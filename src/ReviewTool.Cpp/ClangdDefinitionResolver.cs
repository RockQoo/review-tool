using System.Text.Json.Nodes;
using ReviewTool.Core;
using ReviewTool.Cpp.Lsp;

namespace ReviewTool.Cpp;

// 트레일용 정의 찾기(C++). 분석(analyze)과는 다른 clangd 프로세스를 화면 서버가 따로 띄운다.
// - 처음 누를 때 띄우고(지연 시작), 화면 서버가 끝나거나 그 대상을 다시 분석하기 시작하면 끈다(TrailService).
//   분석과 같은 data/<대상>/clangd 의 compile_commands.json·색인 캐시를 쓴다(대상 저장소에는 쓰지 않음).
// - 파일 열기(didOpen)는 정의를 물을 그 파일과, 정의·구현이 본문 없는 선언으로 오면 그 선언 파일(MoveToBodyAsync)만 한다.
//   최근 몇 개만 열어 둔다. 이 프로세스는 분석과 별개라 열어 둔 파일이 저장된 분석 결과(호출 수)에 영향을 주지 않는다.
// - clangd 가 죽었으면(충돌·강제 종료) 다음 요청 때 다시 띄운다.
// - 정의 위치의 한정 이름·종류는 workspace/symbol(색인)로 붙인다. 정의 파일을 새로 열지 않는다.
public sealed partial class ClangdDefinitionResolver(TargetConfig config, WorkPaths paths) : IDefinitionResolver
{
    private const Int32 MaxOpenDocs = 4;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<string, bool> _filter = GlobMatcher.Build(config.IncludePatterns, config.ExcludePatterns);
    private readonly LinkedList<string> _openFiles = new();
    // 열 때의 파일 크기·수정 시각(바뀌었으면 다시 연다)
    private readonly Dictionary<string, (Int64 Length, Int64 WriteTicks)> _openStamps = [];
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
            var session = await SessionAsync(path, cancellationToken);
            await OpenAsync(session, path, cancellationToken);
            return await ResolveOpenedAsync(session, relativeFile, path, line, column, cancellationToken);
        }
        catch (Exception ex) when (IsRequestFailure(ex))
        {
            return DefinitionResult.Failed($"clangd 요청 실패: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    // clangd 요청 실패로 알릴 예외. ObjectDisposedException 은 InvalidOperationException 의 하위 형식이라 빼야
    // TrailService 가 "정의 찾기가 꺼졌습니다"로 알린다.
    private static bool IsRequestFailure(Exception ex) =>
        ex is not ObjectDisposedException &&
        ex is LspException or TimeoutException or IOException or FileNotFoundException or InvalidOperationException;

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

    // 죽은 clangd(충돌·강제 종료)는 버리고 다시 띄운다. 살아 있으면 그대로.
    private async Task<ClangdSession> SessionAsync(string firstFile, CancellationToken ct)
    {
        if (_session is { HasExited: true } dead)
        {
            _session = null;
            _openFiles.Clear();
            _openStamps.Clear();
            await dead.DisposeAsync();
        }
        return _session ?? await StartAsync(firstFile, ct);
    }

    private async Task<ClangdSession> StartAsync(string firstFile, CancellationToken ct)
    {
        var dbDir = paths.CompileDbDirectory;
        // 지금 설정으로 컴파일 옵션을 만든다(분석과 같은 규칙, data/<대상>/clangd 에만 씀). 분석 뒤 설정을 바꿨으면
        // 옛 옵션이 남아 있으므로 내용이 다를 때만 다시 쓴다(같으면 그대로 두어 색인 캐시를 그대로 쓴다).
        CompileDatabase.Write(CompileDatabase.Build(config, _filter, []), dbDir);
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
            _openStamps.Clear();
            throw;
        }
        _session = session;
        return session;
    }

    // 최근에 연 몇 파일만 열어 둔다(같은 함수 안을 연달아 누르면 다시 해석하지 않게).
    // 열어 둔 뒤 파일이 바뀌었으면(크기·수정 시각) 닫고 지금 내용으로 다시 연다(옛 내용에 새 줄·열을 묻지 않게).
    private async Task OpenAsync(ClangdSession session, string path, CancellationToken ct)
    {
        var stamp = StampOf(path);
        var node = _openFiles.Find(path);
        if (node is not null)
        {
            _openFiles.Remove(node);
            _openFiles.AddFirst(node);
            if (_openStamps.GetValueOrDefault(path) == stamp)
            {
                return;
            }
            await session.CloseAsync(path, ct);
            await session.OpenAsync(path, ct);
            _openStamps[path] = stamp;
            return;
        }
        await session.OpenAsync(path, ct);
        _openFiles.AddFirst(path);
        _openStamps[path] = stamp;
        while (_openFiles.Count > MaxOpenDocs)
        {
            var last = _openFiles.Last!.Value;
            _openFiles.RemoveLast();
            _openStamps.Remove(last);
            await session.CloseAsync(last, ct);
        }
    }

    private static (Int64 Length, Int64 WriteTicks) StampOf(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? (info.Length, info.LastWriteTimeUtc.Ticks) : (-1, 0);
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
            _openStamps.Clear();
        }
        finally
        {
            _gate.Release();
        }
    }
}
