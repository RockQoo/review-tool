using System.Text.RegularExpressions;
using ReviewTool.Core;

namespace ReviewTool.Cpp;

// 진입점 찾기(규칙 정규식)와 진입점 표시 이름·묶음 만들기.
public sealed partial class CppTraceAnalyzer
{
    public sealed record EntryCandidate(EntryPointRule Rule, string File, string RelativeFile, Int32 Line, Int32 Column,
                                          string Method, string? ClassName, string? Label);

    // 파일을 한 번만 읽고 모든 규칙을 적용한다. 결과는 규칙 순서대로.
    internal static List<EntryCandidate> FindEntryPoints(TargetConfig config, Func<string, bool> filter)
    {
        var rules = EntryRules(config);
        var candidateLists = rules.Select(_ => new List<EntryCandidate>()).ToList();
        foreach (var file in SourceFiles.Enumerate(config.Root, SourceFiles.IsCode, config.ExcludePatterns))
        {
            var rel = Path.GetRelativePath(config.Root, file).Replace('\\', '/');
            if (!filter(rel))
            {
                continue;
            }
            AddFileCandidates(file, rel, rules, candidateLists);
        }
        return candidateLists.SelectMany(ruleCandidates => ruleCandidates).ToList();
    }

    // 설정의 진입점 규칙 + 메시지 통로의 핸들러 등록 규칙, 각각 정규식과 파일 거르개를 붙여서.
    private static List<(EntryPointRule Rule, Regex Regex, Func<string, bool> Files)> EntryRules(TargetConfig config)
    {
        // 메시지 통로의 핸들러 등록(Regist(EMsg::X, &C::H) 등)도 진입점이다. 표시 이름은 메시지 이름(key).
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

    // 파일 하나에 규칙을 차례로 적용해 규칙별 후보 목록에 더한다. 파일은 적용할 규칙이 있을 때만 한 번 읽는다.
    private static void AddFileCandidates(string file, string rel,
                                          List<(EntryPointRule Rule, Regex Regex, Func<string, bool> Files)> rules,
                                          List<List<EntryCandidate>> candidateLists)
    {
        string? text = null;
        Int32[]? lineStarts = null;
        for (var r = 0; r < rules.Count; r++)
        {
            var (rule, regex, ruleFilter) = rules[r];
            if (!ruleFilter(rel))
            {
                continue;
            }
            text ??= File.ReadAllText(file);
            foreach (Match m in regex.Matches(text))
            {
                var method = m.Groups["method"];
                if (!method.Success || IsInComment(text, m.Index))
                {
                    continue;
                }
                lineStarts ??= LineStarts(text);
                candidateLists[r].Add(CandidateOf(rule, file, rel, m, lineStarts));
            }
        }
    }

    private static EntryCandidate CandidateOf(EntryPointRule rule, string file, string rel, Match m,
                                              Int32[] lineStarts)
    {
        var method = m.Groups["method"];
        // 매크로 규칙은 매크로 이름(일치 시작) 위치를 노드 위치로 쓴다. 본문은 그 뒤 중괄호에서 찾는다.
        var (line, col) = ToLineColumn(lineStarts, rule.IsMacro ? m.Index : method.Index);
        return new EntryCandidate(rule, file, rel, line, col, method.Value,
            m.Groups["class"].Success ? m.Groups["class"].Value : null,
            m.Groups["label"].Success ? m.Groups["label"].Value
            : m.Groups["key"].Success ? m.Groups["key"].Value : null);
    }

    internal static Int32[] LineStarts(string text)
    {
        var starts = new List<Int32> { 0 };
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                starts.Add(i + 1);
            }
        }
        return [.. starts];
    }

    internal static (Int32 Line, Int32 Column) ToLineColumn(Int32[] lineStarts, Int32 index)
    {
        var i = Array.BinarySearch(lineStarts, index);
        var line = i >= 0 ? i : ~i - 1;
        return (line + 1, index - lineStarts[line]);
    }

    // 주석 속 예시 코드(`Register(this, &X::Handle)` 같은)를 진입점으로 잡지 않기 위한 근사 판정:
    // 같은 줄 앞에 // 가 있거나, 줄이 * 로 시작하는(블록 주석 안) 경우.
    internal static bool IsInComment(string text, Int32 index)
    {
        var lineStart = text.LastIndexOf('\n', Math.Max(0, index - 1)) + 1;
        var before = text[lineStart..index];
        return before.Contains("//", StringComparison.Ordinal) || before.TrimStart().StartsWith('*') ||
               before.TrimStart().StartsWith("/*", StringComparison.Ordinal);
    }

    // 1부터 세는 줄, 0부터 세는 열(UTF-16 코드 단위, LSP 기본과 같음)
    internal static (Int32 Line, Int32 Column) ToLineColumn(string text, Int32 index) =>
        ToLineColumn(LineStarts(text), index);

    // 패킷 핸들러는 두 번째 인자 타입이 패킷이라, 시그니처에서 C2ZMove 같은 이름을 뽑는다.
    private static string MakeLabel(EntryCandidate candidate, TraceNode node)
    {
        if (!string.IsNullOrEmpty(candidate.Label))
        {
            return candidate.Label;
        }
        var signatureEnd = node.Code.IndexOf('{');
        var signature = signatureEnd > 0 ? node.Code[..signatureEnd] : node.Code;
        var packet = s_packetParam.Match(signature);
        return packet.Success ? packet.Groups[1].Value : candidate.Method;
    }

    private static readonly Regex s_packetParam =
        new(@"const\s+(?:\w+::)*([A-Z]\d?2[A-Z]\w+|[A-Z]2[A-Z]\w+)\s*&", RegexOptions.Compiled);

    // 묶음 = "프로젝트 / 클래스". 프로젝트는 파일에서 가장 가까운 빌드 프로젝트 폴더(vcxproj·CMakeLists.txt 가 있는 곳,
    // 루트 제외) 이름이라 실행 파일 하나 = 프로세스 하나가 된다. 그런 폴더가 없으면 진입점 파일들의 공통 폴더 아래 첫 폴더.
    internal static string MakeGroup(string relativeFile, string? className, string prefix,
                                     IReadOnlySet<string> projectDirs)
    {
        var cls = className ?? Path.GetFileNameWithoutExtension(relativeFile);
        var dir = relativeFile.Contains('/') ? relativeFile[..relativeFile.LastIndexOf('/')] : "";
        for (; dir.Length > 0; dir = dir.Contains('/') ? dir[..dir.LastIndexOf('/')] : "")
        {
            if (projectDirs.Contains(dir))
            {
                return $"{dir.Split('/')[^1]} / {cls}";
            }
        }
        var rel = relativeFile[prefix.Length..];
        var top = rel.Split('/')[0];
        return top == rel ? cls : $"{top} / {cls}";
    }

    private static HashSet<string> ProjectDirectories(TargetConfig config) =>
        SourceFiles.Enumerate(config.Root, f => CompileDatabase.IsVcxproj(f) ||
                                                Path.GetFileName(f)
                                                    .Equals("CMakeLists.txt", StringComparison.OrdinalIgnoreCase),
                              config.ExcludePatterns)
            .Select(f => Path.GetRelativePath(config.Root, Path.GetDirectoryName(f)!).Replace('\\', '/'))
            .Where(d => d != ".")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static string CommonDirectoryPrefix(IEnumerable<string> files)
    {
        string? prefix = null;
        foreach (var f in files)
        {
            var dir = f.Contains('/') ? f[..(f.LastIndexOf('/') + 1)] : "";
            if (prefix is null)
            {
                prefix = dir;
                continue;
            }
            var n = 0;
            while (n < prefix.Length && n < dir.Length &&
                   char.ToLowerInvariant(prefix[n]) == char.ToLowerInvariant(dir[n]))
            {
                n++;
            }
            prefix = prefix[..n];
        }
        prefix ??= "";
        var slash = prefix.LastIndexOf('/');
        return slash >= 0 ? prefix[..(slash + 1)] : "";
    }
}
