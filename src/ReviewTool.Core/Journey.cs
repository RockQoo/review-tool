namespace ReviewTool.Core;

public enum JourneyKind
{
    // 메시지를 받는 곳(진입점, case 줄, 네트워크 수신 함수)
    Station,
    // 더 거슬러 올라갈 수 없음(보낸 쪽이 분석 범위 밖이거나 못 찾음)
    Origin,
    // 보냈지만 받는 곳을 못 찾음(클라이언트 등 범위 밖)
    Exit,
    // 위에서 이미 펼친 곳
    Repeat,
    // 깊이·개수 제한
    Cut,
}

// 여정 트리의 한 칸. 부모와 어떻게 이어지는지(Link*)를 함께 담는다.
//  거슬러 올라가기: 부모 ← 자식. 자식(앞 단계)의 Path 끝 함수가 LinkKey 를 보냈고, 그게 부모에 도착했다.
//  따라 내려가기:   부모 → 자식. 부모의 Path 끝 함수가 LinkKey 를 보냈고, 자식이 받았다.
//  LinkKey 가 "" 이면 보낸 것이 아니라 같은 프로세스 안 호출로 이어진 것(중계 봉투를 연 뒤 안쪽 핸들러로).
public sealed class JourneyNode
{
    public JourneyKind Kind { get; init; }
    // 이 곳이 받은 메시지. "" = 이름 없이 받는 함수(OnPacket 같은 네트워크 수신)
    public string Key { get; init; } = "";
    public string Channel { get; init; } = "";
    // 받는 함수
    public string NodeId { get; init; } = "";
    public string Process { get; init; } = "";
    public SourceRef? ReceivedAt { get; init; }
    public string ReceivedHow { get; init; } = "";

    public string LinkKey { get; init; } = "";
    public string? SenderId { get; init; }
    public SourceRef? SentAt { get; init; }
    public string SentHow { get; init; } = "";
    public string SenderProcess { get; init; } = "";
    // 같은 프로세스 안 호출 경로(코드 스택으로 연다). 첫 함수부터 보낸 함수(또는 도착 함수)까지.
    public IReadOnlyList<string> PathIds { get; init; } = [];

    public List<JourneyNode> Children { get; } = [];
}

public sealed record JourneyResult(JourneyNode Upstream, JourneyNode Downstream, bool HasMessageData, Int32 Count);

// 패킷 여정: 보낸 곳(이름 X) ↔ X 를 받는 곳을 이어 프로세스를 넘는 흐름을 만든다. 같은 프로세스 안은 호출 선을 따라간다.
public sealed partial class Journey
{
    public const Int32 MaxDepth = 6;
    public const Int32 MaxNodes = 300;

    public static readonly string[] Limits =
    [
        "보내는 곳·받는 곳은 소스 텍스트(설정 channels 의 정규식)로 찾은 추정입니다.",
        "보내는 곳은 분석한 함수(진입점에서 닿은 함수) 안에서만 찾습니다. 흐름 밖 콜백·타이머가 보내는 것은 빠질 수 있습니다.",
        "실행 중에 정해지는 이름(중계 봉투 안의 패킷 id 등)은 이름으로 잇지 못합니다. 그런 곳은 \"안쪽 호출로 이어짐\"으로 보입니다.",
    ];

    private sealed record Rp(string NodeId, MessageSite? Site)
    {
        public string Key => Site?.Key ?? "";
        public string Id => NodeId + "|" + (Site?.Channel ?? "") + "|" + Key;
    }

    private readonly TraceGraph _graph;
    private readonly TraceIndex _index;
    private readonly ProcessMap _processes;
    private readonly HashSet<string> _crossChannels;
    private readonly Dictionary<string, List<MessageSite>> _nodeReceives;
    private readonly Dictionary<string, List<MessageSite>> _nodeSends;
    private readonly Dictionary<(string Channel, string Key), List<MessageSite>> _keySends;
    private readonly Dictionary<(string Channel, string Key), List<MessageSite>> _keyReceivers;
    private readonly HashSet<string> _entryNodes;
    private Int32 _count;

    public Journey(TraceGraph graph, TraceIndex index)
    {
        _graph = graph;
        _index = index;
        _processes = new ProcessMap(graph);
        _crossChannels = graph.Channels.Where(c => c.IsCrossProcess).Select(c => c.Name).ToHashSet();
        var messages =
            graph.Messages.Where(m => _crossChannels.Contains(m.Channel) && graph.Nodes.ContainsKey(m.NodeId)).ToList();
        _nodeReceives =
            messages.Where(m => m.Role == MessageRole.Receive).GroupBy(m => m.NodeId)
                .ToDictionary(nodeSites => nodeSites.Key, nodeSites => nodeSites.ToList());
        _nodeSends =
            messages.Where(m => m.Role == MessageRole.Send).GroupBy(m => m.NodeId)
                .ToDictionary(nodeSites => nodeSites.Key, nodeSites => nodeSites.ToList());
        _keySends =
            messages.Where(m => m.Role == MessageRole.Send).GroupBy(m => (m.Channel, m.Key))
                .ToDictionary(keySites => keySites.Key, keySites => keySites.ToList());
        _keyReceivers = messages.Where(m => m.Role == MessageRole.Receive).GroupBy(m => (m.Channel, m.Key))
            .ToDictionary(keySites => keySites.Key,
                keySites => keySites.GroupBy(m => m.NodeId).Select(sameNodeSites => sameNodeSites.First()).ToList());
        _entryNodes = graph.EntryPoints.Select(e => e.NodeId).ToHashSet();
    }

    public ProcessMap Processes => _processes;

    // 진입점(함수) 하나의 여정
    public JourneyResult Build(string nodeId)
    {
        _count = 0;
        var root = new Rp(nodeId, RootSite(nodeId));
        var up = BuildUp(root, null, [], 0, []);
        var down = BuildDown(root, null, [], 0, []);
        return new JourneyResult(up, down, _graph.Channels.Count > 0, _count);
    }

    // 진입점 자체로 받는 메시지(등록 줄). 없으면 함수 전체(이름 없음).
    private MessageSite? RootSite(string nodeId) =>
        _nodeReceives.GetValueOrDefault(nodeId)?.FirstOrDefault(m => m.How == "등록");

    // 진입점인데 실제로 부르는 곳이 없다(주소만 넘긴 등록은 부르는 것이 아님): 네트워크 수신 함수, main 등
    private bool IsRaw(string nodeId) =>
        _entryNodes.Contains(nodeId) && !(_index.Callers.GetValueOrDefault(nodeId) ?? []).Any(c => HasCall(c, nodeId));

    private bool IsStation(string nodeId) => _nodeReceives.ContainsKey(nodeId) || IsRaw(nodeId);

    // 이 함수가 line 줄을 지날 때 받은 메시지: 그 줄 앞의 가장 가까운 case, 없으면 등록, 없으면 이름 없음
    private MessageSite? SiteAt(string nodeId, Int32 line)
    {
        var sites = _nodeReceives.GetValueOrDefault(nodeId);
        if (sites is null)
        {
            return null;
        }
        var file = _graph.Nodes[nodeId].File;
        var cases = sites.Where(s => s.How == "case" && s.Site.File == file).ToList();
        return cases.Where(s => s.Site.Line <= line).MaxBy(s => s.Site.Line)
               ?? sites.FirstOrDefault(s => s.How == "등록")
               ?? (cases.Count == 1 ? cases[0] : null);
    }

    // case 로 받은 곳이면 그 case 부터 다음 case 앞까지만 그 메시지의 처리로 본다
    private (Int32 From, Int32 To)? CaseRange(Rp rp)
    {
        if (rp.Site is not { How: "case" } site)
        {
            return null;
        }
        var next = _nodeReceives[rp.NodeId].Where(s => s.How == "case" && s.Site.File == site.Site.File &&
                                                    s.Site.Line > site.Site.Line)
            .Select(s => s.Site.Line).DefaultIfEmpty(Int32.MaxValue).Min();
        return (site.Site.Line, next - 1);
    }

    private Int32 FirstCallLine(string from, string to) =>
        _index.CallLines(from, to).DefaultIfEmpty(Int32.MaxValue).First();

    // start 를 부르는 쪽으로 올라가며 처음 만나는 받는 곳들(그 위로는 다른 메시지의 처리라 멈춘다)
    private List<(Rp Rp, List<string> Path)> Above(string start)
    {
        var nextIds = new Dictionary<string, string?> { [start] = null };
        var pendingIds = new Queue<string>([start]);
        var reachedPaths = new List<(Rp, List<string>)>();
        while (pendingIds.Count > 0)
        {
            var id = pendingIds.Dequeue();
            if (id != start && IsStation(id))
            {
                var pathIds = PathDown(nextIds, id);
                // 여러 case 에서 같은 함수를 부르면 case 마다 따로(각각 다른 메시지로 들어온 길이다)
                foreach (var site in _index.CallLines(id, pathIds[1]).Select(l => SiteAt(id, l))
                                           .DistinctBy(s => s?.Key))
                {
                    reachedPaths.Add((new Rp(id, site), pathIds));
                }
                continue;
            }
            foreach (var caller in _index.Callers.GetValueOrDefault(id) ?? [])
            {
                if (HasCall(caller, id) && nextIds.TryAdd(caller, id))
                {
                    pendingIds.Enqueue(caller);
                }
            }
        }
        return reachedPaths;
    }

    // id 에서 nextIds 를 따라 처음 함수까지(위에서 아래 순서)
    private static List<string> PathDown(Dictionary<string, string?> nextIds, string id)
    {
        var pathIds = new List<string>();
        for (var cur = id; cur is not null; cur = nextIds[cur])
        {
            pathIds.Add(cur);
        }
        return pathIds;
    }

    // 함수 주소만 넘긴 선(핸들러 등록)은 실행 흐름이 아니라 따라가지 않는다. 판정은 선마다 한 번만.
    private readonly Dictionary<(string, string), bool> _knownCalls = [];

    private bool HasCall(string from, string to)
    {
        if (_knownCalls.Count == 0)
        {
            foreach (var e in _graph.Edges)
            {
                var isReal = !TraceQueries.IsAddressOnly(_graph, e);
                _knownCalls[(e.From, e.To)] = _knownCalls.GetValueOrDefault((e.From, e.To)) || isReal;
            }
        }
        return _knownCalls.GetValueOrDefault((from, to));
    }

    private List<(Rp Rp, List<string> Path)> AboveOrSelf(string nodeId, Int32 line) =>
        IsStation(nodeId) ? [(new Rp(nodeId, SiteAt(nodeId, line)), [nodeId])] : Above(nodeId);

    // rp 에서 닿는 함수들(같은 프로세스 안 호출 선). parent 로 경로를 되짚는다.
    private (List<string> Order, Dictionary<string, string?> Parent) Reach(Rp rp)
    {
        var range = CaseRange(rp);
        var parents = new Dictionary<string, string?> { [rp.NodeId] = null };
        var orderedIds = new List<string>();
        var pendingIds = new Queue<string>([rp.NodeId]);
        while (pendingIds.Count > 0)
        {
            var id = pendingIds.Dequeue();
            orderedIds.Add(id);
            foreach (var e in _index.ChildrenOf(id))
            {
                if (id == rp.NodeId && range is { } r && !e.CallSites.Any(s => s.Line >= r.From && s.Line <= r.To))
                {
                    continue;
                }
                if (!parents.ContainsKey(e.To) && HasCall(id, e.To) && parents.TryAdd(e.To, id))
                {
                    pendingIds.Enqueue(e.To);
                }
            }
        }
        return (orderedIds, parents);
    }

    private static List<string> PathTo(Dictionary<string, string?> parents, string id)
    {
        var pathIds = new List<string>();
        for (var cur = id; cur is not null; cur = parents[cur])
        {
            pathIds.Add(cur);
        }
        pathIds.Reverse();
        return pathIds;
    }
}
