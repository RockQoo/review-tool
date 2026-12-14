using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ReviewTool.Core;

namespace ReviewTool.Cpp;

// C++ 어댑터. 진입점을 정규식으로 찾고, clangd 의 호출 계층(callHierarchy)으로 아래를 따라간다.
public sealed class CppTraceAnalyzer : ITraceAnalyzer
{
    public string Language => "cpp";

    // 분석 범위의 C++ 소스·헤더 + 컴파일 옵션을 정하는 파일(vcxproj, props, compile_flags.txt).
    // 범위 밖 헤더(3rd 등)는 "외부"로만 쓰므로 넣지 않는다.
    public IEnumerable<string> EnumerateInputs(TargetConfig config)
    {
        var filter = GlobMatcher.Build(config.IncludePatterns, config.ExcludePatterns);
        foreach (var file in SourceFiles.Enumerate(config.Root, f => SourceFiles.IsCode(f) || IsBuildSetting(f),
                                                   config.ExcludePatterns))
        {
            var rel = Path.GetRelativePath(config.Root, file).Replace('\\', '/');
            if (IsBuildSetting(file) || filter(rel))
            {
                yield return file;
            }
        }
    }

    private static bool IsBuildSetting(string path)
    {
        var name = Path.GetFileName(path);
        return name.EndsWith(".vcxproj", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("Directory.Build.props", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("Directory.Build.targets", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("compile_flags.txt", StringComparison.OrdinalIgnoreCase);
    }

    // 색인이 조용해졌다고 볼 때까지 기다리는 시간
    private const Int32 IndexQuietSeconds = 8;
    // 진단에 그대로 남기는 실패 수(넘으면 개수만)
    private const Int32 MaxFailuresShown = 30;

    public async Task<TraceGraph> AnalyzeAsync(TargetConfig config, WorkPaths paths,
                                               IProgress<AnalysisProgress>? progress,
                                               CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var graph = new TraceGraph
        {
            TargetName = config.Name,
            RootDirectory = config.Root,
            Language = Language,
            AnalyzedAt = DateTimeOffset.Now,
            AnalyzerVersion = typeof(CppTraceAnalyzer).Assembly.GetName().Version?.ToString() ?? "",
        };

        var filter = GlobMatcher.Build(config.IncludePatterns, config.ExcludePatterns);

        // 신선도용 입력 지문은 분석 "전"에 찍는다. 분석 도중 바뀐 파일은 다음 확인에서 바뀐 것으로 잡힌다.
        progress?.Report(new AnalysisProgress("prepare", "입력 파일 기록 중"));
        graph.Inputs = EnumerateInputs(config).Select(f => InputFile.Read(config.Root, f)).ToList();
        graph.ConfigHash = config.ContentHash();
        graph.FingerprintVersion = CodeFingerprint.Version;

        progress?.Report(new AnalysisProgress("prepare", "컴파일 옵션 정리 중"));
        var entries = CompileDatabase.Build(config, filter, graph.Diagnostics);
        CompileDatabase.Write(entries, paths.CompileDbDirectory);
        progress?.Report(new AnalysisProgress("prepare", $"분석할 .cpp {entries.Count}개"));
        if (entries.Count == 0)
        {
            graph.Diagnostics.Add("분석할 .cpp 가 없습니다. include/exclude 설정을 확인하세요.");
            return graph;
        }

        var clangd = ClangdSession.FindClangd(config.Cpp.Clangd);
        await using var session =
            await ClangdSession.StartAsync(clangd, config.Root, paths.CompileDbDirectory, cancellationToken);
        session.IndexProgress += m => progress?.Report(new AnalysisProgress("index", m));

        // 색인은 파일을 하나 열어야 시작하는 경우가 있어 먼저 하나 연다.
        var first = entries[0].File;
        await session.OpenAsync(first, cancellationToken);
        progress?.Report(new AnalysisProgress("index", "clangd 색인 중 (처음 한 번은 오래 걸림)"));
        var isIndexed = await session.WaitForIndexAsync(TimeSpan.FromSeconds(IndexQuietSeconds),
                                                      TimeSpan.FromSeconds(config.Cpp.IndexTimeoutSeconds),
                                                      cancellationToken);
        await session.CloseAsync(first, cancellationToken);
        if (!isIndexed)
        {
            graph.Diagnostics.Add($"clangd 색인이 {config.Cpp.IndexTimeoutSeconds}초 안에 끝나지 않아 일부 호출이 빠졌을 수 있습니다.");
        }

        var walker = new CallTreeWalker(config, graph, session, filter);
        var candidates = FindEntryPoints(config, filter);
        progress?.Report(new AnalysisProgress("entry", $"진입점 후보 {candidates.Count}개"));
        var groupPrefix = CommonDirectoryPrefix(candidates.Select(f => f.RelativeFile));
        var projectDirs = ProjectDirectories(config);

        var done = 0;
        var registrations = new List<LinkPass.Registration>();
        var fileLines = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        string[] ReadLines(string path) =>
            fileLines.TryGetValue(path, out var cachedLines)
                ? cachedLines
                : fileLines[path] = File.Exists(path) ? File.ReadAllLines(path) : [];
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new AnalysisProgress("trace", candidate.Method, done++, candidates.Count));
            var root = await walker.ResolveEntryAsync(candidate, cancellationToken);
            if (root is null)
            {
                graph.Diagnostics.Add($"진입점의 정의를 찾지 못함: {candidate.RelativeFile}:{candidate.Line} {candidate.Method}");
                continue;
            }
            // 디스패처 연결용: 이 진입점을 등록한 줄의 받는 쪽(X.Register(..) 의 X)
            var regLine = ReadLines(candidate.File) is var regLines && candidate.Line <= regLines.Length
                ? regLines[candidate.Line - 1]
                : "";
            if (LinkPass.RegistrationReceiver(regLine, candidate.Column) is { } receiver)
            {
                registrations.Add(new LinkPass.Registration(receiver, candidate.RelativeFile, root));
            }
            if (graph.EntryPoints.FirstOrDefault(e => e.NodeId == root) is { } existing)
            {
                // 같은 함수를 일반 규칙(Handle* 등)과 메시지 통로 등록이 함께 찾으면, 통로의 종류(crossProcess 로 정한 패킷/메시지)가
                // 더 확실한 근거다. 일반 규칙이 먼저 처리돼도 통로 쪽 종류로 바꾼다(표시 이름·묶음은 먼저 것 그대로).
                if (!config.EntryPoints.Contains(candidate.Rule))
                {
                    existing.Kind = EntryKind.Of(candidate.Rule);
                }
                continue;
            }
            var node = graph.Nodes[root];
            graph.EntryPoints.Add(new EntryPoint
            {
                NodeId = root,
                Label = MakeLabel(candidate, node),
                Group = MakeGroup(candidate.RelativeFile, candidate.ClassName, groupPrefix, projectDirs),
                RegisteredAt = new SourceRef
                {
                    File = candidate.RelativeFile,
                    Line = candidate.Line,
                    Column = candidate.Column
                },
                Detector = candidate.Rule.Name,
                Kind = EntryKind.Of(candidate.Rule),
            });
            await walker.WalkAsync(root, cancellationToken);
        }

        walker.PruneSharedSymbols();

        // 후처리: 정적 호출이 끊기는 디스패처·가상 함수를 소스 텍스트로 잇는다(clangd 에 파일을 새로 열지 않음)
        progress?.Report(new AnalysisProgress("link", "디스패처·가상 함수 연결 중"));
        var linked = LinkPass.LinkDispatchers(config, graph, registrations, ReadLines);
        var impls =
            await LinkPass.FindImplementationsAsync(config, graph, session, filter, ReadLines, cancellationToken);
        if (linked > 0 || impls > 0)
        {
            graph.Diagnostics.Add($"추정 연결: 디스패처 → 등록 핸들러 {linked}개, 가상 함수 구현 후보 {impls}개 (소스 텍스트 기반, 확실하지 않음)");
        }

        // 메시지(패킷·레인) 보내는 곳·받는 곳, 이름 표시. 소스 텍스트만 본다.
        progress?.Report(new AnalysisProgress("link", "메시지 보내는 곳·받는 곳 찾는 중"));
        var messages = MessagePass.Run(config, graph, ReadLines);
        graph.Diagnostics.Add($"메시지(추정): 보내는 곳 {messages.Sends}개, 받는 곳 {messages.Receives}개," +
            $" 같은 프로세스 안 메시지 연결 {messages.Linked}개 (설정 channels 의 정규식 기준)");

        // 클래스 선언(멤버·부모). 호출 조회가 모두 끝난 뒤라 파일을 열어도 호출 결과에 영향이 없다.
        progress?.Report(new AnalysisProgress("link", "클래스 선언 모으는 중"));
        var types = await TypePass.CollectAsync(config, graph, session, filter, ReadLines, cancellationToken);
        if (types.Missing > 0)
        {
            graph.Diagnostics.Add($"클래스 선언을 찾지 못함 {types.Missing}개 (템플릿·매크로로 만든 클래스일 수 있음)");
        }

        if (walker.HasHitNodeLimit)
        {
            graph.Diagnostics.Add($"노드 수 제한({config.MaxNodes})에 걸려 일부를 펼치지 않았습니다.");
        }
        graph.Diagnostics.AddRange(walker.Failures.Take(MaxFailuresShown));
        if (walker.Failures.Count > MaxFailuresShown)
        {
            graph.Diagnostics.Add($"... 외 실패 {walker.Failures.Count - MaxFailuresShown}건");
        }

        graph.EntryPoints = graph.EntryPoints.OrderBy(e => e.Group).ThenBy(e => e.Label).ToList();
        graph.DurationMs = stopwatch.ElapsedMilliseconds;
        progress?.Report(
            new AnalysisProgress(
                "done", $"노드 {graph.Nodes.Count}개, 호출 {graph.Edges.Count}개, " +
                        $"{graph.DurationMs / TraceGraph.MillisecondsPerSecond:F1}초"));
        return graph;
    }

    public sealed record EntryCandidate(EntryPointRule Rule, string File, string RelativeFile, Int32 Line, Int32 Column,
                                          string Method, string? ClassName, string? Label);

    // 파일을 한 번만 읽고 모든 규칙을 적용한다. 결과는 규칙 순서대로.
    internal static List<EntryCandidate> FindEntryPoints(TargetConfig config, Func<string, bool> filter)
    {
        // 메시지 통로의 핸들러 등록(Regist(EMsg::X, &C::H) 등)도 진입점이다. 표시 이름은 메시지 이름(key).
        var channelRules = config.Channels.Where(c => !string.IsNullOrWhiteSpace(c.Register))
            .Select(c => new EntryPointRule
            {
                Name = c.Name,
                Pattern = c.Register,
                Kind = c.IsCrossProcess ? EntryKind.Packet : EntryKind.Message,
            });
        var rules = config.EntryPoints.Concat(channelRules)
            .Select(rule => (Rule: rule, Regex: new Regex(rule.Pattern, RegexOptions.Multiline),
                             Files: rule.Files.Count > 0 ? GlobMatcher.Build(rule.Files, []) : (_ => true)))
            .ToList();
        var candidateLists = rules.Select(_ => new List<EntryCandidate>()).ToList();
        foreach (var file in SourceFiles.Enumerate(config.Root, SourceFiles.IsCode, config.ExcludePatterns))
        {
            var rel = Path.GetRelativePath(config.Root, file).Replace('\\', '/');
            if (!filter(rel))
            {
                continue;
            }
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
                    // 매크로 규칙은 매크로 이름(일치 시작) 위치를 노드 위치로 쓴다. 본문은 그 뒤 중괄호에서 찾는다.
                    var (line, col) = ToLineColumn(lineStarts, rule.IsMacro ? m.Index : method.Index);
                    candidateLists[r].Add(new EntryCandidate(rule, file, rel, line, col, method.Value,
                        m.Groups["class"].Success ? m.Groups["class"].Value : null,
                        m.Groups["label"].Success ? m.Groups["label"].Value
                        : m.Groups["key"].Success ? m.Groups["key"].Value : null));
                }
            }
        }
        return candidateLists.SelectMany(ruleCandidates => ruleCandidates).ToList();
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
