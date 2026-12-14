namespace ReviewTool.Core;

// 전체 흐름도: 프로세스 × 클래스 지도. 클래스 사이 호출을 묶고, 프로세스를 넘는 패킷을 따로 잇는다.
public static class SystemMap
{
    public sealed record ClassBox(string Id, string Process, Int32 Functions, Int32 Entries);

    // Kind: call(정적 호출), guess(등록·메시지 추정 연결), packet(다른 프로세스로 보낸 패킷)
    public sealed record Link(string From, string To, string Kind, Int32 Count, IReadOnlyList<string> Keys);

    public sealed record Result(IReadOnlyList<string> Processes, IReadOnlyList<ClassBox> Classes,
                                IReadOnlyList<Link> Links);

    // 클래스 이름: Ns::Class::Method → Ns::Class. 클래스 밖 함수는 [상대 경로].
    public static string ClassOf(TraceNode node)
    {
        if (node.Kind == NodeKind.External)
        {
            return "";
        }
        var name = StripTemplate(node.Name);
        var cut = name.LastIndexOf("::", StringComparison.Ordinal);
        if (cut > 0 && node.Kind is NodeKind.Method or NodeKind.Constructor)
        {
            return name[..cut];
        }
        // 프로세스마다 있는 main.cpp 가 합쳐지지 않게 경로째
        return "[" + node.File + "]";
    }

    // 화면용 짧은 이름: Ns::Class → Class, [Server/Zone/main.cpp] → [main.cpp]
    public static string DisplayName(string classId) =>
        classId.StartsWith('[') ? "[" + System.IO.Path.GetFileName(classId.Trim('[', ']')) + "]"
        : classId.Contains("::") ? classId.Split("::")[^1] : classId;

    private static string StripTemplate(string name)
    {
        var sb = new System.Text.StringBuilder();
        var depth = 0;
        foreach (var ch in name)
        {
            if (ch == '<')
            {
                depth++;
            }
            else if (ch == '>')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (depth == 0)
            {
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    public static Result Build(TraceGraph graph, TraceIndex index)
    {
        var processes = new ProcessMap(graph);
        var entryNodes = graph.EntryPoints.Select(e => e.NodeId).ToHashSet();
        var nodeClasses = graph.Nodes.Values.Where(n => n.Kind != NodeKind.External).ToDictionary(n => n.Id, ClassOf);
        var classes = ClassBoxes(graph, processes, entryNodes, nodeClasses);

        var links = new Dictionary<(string, string, string), (Int32 Count, SortedSet<string> Keys)>();
        AddCallLinks(graph, nodeClasses, links);
        AddPacketLinks(graph, nodeClasses, links);
        var mapLinks =
            links.Select(kv => new Link(kv.Key.Item1, kv.Key.Item2, kv.Key.Item3, kv.Value.Count, [.. kv.Value.Keys]))
                .ToList();
        var names =
            classes.Select(c => c.Process).Distinct().OrderBy(p => p.Length == 0).ThenBy(p => p, StringComparer.Ordinal)
                .ToList();
        return new Result(names, classes, mapLinks);
    }

    // 클래스마다 함수가 가장 많이 있는 프로세스에 둔다
    private static List<ClassBox> ClassBoxes(TraceGraph graph, ProcessMap processes, HashSet<string> entryNodes,
                                             Dictionary<string, string> nodeClasses) =>
        nodeClasses.GroupBy(kv => kv.Value).Select(classNodes =>
        {
            var process = classNodes.Select(kv => processes.OfFile(graph.Nodes[kv.Key].File))
                .GroupBy(p => p).OrderByDescending(sameProcesses => sameProcesses.Count())
                .ThenBy(sameProcesses => sameProcesses.Key, StringComparer.Ordinal).First()
                .Key;
            return new ClassBox(classNodes.Key, process, classNodes.Count(),
                                classNodes.Count(kv => entryNodes.Contains(kv.Key)));
        }).OrderBy(c => c.Process, StringComparer.Ordinal).ThenBy(c => c.Id, StringComparer.Ordinal).ToList();

    private static void AddCallLinks(
        TraceGraph graph, Dictionary<string, string> nodeClasses,
        Dictionary<(string, string, string), (Int32 Count, SortedSet<string> Keys)> links)
    {
        foreach (var e in graph.Edges)
        {
            if (nodeClasses.TryGetValue(e.From, out var a) && nodeClasses.TryGetValue(e.To, out var b))
            {
                AddLink(links, a, b, e.Resolution == "Static" ? "call" : "guess", null);
            }
        }
    }

    // 다른 프로세스로 가는 패킷: 보낸 클래스 → 같은 이름을 받는 클래스
    private static void AddPacketLinks(
        TraceGraph graph, Dictionary<string, string> nodeClasses,
        Dictionary<(string, string, string), (Int32 Count, SortedSet<string> Keys)> links)
    {
        var cross = graph.Channels.Where(c => c.IsCrossProcess).Select(c => c.Name).ToHashSet();
        var receivers = graph.Messages.Where(m => m.Role == MessageRole.Receive && cross.Contains(m.Channel))
            .GroupBy(m => (m.Channel, m.Key))
            .ToDictionary(keyNodeIds => keyNodeIds.Key,
                          keyNodeIds => keyNodeIds.Select(m => m.NodeId).Distinct().ToList());
        foreach (var s in graph.Messages.Where(m => m.Role == MessageRole.Send && cross.Contains(m.Channel)))
        {
            if (!nodeClasses.TryGetValue(s.NodeId, out var from))
            {
                continue;
            }
            foreach (var r in receivers.GetValueOrDefault((s.Channel, s.Key)) ?? [])
            {
                if (nodeClasses.TryGetValue(r, out var to))
                {
                    AddLink(links, from, to, "packet", s.Key);
                }
            }
        }
    }

    private static void AddLink(Dictionary<(string, string, string), (Int32 Count, SortedSet<string> Keys)> links,
                                string from, string to, string kind, string? key)
    {
        if (from == to)
        {
            return;
        }
        var k = (from, to, kind);
        if (!links.TryGetValue(k, out var v))
        {
            v = (0, new SortedSet<string>(StringComparer.Ordinal));
        }
        if (key is not null)
        {
            v.Keys.Add(key);
        }
        links[k] = (v.Count + 1, v.Keys);
    }

    // 흐름에서 따라가는 함수 수 상한
    private const Int32 MaxFlowNodes = 5000;

    // 진입점 하나가 거치는 클래스: 같은 프로세스 안 호출 + 여정으로 이어진 다른 프로세스의 처리
    public static HashSet<string> ClassesOnFlow(TraceGraph graph, TraceIndex index, string entryNodeId)
    {
        var starts = new List<string> { entryNodeId };
        if (graph.Channels.Count > 0)
        {
            var journey = new Journey(graph, index).Build(entryNodeId);
            Collect(journey.Downstream, starts);
        }
        var seenIds = new HashSet<string>();
        var pendingIds = new Queue<string>(starts.Where(graph.Nodes.ContainsKey));
        foreach (var s in pendingIds)
        {
            seenIds.Add(s);
        }
        while (pendingIds.Count > 0 && seenIds.Count < MaxFlowNodes)
        {
            foreach (var e in index.ChildrenOf(pendingIds.Dequeue()))
            {
                if (seenIds.Add(e.To))
                {
                    pendingIds.Enqueue(e.To);
                }
            }
        }
        return seenIds.Select(id => ClassOf(graph.Nodes[id])).Where(c => c.Length > 0).ToHashSet();
    }

    private static void Collect(JourneyNode n, List<string> collectedIds)
    {
        if (n.Kind == JourneyKind.Station && n.NodeId.Length > 0)
        {
            collectedIds.Add(n.NodeId);
        }
        foreach (var c in n.Children)
        {
            Collect(c, collectedIds);
        }
    }
}
