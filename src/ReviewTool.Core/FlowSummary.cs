using System.Text;

namespace ReviewTool.Core;

// 흐름 요약: 진입점에서 소스 순서대로(깊이 우선) 내려가며 표시(tags)가 붙은 함수를 부르는 곳만 모은다.
// main 이면 "설정 → 스레드 → 등록 → 네트워크" 같은 시작 순서가, 패킷 핸들러면 DB·캐시·작업 단위 접근 순서가 보인다.
public static class FlowSummary
{
    // CalleeId 가 "" 이면 호출이 아니라 본문 규칙(tags[].code)에 걸린 줄이다(CallerId 본문의 Line).
    public sealed record Item(IReadOnlyList<string> Tags, string CalleeId, string CallerId, Int32 Line, string LineText,
                              Int32 Depth, IReadOnlyList<string> PathIds, string Resolution);

    public sealed record Result(IReadOnlyList<Item> Items, bool IsTruncated, IReadOnlyList<string> AllTags);

    public static readonly string[] Limits =
    [
        "표시는 함수 이름 규칙(설정 tags)으로 붙인 추정입니다. 이름이 규칙과 다르면 빠집니다.",
        "순서는 소스에 적힌 순서입니다. 분기·반복·비동기(레인으로 넘김)는 실제 실행 순서와 다를 수 있습니다.",
        "같은 함수는 처음 만난 곳에서 한 번만 펼칩니다. 함수 주소만 넘긴 곳(핸들러 등록)은 따라가지 않습니다.",
    ];

    private const Int32 DefaultMaxDepth = 10;
    private const Int32 DefaultLimit = 400;

    public static Result Build(TraceGraph graph, TraceIndex index, string rootId, Int32 maxDepth = DefaultMaxDepth,
                               Int32 limit = DefaultLimit)
    {
        var walker = new Walker(graph, index, maxDepth, limit);
        if (graph.Nodes.ContainsKey(rootId))
        {
            walker.Walk([rootId], 0);
        }
        var tags = walker.Items.SelectMany(i => i.Tags).Distinct().ToList();
        return new Result(walker.Items, walker.IsTruncated, tags);
    }

    // 깊이 우선으로 내려가며 항목을 모은다. 같은 함수는 처음 만난 곳에서 한 번만 펼친다.
    private sealed class Walker(TraceGraph graph, TraceIndex index, Int32 maxDepth, Int32 limit)
    {
        private readonly HashSet<string> _expandedIds = [];

        public List<Item> Items { get; } = [];

        public bool IsTruncated { get; private set; }

        public void Walk(List<string> pathIds, Int32 depth)
        {
            var id = pathIds[^1];
            if (!_expandedIds.Add(id))
            {
                return;
            }
            var caller = graph.Nodes[id];
            var edges = index.ChildrenOf(id);
            var lineHits = UncalledTagLines(caller, edges);
            foreach (var e in edges)
            {
                if (Items.Count >= limit)
                {
                    IsTruncated = true;
                    return;
                }
                AddLinesBefore(lineHits, caller, pathIds, depth,
                               e.CallSites.Count > 0 ? e.CallSites.Min(s => s.Line) : Int32.MaxValue);
                VisitEdge(caller, e, pathIds, depth);
            }
            AddLinesBefore(lineHits, caller, pathIds, depth, Int32.MaxValue);
            if (lineHits.Count > 0)
            {
                IsTruncated = true;
            }
        }

        // 본문 규칙에 걸린 줄(호출로 잡히지 않은 SP 이름 등)은 그 줄 앞의 호출들 사이에 끼운다
        private Queue<TaggedLine> UncalledTagLines(TraceNode caller, List<TraceEdge> edges)
        {
            var callLines = edges.Where(e => graph.Nodes.TryGetValue(e.To, out var t) && t.Tags.Count > 0)
                .SelectMany(e => e.CallSites.Select(s => s.Line)).ToHashSet();
            return new Queue<TaggedLine>(caller.TagLines.Where(t => !callLines.Contains(t.Line)).OrderBy(t => t.Line));
        }

        private void AddLinesBefore(Queue<TaggedLine> lineHits, TraceNode caller, List<string> pathIds, Int32 depth,
                                    Int32 line)
        {
            var id = pathIds[^1];
            while (lineHits.Count > 0 && lineHits.Peek().Line < line && Items.Count < limit)
            {
                var hit = lineHits.Dequeue();
                Items.Add(
                    new Item(hit.Tags, "", id, hit.Line, LineText(caller, hit.Line), depth, [.. pathIds],
                             "Static"));
            }
        }

        private void VisitEdge(TraceNode caller, TraceEdge e, List<string> pathIds, Int32 depth)
        {
            // Register(this, &C::H) 처럼 주소만 넘긴 것은 실행이 아니다(시작 흐름이 핸들러 안으로 새지 않게)
            if (!graph.Nodes.TryGetValue(e.To, out var callee) || TraceQueries.IsAddressOnly(graph, e))
            {
                return;
            }
            if (callee.Tags.Count > 0)
            {
                var line = e.CallSites.Count > 0 ? e.CallSites.Min(s => s.Line) : caller.StartLine;
                Items.Add(
                    new Item(callee.Tags, e.To, pathIds[^1], line, LineText(caller, line), depth, [.. pathIds, e.To],
                             e.Resolution));
            }
            if (depth < maxDepth && callee.Kind != NodeKind.External && !pathIds.Contains(e.To))
            {
                Walk([.. pathIds, e.To], depth + 1);
            }
        }
    }

    private static string LineText(TraceNode node, Int32 line)
    {
        var lines = node.Code.Split('\n');
        var i = line - node.StartLine;
        return i >= 0 && i < lines.Length ? lines[i].Trim() : "";
    }

    public static string ToText(TraceGraph graph, Result result, string title)
    {
        var sb = new StringBuilder();
        sb.Append("# 흐름 요약: ").Append(title).Append("\n\n");
        if (result.Items.Count == 0)
        {
            sb.Append("표시(tags)가 붙은 호출이 없습니다.\n");
        }
        foreach (var i in result.Items)
        {
            AppendItem(sb, graph, i);
        }
        if (result.IsTruncated)
        {
            sb.Append("… (개수 제한에서 자름)\n");
        }
        sb.Append("\n## 이 결과가 보여 주지 못하는 것\n\n");
        foreach (var l in Limits)
        {
            sb.Append("- ").Append(l).Append('\n');
        }
        return sb.ToString();
    }

    private static void AppendItem(StringBuilder sb, TraceGraph graph, Item i)
    {
        var caller = graph.Nodes[i.CallerId];
        sb.Append(' ', i.Depth * 2).Append("- [").Append(string.Join(", ", i.Tags)).Append("] ")
          .Append(i.CalleeId.Length > 0 ? graph.Nodes[i.CalleeId].Name : $"{caller.Name} 본문")
          .Append("  (").Append(caller.File).Append(':').Append(i.Line).Append(')');
        if (i.LineText.Length > 0)
        {
            sb.Append("  `").Append(i.LineText.Replace('`', '\'')).Append('`');
        }
        sb.Append('\n');
    }
}
