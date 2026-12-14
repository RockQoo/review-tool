namespace ReviewTool.Core;

// ---- 순서 ----
public static partial class Checks
{
    private sealed record Step(string CalleeId, string CallerId, Int32 Line, Int32 Column, List<string> PathIds,
                               bool IsGuess);

    // 걸음 목록을 만들 때 경로 깊이와 걸음 수 상한
    private const Int32 MaxStepDepth = 12;
    private const Int32 MaxSteps = 2000;

    // 진입점에서 소스 순서대로 깊이 우선(흐름 요약과 같은 걸음)
    private static List<Step> Steps(Context c, string rootId)
    {
        var steps = new List<Step>();
        var expandedIds = new HashSet<string>();
        void Walk(List<string> pathIds, bool isGuess)
        {
            var id = pathIds[^1];
            if (!expandedIds.Add(id) || pathIds.Count > MaxStepDepth || steps.Count > MaxSteps)
            {
                return;
            }
            foreach (var (e, line, column) in OrderedSites(c, id))
            {
                var callee = c.Graph.Nodes[e.To];
                var isStepGuess = isGuess || TraceQueries.IsGuess(e);
                steps.Add(new Step(e.To, id, line, column, [.. pathIds, e.To], isStepGuess));
                if (callee.Kind != NodeKind.External && !pathIds.Contains(e.To))
                {
                    Walk([.. pathIds, e.To], isStepGuess);
                }
            }
        }
        Walk([rootId], false);
        return steps;
    }

    // 같은 함수를 여러 번 부르면 부를 때마다 한 걸음(두 번째 호출이 순서에서 빠지지 않게). 안쪽은 처음 만난 곳에서만 펼친다.
    private static List<(TraceEdge Edge, Int32 Line, Int32 Column)> OrderedSites(Context c, string id) =>
        c.Index.ChildrenOf(id)
            .Where(e => !c.IsAddressOnly(e) && c.Graph.Nodes.ContainsKey(e.To))
            .SelectMany(e => e.CallSites.Count > 0
                ? e.CallSites.Select(s => (Edge: e, s.Line, s.Column))
                : [(Edge: e, Line: c.Graph.Nodes[id].StartLine, Column: 0)])
            .OrderBy(x => x.Line).ThenBy(x => x.Column).ToList();

    private static (List<Finding>, string) RunOrder(CheckRule rule, Context c)
    {
        var first = Re(rule, "first", rule.First);
        var then = Re(rule, "then", rule.Then);
        var unless = Re(rule, "unless", rule.Unless, isRequired: false);
        var g = c.Graph;
        var findings = new List<Finding>();
        var saved = 0;
        foreach (var entry in g.EntryPoints.Where(e => g.Nodes.ContainsKey(e.NodeId)))
        {
            var steps = Steps(c, entry.NodeId);
            var a = steps.FindIndex(s => first.IsMatch(g.Nodes[s.CalleeId].Name));
            if (a < 0)
            {
                continue;
            }
            var b = steps.FindIndex(a + 1, s => then.IsMatch(g.Nodes[s.CalleeId].Name));
            if (b < 0)
            {
                continue;
            }
            if (steps.Any(s => unless.IsMatch(g.Nodes[s.CalleeId].Name)) || unless.IsMatch(g.Nodes[entry.NodeId].Name))
            {
                saved++;
                continue;
            }
            findings.Add(OrderFinding(rule, g, entry, steps[a], steps[b]));
        }
        return (findings, $"진입점 {g.EntryPoints.Count}개를 봄" + (saved > 0 ? $", 되돌리는 호출이 있어 넘긴 흐름 {saved}개" : ""));
    }

    private static Finding OrderFinding(CheckRule rule, TraceGraph g, EntryPoint entry, Step sa, Step sb)
    {
        var (na, nb) = (g.Nodes[sa.CalleeId], g.Nodes[sb.CalleeId]);
        var ca = g.Nodes[sa.CallerId];
        var cb = g.Nodes[sb.CallerId];
        var isGuess = sa.IsGuess || sb.IsGuess;
        return new Finding(rule.Name, rule.Kind, isGuess ? Certainty.Low : Certainty.Medium,
            (isGuess ? "경로에 추정 연결이 끼어 있습니다. " : "") + "소스 순서로 판단했습니다(분기·실패 처리는 따지지 않음).",
            $"{entry.Label}: {TraceQueries.ShortName(na.Name)} 뒤 {TraceQueries.ShortName(nb.Name)}",
            $"{TraceQueries.ShortName(na.Name)} 를 먼저 부르고 {TraceQueries.ShortName(nb.Name)} 를 부릅니다. " +
            "뒤의 것이 실패해도 앞의 것을 되돌리는 호출(unless)을 이 흐름에서 찾지 못했습니다.",
            sb.CallerId, new SourceRef { File = cb.File, Line = sb.Line },
            [
                new Evidence(new SourceRef { File = ca.File, Line = sa.Line },
                             LineText(ca, sa.Line), $"먼저: {TraceQueries.ShortName(na.Name)}"),
                new Evidence(new SourceRef { File = cb.File, Line = sb.Line },
                             LineText(cb, sb.Line), $"나중: {TraceQueries.ShortName(nb.Name)}"),
            ],
            sb.PathIds)
        { Entries = [entry.NodeId] };
    }
}
