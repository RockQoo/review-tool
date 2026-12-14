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
public sealed partial class ClangdDefinitionResolver(TargetConfig config, WorkPaths paths) : IDefinitionResolver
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
            return await ResolveOpenedAsync(session, relativeFile, path, line, column, cancellationToken);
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

    // 열어 둔 파일의 한 자리에서 정의·구현을 묻고 후보로 만든다. 둘 다 없으면 이름으로 찾는다.
    private async Task<DefinitionResult> ResolveOpenedAsync(ClangdSession session, string relativeFile, string path,
                                                            Int32 line, Int32 column, CancellationToken ct)
    {
        var position = new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = PathUri.ToUri(path) },
            ["position"] = new JsonObject { ["line"] = line - 1, ["character"] = column },
        };
        var definitions = Locations(
            await session.RawRequestAsync("textDocument/definition", position.DeepClone(), ct));
        var implementations = await ImplementationsAsync(session, position, ct);
        if (definitions.Count == 0 && implementations.Count == 0)
        {
            return await ByNameAsync(session, path, line, column, ct);
        }
        var targets = await DescribeAllAsync(session, definitions, implementations, ct);
        // 누른 자리를 품은 함수 자신으로 풀렸다: 진짜 재귀일 수도 있지만, 템플릿 안의 의존 이름 호출은 clangd 가 어림으로
        // 자기 자신을 주는 것을 실측했다(오버로드가 따로 있는데도). 이름으로 찾은 후보를 더해 사람이 고르게 한다.
        if (targets is [{ IsExternal: false } only] &&
            string.Equals(only.File, relativeFile, StringComparison.OrdinalIgnoreCase) &&
            only.StartLine <= line && line <= only.EndLine)
        {
            only.Via = "정의(자기 자신: 재귀이거나 템플릿 안 호출)";
            only.IsGuess = true;
            var byName = await ByNameAsync(session, path, line, column, ct);
            targets.AddRange(byName.Targets.Where(t => !(t.File == only.File && t.StartLine == only.StartLine)));
        }
        // 정의(선언만 있는 순수 가상 등)와 구현이 함께 오면 사람이 고른다. 하나면 바로 붙인다.
        return DefinitionResult.Found(targets);
    }

    // 가상 함수면 파생 클래스의 구현들. 가상이 아니면 빈 답이다.
    private static async Task<List<(string Path, Int32 Line0, Int32 Col)>> ImplementationsAsync(
        ClangdSession session, JsonObject position, CancellationToken ct)
    {
        try
        {
            return Locations(await session.RawRequestAsync("textDocument/implementation", position.DeepClone(), ct));
        }
        catch (Exception ex) when (ex is LspException or TimeoutException)
        {
            return [];
        }
    }

    // 정의 다음 구현 순서로, 같은 자리(파일|줄)는 한 번만 후보로 만든다.
    private async Task<List<DefinitionTarget>> DescribeAllAsync(
        ClangdSession session, List<(string Path, Int32 Line0, Int32 Col)> definitions,
        List<(string Path, Int32 Line0, Int32 Col)> implementations, CancellationToken ct)
    {
        var targets = new List<DefinitionTarget>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (loc, via) in definitions.Select(d => (d, "정의"))
                                       .Concat(implementations.Select(i => (i, "구현"))))
        {
            if (!seenKeys.Add($"{loc.Path}|{loc.Line0}"))
            {
                continue;
            }
            var target = await DescribeAsync(session, loc, ct);
            target.Via = via;
            targets.Add(target);
        }
        return targets;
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
