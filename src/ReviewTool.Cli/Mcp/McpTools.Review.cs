using System.Globalization;
using System.Text;
using ReviewTool.Core;

namespace ReviewTool.Cli.Mcp;

// 점검·비교·검토 기록 도구(get_checks, compare, get_review)
public sealed partial class McpTools
{
    private string ChecksText(string name, (TraceGraph G, TraceIndex I) t, string? rule, string? entry)
    {
        var config = LoadConfig(name);
        var rules = config.Checks.Where(r => rule is null || r.Name == rule).ToList();
        if (rules.Count == 0)
        {
            throw new ToolException(rule is null ? "대상 설정에 점검 규칙(checks)이 없습니다."
                : $"규칙 {rule} 이 없습니다. 있는 규칙: {string.Join(", ", config.Checks.Select(r => r.Name))}");
        }
        var report = Checks.Run(rules, t.G, t.I, Checks.ReadFrom(config.Root));
        var title = config.Name;
        if (entry is not null)
        {
            var n = ResolveEntry(t.G, entry);
            report = report with { Findings = report.Findings.Where(f => f.Entries.Contains(n.Id)).ToList() };
            title += " · " + EntryTitle(t.G, n);
        }
        return Checks.ToText(t.G, report, title);
    }

    // 비교 결과 구역마다 보이는 항목 수
    private const Int32 MaxSectionItems = 100;

    private string Compare((TraceGraph G, TraceIndex I) t, string baseline)
    {
        var config = LoadConfig(t.G.TargetName);
        var before = SnapshotStore.Load(Paths(config), baseline)
                     ?? throw new ToolException($"기준 {baseline} 이 없습니다. list_targets 의 비교 기준을 보세요.");
        var r = SnapshotComparer.Compare(before, t.G);
        var sb = new StringBuilder();
        sb.Append("기준 ").Append(baseline).Append(" (")
          .Append(before.AnalyzedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))
          .Append(") → 지금 (")
          .Append(t.G.AnalyzedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))
          .Append(")\n");
        foreach (var w in r.ConditionWarnings)
        {
            sb.Append("! ").Append(w).Append('\n');
        }
        if (!r.HasChanges)
        {
            sb.Append("\n구조 차이 없음\n");
        }
        AppendCompareSections(sb, r);
        sb.Append("\n증명하지 않는 것:\n");
        foreach (var l in SnapshotComparer.Limits)
        {
            sb.Append("- ").Append(l).Append('\n');
        }
        return sb.ToString();
    }

    private static void AppendCompareSections(StringBuilder sb, SnapshotComparer.CompareResult r)
    {
        static string F(SnapshotComparer.FunctionRef f) => $"{f.Name} ({f.File}:{f.Line})";
        AppendSection(sb, "본문 바뀜", r.BodyChangedFunctions.Select(F));
        AppendSection(sb, "시그니처 바뀜", r.SignatureChangedFunctions.Select(p => $"{F(p.Before)} → {F(p.After)}"));
        AppendSection(sb, "함수 추가", r.AddedFunctions.Select(F));
        AppendSection(sb, "함수 삭제", r.RemovedFunctions.Select(F));
        AppendSection(sb, "이름 변경 후보(본문 같음)", r.RenameCandidates.Select(p => $"{p.Before.Name} → {p.After.Name}"));
        AppendSection(sb, "호출 추가", r.AddedCalls.Select(c => $"{c.From} → {c.To}"));
        AppendSection(sb, "호출 삭제", r.RemovedCalls.Select(c => $"{c.From} → {c.To}"));
        AppendSection(sb, "진입점 추가", r.AddedEntries);
        AppendSection(sb, "진입점 삭제", r.RemovedEntries);
    }

    // 항목이 있을 때만 구역 제목과 항목(최대 MaxSectionItems)을 적는다
    private static void AppendSection(StringBuilder sb, string title, IEnumerable<string> items)
    {
        var listedItems = items.ToList();
        if (listedItems.Count == 0)
        {
            return;
        }
        sb.Append("\n## ").Append(title).Append(' ').Append(listedItems.Count).Append('\n');
        foreach (var i in listedItems.Take(MaxSectionItems))
        {
            sb.Append("- ").Append(i).Append('\n');
        }
        if (listedItems.Count > MaxSectionItems)
        {
            sb.Append("- … ").Append(listedItems.Count - MaxSectionItems).Append("개 더\n");
        }
    }

    // 읽기만 하므로 폴더를 만들지 않는다
    private string ReviewText(string name, (TraceGraph G, TraceIndex I) t, string? entry)
    {
        var log = ReviewLog.Load(ReviewLog.PathOf(Paths(LoadConfig(name))));
        var sb = new StringBuilder("# 검토 기록: ").Append(name).Append("\n\n");
        AppendMarkedFunctions(sb, log, t.G);
        if (entry is not null)
        {
            AppendRemainingFunctions(sb, log, t, ResolveEntry(t.G, entry));
        }
        sb.Append("\n사람이 남긴 표시다. \"확인\"은 그 사람이 읽었다는 뜻이지 문제없다는 증명이 아니다.\n");
        return sb.ToString();
    }

    private static void AppendMarkedFunctions(StringBuilder sb, ReviewLog log, TraceGraph g)
    {
        var markedNodes =
            g.Nodes.Values.Where(n => log.StateOf(n) != ReviewLog.State.None)
                .OrderBy(n => n.Name, StringComparer.Ordinal).ToList();
        if (markedNodes.Count == 0)
        {
            sb.Append("- 표시한 함수가 없습니다(화면의 코드 칸에서 \"확인\"·\"보류\").\n");
        }
        foreach (var n in markedNodes)
        {
            var state = log.StateOf(n) switch
            {
                ReviewLog.State.Checked => "확인",
                ReviewLog.State.Hold => "보류",
                _ => "다시 봐야 함(표시 뒤 본문이 바뀜)",
            };
            var note = log.Find(n)?.Note ?? "";
            sb.Append("- [").Append(state).Append("] `").Append(n.Name).Append("` ").Append(n.File).Append(':')
              .Append(n.StartLine)
              .Append(note.Length > 0 ? " — " + note : "").Append('\n');
        }
    }

    // 진입점에서 닿는 함수 중 아직 확인하지 않은 것(넓이 우선 순서)
    private static void AppendRemainingFunctions(StringBuilder sb, ReviewLog log, (TraceGraph G, TraceIndex I) t,
                                                 TraceNode e)
    {
        var (done, total) = log.Progress(t.G, t.I, e.Id);
        sb.Append("\n## ").Append(EntryTitle(t.G, e)).Append(": 확인 ").Append(done).Append('/').Append(total)
            .Append("\n\n");
        var seenIds = new HashSet<string> { e.Id };
        var pendingIds = new Queue<string>(seenIds);
        while (pendingIds.Count > 0)
        {
            var id = pendingIds.Dequeue();
            if (t.G.Nodes.TryGetValue(id, out var n) && n.Kind != NodeKind.External &&
                log.StateOf(n) != ReviewLog.State.Checked)
            {
                sb.Append("- 남음: `").Append(n.Name).Append("` ").Append(n.File).Append(':').Append(n.StartLine)
                    .Append('\n');
            }
            foreach (var c in t.I.ChildrenOf(id).Where(c => seenIds.Add(c.To)))
            {
                pendingIds.Enqueue(c.To);
            }
        }
    }
}
