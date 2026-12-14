using System.Text;

namespace ReviewTool.Core;

// 공유용 호출 트리
public static partial class ShareReport
{
    private const Int32 DefaultTreeLines = 120;

    // 공유용 트리: 분석 범위 안 함수만, 내부 id 없이. 추정 연결·멈춘 이유·이미 펼친 함수는 표시한다.
    private static string Tree(TraceGraph graph, TraceIndex index, string rootId, Int32 maxDepth,
                               Int32 maxLines = DefaultTreeLines)
    {
        var writer = new TreeWriter(graph, index, maxDepth, maxLines);
        writer.Walk(rootId, 0, null);
        return writer.Finish();
    }

    private sealed class TreeWriter(TraceGraph graph, TraceIndex index, Int32 maxDepth, Int32 maxLines)
    {
        private readonly StringBuilder _sb = new();
        private readonly HashSet<string> _expandedIds = [];
        private Int32 _lines;

        public void Walk(string id, Int32 depth, TraceEdge? via)
        {
            if (_lines >= maxLines)
            {
                return;
            }
            AppendLabels(graph.Nodes[id], depth, via);
            _lines++;
            if (!_expandedIds.Add(id))
            {
                _sb.Append("  (위에서 펼침)\n");
                return;
            }
            _sb.Append('\n');
            var children = Children(id);
            if (depth >= maxDepth)
            {
                if (children.Count > 0)
                {
                    _sb.Append(' ', (depth + 1) * 2).Append("… 호출 ").Append(children.Count).Append("개 더\n");
                    _lines++;
                }
                return;
            }
            foreach (var e in children)
            {
                Walk(e.To, depth + 1, e);
            }
        }

        public string Finish()
        {
            if (_lines >= maxLines)
            {
                _sb.Append("… (").Append(maxLines).Append("줄에서 자름)\n");
            }
            return _sb.ToString();
        }

        private void AppendLabels(TraceNode n, Int32 depth, TraceEdge? via)
        {
            _sb.Append(' ', depth * 2).Append("- ").Append(n.Name).Append("  (").Append(n.File).Append(':')
                .Append(n.StartLine).Append(')');
            if (via is not null && TraceQueries.IsGuess(via))
            {
                _sb.Append("  [").Append(TraceQueries.ResolutionText(via.Resolution)).Append(']');
            }
            if (n.Stop is { } stop && stop != StopReason.External)
            {
                _sb.Append("  [멈춤: ").Append(stop).Append(']');
            }
        }

        // 분석 범위 안 함수로 가는 실제 호출(주소만 넘긴 선 제외), 부른 함수마다 하나
        private List<TraceEdge> Children(string id) =>
            index.ChildrenOf(id)
                .Where(e => graph.Nodes.TryGetValue(e.To, out var c) && c.Kind != NodeKind.External &&
                       !TraceQueries.IsAddressOnly(graph, e))
                .GroupBy(e => e.To).Select(calleeEdges => calleeEdges.First()).ToList();
    }
}
