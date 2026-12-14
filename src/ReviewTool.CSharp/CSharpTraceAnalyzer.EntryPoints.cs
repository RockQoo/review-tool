using System.Text.RegularExpressions;
using ReviewTool.Core;

namespace ReviewTool.CSharp;

// 진입점 찾기(설정 entryPoints·channels 정규식)와 진입점마다 호출 따라가기, 표시 이름·묶음 만들기
public sealed partial class CSharpTraceAnalyzer
{
    private static void TraceEntryPoints(TargetConfig config, TraceGraph graph, RoslynWalker walker,
                                         ProjectSet projects, List<string> files, List<string> csprojs,
                                         IProgress<AnalysisProgress>? progress, CancellationToken ct)
    {
        var candidates = FindEntryPoints(config, files);
        progress?.Report(new AnalysisProgress("entry", $"진입점 후보 {candidates.Count}개"));
        var projectDirs = ProjectDirs(config, csprojs);
        var done = 0;
        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new AnalysisProgress("trace", candidate.Method, done++, candidates.Count));
            var root = walker.ResolveEntry(candidate);
            if (root is null)
            {
                graph.Diagnostics.Add($"진입점의 정의를 찾지 못함: {candidate.RelativeFile}:{candidate.Line} {candidate.Method}");
                continue;
            }
            if (TryAddEntry(config, graph, candidate, root, projectDirs))
            {
                walker.Walk(root, ct);
            }
        }

        // 최상위 문(top-level statements) 시작 지점: "시작 함수" 규칙이 켜져 있으면 프로젝트마다 하나
        if (config.EntryPoints.Any(r => r.Name == StartRule))
        {
            TraceTopLevelEntries(graph, walker, projects, projectDirs, ct);
        }
    }

    // .csproj 가 있는 폴더(대상 루트 기준, 루트 자신은 뺌)
    private static HashSet<string> ProjectDirs(TargetConfig config, List<string> csprojs) =>
        csprojs
            .Select(f => Path.GetRelativePath(config.Root, Path.GetDirectoryName(f)!).Replace('\\', '/'))
            .Where(d => d != ".")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    // 새 진입점이면 더하고 true. 이미 있는 함수면 종류만 고치고 false(다시 따라가지 않는다)
    private static bool TryAddEntry(TargetConfig config, TraceGraph graph, EntryCandidate candidate, string root,
                                    HashSet<string> projectDirs)
    {
        if (graph.EntryPoints.FirstOrDefault(e => e.NodeId == root) is { } existing)
        {
            // 같은 함수를 일반 규칙(Handle* 등)과 메시지 통로 등록이 함께 찾으면, 통로의 종류(crossProcess 로 정한 패킷/메시지)가
            // 더 확실한 근거다. 일반 규칙이 먼저 처리돼도 통로 쪽 종류로 바꾼다(표시 이름·묶음은 먼저 것 그대로).
            if (!config.EntryPoints.Contains(candidate.Rule))
            {
                existing.Kind = EntryKind.Of(candidate.Rule);
            }
            return false;
        }
        var node = graph.Nodes[root];
        graph.EntryPoints.Add(new EntryPoint
        {
            NodeId = root,
            Label = MakeLabel(candidate, node),
            Group = MakeGroup(candidate.RelativeFile, candidate.ClassName ?? ClassOf(node), projectDirs),
            RegisteredAt = new SourceRef
            {
                File = candidate.RelativeFile,
                Line = candidate.Line,
                Column = candidate.Column
            },
            Detector = candidate.Rule.Name,
            Kind = EntryKind.Of(candidate.Rule),
        });
        return true;
    }

    private static void TraceTopLevelEntries(TraceGraph graph, RoslynWalker walker, ProjectSet projects,
                                             HashSet<string> projectDirs, CancellationToken ct)
    {
        foreach (var main in projects.TopLevelEntryPoints(ct))
        {
            var root = walker.EnsureEntry(main);
            if (graph.EntryPoints.Any(e => e.NodeId == root))
            {
                continue;
            }
            var node = graph.Nodes[root];
            graph.EntryPoints.Add(new EntryPoint
            {
                NodeId = root,
                Label = "Main",
                Group = MakeGroup(node.File, "Program", projectDirs),
                RegisteredAt = new SourceRef { File = node.File, Line = node.StartLine },
                Detector = StartRule + "(최상위 문)",
                Kind = EntryKind.Start,
            });
            walker.Walk(root, ct);
        }
    }

    internal const string StartRule = "시작 함수";

    public sealed record EntryCandidate(EntryPointRule Rule, string File, string RelativeFile, Int32 Line, Int32 Column,
                                        Int32 Index,
                                          string Method, string? ClassName, string? Label);

    internal static List<EntryCandidate> FindEntryPoints(TargetConfig config, IEnumerable<string> files)
    {
        var rules = CompileRules(config);
        var candidateLists = rules.Select(_ => new List<EntryCandidate>()).ToList();
        foreach (var file in files)
        {
            var rel = Path.GetRelativePath(config.Root, file).Replace('\\', '/');
            string? text = null;
            for (var r = 0; r < rules.Count; r++)
            {
                var (rule, regex, ruleFilter) = rules[r];
                if (!ruleFilter(rel))
                {
                    continue;
                }
                text ??= File.ReadAllText(file);
                AddMatches(candidateLists[r], rule, regex, file, rel, text);
            }
        }
        return candidateLists.SelectMany(ruleCandidates => ruleCandidates).ToList();
    }

    // 설정 진입점 규칙 + 메시지 통로 등록 규칙(channels.register)을 정규식·파일 거르개와 함께
    private static List<(EntryPointRule Rule, Regex Regex, Func<string, bool> Files)> CompileRules(TargetConfig config)
    {
        var channelRules = config.Channels.Where(c => !string.IsNullOrWhiteSpace(c.Register))
            .Select(c => new EntryPointRule
            {
                Name = c.Name,
                Pattern = c.Register,
                Kind = c.IsCrossProcess ? EntryKind.Packet : EntryKind.Message,
            });
        return config.EntryPoints.Concat(channelRules)
            .Select(rule => (Rule: rule, Regex: new Regex(rule.Pattern, RegexOptions.Multiline),
                             Files: rule.Files.Count > 0 ? GlobMatcher.Build(rule.Files, []) : (_ => true)))
            .ToList();
    }

    private static void AddMatches(List<EntryCandidate> candidates, EntryPointRule rule, Regex regex, string file,
                                   string rel, string text)
    {
        foreach (Match m in regex.Matches(text))
        {
            var method = m.Groups["method"];
            if (!method.Success || IsInComment(text, m.Index) || IsInString(text, method.Index))
            {
                continue;
            }
            var line = 1 + text.AsSpan(0, method.Index).Count('\n');
            var col = method.Index - (text.LastIndexOf('\n', Math.Max(0, method.Index - 1)) + 1);
            candidates.Add(new EntryCandidate(rule, file, rel, line, col, method.Index, method.Value,
                m.Groups["class"].Success ? m.Groups["class"].Value : null,
                m.Groups["label"].Success ? m.Groups["label"].Value
                    : m.Groups["key"].Success ? m.Groups["key"].Value : null));
        }
    }

    // 같은 줄에서 앞의 따옴표 수가 홀수면 문자열 안(설명 문자열 속 예시 코드를 진입점으로 잡지 않게). 근사치.
    private static bool IsInString(string text, Int32 index)
    {
        var lineStart = text.LastIndexOf('\n', Math.Max(0, index - 1)) + 1;
        var quotes = 0;
        for (var i = lineStart; i < index; i++)
        {
            if (text[i] == '"' && (i == 0 || text[i - 1] != '\\'))
            {
                quotes++;
            }
        }
        return quotes % 2 == 1;
    }

    private static bool IsInComment(string text, Int32 index)
    {
        var lineStart = text.LastIndexOf('\n', Math.Max(0, index - 1)) + 1;
        var before = text[lineStart..index].TrimStart();
        return before.Contains("//", StringComparison.Ordinal) || before.StartsWith('*') ||
            before.StartsWith("/*", StringComparison.Ordinal);
    }

    // 패킷 핸들러는 인자 타입이 패킷이라(HandleLogin(Session s, C2SLogin packet)) 그 이름을 표시 이름으로 쓴다
    private static string MakeLabel(EntryCandidate candidate, TraceNode node)
    {
        if (!string.IsNullOrEmpty(candidate.Label))
        {
            return candidate.Label;
        }
        var paren = node.Code.IndexOf('(');
        var close = paren >= 0 ? node.Code.IndexOf(')', paren) : -1;
        var parameters = paren >= 0 && close > paren ? node.Code[paren..close] : "";
        var packet = PacketParam().Match(parameters);
        return packet.Success ? packet.Groups[1].Value : candidate.Method;
    }

    private static Regex PacketParam() => new(@"(?:\w+\.)*([A-Z][A-Za-z0-9]?2[A-Z]\w+)\s+\w+\s*[,)]?");

    private static string ClassOf(TraceNode node)
    {
        var cut = node.Name.LastIndexOf("::", StringComparison.Ordinal);
        return cut > 0 ? node.Name[..cut].Split("::")[^1] : Path.GetFileNameWithoutExtension(node.File);
    }

    // 묶음 = "프로젝트 / 클래스". 프로젝트는 파일에서 가장 가까운 .csproj 폴더(실행 파일 하나 = 프로세스 하나)
    internal static string MakeGroup(string relativeFile, string className, IReadOnlySet<string> projectDirs)
    {
        var dir = relativeFile.Contains('/') ? relativeFile[..relativeFile.LastIndexOf('/')] : "";
        for (; dir.Length > 0; dir = dir.Contains('/') ? dir[..dir.LastIndexOf('/')] : "")
        {
            if (projectDirs.Contains(dir))
            {
                return $"{dir.Split('/')[^1]} / {className}";
            }
        }
        return className;
    }
}
