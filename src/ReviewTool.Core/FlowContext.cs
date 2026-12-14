using System.Globalization;
using System.Text;

namespace ReviewTool.Core;

// 선택한 흐름(진입점 → … → 함수)을 AI 에게 그대로 붙여 넣을 수 있는 Markdown 으로.
// 경로·코드·호출 근거(파일:줄)·추정 연결·못 본 것을 함께 담는다. 절대 경로는 넣지 않는다.
public static class FlowContext
{
    public sealed class Options
    {
        // false 면 코드 본문을 빼고 구조(이름·파일:줄)만. 공유용.
        public bool ShouldIncludeCode { get; init; } = true;
        // 분석 뒤 바뀐 파일(신선도). 있으면 경고로 적는다.
        public IReadOnlyCollection<string>? ChangedFiles { get; init; }
    }

    // 그대로 보이는 분석 진단 수(넘으면 개수만)
    private const Int32 MaxDiagnosticsShown = 20;

    public static string ToMarkdown(TraceGraph graph, IReadOnlyList<string> pathIds, Options? options = null)
    {
        options ??= new Options();
        var index = new TraceIndex(graph);
        var nodes = pathIds.Where(graph.Nodes.ContainsKey).Select(id => graph.Nodes[id]).ToList();
        var sb = new StringBuilder();
        if (nodes.Count == 0)
        {
            return "(선택한 흐름이 없습니다)\n";
        }

        AppendHeader(sb, graph, nodes);
        var changedFiles = options.ChangedFiles is { Count: > 0 } givenFiles
            ? new HashSet<string>(givenFiles, StringComparer.OrdinalIgnoreCase)
            : null;
        var fence = graph.Language switch { "cpp" => "cpp", "csharp" => "csharp", _ => "" };
        var notes = new List<string>();

        for (var i = 0; i < nodes.Count; i++)
        {
            AppendNode(sb, graph, index, options, nodes, i, changedFiles, fence, notes);
        }

        AppendLimits(sb, graph, notes);
        return sb.ToString();
    }

    // 경로의 i 번째 함수 한 칸
    private static void AppendNode(StringBuilder sb, TraceGraph graph, TraceIndex index, Options options,
                                   List<TraceNode> nodes, Int32 i, HashSet<string>? changedFiles, string fence,
                                   List<string> notes)
    {
        var n = nodes[i];
        AppendNodeHead(sb, index, nodes, i, changedFiles);
        if (n.Kind == NodeKind.External)
        {
            sb.Append("(분석 범위 밖 함수라 코드 없음)\n\n");
            return;
        }
        if (options.ShouldIncludeCode)
        {
            AppendCode(sb, graph, index, nodes, i, fence);
        }
        AppendNodeTail(sb, n, notes);
    }

    private static void AppendHeader(StringBuilder sb, TraceGraph graph, List<TraceNode> nodes)
    {
        var entry = graph.EntryPoints.FirstOrDefault(e => e.NodeId == nodes[0].Id);
        sb.Append("# 흐름: ").Append(entry?.Label ?? nodes[0].Name);
        if (nodes.Count > 1)
        {
            sb.Append(" → ").Append(TraceQueries.ShortName(nodes[^1].Name));
        }
        sb.Append("\n\n");
        sb.Append("- 대상: ").Append(graph.TargetName).Append(" (").Append(graph.Language).Append(")\n");
        sb.Append("- 분석 시각: ")
            .Append(graph.AnalyzedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))
            .Append(" (정적 분석, review-tool)\n");
        if (entry is not null)
        {
            sb.Append("- 진입점: ").Append(entry.Label).Append(" · ").Append(entry.Group)
              .Append(" · 등록 ").Append(entry.RegisteredAt).Append('\n');
        }
        sb.Append("- 경로: ").Append(string.Join(" → ", nodes.Select(n => TraceQueries.ShortName(n.Name))))
            .Append("\n\n");
    }

    // 함수 제목, 앞 함수에서의 호출 근거, 분석 뒤 바뀐 파일 경고
    private static void AppendNodeHead(StringBuilder sb, TraceIndex index, List<TraceNode> nodes, Int32 i,
                                       HashSet<string>? changedFiles)
    {
        var n = nodes[i];
        sb.Append("## ").Append(i + 1).Append(". ").Append(n.Name);
        if (n.Kind != NodeKind.External)
        {
            sb.Append("  (").Append(n.File).Append(':').Append(n.StartLine).Append('-').Append(n.EndLine)
                .Append(')');
        }
        sb.Append('\n');

        if (i > 0)
        {
            AppendCallEvidence(sb, index, nodes[i - 1], n);
        }
        if (changedFiles?.Contains(n.File) == true)
        {
            sb.Append("> 주의: 이 파일은 분석 뒤 바뀌었다. 아래 코드·줄 번호는 분석 당시 것이다.\n");
        }
    }

    private static void AppendCallEvidence(StringBuilder sb, TraceIndex index, TraceNode caller, TraceNode n)
    {
        var edge = index.ChildrenOf(caller.Id).FirstOrDefault(e => e.To == n.Id);
        var lines = index.CallLines(caller.Id, n.Id).ToList();
        sb.Append("호출 근거: ").Append(caller.File).Append(':')
          .Append(lines.Count > 0 ? string.Join(",", lines) : "?");
        if (edge is not null && TraceQueries.IsGuess(edge))
        {
            sb.Append(" — **추정 연결**(").Append(edge.Resolution).Append("): ")
                .Append(TraceQueries.ResolutionHint(edge.Resolution));
        }
        sb.Append('\n');
    }

    private static void AppendCode(StringBuilder sb, TraceGraph graph, TraceIndex index, List<TraceNode> nodes,
                                   Int32 i, string fence)
    {
        var n = nodes[i];
        var nextCallLines = i + 1 < nodes.Count ? index.CallLines(n.Id, nodes[i + 1].Id).ToHashSet() : null;
        sb.Append("```").Append(fence).Append('\n')
          .Append(TraceQueries.NumberedCode(graph, index, n, nextCallLines))
          .Append("```\n");
        if (nextCallLines is { Count: > 0 })
        {
            sb.Append("(`>` 표시 줄이 다음 함수를 부르는 곳)\n");
        }
    }

    // 멈춘 이유는 notes 로 모으고, 구현 후보를 적는다
    private static void AppendNodeTail(StringBuilder sb, TraceNode n, List<string> notes)
    {
        if (n.Stop is { } stop && stop != StopReason.External)
        {
            notes.Add($"{n.Name}: {TraceQueries.StopText(stop)}");
        }
        if (n.Implementations.Count > 0)
        {
            sb.Append("구현 후보(추정): ")
              .Append(string.Join(", ", n.Implementations.Select(im => $"{im.Name} ({im.File}:{im.Line})")))
              .Append('\n');
        }
        sb.Append('\n');
    }

    private static void AppendLimits(StringBuilder sb, TraceGraph graph, List<string> notes)
    {
        sb.Append("## 이 자료가 보여 주지 못하는 것\n");
        foreach (var note in notes)
        {
            sb.Append("- ").Append(note).Append('\n');
        }
        foreach (var d in graph.Diagnostics.Take(MaxDiagnosticsShown))
        {
            sb.Append("- 분석 진단: ").Append(d).Append('\n');
        }
        if (graph.Diagnostics.Count > MaxDiagnosticsShown)
        {
            sb.Append("- 분석 진단 ").Append(graph.Diagnostics.Count - MaxDiagnosticsShown).Append("개 더 있음\n");
        }
        foreach (var l in Limits)
        {
            sb.Append("- ").Append(l).Append('\n');
        }
    }

    public static readonly string[] Limits =
    [
        "정적 분석 결과다. 가상 함수·std::function·함수 포인터 너머는 끊기거나 \"추정\"으로만 이어져 있다.",
        "경로에 없는 호출(같은 함수의 다른 분기, 다른 스레드·타이머·다른 프로세스에서 오는 호출)은 여기 없다.",
    ];

    // AI 에게 보낼 질문 전체: 지시 + 문맥 + 질문.
    public static string Prompt(string context, string question) =>
        $"""
        아래는 코드 리뷰 도구(review-tool)가 정적 분석으로 뽑은 서버 코드의 호출 흐름이다.
        이 자료와, 필요하면 현재 폴더의 소스 파일을 읽어서 질문에 답해라. 파일은 고치지 말고 읽기만 해라.
        - 판단마다 근거를 파일:줄로 적는다.
        - "추정 연결"과 정적 호출을 구분하고, 자료로 확인할 수 없는 것은 모른다고 말한다.
        - 한국어로 답한다.

        {context}

        # 질문
        {question}
        """;
}
