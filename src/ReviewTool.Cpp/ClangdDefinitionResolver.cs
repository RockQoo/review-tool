using System.Text.Json.Nodes;
using ReviewTool.Core;
using ReviewTool.Cpp.Lsp;

namespace ReviewTool.Cpp;

// 트레일용 정의 찾기(C++). 분석(analyze)과는 다른 clangd 프로세스를 화면 서버가 따로 띄운다.
// - 처음 누를 때 띄우고(지연 시작), 화면 서버가 끝나거나 그 대상을 다시 분석하기 시작하면 끈다(TrailService).
//   분석과 같은 data/<대상>/clangd 의 compile_commands.json·색인 캐시를 쓴다(대상 저장소에는 쓰지 않음).
// - 파일 열기(didOpen)는 정의를 물을 그 파일 하나만 하고, 최근 몇 개만 열어 둔다. 이 프로세스는 분석과 별개라
//   열어 둔 파일이 저장된 분석 결과(호출 수)에 영향을 주지 않는다.
// - 정의 위치의 한정 이름·종류는 workspace/symbol(색인)로 붙인다. 정의 파일을 새로 열지 않는다.
public sealed class ClangdDefinitionResolver(TargetConfig config, WorkPaths paths) : IDefinitionResolver
{
    private const Int32 MaxOpenDocs = 4;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<string, bool> _filter = GlobMatcher.Build(config.IncludePatterns, config.ExcludePatterns);
    private readonly LinkedList<string> _openFiles = new();
    private ClangdSession? _session;
    // 끌 때 진행 중인 요청(색인 기다리기 등)을 멈춘다
    private readonly CancellationTokenSource _life = new();
    private bool _isDisposed;

    public bool IsReady => _session is not null;

    public SourceSpan? SpanAt(IReadOnlyList<string> lines, Int32 nameLine, Int32 nameColumn)
    {
        var textLines = lines as string[] ?? [.. lines];
        if (nameLine < 1 || nameLine > textLines.Length)
        {
            return null;
        }
        var span = FunctionBody.Find(textLines, nameLine - 1, nameColumn);
        return new SourceSpan(span.StartLine, span.EndLine, span.HasBody);
    }

    public async Task<DefinitionResult> ResolveAsync(string relativeFile, Int32 line, Int32 column,
                                                     CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _life.Token);
        cancellationToken = linked.Token;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            var path = Path.GetFullPath(Path.Combine(config.Root, relativeFile));
            if (!File.Exists(path))
            {
                return DefinitionResult.Failed($"파일이 없습니다: {relativeFile}");
            }
            var session = _session ?? await StartAsync(path, cancellationToken);
            await OpenAsync(session, path, cancellationToken);

            var position = new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = PathUri.ToUri(path) },
                ["position"] = new JsonObject { ["line"] = line - 1, ["character"] = column },
            };
            var definitions = Locations(
                await session.RawRequestAsync("textDocument/definition", position.DeepClone(), cancellationToken));
            // 가상 함수면 파생 클래스의 구현들. 가상이 아니면 빈 답이다.
            List<(string Path, Int32 Line0, Int32 Col)> implementations;
            try
            {
                implementations = Locations(await session.RawRequestAsync("textDocument/implementation",
                                                                          position.DeepClone(), cancellationToken));
            }
            catch (Exception ex) when (ex is LspException or TimeoutException)
            {
                implementations = [];
            }
            if (definitions.Count == 0 && implementations.Count == 0)
            {
                return await ByNameAsync(session, path, line, column, cancellationToken);
            }

            var targets = new List<DefinitionTarget>();
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (loc, via) in definitions.Select(d => (d, "정의"))
                                           .Concat(implementations.Select(i => (i, "구현"))))
            {
                if (!seenKeys.Add($"{loc.Path}|{loc.Line0}"))
                {
                    continue;
                }
                var target = await DescribeAsync(session, loc, cancellationToken);
                target.Via = via;
                targets.Add(target);
            }
            // 누른 자리를 품은 함수 자신으로 풀렸다: 진짜 재귀일 수도 있지만, 템플릿 안의 의존 이름 호출은 clangd 가 어림으로
            // 자기 자신을 주는 것을 실측했다(오버로드가 따로 있는데도). 이름으로 찾은 후보를 더해 사람이 고르게 한다.
            if (targets is [{ IsExternal: false } only] &&
                string.Equals(only.File, relativeFile, StringComparison.OrdinalIgnoreCase) &&
                only.StartLine <= line && line <= only.EndLine)
            {
                only.Via = "정의(자기 자신: 재귀이거나 템플릿 안 호출)";
                only.IsGuess = true;
                var byName = await ByNameAsync(session, path, line, column, cancellationToken);
                targets.AddRange(byName.Targets.Where(t => !(t.File == only.File && t.StartLine == only.StartLine)));
            }
            // 정의(선언만 있는 순수 가상 등)와 구현이 함께 오면 사람이 고른다. 하나면 바로 붙인다.
            return DefinitionResult.Found(targets);
        }
        catch (Exception ex) when (ex is LspException or TimeoutException or IOException or FileNotFoundException or
                                   InvalidOperationException)
        {
            return DefinitionResult.Failed($"clangd 요청 실패: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    private const Int32 MaxNameMatches = 12;

    // clangd 가 그 자리의 정의를 못 줄 때(실측: 헤더를 혼자 해석하면 그 헤더가 직접 include 하지 않은 std::span 같은 형식이
    // 안 풀려 같은 파일의 멤버 호출까지 빈 답). 색인에서 같은 이름의 심볼을 찾아 "이름으로 찾음(추정)" 후보로 낸다.
    // 하나여도 추정이라 화면이 고르게 한다. 그 파일의 해석 오류도 이유에 붙인다(못 본 것을 숨기지 않는다).
    private async Task<DefinitionResult> ByNameAsync(ClangdSession session, string path, Int32 line, Int32 column,
                                                     CancellationToken ct)
    {
        var lines = await File.ReadAllLinesAsync(path, ct);
        var token = line >= 1 && line <= lines.Length ? WordAt(lines[line - 1], column) : "";
        var (errorCount, firstErrors) = session.ErrorsOf(path);
        var why = errorCount > 0
            ? $"clangd 가 이 파일을 해석하며 오류 {errorCount}개를 냈습니다(예: {string.Join(" / ", firstErrors)}). " +
                "헤더가 쓰는 형식을 직접 include 하지 않으면 혼자 해석할 때 이름이 안 풀릴 수 있습니다."
            : "";
        if (token.Length == 0 || !char.IsLetter(token[0]) && token[0] != '_')
        {
            return DefinitionResult.NotFound("이름이 아닙니다");
        }
        JsonArray symbols;
        try
        {
            symbols = await session.WorkspaceSymbolAsync(token, ct);
        }
        catch (Exception ex) when (ex is LspException or TimeoutException)
        {
            symbols = [];
        }
        var targets = new List<DefinitionTarget>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in symbols.OfType<JsonObject>().Where(s => s["name"]?.GetValue<string>() == token)
                              .Take(MaxNameMatches))
        {
            var uri = s["location"]?["uri"]?.GetValue<string>();
            var start = s["location"]?["range"]?["start"];
            if (uri is null || start is null)
            {
                continue;
            }
            var loc = (PathUri.ToPath(uri), start["line"]!.GetValue<Int32>(), start["character"]!.GetValue<Int32>());
            if (!seenKeys.Add($"{loc.Item1}|{loc.Item2}"))
            {
                continue;
            }
            var target = await DescribeAsync(session, loc, ct);
            target.Via = "이름으로 찾음(추정)";
            target.IsGuess = true;
            targets.Add(target);
        }
        // 분석 범위 안에 같은 이름이 있으면 범위 밖(표준 라이브러리의 end, size 등)은 빼서 후보를 줄인다
        if (targets.Any(t => !t.IsExternal))
        {
            targets.RemoveAll(t => t.IsExternal);
        }
        if (targets.Count == 0)
        {
            return DefinitionResult.NotFound(why.Length > 0
                                                 ? $"정의를 찾지 못함. {why}"
                                                 : "정의를 찾지 못함(키워드·매크로·템플릿 인자이거나 색인에 없음)");
        }
        return new DefinitionResult(DefinitionStatus.Found, targets, why.Length > 0
                                    ? $"clangd 가 이 자리의 정의를 주지 않아 이름으로 찾았습니다. {why}"
                                    : "clangd 가 이 자리의 정의를 주지 않아 이름으로 찾았습니다.");
    }

    // 색인을 기다리는 조용한 시간, 설정값(cpp.indexTimeoutSeconds)을 묶는 범위
    private const Int32 IndexQuietSeconds = 3;
    private const Int32 MinIndexTimeoutSeconds = 10;
    private const Int32 MaxIndexTimeoutSeconds = 120;

    private async Task<ClangdSession> StartAsync(string firstFile, CancellationToken ct)
    {
        var dbDir = paths.CompileDbDirectory;
        if (!File.Exists(Path.Combine(dbDir, "compile_commands.json")))
        {
            // 아직 분석하지 않은 대상: 분석과 같은 규칙으로 컴파일 옵션을 만든다(data/<대상>/clangd 에만 씀)
            CompileDatabase.Write(CompileDatabase.Build(config, _filter, []), dbDir);
        }
        var session =
            await ClangdSession.StartAsync(ClangdSession.FindClangd(config.Cpp.Clangd), config.Root, dbDir, ct);
        try
        {
            // 다른 파일의 정의는 색인으로 찾는다. 분석 때 만든 캐시를 읽는 동안 기다린다(캐시가 최신이면 금방 끝남).
            await OpenAsync(session, firstFile, ct);
            var indexTimeoutSeconds = Math.Clamp(config.Cpp.IndexTimeoutSeconds, MinIndexTimeoutSeconds,
                                                 MaxIndexTimeoutSeconds);
            await session.WaitForIndexAsync(TimeSpan.FromSeconds(IndexQuietSeconds),
                                            TimeSpan.FromSeconds(indexTimeoutSeconds), ct);
        }
        catch
        {
            await session.DisposeAsync();
            _openFiles.Clear();
            throw;
        }
        _session = session;
        return session;
    }

    // 최근에 연 몇 파일만 열어 둔다(같은 함수 안을 연달아 누르면 다시 해석하지 않게)
    private async Task OpenAsync(ClangdSession session, string path, CancellationToken ct)
    {
        var node = _openFiles.Find(path);
        if (node is not null)
        {
            _openFiles.Remove(node);
            _openFiles.AddFirst(node);
            return;
        }
        await session.OpenAsync(path, ct);
        _openFiles.AddFirst(path);
        while (_openFiles.Count > MaxOpenDocs)
        {
            var last = _openFiles.Last!.Value;
            _openFiles.RemoveLast();
            await session.CloseAsync(last, ct);
        }
    }

    private static List<(string Path, Int32 Line0, Int32 Col)> Locations(JsonNode? result)
    {
        var locations = new List<(string, Int32, Int32)>();
        var items = result switch
        {
            JsonArray results => results.OfType<JsonObject>(),
            JsonObject single => [single],
            _ => [],
        };
        foreach (var o in items)
        {
            // Location(uri, range) 또는 LocationLink(targetUri, targetSelectionRange)
            var uri = (o["uri"] ?? o["targetUri"])?.GetValue<string>();
            var start = (o["range"] ?? o["targetSelectionRange"])?["start"];
            if (uri is not null && start is not null)
            {
                locations.Add(
                    (PathUri.ToPath(uri), start["line"]!.GetValue<Int32>(), start["character"]!.GetValue<Int32>()));
            }
        }
        return locations;
    }

    private async Task<DefinitionTarget> DescribeAsync(ClangdSession session, (string Path, Int32 Line0, Int32 Col) loc,
                                                       CancellationToken ct)
    {
        var lines = File.Exists(loc.Path) ? await File.ReadAllLinesAsync(loc.Path, ct) : [];
        var token = loc.Line0 < lines.Length ? WordAt(lines[loc.Line0], loc.Col) : "";
        // 구현(implementation)·정의가 헤더의 선언(본문 없음)을 주면, 그 선언 자리에서 다시 정의를 묻는다(실측: 구현 요청은
        // override 선언을 준다). 선언 파일을 여는 것은 이 정의 찾기용 clangd 안에서만이라 저장된 분석 결과와 무관하다.
        if (IsInside(loc.Path, out _) && loc.Line0 < lines.Length &&
            !FunctionBody.Find(lines, loc.Line0, loc.Col).HasBody &&
            GuessKind(lines, loc.Line0, loc.Col, token) == DefinitionKind.Function)
        {
            await OpenAsync(session, loc.Path, ct);
            var defs = Locations(await session.RawRequestAsync("textDocument/definition", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = PathUri.ToUri(loc.Path) },
                ["position"] = new JsonObject { ["line"] = loc.Line0, ["character"] = loc.Col },
            }, ct));
            foreach (var d in defs.Where(d => (d.Path, d.Line0) != (loc.Path, loc.Line0) && IsInside(d.Path, out _) &&
                                         File.Exists(d.Path)))
            {
                var defLines = await File.ReadAllLinesAsync(d.Path, ct);
                if (d.Line0 < defLines.Length && FunctionBody.Find(defLines, d.Line0, d.Col).HasBody)
                {
                    (loc, lines) = (d, defLines);
                    token = WordAt(lines[loc.Line0], loc.Col);
                    break;
                }
            }
        }
        var (qualified, kind) = await QualifyAsync(session, token, loc, ct);
        kind ??= GuessKind(lines, loc.Line0, loc.Col, token);
        var target = new DefinitionTarget
        {
            Name = qualified ?? token,
            Kind = kind.Value,
            NameLine = loc.Line0 + 1,
            NameColumn = loc.Col,
        };
        if (!IsInside(loc.Path, out var rel))
        {
            target.IsExternal = true;
            target.File = loc.Path;
            target.StartLine = target.EndLine = loc.Line0 + 1;
            return target;
        }
        target.File = rel;
        TrailSource.Fill(target, lines, this);
        return target;
    }

    // 색인에서 같은 이름·같은 위치의 심볼을 찾아 소속(containerName)과 종류를 붙인다. 못 찾으면 (null, null).
    private static async Task<(string? Name, DefinitionKind? Kind)> QualifyAsync(
        ClangdSession session, string token, (string Path, Int32 Line0, Int32 Col) loc, CancellationToken ct)
    {
        if (token.Length == 0)
        {
            return (null, null);
        }
        JsonArray symbols;
        try
        {
            symbols = await session.WorkspaceSymbolAsync(token, ct);
        }
        catch (Exception ex) when (ex is LspException or TimeoutException)
        {
            return (null, null);
        }
        var uri = PathUri.ToUri(loc.Path);
        foreach (var s in symbols.OfType<JsonObject>())
        {
            var at = s["location"];
            if (s["name"]?.GetValue<string>() != token ||
                at?["range"]?["start"]?["line"]?.GetValue<Int32>() != loc.Line0 ||
                !string.Equals(at["uri"]?.GetValue<string>(), uri, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var container = s["containerName"]?.GetValue<string>() ?? "";
            var kind = s["kind"]?.GetValue<Int32>() switch
            {
                LspSymbolKind.Class or LspSymbolKind.Enum or LspSymbolKind.Interface or LspSymbolKind.Struct
                    or LspSymbolKind.TypeParameter => DefinitionKind.Type,
                LspSymbolKind.Method => DefinitionKind.Method,
                LspSymbolKind.Constructor => DefinitionKind.Constructor,
                LspSymbolKind.Property or LspSymbolKind.Field or LspSymbolKind.EnumMember => DefinitionKind.Field,
                LspSymbolKind.Function => DefinitionKind.Function,
                LspSymbolKind.Variable or LspSymbolKind.Constant => DefinitionKind.Variable,
                _ => DefinitionKind.Other,
            };
            return (container.Length > 0 ? $"{container}::{token}" : token, kind);
        }
        return (null, null);
    }

    // 색인에 없는 정의(지역 변수·매개변수 등): 이름 뒤가 '(' 면 함수, 앞이 class/struct 면 형식, 아니면 변수
    private static DefinitionKind GuessKind(string[] lines, Int32 line0, Int32 col, string token)
    {
        if (line0 >= lines.Length)
        {
            return DefinitionKind.Other;
        }
        var text = lines[line0];
        var after = text[Math.Min(text.Length, col + token.Length)..].TrimStart();
        var before = text[..Math.Min(col, text.Length)].TrimEnd();
        if (before.EndsWith("class", StringComparison.Ordinal) || before.EndsWith("struct", StringComparison.Ordinal) ||
            before.EndsWith("enum", StringComparison.Ordinal))
        {
            return DefinitionKind.Type;
        }
        return after.StartsWith('(') ? DefinitionKind.Function : DefinitionKind.Variable;
    }

    private static string WordAt(string text, Int32 col)
    {
        if (col < 0 || col >= text.Length)
        {
            return "";
        }
        var end = col;
        while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_' || text[end] == '~'))
        {
            end++;
        }
        return text[col..end];
    }

    private bool IsInside(string path, out string rel)
    {
        rel = Path.GetRelativePath(config.Root, path).Replace('\\', '/');
        return !rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel) && _filter(rel) &&
               !CompileDatabase.IsBuildOutput(rel);
    }

    public async ValueTask DisposeAsync()
    {
        if (_isDisposed)
        {
            return;
        }
        _isDisposed = true;
        await _life.CancelAsync();
        await _gate.WaitAsync();
        try
        {
            if (_session is not null)
            {
                await _session.DisposeAsync();
                _session = null;
            }
            _openFiles.Clear();
        }
        finally
        {
            _gate.Release();
        }
    }
}
