using ReviewTool.Core;

namespace ReviewTool.Web.Services;

// 전후 비교, 검토 기록, 신선도 확인
public sealed partial class TraceWorkspace
{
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
}
