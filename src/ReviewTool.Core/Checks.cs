using System.Text.RegularExpressions;

namespace ReviewTool.Core;

// 점검: 저장된 분석 결과와 대상 설정의 checks 로 그때그때 돈다(재분석 없이 규칙을 고쳐 다시 볼 수 있게).
// 규칙 종류별 실행은 Checks.<종류>.cs, 규칙마다 다시 만들지 않는 것은 Checks.Context.cs, 글은 Checks.Text.cs.
public static partial class Checks
{
    public const string ForbidInScope = "forbidInScope";
    public const string RequireWithin = "requireWithin";
    public const string Order = "order";
    public const string Dependency = "dependency";

    public const Int32 MaxFindingsPerRule = 200;

    // 지적 하나에 붙이는 근거 수
    private const Int32 MaxEvidenceItems = 10;

    public sealed record Evidence(SourceRef Site, string Text, string Note);

    // Path: 가장 가까운 진입점 → … → 문제 함수(찾지 못하면 그 함수 하나). 화면은 이것을 코드 스택으로 연다.
    // Entries: 이 지적에 닿는 진입점 함수 id 전부(진입점으로 거를 때 쓴다). 비어 있으면 진입점과 무관(#include 등).
    public sealed record Finding(string Rule, string Kind, Certainty Certainty, string Why, string Title,
                                 string Message, string NodeId, SourceRef Site, IReadOnlyList<Evidence> EvidenceItems,
                                 IReadOnlyList<string> PathIds)
    {
        public IReadOnlyList<string> Entries { get; init; } = [];
    }

    public sealed record RuleRun(CheckRule Rule, RuleState State, string Note, Int32 Count, bool IsTruncated);

    public sealed record Report(IReadOnlyList<RuleRun> Runs, IReadOnlyList<Finding> Findings);

    public static string KindText(string kind) => kind switch
    {
        ForbidInScope => "범위 안 금지",
        RequireWithin => "안에서만",
        Order => "순서",
        Dependency => "의존 금지",
        _ => kind,
    };

    public static string CertaintyText(Certainty c) => c switch
    {
        Certainty.High => "높음",
        Certainty.Medium => "보통",
        _ => "낮음",
    };

    // 루트 기준 상대 경로로 소스를 읽는다(#include 확인용). 루트 밖이나 읽지 못하면 null.
    public static Func<string, string[]?> ReadFrom(string root)
    {
        var full = Path.GetFullPath(root).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        return relative =>
        {
            try
            {
                var path = Path.GetFullPath(Path.Combine(full, relative));
                return path.StartsWith(full, StringComparison.OrdinalIgnoreCase) && File.Exists(path)
                    ? File.ReadAllLines(path)
                    : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                                       NotSupportedException)
            {
                return null;
            }
        };
    }

    public static Report Run(IReadOnlyList<CheckRule> rules, TraceGraph graph, TraceIndex index,
                             Func<string, string[]?> readLines)
    {
        var context = new Context(graph, index, readLines);
        var runs = new List<RuleRun>();
        var findings = new List<Finding>();
        foreach (var rule in rules)
        {
            if (!rule.IsEnabled)
            {
                runs.Add(new RuleRun(rule, RuleState.Off, "꺼짐(설정 checks 에서 enabled: true 로 켭니다)", 0, false));
                continue;
            }
            try
            {
                var (ruleFindings, note) = RunRule(rule, context);
                var isTruncated = ruleFindings.Count > MaxFindingsPerRule;
                findings.AddRange(WithEntries(ruleFindings, context));
                runs.Add(new RuleRun(rule, RuleState.Ran, note, Math.Min(ruleFindings.Count, MaxFindingsPerRule),
                                     isTruncated));
            }
            catch (Exception ex) when (ex is RuleError or ArgumentException or RegexMatchTimeoutException)
            {
                runs.Add(new RuleRun(rule, RuleState.Error, ex.Message, 0, false));
            }
        }
        return new Report(runs, findings);
    }

    private static (List<Finding>, string) RunRule(CheckRule rule, Context context) => rule.Kind switch
    {
        ForbidInScope => RunForbidInScope(rule, context),
        RequireWithin => RunRequireWithin(rule, context),
        Order => RunOrder(rule, context),
        Dependency => RunDependency(rule, context),
        _ => throw new RuleError($"모르는 종류(kind): \"{rule.Kind}\". " +
            $"{ForbidInScope}·{RequireWithin}·{Order}·{Dependency} 중 하나입니다."),
    };

    // 진입점을 따로 정하지 않은 지적은 그 함수까지 닿는 진입점 전부(대표 경로 하나만으로 거르지 않게)
    private static IEnumerable<Finding> WithEntries(List<Finding> ruleFindings, Context context) =>
        ruleFindings.Take(MaxFindingsPerRule).Select(f =>
            f.Entries.Count > 0 || f.NodeId.Length == 0
                ? f
                : f with { Entries = context.EntriesReaching(f.NodeId) });

    private sealed class RuleError(string message) : Exception(message);

    // 정규식 한 번 맞추기의 시간 제한(사용자가 쓴 규칙이 폭주하지 않게)
    private const Int32 RegexTimeoutMs = 200;

    private static Regex Re(CheckRule rule, string field, string pattern, bool isRequired = true)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return isRequired ? throw new RuleError($"{field} 가 비어 있습니다.") : s_never;
        }
        try
        {
            return new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(RegexTimeoutMs));
        }
        catch (ArgumentException ex)
        {
            throw new RuleError($"{field} 정규식 오류: {ex.Message}");
        }
    }

    private static readonly Regex s_never = new("(?!)");

    // from 에서 to 까지 가장 짧은 호출 경로(함수 주소만 넘긴 선은 따라가지 않는다). 없으면 빈 목록.
    // 화면에서 고른 진입점으로 지적을 열 때 쓴다.
    public static IReadOnlyList<string> PathFrom(TraceGraph graph, TraceIndex index, string from, string to)
    {
        var parents = new Dictionary<string, string> { [from] = "" };
        var pendingIds = new Queue<string>();
        pendingIds.Enqueue(from);
        while (pendingIds.Count > 0 && !parents.ContainsKey(to))
        {
            var id = pendingIds.Dequeue();
            foreach (var e in index.ChildrenOf(id))
            {
                if (!TraceQueries.IsAddressOnly(graph, e) && parents.TryAdd(e.To, id))
                {
                    pendingIds.Enqueue(e.To);
                }
            }
        }
        if (!parents.ContainsKey(to))
        {
            return [];
        }
        var pathIds = new List<string>();
        for (var cur = to; cur.Length > 0; cur = parents[cur])
        {
            pathIds.Add(cur);
        }
        pathIds.Reverse();
        return pathIds;
    }

    private static string LineText(TraceNode node, Int32 line)
    {
        var lines = node.Code.Split('\n');
        var i = line - node.StartLine;
        return i >= 0 && i < lines.Length ? lines[i].Trim() : "";
    }

    private static Certainty Worst(Certainty a, Certainty b) => (Certainty)Math.Max((Int32)a, (Int32)b);

    private static IEnumerable<TraceNode> CodeNodes(TraceGraph g) =>
        g.Nodes.Values.Where(n => n.Kind != NodeKind.External && n.Code.Length > 0)
            .OrderBy(n => n.File, StringComparer.Ordinal).ThenBy(n => n.StartLine);
}
