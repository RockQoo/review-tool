using ReviewTool.Core;
using ReviewTool.Cpp;

namespace ReviewTool.Web.Services;

// 대상 목록, 저장된 분석 결과, 진행 중인 재분석을 들고 있는 싱글턴.
// 분석은 한 번에 하나만 돈다(clangd 가 무겁다).
public sealed partial class TraceWorkspace(IConfiguration configuration, IWebHostEnvironment environment,
                                   ILogger<TraceWorkspace> logger) : IDisposable
{
    private readonly object _lock = new();
    private readonly Dictionary<string, TraceGraph> _graphs = [];
    private readonly Dictionary<string, TraceIndex> _indexes = [];
    private CancellationTokenSource? _running;

    public event Action? Changed;

    // 분석 clangd 를 띄우기 전에 기다릴 일(대상 이름). 정의 찾기용 clangd 를 끄고 끝날 때까지 기다린다(TrailService).
    // 같은 data/<대상>/clangd 색인 캐시를 두 clangd 가 같이 쓰지 않게.
    public Func<string, Task>? BeforeAnalysis { get; set; }

    public string RepoRoot { get; } = FindRepoRoot(configuration["ReviewTool:Root"], environment.ContentRootPath);
    public string TargetsDirectory => Path.Combine(RepoRoot, "targets");
    public string DataDirectory => Path.Combine(RepoRoot, "data");

    public string? RunningTarget { get; private set; }
    public string StatusMessage { get; private set; } = "";
    public string? LastError { get; private set; }

    public IReadOnlyList<string> ListTargets() =>
        Directory.Exists(TargetsDirectory)
            ? Directory.EnumerateFiles(TargetsDirectory, "*.json").Select(f => Path.GetFileNameWithoutExtension(f))
                  .Order().ToList()
            : [];

    public TargetConfig LoadConfig(string name) => TargetConfig.Load(Path.Combine(TargetsDirectory, name + ".json"));

    public string ConfigPath(string name) => Path.Combine(TargetsDirectory, name + ".json");

    public (TraceGraph Graph, TraceIndex Index)? Get(string name)
    {
        lock (_lock)
        {
            if (_graphs.TryGetValue(name, out var cached))
            {
                return (cached, _indexes[name]);
            }
        }
        var graph = TraceStore.TryLoad(new WorkPaths(DataDirectory, name).TraceFile);
        if (graph is null || !HasSameRoot(graph, name))
        {
            return null;
        }
        var index = new TraceIndex(graph);
        lock (_lock)
        {
            // 읽는 사이에 분석이 끝나 새 결과가 들어왔으면 그것이 우선이다
            if (_graphs.TryGetValue(name, out var newer))
            {
                return (newer, _indexes[name]);
            }
            _graphs[name] = graph;
            _indexes[name] = index;
        }
        return (graph, index);
    }

    // 결과가 지금 설정과 같은 폴더를 분석한 것인지. 설정을 손으로 바꿨을 때 옛 결과를 보여 주지 않기 위해.
    private bool HasSameRoot(TraceGraph graph, string name)
    {
        try
        {
            return string.Equals(Path.GetFullPath(graph.RootDirectory).TrimEnd('\\', '/'),
                                 LoadConfig(name).Root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException)
        {
            return false;
        }
    }

    public static ITraceAnalyzer AnalyzerFor(string language) => language switch
    {
        "cpp" => new CppTraceAnalyzer(),
        "csharp" => new ReviewTool.CSharp.CSharpTraceAnalyzer(),
        _ => throw new NotSupportedException($"지원하지 않는 언어: {language}"),
    };

    public bool TryStartAnalysis(string name)
    {
        lock (_lock)
        {
            if (RunningTarget is not null)
            {
                return false;
            }
            RunningTarget = name;
            LastError = null;
            StatusMessage = "시작";
            _running = new CancellationTokenSource();
        }
        var token = _running.Token;
        _ = Task.Run(() => RunAnalysisAsync(name, token));
        Changed?.Invoke();
        return true;
    }

    // 백그라운드 분석 하나. 결과·취소·실패를 상태 문구로 남기고, 끝나면 "분석 중"을 푼다
    private async Task RunAnalysisAsync(string name, CancellationToken token)
    {
        try
        {
            await (BeforeAnalysis?.Invoke(name) ?? Task.CompletedTask);
            await AnalyzeAndStoreAsync(name, token);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "취소됨";
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "분석 실패 {Target}", name);
            LastError = ex.Message;
            StatusMessage = "실패";
        }
        finally
        {
            lock (_lock)
            {
                RunningTarget = null;
                _running?.Dispose();
                _running = null;
            }
            Changed?.Invoke();
        }
    }

    private async Task AnalyzeAndStoreAsync(string name, CancellationToken token)
    {
        var config = LoadConfig(name);
        var paths = new WorkPaths(DataDirectory, config.Name);
        var analyzer = AnalyzerFor(config.Language);
        var progress = new Progress<AnalysisProgress>(p =>
        {
            StatusMessage = p.Total > 0 ? $"{p.Message} ({p.Done}/{p.Total})" : p.Message;
            Changed?.Invoke();
        });
        var graph = await analyzer.AnalyzeAsync(config, paths, progress, token);
        // 전후 비교의 "직전 분석"
        SnapshotStore.KeepPrevious(paths);
        TraceStore.Save(graph, paths.TraceFile);
        lock (_lock)
        {
            _graphs[name] = graph;
            _indexes[name] = new TraceIndex(graph);
        }
        StatusMessage = $"완료: 함수 {graph.Nodes.Count}개, 호출 {graph.Edges.Count}개, " +
            $"{graph.DurationMs / TraceGraph.MillisecondsPerSecond:F1}초";
    }

    public void CancelAnalysis()
    {
        lock (_lock)
        {
            _running?.Cancel();
        }
    }

    // 앱이 끝날 때(싱글턴 정리) 돌던 분석을 멈추고 토큰 소스를 놓는다.
    public void Dispose()
    {
        lock (_lock)
        {
            _running?.Cancel();
            _running?.Dispose();
            _running = null;
        }
    }

    // targets/ 폴더가 있는 곳을 저장소 루트로 본다. dotnet run 이면 src/ReviewTool.Web 에서 위로 올라간다.
    private static string FindRepoRoot(string? configured, string contentRoot)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }
        foreach (var start in new[] { contentRoot, AppContext.BaseDirectory })
        {
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            {
                if (Directory.Exists(Path.Combine(dir.FullName, "targets")))
                {
                    return dir.FullName;
                }
            }
        }
        return contentRoot;
    }
}

public sealed record FolderEntry(string Name, string FullPath, bool IsProject);
