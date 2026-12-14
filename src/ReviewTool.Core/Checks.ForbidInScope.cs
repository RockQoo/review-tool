using System.Text.RegularExpressions;

namespace ReviewTool.Core;

// ---- 범위 안 금지 ----
public static partial class Checks
{
    // 규칙에서 한 번 만들어 잠그는 곳마다 같이 쓰는 값
    private sealed record ScopeRule(CheckRule Rule, Regex Close, Regex Forbid, HashSet<string> Tags,
                                    bool IsStatementScope, Int32 Depth)
    {
        public bool IsBad(TraceNode n) => Forbid.IsMatch(n.Name) || n.Tags.Any(Tags.Contains);
    }

    // 잠근 범위 하나에서 모은 근거
    private sealed class ScopeHits
    {
        public List<Evidence> EvidenceItems { get; } = [];
        public Certainty Certainty { get; set; } = Certainty.High;
        public List<string> DeepestPathIds { get; set; } = [];
    }

    private static (List<Finding>, string) RunForbidInScope(CheckRule rule, Context c)
    {
        var open = Re(rule, "scopeOpen", rule.ScopeOpen);
        var close = Re(rule, "scopeClose", rule.ScopeClose, isRequired: false);
        var forbid = Re(rule, "forbid", rule.Forbid, isRequired: rule.ForbidTags.Count == 0);
        var depth = Math.Clamp(rule.Depth, 0, 6);
        var scope = new ScopeRule(rule, close, forbid, rule.ForbidTags.ToHashSet(), rule.Scope == "statement", depth);

        var findings = new List<Finding>();
        var scopes = 0;
        foreach (var node in CodeNodes(c.Graph))
        {
            var lines = c.Clean(node);
            for (var i = 0; i < lines.Length; i++)
            {
                var m = open.Match(lines[i]);
                if (!m.Success)
                {
                    continue;
                }
                scopes++;
                if (ScopeFinding(scope, c, node, lines, i, m) is { } finding)
                {
                    findings.Add(finding);
                }
            }
        }
        return (findings, $"잠그는 곳 {scopes}개를 봄");
    }

    // i 번째 줄에서 잠근 범위 하나를 보고 지적을 만든다. 범위 안에 걸리는 것이 없으면 null.
    private static Finding? ScopeFinding(ScopeRule scope, Context c, TraceNode node, string[] lines, Int32 i, Match m)
    {
        // 범위는 (줄, 열)로 잰다: 같은 줄에서 잠그기 전·푼 뒤의 호출은 빼야 한다. 열은 0부터(LSP 와 같음).
        var begin = (i, scope.IsStatementScope ? m.Index : m.Index + m.Length);
        var (end, hasReachedEnd) = scope.IsStatementScope
            ? StatementEnd(lines, i, m.Index)
            : BlockEnd(lines, i, m.Index + m.Length, scope.Close);
        bool Inside(Int32 line, Int32 column)
        {
            var at = (line - node.StartLine, column);
            return Compare(at, begin) >= 0 && Compare(at, end) < 0;
        }
        var to = node.StartLine + end.Line;
        var hits = new ScopeHits();
        AddCallHits(scope, c, node, Inside, hits);
        AddTagLineHits(scope, node, i, to, hits);
        if (hits.EvidenceItems.Count == 0)
        {
            return null;
        }
        return ToScopeFinding(scope.Rule, c, node, i, to, hasReachedEnd, hits);
    }

    private static Finding ToScopeFinding(CheckRule rule, Context c, TraceNode node, Int32 i, Int32 to,
                                          bool hasReachedEnd, ScopeHits hits)
    {
        var why = "잠근 범위 안에 정적 호출이 직접 있습니다.";
        if (hits.Certainty != Certainty.High)
        {
            why = hits.Certainty == Certainty.Low
                ? "추정 연결(등록·메시지)을 지나서 찾았습니다."
                : "아래 함수 안에서, 또는 이름 표시(tags)로 찾았습니다.";
        }
        if (!hasReachedEnd && node.IsCodeTruncated)
        {
            why += " 본문이 잘려 범위 끝을 보지 못했습니다.";
        }
        var openRef = new SourceRef { File = node.File, Line = node.StartLine + i };
        return new Finding(rule.Name, rule.Kind, hits.Certainty, why,
            $"{TraceQueries.ShortName(node.Name)}: 잠근 범위 안에서 {hits.EvidenceItems.Count}곳",
            $"{openRef.Line}줄({LineText(node, openRef.Line)})부터 {to}줄까지 잠근 채로 부릅니다.",
            node.Id, openRef, hits.EvidenceItems.Take(MaxEvidenceItems).ToList(),
            [.. c.PathTo(node.Id), .. hits.DeepestPathIds]);
    }

    // 범위 안 호출: 금지 함수를 직접 부르거나, depth 단계 아래에서 금지 함수에 닿는 호출
    private static void AddCallHits(ScopeRule scope, Context c, TraceNode node, Func<Int32, Int32, bool> inside,
                                    ScopeHits hits)
    {
        foreach (var edge in c.Index.ChildrenOf(node.Id))
        {
            var sites = edge.CallSites.Where(s => inside(s.Line, s.Column)).ToList();
            if (sites.Count == 0 || c.IsAddressOnly(edge) ||
                !c.Graph.Nodes.TryGetValue(edge.To, out var callee))
            {
                continue;
            }
            var site = sites[0];
            var isGuess = TraceQueries.IsGuess(edge);
            if (scope.IsBad(callee))
            {
                AddDirectHit(scope, node, edge, callee, site, isGuess, hits);
                continue;
            }
            if (scope.Depth > 0 && callee.Kind != NodeKind.External &&
                Below(c, edge.To, scope.Depth, scope.IsBad) is { } chainIds)
            {
                AddDeepHit(c, node, edge, callee, site, isGuess, chainIds, hits);
            }
        }
    }

    // 부른 함수 아래 chainIds 끝에서 금지 함수에 닿는 호출
    private static void AddDeepHit(Context c, TraceNode node, TraceEdge edge, TraceNode callee, SourceRef site,
                                   bool isGuess, List<string> chainIds, ScopeHits hits)
    {
        var last = c.Graph.Nodes[chainIds[^1]];
        hits.EvidenceItems.Add(new Evidence(site, LineText(node, site.Line),
            $"{TraceQueries.ShortName(callee.Name)} 안에서 {chainIds.Count}단계 아래" +
            $" {TraceQueries.ShortName(last.Name)}"));
        hits.Certainty = Worst(hits.Certainty, isGuess ? Certainty.Low : Certainty.Medium);
        if (hits.DeepestPathIds.Count == 0)
        {
            hits.DeepestPathIds = [edge.To, .. chainIds];
        }
    }

    private static void AddDirectHit(ScopeRule scope, TraceNode node, TraceEdge edge, TraceNode callee,
                                     SourceRef site, bool isGuess, ScopeHits hits)
    {
        var isNameMatch = scope.Forbid.IsMatch(callee.Name);
        hits.EvidenceItems.Add(new Evidence(site, LineText(node, site.Line),
            $"{TraceQueries.ShortName(callee.Name)} 호출" +
            (isNameMatch ? "" : $" (표시: {string.Join(", ", callee.Tags.Where(scope.Tags.Contains))})")));
        if (!isNameMatch || isGuess)
        {
            hits.Certainty = Worst(hits.Certainty, isGuess ? Certainty.Low : Certainty.Medium);
        }
        if (hits.DeepestPathIds.Count == 0)
        {
            hits.DeepestPathIds = [edge.To];
        }
    }

    // 범위 안 본문 줄 표시(tags)
    private static void AddTagLineHits(ScopeRule scope, TraceNode node, Int32 i, Int32 to, ScopeHits hits)
    {
        foreach (var hit in node.TagLines.Where(t => t.Line - node.StartLine > i && t.Line <= to &&
                                                t.Tags.Any(scope.Tags.Contains)))
        {
            hits.EvidenceItems.Add(
                new Evidence(new SourceRef { File = node.File, Line = hit.Line }, LineText(node, hit.Line),
                $"본문 줄 표시: {string.Join(", ", hit.Tags.Where(scope.Tags.Contains))}"));
            hits.Certainty = Worst(hits.Certainty, Certainty.Medium);
        }
    }

    // id 아래 depth 단계 안에서 처음 만나는 bad 함수까지의 경로(id 제외)
    private static List<string>? Below(Context c, string id, Int32 depth, Func<TraceNode, bool> bad)
    {
        var parents = new Dictionary<string, string> { [id] = "" };
        var frontierIds = new List<string> { id };
        for (var d = 0; d < depth && frontierIds.Count > 0; d++)
        {
            var nextIds = new List<string>();
            foreach (var u in frontierIds)
            {
                foreach (var e in c.Index.ChildrenOf(u))
                {
                    if (c.IsAddressOnly(e) || !c.Graph.Nodes.TryGetValue(e.To, out var v) || !parents.TryAdd(e.To, u))
                    {
                        continue;
                    }
                    if (bad(v))
                    {
                        return ChainTo(parents, e.To, id);
                    }
                    if (v.Kind != NodeKind.External)
                    {
                        nextIds.Add(e.To);
                    }
                }
            }
            frontierIds = nextIds;
        }
        return null;
    }

    // parents 를 따라 to 에서 id 바로 아래까지 거슬러 올라간 경로(id 제외, 위에서 아래 순서)
    private static List<string> ChainTo(Dictionary<string, string> parents, string to, string id)
    {
        var chainIds = new List<string>();
        for (var cur = to; cur != id; cur = parents[cur])
        {
            chainIds.Add(cur);
        }
        chainIds.Reverse();
        return chainIds;
    }
}
