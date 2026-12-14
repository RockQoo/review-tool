using System.Text.RegularExpressions;
using WithinHit = (ReviewTool.Core.EntryPoint Entry, System.Collections.Generic.List<string> Path, bool Guess);

namespace ReviewTool.Core;

// ---- 안에서만 ----
public static partial class Checks
{
    // 진입점 하나에서 너비 우선으로 모으는 노드 수 상한
    private const Int32 MaxReachNodes = 20000;
    // 지적 하나에 붙이는 경로 근거 수
    private const Int32 MaxPathEvidenceItems = 8;

    // 진입점에서 대상 함수를 찾을 때 거르는 값
    private sealed record WithinScan(Regex Subject, Regex Within, Regex WithinEntry, HashSet<string> Edges);

    private static WithinScan ScanOf(CheckRule rule)
    {
        var subject = Re(rule, "subject", rule.Subject);
        var within = Re(rule, "within", rule.Within,
                        isRequired: rule.WithinEdges.Count == 0 && string.IsNullOrWhiteSpace(rule.WithinEntry));
        var withinEntry = Re(rule, "withinEntry", rule.WithinEntry, isRequired: false);
        return new WithinScan(subject, within, withinEntry,
                              rule.WithinEdges.ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    private static (List<Finding>, string) RunRequireWithin(CheckRule rule, Context c)
    {
        var scan = ScanOf(rule);
        var g = c.Graph;
        var subjects = g.Nodes.Values.Count(n => scan.Subject.IsMatch(n.Name));
        if (subjects == 0)
        {
            return ([], "subject 에 맞는 함수가 분석 결과에 없음(이름 규칙을 확인하세요)");
        }

        // 대상 함수마다: 닿은 진입점들과 가장 짧은 경로
        var hits = new Dictionary<string, List<WithinHit>>();
        var skipped = 0;
        foreach (var entry in g.EntryPoints.Where(e => g.Nodes.ContainsKey(e.NodeId)))
        {
            if (IsInsideEntry(scan, g.Nodes[entry.NodeId], entry))
            {
                skipped++;
                continue;
            }
            ReachSubjects(scan, c, entry, hits);
        }

        var findings = hits.OrderBy(h => g.Nodes[h.Key].Name, StringComparer.Ordinal)
            .Select(h => WithinFinding(rule, c, h.Key, h.Value)).ToList();
        return (findings, $"대상 함수 {subjects}개, 진입점 {g.EntryPoints.Count - skipped}개를 봄" +
                (skipped > 0 ? $"(안쪽 진입점 {skipped}개 제외)" : ""));
    }

    // 진입점 자체가 이미 안쪽(within 함수이거나 withinEntry 에 맞는 진입점)
    private static bool IsInsideEntry(WithinScan scan, TraceNode root, EntryPoint entry) =>
        scan.Within.IsMatch(root.Name) || scan.WithinEntry.IsMatch(entry.Label) ||
        scan.WithinEntry.IsMatch(entry.Group) || scan.WithinEntry.IsMatch(entry.Detector);

    // 진입점 하나에서 within 을 거치지 않고 닿는 대상 함수를 너비 우선으로 찾아 hits 에 더한다
    private static void ReachSubjects(WithinScan scan, Context c, EntryPoint entry,
                                      Dictionary<string, List<WithinHit>> hits)
    {
        var parents = new Dictionary<string, (string From, bool Guess)> { [entry.NodeId] = ("", false) };
        var pendingIds = new Queue<string>();
        pendingIds.Enqueue(entry.NodeId);
        while (pendingIds.Count > 0 && parents.Count < MaxReachNodes)
        {
            var u = pendingIds.Dequeue();
            foreach (var e in c.Index.ChildrenOf(u))
            {
                if (TryVisit(scan, c, entry, u, e, parents, hits))
                {
                    pendingIds.Enqueue(e.To);
                }
            }
        }
    }

    // 선 e 를 따라 한 칸. 대상 함수면 hits 에 더하고 안쪽은 더 보지 않는다. 더 펼칠 함수면 true.
    private static bool TryVisit(WithinScan scan, Context c, EntryPoint entry, string u, TraceEdge e,
                                 Dictionary<string, (string From, bool Guess)> parents,
                                 Dictionary<string, List<WithinHit>> hits)
    {
        if (c.IsAddressOnly(e) || scan.Edges.Contains(e.Resolution) || !c.Graph.Nodes.TryGetValue(e.To, out var v) ||
            scan.Within.IsMatch(v.Name) || parents.ContainsKey(e.To))
        {
            return false;
        }
        parents[e.To] = (u, parents[u].Guess || TraceQueries.IsGuess(e));
        if (scan.Subject.IsMatch(v.Name))
        {
            (hits.TryGetValue(e.To, out var entryHits) ? entryHits : hits[e.To] = [])
                .Add((entry, PathFromParents(parents, e.To), parents[e.To].Guess));
            return false;
        }
        return v.Kind != NodeKind.External;
    }

    private static List<string> PathFromParents(Dictionary<string, (string From, bool Guess)> parents, string to)
    {
        var pathIds = new List<string>();
        for (var cur = to; cur.Length > 0; cur = parents[cur].From)
        {
            pathIds.Add(cur);
        }
        pathIds.Reverse();
        return pathIds;
    }

    private static Finding WithinFinding(CheckRule rule, Context c, string id, List<WithinHit> nodeHits)
    {
        var g = c.Graph;
        var node = g.Nodes[id];
        var best = nodeHits.OrderBy(h => h.Guess).ThenBy(h => h.Path.Count).First();
        var caller = g.Nodes[best.Path[^2]];
        var line = c.Index.CallLines(caller.Id, id).DefaultIfEmpty(caller.StartLine).First();
        var site = new SourceRef { File = caller.File, Line = line };
        var certainty = best.Guess ? Certainty.Low : Certainty.High;
        var evidenceItems = nodeHits.OrderBy(h => h.Path.Count).Take(MaxPathEvidenceItems)
            .Select(h => WithinEvidence(c, id, h)).ToList();
        return new Finding(rule.Name, rule.Kind, certainty,
            best.Guess ? "경로에 추정 연결(등록·메시지)이 끼어 있습니다." : "진입점에서 정적 호출만으로 닿습니다.",
            $"{TraceQueries.ShortName(node.Name)}: 진입점 {nodeHits.Count}개에서 바로 닿음",
            $"{best.Entry.Label} 에서 {(rule.Within.Length > 0 ? "within 함수" : "안쪽 연결")}" +
            $"을 거치지 않고 {TraceQueries.ShortName(node.Name)} 까지 옵니다.",
            id, site, evidenceItems, best.Path)
        { Entries = nodeHits.Select(h => h.Entry.NodeId).Distinct().ToList() };
    }

    private static Evidence WithinEvidence(Context c, string id, WithinHit h)
    {
        var last = c.Graph.Nodes[h.Path[^2]];
        var l = c.Index.CallLines(last.Id, id).DefaultIfEmpty(last.StartLine).First();
        return new Evidence(new SourceRef { File = last.File, Line = l }, LineText(last, l),
            $"{h.Entry.Label} → … → {TraceQueries.ShortName(last.Name)}" +
            $" ({h.Path.Count - 1}단계{(h.Guess ? ", 추정 연결 포함" : "")})");
    }
}
