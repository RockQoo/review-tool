namespace ReviewTool.Core;

// 메시지 통로: 같은 프로세스 안 메시지를 호출 선(Resolution = Message)으로 잇기
public static partial class MessagePass
{
    // 같은 프로세스 안 메시지: 보낸 함수 → 같은 이름을 받는 함수. 받는 곳이 여러 프로세스에 있으면 보낸 쪽과 같은 프로세스만.
    private static Int32 LinkInProcess(TraceGraph graph)
    {
        var inProcess = graph.Channels.Where(c => !c.IsCrossProcess).Select(c => c.Name).ToHashSet();
        if (inProcess.Count == 0)
        {
            return 0;
        }
        var processes = new ProcessMap(graph);
        var receivers = ReceiversOf(graph, inProcess);
        var existingEdges = graph.Edges.Select(e => (e.From, e.To)).ToHashSet();
        var madeEdges = new Dictionary<(string, string), TraceEdge>();
        var linked = 0;
        foreach (var send in graph.Messages.Where(m => m.Role == MessageRole.Send && inProcess.Contains(m.Channel))
                                 .ToList())
        {
            if (!receivers.TryGetValue((send.Channel, send.Key), out var targets))
            {
                continue;
            }
            // 보낸 쪽 프로세스를 알면 같은 프로세스의 받는 곳만. 모르는 공용 코드(또는 프로세스 구분 없는 대상)만 전부.
            var from = processes.Of(send.NodeId);
            var chosenTargets = from.Length > 0 ? targets.Where(t => processes.Of(t) == from).ToList() : targets;
            foreach (var to in chosenTargets)
            {
                linked += LinkSend(graph, send, to, existingEdges, madeEdges);
            }
        }
        return linked;
    }

    // (통로, 이름) → 받는 함수들
    private static Dictionary<(string Channel, string Key), List<string>> ReceiversOf(TraceGraph graph,
                                                                                      HashSet<string> channels) =>
        graph.Messages.Where(m => m.Role == MessageRole.Receive && channels.Contains(m.Channel))
            .GroupBy(m => (m.Channel, m.Key))
            .ToDictionary(keyNodeIds => keyNodeIds.Key,
                          keyNodeIds => keyNodeIds.Select(m => m.NodeId).Distinct().ToList());

    // 보낸 함수 → 받는 함수 선을 (없으면 만들어) 보낸 줄을 호출 위치로 단다. 새로 만든 선 수(0 또는 1)를 돌려준다.
    private static Int32 LinkSend(TraceGraph graph, MessageSite send, string to,
                                  HashSet<(string From, string To)> existingEdges,
                                  Dictionary<(string, string), TraceEdge> madeEdges)
    {
        var linked = 0;
        if (!madeEdges.TryGetValue((send.NodeId, to), out var edge))
        {
            if (!existingEdges.Add((send.NodeId, to)))
            {
                // 이미 정적 호출로 이어져 있음
                return 0;
            }
            edge =
                madeEdges[(send.NodeId, to)] =
                    new TraceEdge { From = send.NodeId, To = to, Resolution = "Message" };
            graph.Edges.Add(edge);
            linked++;
        }
        if (!edge.CallSites.Any(s => s.Line == send.Site.Line))
        {
            edge.CallSites.Add(
                new SourceRef { File = send.Site.File, Line = send.Site.Line, Column = send.Site.Column });
        }
        return linked;
    }
}
