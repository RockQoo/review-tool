using System.Text;
using ReviewTool.Core;

namespace ReviewTool.Cli.Mcp;

// 진입점·함수 찾기와 흐름 조회 도구(get_entrypoints, find_functions, get_flow, get_source, get_flow_context,
// get_impact, get_journey, get_flow_summary)
public sealed partial class McpTools
{
    private static string Entrypoints((TraceGraph G, TraceIndex I) t, string? filter, string? kind = null)
    {
        if (kind is not null && EntryKind.Normalize(kind) is null)
        {
            return $"모르는 종류: {kind} (packet·message·start·test·function)";
        }
        var wanted = kind is null ? null : EntryKind.Normalize(kind);
        var sb = new StringBuilder();
        var entries = t.G.EntryPoints.Where(e => wanted is null || EntryKind.Of(e) == wanted)
                                     .Where(e => filter is null ||
                                              e.Label.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                                              e.Group.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var groupEntries in entries.GroupBy(e => e.Group))
        {
            sb.Append("## ").Append(groupEntries.Key).Append('\n');
            foreach (var e in groupEntries)
            {
                sb.Append("- ").Append(e.Label).Append("  [").Append(EntryKind.Label(EntryKind.Of(e))).Append("]  id=")
                  .Append(e.NodeId)
                  .Append("  등록 ").Append(e.RegisteredAt).Append('\n');
            }
        }
        return entries.Count == 0 ? "맞는 진입점이 없습니다." : $"진입점 {entries.Count}개\n\n{sb}";
    }

    private static string Find((TraceGraph G, TraceIndex I) t, string query)
    {
        var matches = TraceQueries.FindFunctions(t.G, query, 50);
        if (matches.Count == 0)
        {
            return "찾지 못했습니다. (분석에서 진입점으로부터 닿은 함수만 있습니다)";
        }
        var entries = t.G.EntryPoints.Select(e => e.NodeId).ToHashSet();
        return string.Join('\n', matches.Select(n =>
            $"- {n.Name}{(n.Kind == NodeKind.External ? "  [범위 밖]" : $"  {n.File}:{n.StartLine}")}" +
            $"{(entries.Contains(n.Id) ? "  [진입점]" : "")}  id={n.Id}"));
    }

    // get_flow 호출 트리 최대 줄 수
    private const Int32 MaxFlowLines = 400;

    private static string Flow((TraceGraph G, TraceIndex I) t, string function, Int32 depth)
    {
        var node = Resolve(t.G, function);
        return TraceQueries.CallTreeText(t.G, t.I, node.Id, depth, maxLines: MaxFlowLines) +
               "\n표시: [추정 연결] 정적 호출이 아닌 등록 관계 · [멈춤] 더 펼치지 않은 이유 · (위에서 펼침) 이미 나온 함수\n";
    }

    private static string Source((TraceGraph G, TraceIndex I) t, string function)
    {
        var n = Resolve(t.G, function);
        var sb = new StringBuilder();
        sb.Append("# ").Append(n.Name).Append('\n');
        if (n.Kind == NodeKind.External)
        {
            return sb.Append("분석 범위 밖 함수라 코드가 없습니다.\n").ToString();
        }
        sb.Append(n.File).Append(':').Append(n.StartLine).Append('-').Append(n.EndLine).Append("  id=").Append(n.Id)
          .Append("\n\n```\n")
          .Append(TraceQueries.NumberedCode(t.G, t.I, n)).Append("```\n");
        if (n.Stop is { } stop && stop != StopReason.External)
        {
            sb.Append("멈춤: ").Append(TraceQueries.StopText(stop)).Append('\n');
        }
        foreach (var im in n.Implementations)
        {
            sb.Append("구현 후보(추정): ").Append(im.Name).Append(' ').Append(im.File).Append(':').Append(im.Line)
                .Append('\n');
        }
        AppendCallers(sb, t, n);
        return sb.ToString();
    }

    private static void AppendCallers(StringBuilder sb, (TraceGraph G, TraceIndex I) t, TraceNode n)
    {
        var callers = t.I.Callers.GetValueOrDefault(n.Id) ?? [];
        sb.Append("\n부르는 곳 ").Append(callers.Count).Append("개\n");
        foreach (var c in callers)
        {
            var cn = t.G.Nodes[c];
            sb.Append("- ").Append(cn.Name).Append("  ").Append(cn.File).Append(':')
              .Append(string.Join(",", t.I.CallLines(c, n.Id)))
              .Append("  id=").Append(c).Append('\n');
        }
    }

    private static string FlowContextText((TraceGraph G, TraceIndex I) t, string function, string? entry,
                                          bool shouldIncludeCode)
    {
        var target = Resolve(t.G, function);
        List<string>? pathIds;
        if (entry is not null)
        {
            var start = Resolve(t.G, entry);
            pathIds = TraceQueries.PathFrom(t.G, t.I, start.Id, target.Id)
                   ?? throw new ToolException($"{start.Name} 에서 {target.Name} 까지 가는 호출 경로가 분석 결과에 없습니다.");
        }
        else
        {
            var hit = ImpactAnalyzer.Analyze(t.G, target.Id).Entries.OrderBy(e => e.PathIds.Count).FirstOrDefault()
                      ?? throw new ToolException($"{target.Name} 에 닿는 진입점을 찾지 못했습니다.");
            pathIds = [.. hit.PathIds];
        }
        return FlowContext.ToMarkdown(t.G, pathIds, new FlowContext.Options { ShouldIncludeCode = shouldIncludeCode });
    }

    private static string Impact((TraceGraph G, TraceIndex I) t, string function)
    {
        var n = Resolve(t.G, function);
        var r = ImpactAnalyzer.Analyze(t.G, n.Id);
        var sb = new StringBuilder();
        sb.Append(n.Name).Append(" 을(를) 바꾸면 영향받는 진입점 ").Append(r.Entries.Count).Append("개 (거슬러 올라간 함수 ")
            .Append(r.CallerCount).Append("개)\n\n");
        foreach (var e in r.Entries)
        {
            sb.Append("- ").Append(e.Entry.Label).Append(" · ").Append(e.Entry.Group).Append(": ")
              .Append(string.Join(" → ", e.PathIds.Select(p => TraceQueries.ShortName(t.G.Nodes[p].Name))))
              .Append('\n');
        }
        sb.Append("\n증명하지 않는 것:\n");
        foreach (var l in ImpactAnalyzer.Limits)
        {
            sb.Append("- ").Append(l).Append('\n');
        }
        return sb.ToString();
    }

    // 진입점 표시 이름(패킷 이름)이 정확히 맞으면 그 진입점, 아니면 함수로 찾는다
    private static TraceNode ResolveEntry(TraceGraph g, string query)
    {
        var labelMatches = g.EntryPoints.Where(e => e.Label == query.Trim()).ToList();
        if (labelMatches.Count == 1)
        {
            return g.Nodes[labelMatches[0].NodeId];
        }
        if (labelMatches.Count > 1)
        {
            throw new ToolException($"이 이름의 진입점이 {labelMatches.Count}개입니다. id 로 고르세요:\n" +
                                string.Join('\n', labelMatches.Select(e => $"- {e.Label} · {e.Group}  id={e.NodeId}")));
        }
        return Resolve(g, query);
    }

    private static string EntryTitle(TraceGraph g, TraceNode n) =>
        g.EntryPoints.FirstOrDefault(e => e.NodeId == n.Id) is { } e ? $"{e.Label} ({e.Group})" : n.Name;

    private static string JourneyText((TraceGraph G, TraceIndex I) t, string entry)
    {
        var n = ResolveEntry(t.G, entry);
        var journey = new Journey(t.G, t.I);
        return journey.ToText(journey.Build(n.Id), EntryTitle(t.G, n));
    }

    private static string SummaryText((TraceGraph G, TraceIndex I) t, string entry, string? tag)
    {
        var n = ResolveEntry(t.G, entry);
        var result = FlowSummary.Build(t.G, t.I, n.Id);
        if (tag is not null)
        {
            result = result with { Items = result.Items.Where(i => i.Tags.Contains(tag)).ToList() };
        }
        return FlowSummary.ToText(t.G, result, EntryTitle(t.G, n) + (tag is null ? "" : $" [{tag}]"));
    }

    private static TraceNode Resolve(TraceGraph g, string function)
    {
        var matches = TraceQueries.FindFunctions(g, function, 20);
        return matches.Count switch
        {
            0 => throw new ToolException($"함수 {function} 을(를) 찾지 못했습니다. find_functions 로 찾아 보세요."),
            1 => matches[0],
            // FindFunctions 는 이름이 정확히 같은 것이 있으면 그것만 준다: 여럿이면 오버로드나 파일별 static 함수
            _ => throw new ToolException(
                $"{function} 에 맞는 함수가 여러 개입니다. id 로 지정하세요:\n" +
                string.Join('\n', matches.Select(n => $"- {n.Name}  {n.File}:{n.StartLine}  id={n.Id}"))),
        };
    }
}
