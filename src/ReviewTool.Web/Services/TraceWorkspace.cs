using ReviewTool.Core;
using ReviewTool.Cpp;

namespace ReviewTool.Web.Services;

// 대상 목록, 저장된 분석 결과, 진행 중인 재분석을 들고 있는 싱글턴.
// 분석은 한 번에 하나만 돈다(clangd 가 무겁다).
public sealed class TraceWorkspace(IConfiguration configuration, IWebHostEnvironment environment,
                                   ILogger<TraceWorkspace> logger) : IDisposable
{
    private readonly object _lock = new();
    private readonly Dictionary<string, TraceGraph> _graphs = [];
    private readonly Dictionary<string, TraceIndex> _indexes = [];
    private CancellationTokenSource? _running;

    public event Action? Changed;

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

    // ---- 대상 추가 (폴더 고르기 → 설정 제안 → 저장) ----

    // C++ 소스가 없고 .csproj·.cs 가 있으면 C# 감지기
    public TargetSuggestion Suggest(string folder) =>
        ReviewTool.CSharp.CSharpTargetDetector.IsCSharpFolder(folder)
            ? ReviewTool.CSharp.CSharpTargetDetector.Suggest(folder)
            : CppTargetDetector.Suggest(folder);

    public string SaveTarget(TargetConfig config, bool shouldOverwrite)
    {
        config.Name = CppTargetDetector.SanitizeName(config.Name);
        var path = config.Save(TargetsDirectory, shouldOverwrite);
        lock (_lock)
        {
            _graphs.Remove(config.Name);
            _indexes.Remove(config.Name);
        }
        // 같은 이름으로 덮어쓰면 이전 설정(다른 폴더일 수 있음)의 결과는 버린다. 색인 캐시는 clangd 가 알아서 갱신한다.
        var trace = new WorkPaths(DataDirectory, config.Name).TraceFile;
        if (File.Exists(trace))
        {
            File.Delete(trace);
        }
        Changed?.Invoke();
        return path;
    }

    public bool HasTarget(string name) => File.Exists(ConfigPath(CppTargetDetector.SanitizeName(name)));

    // 브라우저는 내 PC 폴더를 못 보므로 서버가 목록을 대신 읽어 준다(이 서버는 127.0.0.1 전용).
    public static IReadOnlyList<FolderEntry> ListFolders(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return DriveInfo.GetDrives().Where(d => d.IsReady)
                .Select(d => new FolderEntry(d.Name.TrimEnd('\\'), d.RootDirectory.FullName, false)).ToList();
        }
        var dir = new DirectoryInfo(path);
        if (!dir.Exists)
        {
            return [];
        }
        try
        {
            return dir.EnumerateDirectories()
                .Where(d => !d.Attributes.HasFlag(FileAttributes.Hidden) && !d.Name.StartsWith('.') &&
                            d.Name is not ("bin" or "obj" or "node_modules"))
                .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .Select(d => new FolderEntry(d.Name, d.FullName, IsProjectFolder(d)))
                .ToList();
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool IsProjectFolder(DirectoryInfo dir)
    {
        try
        {
            return dir.EnumerateFiles().Any(f => f.Extension is ".sln" or ".slnx" or ".vcxproj" or ".csproj" ||
                                                 f.Name is "CMakeLists.txt" or "compile_flags.txt" or
                                                 "compile_commands.json");
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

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

    // ---- 전후 비교 ----

    public IReadOnlyList<SnapshotStore.Snapshot> ListSnapshots(string name) =>
        SnapshotStore.List(new WorkPaths(DataDirectory, name));

    public SnapshotStore.Snapshot? SaveBaseline(string name) =>
        Get(name) is { } loaded ? SnapshotStore.SaveBaseline(new WorkPaths(DataDirectory, name), loaded.Graph) : null;

    // 검토 기록(확인·보류·메모). 탭이 여러 개여도 같은 파일을 쓰므로 저장은 잠그고, 읽을 때는 파일에서 새로 읽는다.
    public ReviewLog LoadReview(string name)
    {
        lock (_reviewLock)
        {
            return ReviewLog.Load(ReviewLog.PathOf(new WorkPaths(DataDirectory, name)));
        }
    }

    // 표시 하나를 바꿔 저장한다. 다른 탭이 그사이 남긴 표시를 덮지 않게 파일에서 읽어 고친 뒤 쓴다.
    public ReviewLog UpdateReview(string name, Action<ReviewLog> change)
    {
        lock (_reviewLock)
        {
            var path = ReviewLog.PathOf(new WorkPaths(DataDirectory, name));
            var log = ReviewLog.Load(path);
            change(log);
            log.Save(path);
            return log;
        }
    }

    private readonly object _reviewLock = new();

    // 비교 기준 결과(코드 포함). 코드 칸의 "바뀐 줄 보기"와 지워진 함수 보기에 쓴다.
    public TraceGraph? LoadSnapshot(string name, string snapshotId) =>
        SnapshotStore.Load(new WorkPaths(DataDirectory, name), snapshotId);

    public SnapshotComparer.CompareResult? Compare(string name, string snapshotId)
    {
        var current = Get(name);
        var baseline = SnapshotStore.Load(new WorkPaths(DataDirectory, name), snapshotId);
        return current is null || baseline is null ? null : SnapshotComparer.Compare(baseline, current.Value.Graph);
    }

    // 신선도 확인 결과를 다시 쓰는 시간
    private const Int32 FreshnessCacheSeconds = 10;

    // 분석 결과가 지금 코드와 같은지. 파일 목록·크기·시각 비교(다르면 해시)라 분석은 돌리지 않는다.
    // 저장소를 도는 일이라 화면 스레드가 아니라 백그라운드에서 하고, 같은 대상의 진행 중·최근(10초) 검사는
    // 탭이 여러 개여도 하나를 같이 쓴다.
    public Task<FreshnessReport> CheckFreshnessAsync(string name)
    {
        var loaded = Get(name);
        if (loaded is null)
        {
            return Task.FromResult(new FreshnessReport(FreshnessState.Unknown, [], [], [], false, "분석 결과가 없습니다."));
        }
        var graph = loaded.Value.Graph;
        lock (_lock)
        {
            if (_freshnessChecks.TryGetValue(name, out var cached) && ReferenceEquals(cached.Graph, graph) &&
                (!cached.Task.IsCompleted ||
                 DateTime.UtcNow - cached.StartedAt < TimeSpan.FromSeconds(FreshnessCacheSeconds)))
            {
                return cached.Task;
            }
            var task = Task.Run(() => EvaluateFreshness(name, graph));
            _freshnessChecks[name] = (graph, task, DateTime.UtcNow);
            return task;
        }
    }

    private readonly Dictionary<string, (TraceGraph Graph, Task<FreshnessReport> Task, DateTime StartedAt)>
        _freshnessChecks = [];

    private FreshnessReport EvaluateFreshness(string name, TraceGraph graph)
    {
        try
        {
            var config = LoadConfig(name);
            var inputs = AnalyzerFor(config.Language).EnumerateInputs(config);
            return Freshness.Evaluate(graph, inputs, config.ContentHash());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                                       NotSupportedException or System.Text.Json.JsonException)
        {
            // 설정을 손으로 고치는 중(문법 오류)이면 "확인 불가"로 두고, 고치면 다음 검사에서 돌아온다
            return new FreshnessReport(FreshnessState.Unknown, [], [], [], false, ex.Message);
        }
    }

    public bool StartAnalysis(string name)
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
        _ = Task.Run(async () =>
        {
            try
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
        });
        Changed?.Invoke();
        return true;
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
