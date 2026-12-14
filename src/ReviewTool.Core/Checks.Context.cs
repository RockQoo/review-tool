namespace ReviewTool.Core;

public static partial class Checks
{
    // 규칙마다 다시 만들지 않는 것: 진입점에서의 대표 경로, 정리한 본문 줄, 선마다의 "주소만 넘김" 판정, 거꾸로 닿는 진입점
    private sealed class Context(TraceGraph graph, TraceIndex index, Func<string, string[]?> readLines)
    {
        public TraceGraph Graph { get; } = graph;
        public TraceIndex Index { get; } = index;
        public Func<string, string[]?> ReadLines { get; } = readLines;
        private Dictionary<string, string>? _parents;
        private readonly Dictionary<string, string[]> _cleanLines = [];
        private readonly Dictionary<TraceEdge, bool> _addressOnlyFlags = new(ReferenceEqualityComparer.Instance);
        private Dictionary<string, List<string>>? _callers;
        private HashSet<string>? _entryNodes;
        private readonly Dictionary<string, IReadOnlyList<string>> _reachingEntries = [];

        // 이 함수까지 닿는 진입점 함수 id 전부(호출자를 거슬러 올라간다)
        public IReadOnlyList<string> EntriesReaching(string nodeId)
        {
            if (_reachingEntries.TryGetValue(nodeId, out var cachedEntries))
            {
                return cachedEntries;
            }
            var callers = Callers();
            var seenIds = new HashSet<string> { nodeId };
            var pendingIds = new Queue<string>();
            pendingIds.Enqueue(nodeId);
            var entryIds = new List<string>();
            while (pendingIds.Count > 0)
            {
                var id = pendingIds.Dequeue();
                if (_entryNodes!.Contains(id))
                {
                    entryIds.Add(id);
                }
                foreach (var c in callers.GetValueOrDefault(id) ?? [])
                {
                    if (seenIds.Add(c))
                    {
                        pendingIds.Enqueue(c);
                    }
                }
            }
            return _reachingEntries[nodeId] = entryIds;
        }

        // 함수마다 부르는 쪽 목록(주소만 넘긴 선 제외)과 진입점 함수 묶음. 처음 물을 때 한 번 만든다.
        private Dictionary<string, List<string>> Callers()
        {
            if (_callers is null)
            {
                _callers = [];
                foreach (var e in Graph.Edges.Where(e => !IsAddressOnly(e)))
                {
                    (_callers.TryGetValue(e.To, out var callerIds) ? callerIds : _callers[e.To] = []).Add(e.From);
                }
                _entryNodes = Graph.EntryPoints.Select(e => e.NodeId).ToHashSet();
            }
            return _callers;
        }

        // 진입점까지 거슬러 올라가는 경로 길이 상한
        private const Int32 MaxPathLength = 64;

        // 모든 진입점에서 한꺼번에 너비 우선: 어느 함수든 가장 가까운 진입점에서의 경로 하나
        public List<string> PathTo(string nodeId)
        {
            var parents = Parents();
            var pathIds = new List<string>();
            for (var cur = nodeId; cur.Length > 0 && pathIds.Count < MaxPathLength;
                 cur = parents.GetValueOrDefault(cur) ?? "")
            {
                pathIds.Add(cur);
            }
            pathIds.Reverse();
            return pathIds;
        }

        // 가장 가까운 진입점 쪽 부모. 처음 물을 때 모든 진입점에서 한꺼번에 너비 우선으로 만든다.
        private Dictionary<string, string> Parents()
        {
            if (_parents is null)
            {
                _parents = [];
                var pendingIds = new Queue<string>();
                foreach (var e in Graph.EntryPoints.Where(e => Graph.Nodes.ContainsKey(e.NodeId)))
                {
                    if (_parents.TryAdd(e.NodeId, ""))
                    {
                        pendingIds.Enqueue(e.NodeId);
                    }
                }
                while (pendingIds.Count > 0)
                {
                    var id = pendingIds.Dequeue();
                    foreach (var edge in Index.ChildrenOf(id))
                    {
                        if (!IsAddressOnly(edge) && _parents.TryAdd(edge.To, id))
                        {
                            pendingIds.Enqueue(edge.To);
                        }
                    }
                }
            }
            return _parents;
        }

        public string[] Clean(TraceNode node)
        {
            if (!_cleanLines.TryGetValue(node.Id, out var lines))
            {
                lines = CodeText.Clean(node.Code.Split('\n'));
                _cleanLines[node.Id] = lines;
            }
            return lines;
        }

        public bool IsAddressOnly(TraceEdge e)
        {
            if (!_addressOnlyFlags.TryGetValue(e, out var isAddressOnly))
            {
                isAddressOnly = TraceQueries.IsAddressOnly(Graph, e);
                _addressOnlyFlags[e] = isAddressOnly;
            }
            return isAddressOnly;
        }
    }
}
