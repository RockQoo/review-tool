using System.Globalization;
using System.Text;

namespace ReviewTool.Core;

// 호출 트리·코드를 글로(MCP·문맥 복사용)
public static partial class TraceQueries
{
    private const Int32 DefaultTreeDepth = 4;
    private const Int32 DefaultTreeLines = 300;

    // 들여쓴 호출 트리 텍스트. 이미 위에서 펼친 함수는 다시 펼치지 않는다(재귀·공유 호출).
    public static string CallTreeText(TraceGraph graph, TraceIndex index, string rootId,
                                      Int32 maxDepth = DefaultTreeDepth, Int32 maxLines = DefaultTreeLines)
    {
        var writer = new CallTreeWriter(graph, index, maxDepth, maxLines);
        if (graph.Nodes.ContainsKey(rootId))
        {
            writer.Walk(rootId, 0, null);
        }
        return writer.Finish();
    }

    private sealed class CallTreeWriter(TraceGraph graph, TraceIndex index, Int32 maxDepth, Int32 maxLines)
    {
        private readonly StringBuilder _sb = new();
        // 자식을 실제로 펼친 깊이
        private readonly Dictionary<string, Int32> _expandedDepths = [];
        private Int32 _lines;
        private bool _isTruncated;

        public void Walk(string id, Int32 depth, TraceEdge? via)
        {
            if (_lines >= maxLines)
            {
                _isTruncated = true;
                return;
            }
            AppendLabels(graph.Nodes[id], depth, via);
            var children = index.ChildrenOf(id);
            // 같은 깊이나 더 얕은 곳에서 이미 자식을 펼쳤으면 반복하지 않는다(재귀·공유 호출).
            // 깊이 제한으로 못 펼친 것은 기록하지 않아서, 더 얕은 경로에서 다시 만나면 펼친다.
            var isRepeated = children.Count > 0 && _expandedDepths.TryGetValue(id, out var at) && at <= depth;
            AppendIdLine(id, isRepeated);
            if (isRepeated || children.Count == 0)
            {
                return;
            }
            if (depth + 1 > maxDepth)
            {
                AppendCut(depth, children.Count);
                return;
            }
            _expandedDepths[id] = depth;
            foreach (var e in children)
            {
                Walk(e.To, depth + 1, e);
            }
        }

        public string Finish()
        {
            if (_isTruncated)
            {
                _sb.Append("… (").Append(maxLines).Append("줄에서 자름)\n");
            }
            return _sb.ToString();
        }

        // 한 줄의 앞부분: 이름, 위치, 추정 연결·범위 밖·멈춤·구현 후보 표시
        private void AppendLabels(TraceNode n, Int32 depth, TraceEdge? via)
        {
            _sb.Append(' ', depth * 2).Append("- ").Append(n.Name);
            if (n.Kind != NodeKind.External)
            {
                _sb.Append("  (").Append(n.File).Append(':').Append(n.StartLine).Append(')');
            }
            if (via is not null && IsGuess(via))
            {
                _sb.Append("  [추정 연결: ").Append(via.Resolution).Append(']');
            }
            if (n.Kind == NodeKind.External)
            {
                _sb.Append("  [범위 밖]");
            }
            else if (n.Stop is { } stop)
            {
                _sb.Append("  [멈춤: ").Append(stop).Append(']');
            }
            if (n.Implementations.Count > 0)
            {
                _sb.Append("  [구현 후보(추정): ").Append(string.Join(", ", n.Implementations.Select(i => i.Name)))
                    .Append(']');
            }
        }

        private void AppendIdLine(string id, bool isRepeated)
        {
            if (isRepeated)
            {
                _sb.Append("  (위에서 펼침)");
            }
            _sb.Append("  id=").Append(id).Append('\n');
            _lines++;
        }

        private void AppendCut(Int32 depth, Int32 childCount)
        {
            _sb.Append(' ', (depth + 1) * 2).Append("… (깊이 ").Append(maxDepth).Append(" 에서 자름, 호출 ")
                .Append(childCount).Append("개)\n");
            _lines++;
        }
    }

    // 줄 번호를 붙인 코드. 호출이 있는 줄 끝에 "// → 부른 함수" 를 단다.
    public static string NumberedCode(TraceGraph graph, TraceIndex index, TraceNode node,
                                      ISet<Int32>? highlightLines = null)
    {
        var calls = CallNamesByLine(graph, index, node);
        var lines = node.Code.Split('\n');
        var width = (node.StartLine + lines.Length).ToString(CultureInfo.InvariantCulture).Length;
        var sb = new StringBuilder();
        for (var i = 0; i < lines.Length; i++)
        {
            var no = node.StartLine + i;
            sb.Append(highlightLines?.Contains(no) == true ? '>' : ' ')
              .Append(no.ToString(CultureInfo.InvariantCulture).PadLeft(width)).Append(" | ")
              .Append(lines[i].TrimEnd('\r'));
            if (calls.TryGetValue(no, out var names))
            {
                sb.Append("    // → ").Append(string.Join(", ", names));
            }
            sb.Append('\n');
        }
        if (node.IsCodeTruncated)
        {
            sb.Append("… 길어서 잘림 (").Append(node.File).Append(':').Append(node.EndLine).Append(" 까지)\n");
        }
        return sb.ToString();
    }

    // 줄마다 그 줄에서 부른 함수 짧은 이름(같은 이름은 한 번)
    private static Dictionary<Int32, List<string>> CallNamesByLine(TraceGraph graph, TraceIndex index, TraceNode node)
    {
        var calls = new Dictionary<Int32, List<string>>();
        foreach (var e in index.ChildrenOf(node.Id))
        {
            foreach (var s in e.CallSites)
            {
                var lineNames = calls.TryGetValue(s.Line, out var existingNames) ? existingNames : calls[s.Line] = [];
                var name = ShortName(graph.Nodes[e.To].Name) + (IsGuess(e) ? "(추정)" : "");
                if (!lineNames.Contains(name))
                {
                    lineNames.Add(name);
                }
            }
        }
        return calls;
    }
}
