using System.Text;

namespace ReviewTool.Core;

// ---- 글 ----
public static partial class Checks
{
    public static readonly string[] Limits =
    [
        "규칙은 함수 이름과 소스 텍스트로 거는 추정입니다. 이름이 규칙과 다르면 빠지고, 이름만 비슷하면 잘못 걸립니다.",
        "분석에서 펼친 함수(호출 트리)만 봅니다. 람다 안 호출, 깊이·개수 제한 너머는 보지 않습니다.",
        "순서는 소스에 적힌 순서입니다. 분기·예외·비동기 실행 순서는 따지지 않습니다.",
        "지적이 없다는 것은 \"찾지 못했다\"는 뜻이지 \"규칙을 지킨다\"는 뜻이 아닙니다. 꺼진 규칙은 돌지 않았습니다.",
    ];

    public static string ToText(TraceGraph graph, Report report, string title, Certainty? atLeast = null)
    {
        var sb = new StringBuilder();
        sb.Append("# 점검: ").Append(title).Append("\n\n");
        AppendRunTable(sb, report);
        foreach (var ruleFindings in report.Findings.Where(f => atLeast is null || f.Certainty <= atLeast)
                                  .GroupBy(f => f.Rule))
        {
            sb.Append("\n## ").Append(ruleFindings.Key).Append('\n');
            foreach (var f in ruleFindings)
            {
                AppendFinding(sb, graph, f);
            }
        }
        sb.Append("\n## 이 결과가 증명하지 않는 것\n\n");
        foreach (var l in Limits)
        {
            sb.Append("- ").Append(l).Append('\n');
        }
        return sb.ToString();
    }

    private static void AppendRunTable(StringBuilder sb, Report report)
    {
        sb.Append("| 규칙 | 종류 | 상태 | 지적 |\n|---|---|---|---|\n");
        foreach (var r in report.Runs)
        {
            sb.Append("| ").Append(r.Rule.Name).Append(" | ").Append(KindText(r.Rule.Kind)).Append(" | ")
              .Append(r.State switch
              {
                  RuleState.Off => "꺼짐",
                  RuleState.Error => "오류: " + r.Note.Replace('|', '/'),
                  _ => r.Note
              })
              .Append(" | ").Append(r.State == RuleState.Ran ? r.Count + (r.IsTruncated ? "+" : "") : "-")
              .Append(" |\n");
        }
    }

    private static void AppendFinding(StringBuilder sb, TraceGraph graph, Finding f)
    {
        sb.Append("\n- **").Append(f.Title).Append("** · 확실도 ").Append(CertaintyText(f.Certainty))
          .Append(" · ").Append(f.Site).Append('\n');
        sb.Append("  ").Append(f.Message).Append(" (").Append(f.Why).Append(")\n");
        foreach (var e in f.EvidenceItems)
        {
            sb.Append("  - ").Append(e.Site).Append(' ').Append(e.Note);
            if (e.Text.Length > 0)
            {
                sb.Append("  `").Append(e.Text.Replace('`', '\'')).Append('`');
            }
            sb.Append('\n');
        }
        if (f.PathIds.Count > 1)
        {
            sb.Append("  - 경로: ").Append(string.Join(" → ", f.PathIds.Where(graph.Nodes.ContainsKey)
                .Select(p => TraceQueries.ShortName(graph.Nodes[p].Name)))).Append('\n');
        }
    }
}
