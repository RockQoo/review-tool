using System.Text.RegularExpressions;

namespace ReviewTool.Core;

// ---- 의존 금지 ----
public static partial class Checks
{
    private static readonly Regex s_includeLine =
        new(@"^\s*#\s*include\s*[<""](?<path>[^>""]+)[>""]", RegexOptions.CultureInvariant);

    private static readonly Regex s_includeDirective = new(@"^\s*#\s*include\b", RegexOptions.CultureInvariant);

    private static (List<Finding>, string) RunDependency(CheckRule rule, Context c)
    {
        if (rule.FromPatterns.Count == 0 || rule.ToPatterns.Count == 0)
        {
            throw new RuleError("from 과 to(파일 glob)가 둘 다 있어야 합니다.");
        }
        var isFrom = GlobMatcher.Build(rule.FromPatterns, []);
        var isTo = GlobMatcher.Build(rule.ToPatterns, []);
        bool Cross(string file) => file.Length > 0 && isFrom(file) is var isFromFile && isFromFile && !isTo(file);
        var g = c.Graph;
        var findings = new List<Finding>();
        AddCallDependencies(rule, c, Cross, isTo, findings);
        var unread = AddIncludeDependencies(rule, c, Cross, isTo, findings);
        return (findings,
                $"from 파일 {g.Nodes.Values.Where(n => Cross(n.File)).Select(n => n.File).Distinct().Count()}" +
                "개의 함수와 #include 를 봄" + (unread > 0 ? $", 읽지 못한 파일 {unread}개" : ""));
    }

    // from 쪽 함수가 to 쪽 함수를 부르는 곳(부르는 함수마다 지적 하나)
    private static void AddCallDependencies(CheckRule rule, Context c, Func<string, bool> cross,
                                            Func<string, bool> isTo, List<Finding> findings)
    {
        var g = c.Graph;
        foreach (var callerEdges in g.Edges.Where(e => g.Nodes.TryGetValue(e.From, out var a) && cross(a.File) &&
                                                 g.Nodes.TryGetValue(e.To, out var b) && b.Kind != NodeKind.External &&
                                                 isTo(b.File) && !c.IsAddressOnly(e))
                     .GroupBy(e => e.From).OrderBy(fromEdges => g.Nodes[fromEdges.Key].File, StringComparer.Ordinal))
        {
            var from = g.Nodes[callerEdges.Key];
            var isGuess = callerEdges.All(TraceQueries.IsGuess);
            var evidenceItems = callerEdges.Take(MaxEvidenceItems).Select(e => CallEvidence(g, from, e)).ToList();
            findings.Add(new Finding(rule.Name, rule.Kind, isGuess ? Certainty.Low : Certainty.High,
                isGuess ? "추정 연결로만 이어집니다." : "정적 호출입니다.",
                $"{TraceQueries.ShortName(from.Name)} → 콘텐츠 함수 {callerEdges.Count()}개",
                $"{from.File} 의 {TraceQueries.ShortName(from.Name)} 가 to 쪽 함수를 부릅니다.",
                from.Id, evidenceItems[0].Site, evidenceItems, [.. c.PathTo(from.Id), callerEdges.First().To]));
        }
    }

    private static Evidence CallEvidence(TraceGraph g, TraceNode from, TraceEdge e)
    {
        var site = e.CallSites.FirstOrDefault() ?? new SourceRef { File = from.File, Line = from.StartLine };
        var to = g.Nodes[e.To];
        return new Evidence(site, LineText(from, site.Line),
            $"{TraceQueries.ShortName(to.Name)} ({to.File})" +
            (TraceQueries.IsGuess(e) ? " · " + TraceQueries.ResolutionText(e.Resolution) : ""));
    }

    // from 쪽 파일이 to 쪽 파일을 #include 하는 곳(파일마다 지적 하나). 읽지 못한 파일 수를 돌려준다.
    private static Int32 AddIncludeDependencies(CheckRule rule, Context c, Func<string, bool> cross,
                                                Func<string, bool> isTo, List<Finding> findings)
    {
        var g = c.Graph;
        var resolver = new IncludeResolver(g.Inputs.Select(i => i.File.Replace('\\', '/')));
        var unread = 0;
        foreach (var file in g.Inputs.Select(i => i.File.Replace('\\', '/')).Where(cross).Order(StringComparer.Ordinal))
        {
            var lines = c.ReadLines(file);
            if (lines is null)
            {
                unread++;
                continue;
            }
            var (evidenceItems, isSure) = IncludeEvidence(lines, file, resolver, isTo);
            if (evidenceItems.Count > 0)
            {
                findings.Add(new Finding(rule.Name, rule.Kind, isSure ? Certainty.High : Certainty.Medium,
                    isSure ? "#include 줄입니다." : "#include 줄입니다. 같은 이름 파일이 여럿이라 가장 가까운 폴더의 것으로 봤습니다.",
                    $"{file}: 콘텐츠 헤더 {evidenceItems.Count}개 포함", $"{file} 이(가) to 쪽 파일을 #include 합니다.",
                    "", evidenceItems[0].Site, evidenceItems.Take(MaxEvidenceItems).ToList(), []));
            }
        }
        return unread;
    }

    private static (List<Evidence> EvidenceItems, bool IsSure) IncludeEvidence(string[] lines, string file,
                                                                              IncludeResolver resolver,
                                                                              Func<string, bool> isTo)
    {
        var evidenceItems = new List<Evidence>();
        var isSure = true;
        // 블록 주석·문자열 안의 #include 는 빼려고, 주석을 비운 줄에서 지시문인지 보고 경로는 원래 줄에서 읽는다
        var cleanLines = CodeText.Clean(lines);
        for (var i = 0; i < lines.Length; i++)
        {
            var m = s_includeLine.Match(lines[i]);
            if (m.Success && s_includeDirective.IsMatch(cleanLines[i]) &&
                resolver.Resolve(m.Groups["path"].Value, file) is { } hit && isTo(hit.File))
            {
                isSure &= hit.Unique;
                evidenceItems.Add(new Evidence(new SourceRef { File = file, Line = i + 1 }, lines[i].Trim(),
                    $"포함: {hit.File}" + (hit.Unique ? "" : " (같은 이름 파일 중 가장 가까운 것)")));
            }
        }
        return (evidenceItems, isSure);
    }

    // #include "a/b.h" 가 가리키는 입력 파일: 포함한 파일 기준 상대 경로가 있으면 그것, 아니면 경로 끝이 같은 파일 중
    // 포함한 파일과 가장 많은 폴더를 공유하는 것(각 프로젝트의 pch.h 처럼 같은 이름이 여럿일 때). 컴파일러의 include 경로는 보지 않는다.
    // 파일 이름별 색인과 (폴더, include) 결과 캐시를 둬서 include 마다 전체 목록을 훑지 않는다.
    private sealed class IncludeResolver
    {
        private readonly Dictionary<string, string> _exactPaths = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> _namedPaths = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(string Dir, string Include), (string File, bool Unique)?> _resolvedIncludes = [];

        public IncludeResolver(IEnumerable<string> files)
        {
            foreach (var f in files)
            {
                if (_exactPaths.TryAdd(f, f))
                {
                    var name = f[(f.LastIndexOf('/') + 1)..];
                    (_namedPaths.TryGetValue(name, out var sameNamePaths) ? sameNamePaths : _namedPaths[name] = [])
                        .Add(f);
                }
            }
        }

        public (string File, bool Unique)? Resolve(string include, string includer)
        {
            var inc = include.Replace('\\', '/');
            var dir = includer.Contains('/') ? includer[..includer.LastIndexOf('/')] : "";
            if (_resolvedIncludes.TryGetValue((dir, inc), out var cached))
            {
                return cached;
            }
            return _resolvedIncludes[(dir, inc)] = Find(inc, dir);
        }

        private (string File, bool Unique)? Find(string inc, string dir)
        {
            if (_exactPaths.TryGetValue(Normalize(dir.Length > 0 ? dir + "/" + inc : inc), out var exact))
            {
                return (exact, true);
            }
            var tail = Normalize(inc);
            if (tail.Length == 0 ||
                !_namedPaths.TryGetValue(tail[(tail.LastIndexOf('/') + 1)..], out var sameNamePaths))
            {
                return null;
            }
            var candidates = sameNamePaths.Where(f => f.Equals(tail, StringComparison.OrdinalIgnoreCase) ||
                                              f.EndsWith("/" + tail, StringComparison.OrdinalIgnoreCase)).ToList();
            if (candidates.Count == 0)
            {
                return null;
            }
            var parts = dir.Split('/');
            var best = candidates.OrderByDescending(f => SharedFolders(parts, f)).ThenBy(f => f.Length)
                .ThenBy(f => f, StringComparer.Ordinal).First();
            return (best, candidates.Count == 1);
        }

        // 포함한 파일의 폴더(parts)와 파일 f 가 앞에서부터 같은 폴더 수
        private static Int32 SharedFolders(string[] parts, string f)
        {
            var fileParts = f.Split('/');
            var n = 0;
            while (n < parts.Length && n < fileParts.Length - 1 &&
                   string.Equals(parts[n], fileParts[n], StringComparison.OrdinalIgnoreCase))
            {
                n++;
            }
            return n;
        }
    }

    private static string Normalize(string path)
    {
        var parts = new List<string>();
        foreach (var p in path.Split('/'))
        {
            if (p == "..")
            {
                if (parts.Count > 0)
                {
                    parts.RemoveAt(parts.Count - 1);
                }
            }
            else if (p is not ("." or ""))
            {
                parts.Add(p);
            }
        }
        return string.Join('/', parts);
    }
}
