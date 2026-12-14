namespace ReviewTool.Core;

// "이 함수를 바꾸면 어떤 진입점(패킷)이 영향을 받나": 호출자를 거슬러 올라가 닿는 진입점과, 각각의 대표 경로 하나.
public static class ImpactAnalyzer
{
    // Path: 진입점 → … → 대상
    public sealed record ImpactedEntry(EntryPoint Entry, IReadOnlyList<string> PathIds);

    public sealed record ImpactResult(string TargetId, IReadOnlyList<ImpactedEntry> Entries, Int32 CallerCount);

    // 증명하지 못하는 것. 결과와 함께 항상 보여 준다(빈 목록을 "안전"으로 읽지 않게).
    public static readonly string[] Limits =
    [
        "정적 호출만 거슬러 올라갑니다. 디스패처(std::function)·가상 함수·함수 포인터로 부르는 곳은 빠질 수 있습니다.",
        "분석 범위 밖(다른 프로세스, 타이머, 배치)에서 부르는 경로는 나오지 않습니다.",
        "영향받는 진입점이 없다는 것은 \"찾지 못했다\"는 뜻이지 \"바꿔도 안전하다\"는 뜻이 아닙니다.",
    ];

    public static ImpactResult Analyze(TraceGraph graph, string targetId)
    {
        var callers = CallersOf(graph);
        var nodeEntries = graph.EntryPoints.GroupBy(e => e.NodeId)
            .ToDictionary(nodeEntryPoints => nodeEntryPoints.Key, nodeEntryPoints => nodeEntryPoints.First());

        // 대상에서 위로 너비 우선. next[x] = x 에서 대상 쪽으로 한 걸음 (가장 짧은 경로가 대표 경로가 된다)
        var nextIds = new Dictionary<string, string?> { [targetId] = null };
        var pendingIds = new Queue<string>();
        pendingIds.Enqueue(targetId);
        var impactedEntries = new List<ImpactedEntry>();
        while (pendingIds.Count > 0)
        {
            var id = pendingIds.Dequeue();
            if (nodeEntries.TryGetValue(id, out var entry))
            {
                impactedEntries.Add(new ImpactedEntry(entry, PathToTarget(nextIds, id)));
            }
            foreach (var caller in callers.GetValueOrDefault(id) ?? [])
            {
                if (nextIds.TryAdd(caller, id))
                {
                    pendingIds.Enqueue(caller);
                }
            }
        }
        return new ImpactResult(targetId,
            impactedEntries.OrderBy(f => f.Entry.Group).ThenBy(f => f.Entry.Label).ToList(),
            nextIds.Count - 1);
    }

    // 함수 → 그 함수를 부르는 함수들(선 순서대로)
    private static Dictionary<string, List<string>> CallersOf(TraceGraph graph)
    {
        var callers = new Dictionary<string, List<string>>();
        foreach (var e in graph.Edges)
        {
            (callers.TryGetValue(e.To, out var callerIds) ? callerIds : callers[e.To] = []).Add(e.From);
        }
        return callers;
    }

    private static List<string> PathToTarget(Dictionary<string, string?> nextIds, string id)
    {
        var pathIds = new List<string>();
        for (var cur = id; cur is not null; cur = nextIds[cur])
        {
            pathIds.Add(cur);
        }
        return pathIds;
    }
}
