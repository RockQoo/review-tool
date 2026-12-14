using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ReviewTool.Core;

// 공유 보고서: 고른 진입점(또는 전체)의 흐름을 Markdown 한 장으로. 회사 코드를 남에게 보여 줄 때를 대비해
// 소스 본문(코드 블록·줄 텍스트)과 절대 경로를 빼는 옵션이 있다. 기본은 둘 다 뺀다(구조만).
public static partial class ShareReport
{
    public sealed class Options
    {
        // 비우면 모든 진입점
        public List<string> EntryNodeIds { get; set; } = [];
        // 진입점 함수 코드, 흐름 요약·점검 근거의 줄 텍스트
        public bool ShouldIncludeSource { get; set; }
        // 분석 폴더(절대 경로)와 그 밖의 드라이브 경로를 그대로 둘지
        public bool ShouldIncludeAbsolutePaths { get; set; }
        public bool ShouldIncludeTree { get; set; } = true;
        public bool ShouldIncludeJourney { get; set; } = true;
        public bool ShouldIncludeSummary { get; set; } = true;
        public bool ShouldIncludeChecks { get; set; } = true;
        public Int32 TreeDepth { get; set; } = 3;
        // 진입점을 전부 넣을 때 너무 길어지지 않게
        public Int32 MaxEntries { get; set; } = 60;
    }

    // 흐름 요약 들여쓰기 깊이 상한(더 깊으면 같은 들여쓰기)
    private const Int32 MaxSummaryIndent = 8;

    public static string Build(TraceGraph graph, TraceIndex index, Options options, Checks.Report? checks = null)
    {
        var entries = SelectEntries(graph, options);
        var shownEntries = entries.Take(Math.Max(1, options.MaxEntries)).ToList();
        // 여정의 보낸 곳·받는 곳 색인은 한 번만 만든다(Build 는 진입점마다 개수를 새로 센다)
        var journey = options.ShouldIncludeJourney && graph.Channels.Count > 0 ? new Journey(graph, index) : null;

        var sb = new StringBuilder();
        AppendHeader(sb, graph, options, entries.Count, shownEntries.Count);
        if (options.ShouldIncludeChecks && checks is not null)
        {
            AppendCheckRuns(sb, checks, options.ShouldIncludeSource);
        }
        foreach (var entry in shownEntries)
        {
            AppendEntry(sb, graph, index, options, checks, journey, entry);
        }

        sb.Append("\n---\n\n## 이 보고서가 증명하지 않는 것\n\n");
        foreach (var l in Limits)
        {
            sb.Append("- ").Append(l).Append('\n');
        }
        var text = sb.ToString();
        return options.ShouldIncludeAbsolutePaths ? text : HidePaths(text, graph.RootDirectory);
    }

    // 고른 진입점(비었으면 전체) 중 함수가 있는 것, 함수마다 하나
    private static List<EntryPoint> SelectEntries(TraceGraph graph, Options options) =>
        (options.EntryNodeIds.Count == 0
                ? graph.EntryPoints
                : graph.EntryPoints.Where(e => options.EntryNodeIds.Contains(e.NodeId)))
            .Where(e => graph.Nodes.ContainsKey(e.NodeId))
            .GroupBy(e => e.NodeId).Select(nodeEntries => nodeEntries.First())
            .ToList();

    private static void AppendHeader(StringBuilder sb, TraceGraph graph, Options options, Int32 entryCount,
                                     Int32 shownCount)
    {
        sb.Append("# 흐름 보고서: ").Append(graph.TargetName).Append("\n\n");
        sb.Append("- 분석: ")
          .Append(graph.AnalyzedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))
          .Append(" · 언어 ").Append(graph.Language)
          .Append(" · 진입점 ").Append(graph.EntryPoints.Count).Append(" · 함수 ").Append(graph.Nodes.Count).Append(" · 호출 ")
          .Append(graph.Edges.Count).Append('\n');
        sb.Append("- 이 보고서: 진입점 ").Append(shownCount).Append('개')
          .Append(entryCount > shownCount ? $" (전체 {entryCount}개 중 앞 {shownCount}개)" : "")
          .Append(" · 소스 본문 ").Append(options.ShouldIncludeSource ? "포함" : "뺌")
          .Append(" · 절대 경로 ").Append(options.ShouldIncludeAbsolutePaths ? "포함" : "뺌").Append('\n');
        sb.Append("- 경로는 분석 폴더 기준 상대 경로(`파일:줄`)다.\n");
    }

    private static void AppendCheckRuns(StringBuilder sb, Checks.Report checks, bool shouldIncludeSource)
    {
        sb.Append("\n## 점검 규칙\n\n| 규칙 | 상태 | 지적 |\n|---|---|---|\n");
        foreach (var r in checks.Runs)
        {
            sb.Append("| ").Append(Cell(r.Rule.Name)).Append(" | ")
              .Append(r.State switch { RuleState.Off => "꺼짐", RuleState.Error => "오류", _ => "돌았음" }).Append(" | ")
              .Append(r.State == RuleState.Ran
                          ? r.Count + (r.IsTruncated ? $" (상한 {Core.Checks.MaxFindingsPerRule}개에서 자름)" : "")
                          : "-").Append(" |\n");
        }
        // 진입점과 무관한 지적(#include 등)은 여기서 한 번만
        var globalFindings = checks.Findings.Where(f => f.Entries.Count == 0).ToList();
        if (globalFindings.Count > 0)
        {
            sb.Append('\n');
            AppendFindings(sb, globalFindings, shouldIncludeSource);
        }
    }

    private static void AppendEntry(StringBuilder sb, TraceGraph graph, TraceIndex index, Options options,
                                    Checks.Report? checks, Journey? journey, EntryPoint entry)
    {
        var node = graph.Nodes[entry.NodeId];
        sb.Append("\n---\n\n## ").Append(entry.Label).Append("  (").Append(entry.Group).Append(")\n\n");
        sb.Append("- 함수: `").Append(node.Name).Append("` ").Append(node.File).Append(':').Append(node.StartLine)
            .Append('\n');
        sb.Append("- 진입점 근거: ").Append(entry.RegisteredAt).Append(" (").Append(entry.Detector).Append(")\n");
        if (options.ShouldIncludeSource && node.Code.Length > 0)
        {
            AppendCode(sb, node);
        }
        if (options.ShouldIncludeTree)
        {
            sb.Append("\n### 호출 트리 (깊이 ").Append(options.TreeDepth).Append(", 분석 범위 밖 함수는 뺌)\n\n```\n")
              .Append(Tree(graph, index, entry.NodeId, options.TreeDepth).TrimEnd()).Append("\n```\n");
        }
        if (journey is not null)
        {
            sb.Append('\n').Append(Demote(StripLimits(journey.ToText(journey.Build(entry.NodeId), entry.Label))));
        }
        if (options.ShouldIncludeSummary)
        {
            AppendSummary(sb, graph, index, entry.NodeId, options.ShouldIncludeSource);
        }
        if (options.ShouldIncludeChecks && checks is not null)
        {
            AppendEntryFindings(sb, checks, entry.NodeId, options.ShouldIncludeSource);
        }
    }

    private static void AppendCode(StringBuilder sb, TraceNode node)
    {
        sb.Append("\n```\n").Append(node.Code.TrimEnd()).Append('\n');
        if (node.IsCodeTruncated)
        {
            sb.Append("// … 잘림\n");
        }
        sb.Append("```\n");
    }

    private static void AppendSummary(StringBuilder sb, TraceGraph graph, TraceIndex index, string entryNodeId,
                                      bool shouldIncludeSource)
    {
        var summary = FlowSummary.Build(graph, index, entryNodeId);
        if (summary.Items.Count == 0)
        {
            return;
        }
        sb.Append("\n### 흐름 요약\n\n");
        foreach (var i in summary.Items)
        {
            var caller = graph.Nodes[i.CallerId];
            sb.Append(' ', Math.Min(i.Depth, MaxSummaryIndent) * 2).Append("- [")
              .Append(string.Join(", ", i.Tags))
              .Append("] ")
              .Append(i.CalleeId.Length > 0 ? graph.Nodes[i.CalleeId].Name : $"{caller.Name} 본문")
              .Append("  (").Append(caller.File).Append(':').Append(i.Line).Append(')');
            if (shouldIncludeSource && i.LineText.Length > 0)
            {
                sb.Append("  `").Append(i.LineText.Replace('`', '\'')).Append('`');
            }
            sb.Append('\n');
        }
    }

    private static void AppendEntryFindings(StringBuilder sb, Checks.Report checks, string entryNodeId,
                                            bool shouldIncludeSource)
    {
        var entryFindings = checks.Findings.Where(f => f.Entries.Contains(entryNodeId)).ToList();
        if (entryFindings.Count > 0)
        {
            sb.Append("\n### 점검 지적 ").Append(entryFindings.Count).Append('개')
              .Append(entryFindings.Count > MaxFindingsShown ? $" (앞 {MaxFindingsShown}개만)" : "")
              .Append("\n\n");
            AppendFindings(sb, entryFindings, shouldIncludeSource);
        }
    }

    public static readonly string[] Limits =
    [
        "정적 분석 결과다. 가상 함수·함수 포인터·실행 중에 정해지는 경로는 빠지거나 \"추정\"으로 표시된다.",
        "패킷 여정·흐름 요약·점검은 이름과 소스 텍스트 규칙으로 만든 추정이다.",
        "지적이 없다는 것은 \"찾지 못했다\"는 뜻이지 \"문제없다\"는 뜻이 아니다.",
    ];

    private const Int32 MaxFindingsShown = 50;
    private const Int32 MaxEvidenceShown = 5;

    private static void AppendFindings(StringBuilder sb, List<Checks.Finding> findings, bool shouldIncludeSource)
    {
        foreach (var f in findings.Take(MaxFindingsShown))
        {
            sb.Append("- **").Append(f.Rule).Append("** ").Append(f.Title).Append(" · 확실도 ")
              .Append(Core.Checks.CertaintyText(f.Certainty))
              .Append(" · ").Append(f.Site).Append('\n');
            foreach (var e in f.EvidenceItems.Take(MaxEvidenceShown))
            {
                sb.Append("  - ").Append(e.Site).Append(' ').Append(e.Note);
                if (shouldIncludeSource && e.Text.Length > 0)
                {
                    sb.Append("  `").Append(e.Text.Replace('`', '\'')).Append('`');
                }
                sb.Append('\n');
            }
        }
        if (findings.Count > MaxFindingsShown)
        {
            sb.Append("- … 외 ").Append(findings.Count - MaxFindingsShown)
                .Append("개는 생략(전체는 화면의 점검 보기나 review-tool check)\n");
        }
    }

    private static string Cell(string s) => s.Replace('|', '/');

    // 여정 글의 "# 제목" → "### 제목", "## 소제목" → "#### 소제목"(보고서 안에 끼우려고)
    private static string Demote(string text) =>
        Regex.Replace(text, @"^(#{1,4}) ", m => new string('#', m.Groups[1].Length + 2) + " ", RegexOptions.Multiline);

    // 여정 글 끝의 한계 목록은 보고서 끝에 한 번만 둔다
    private static string StripLimits(string text)
    {
        var at = text.IndexOf("\n## 이 결과가 보여 주지 못하는 것", StringComparison.Ordinal);
        return at >= 0 ? text[..(at + 1)] : text;
    }

    // 분석 폴더 → <분석 폴더>, 그 밖의 절대 경로(C:\..., \\server\..., /home/..., /Users/...) → <경로>
    public static string HidePaths(string text, string root)
    {
        if (!string.IsNullOrWhiteSpace(root))
        {
            var r = root.TrimEnd('\\', '/');
            foreach (var form in new[] { r, r.Replace('\\', '/'), r.Replace('/', '\\') }.Distinct())
            {
                text = text.Replace(form, "<분석 폴더>", StringComparison.OrdinalIgnoreCase);
            }
        }
        return AbsolutePath().Replace(text, "<경로>");
    }

    private static Regex AbsolutePath() => new(
        @"(?<![\w<])(?:[A-Za-z]:[\\/]|\\\\[\w.$-]+\\|/(?:home|Users|mnt|var|opt|tmp)/)[^\s`'""|()<>]*",
        RegexOptions.CultureInvariant);
}
