using System.Diagnostics;
using ReviewTool.Core;

namespace ReviewTool.Cpp;

// C++ 어댑터. 진입점을 정규식으로 찾고, clangd 의 호출 계층(callHierarchy)으로 아래를 따라간다.
// 진입점 찾기와 표시 이름·묶음은 CppTraceAnalyzer.EntryPoints.cs.
public sealed partial class CppTraceAnalyzer : ITraceAnalyzer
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
        var graph = NewGraph(config);
        var filter = GlobMatcher.Build(config.IncludePatterns, config.ExcludePatterns);
        var entries = PrepareInputs(config, paths, graph, filter, progress);
        if (entries.Count == 0)
        {
            graph.Diagnostics.Add("분석할 .cpp 가 없습니다. include/exclude 설정을 확인하세요.");
            return graph;
        }

        var clangd = ClangdSession.FindClangd(config.Cpp.Clangd);
        await using var session =
            await ClangdSession.StartAsync(clangd, config.Root, paths.CompileDbDirectory, cancellationToken);
        session.IndexProgress += m => progress?.Report(new AnalysisProgress("index", m));
        await WaitForFirstIndexAsync(config, graph, session, entries[0].File, progress, cancellationToken);

        await TraceAndLinkAsync(config, graph, session, filter, progress, cancellationToken);

        graph.EntryPoints = graph.EntryPoints.OrderBy(e => e.Group).ThenBy(e => e.Label).ToList();
        graph.DurationMs = stopwatch.ElapsedMilliseconds;
        progress?.Report(
            new AnalysisProgress(
                "done", $"노드 {graph.Nodes.Count}개, 호출 {graph.Edges.Count}개, " +
                        $"{graph.DurationMs / TraceGraph.MillisecondsPerSecond:F1}초"));
        return graph;
    }

    // 진입점마다 호출 트리를 따라간 뒤, 공유 심볼 정리·후처리(연결·메시지·클래스)·실패 진단까지.
    private static async Task TraceAndLinkAsync(TargetConfig config, TraceGraph graph, ClangdSession session,
                                                Func<string, bool> filter, IProgress<AnalysisProgress>? progress,
                                                CancellationToken cancellationToken)
    {
        var walker = new CallTreeWalker(config, graph, session, filter);
        var readLines = CachedLineReader();
        var registrations = await TraceEntriesAsync(config, graph, walker, filter, readLines, progress,
                                                    cancellationToken);
        walker.PruneSharedSymbols();
        await LinkAndCollectAsync(config, graph, session, filter, registrations, readLines, progress,
                                  cancellationToken);
        AddWalkerDiagnostics(config, graph, walker);
    }

    private TraceGraph NewGraph(TargetConfig config) => new()
    {
        TargetName = config.Name,
        RootDirectory = config.Root,
        Language = Language,
        AnalyzedAt = DateTimeOffset.Now,
        AnalyzerVersion = typeof(CppTraceAnalyzer).Assembly.GetName().Version?.ToString() ?? "",
    };

    // 입력 지문을 찍고 compile_commands.json 을 만든다. 분석할 .cpp 항목을 돌려준다.
    private List<CompileEntry> PrepareInputs(TargetConfig config, WorkPaths paths, TraceGraph graph,
                                             Func<string, bool> filter, IProgress<AnalysisProgress>? progress)
    {
        // 신선도용 입력 지문은 분석 "전"에 찍는다. 분석 도중 바뀐 파일은 다음 확인에서 바뀐 것으로 잡힌다.
        progress?.Report(new AnalysisProgress("prepare", "입력 파일 기록 중"));
        graph.Inputs = EnumerateInputs(config).Select(f => InputFile.Read(config.Root, f)).ToList();
        graph.ConfigHash = config.ContentHash();
        graph.FingerprintVersion = CodeFingerprint.Version;

        progress?.Report(new AnalysisProgress("prepare", "컴파일 옵션 정리 중"));
        var entries = CompileDatabase.Build(config, filter, graph.Diagnostics);
        CompileDatabase.Write(entries, paths.CompileDbDirectory);
        progress?.Report(new AnalysisProgress("prepare", $"분석할 .cpp {entries.Count}개"));
        return entries;
    }

    // 색인은 파일을 하나 열어야 시작하는 경우가 있어 먼저 하나 열고 색인이 끝나기를 기다린다.
    private static async Task WaitForFirstIndexAsync(TargetConfig config, TraceGraph graph, ClangdSession session,
                                                     string first, IProgress<AnalysisProgress>? progress,
                                                     CancellationToken cancellationToken)
    {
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
    }

    // 파일 줄을 한 번만 읽어 두는 읽기 함수(링크·메시지·타입 단계가 같이 쓴다).
    private static Func<string, string[]> CachedLineReader()
    {
        var fileLines = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        return path =>
            fileLines.TryGetValue(path, out var cachedLines)
                ? cachedLines
                : fileLines[path] = File.Exists(path) ? File.ReadAllLines(path) : [];
    }

    // 진입점 후보마다 정의를 풀어 진입점으로 등록하고 호출 트리를 따라간다. 디스패처 연결용 등록 정보를 돌려준다.
    private static async Task<List<LinkPass.Registration>> TraceEntriesAsync(
        TargetConfig config, TraceGraph graph, CallTreeWalker walker, Func<string, bool> filter,
        Func<string, string[]> readLines, IProgress<AnalysisProgress>? progress, CancellationToken cancellationToken)
    {
        var candidates = FindEntryPoints(config, filter);
        progress?.Report(new AnalysisProgress("entry", $"진입점 후보 {candidates.Count}개"));
        var groupPrefix = CommonDirectoryPrefix(candidates.Select(f => f.RelativeFile));
        var projectDirs = ProjectDirectories(config);

        var done = 0;
        var registrations = new List<LinkPass.Registration>();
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
            AddRegistration(candidate, root, readLines, registrations);
            if (TryAddEntryPoint(config, graph, candidate, root, groupPrefix, projectDirs))
            {
                await walker.WalkAsync(root, cancellationToken);
            }
        }
        return registrations;
    }

    // 디스패처 연결용: 이 진입점을 등록한 줄의 받는 쪽(X.Register(..) 의 X)
    private static void AddRegistration(EntryCandidate candidate, string root, Func<string, string[]> readLines,
                                        List<LinkPass.Registration> registrations)
    {
        var regLine = readLines(candidate.File) is var regLines && candidate.Line <= regLines.Length
            ? regLines[candidate.Line - 1]
            : "";
        if (LinkPass.RegistrationReceiver(regLine, candidate.Column) is { } receiver)
        {
            registrations.Add(new LinkPass.Registration(receiver, candidate.RelativeFile, root));
        }
    }

    // 진입점을 더하고 true. 같은 함수가 이미 진입점이면 종류만 고치고 false(다시 따라가지 않는다).
    private static bool TryAddEntryPoint(TargetConfig config, TraceGraph graph, EntryCandidate candidate, string root,
                                      string groupPrefix, IReadOnlySet<string> projectDirs)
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
        return true;
    }

    // 호출 조회 뒤 후처리: 디스패처·가상 함수 연결, 메시지, 클래스 선언.
    private static async Task LinkAndCollectAsync(TargetConfig config, TraceGraph graph, ClangdSession session,
                                                  Func<string, bool> filter,
                                                  List<LinkPass.Registration> registrations,
                                                  Func<string, string[]> readLines,
                                                  IProgress<AnalysisProgress>? progress,
                                                  CancellationToken cancellationToken)
    {
        // 후처리: 정적 호출이 끊기는 디스패처·가상 함수를 소스 텍스트로 잇는다(clangd 에 파일을 새로 열지 않음)
        progress?.Report(new AnalysisProgress("link", "디스패처·가상 함수 연결 중"));
        var linked = LinkPass.LinkDispatchers(config, graph, registrations, readLines);
        var impls =
            await LinkPass.FindImplementationsAsync(config, graph, session, filter, readLines, cancellationToken);
        if (linked > 0 || impls > 0)
        {
            graph.Diagnostics.Add($"추정 연결: 디스패처 → 등록 핸들러 {linked}개, 가상 함수 구현 후보 {impls}개 (소스 텍스트 기반, 확실하지 않음)");
        }

        LinkMessages(config, graph, readLines, progress);

        // 클래스 선언(멤버·부모). 호출 조회가 모두 끝난 뒤라 파일을 열어도 호출 결과에 영향이 없다.
        progress?.Report(new AnalysisProgress("link", "클래스 선언 모으는 중"));
        var types = await TypePass.CollectAsync(config, graph, session, filter, readLines, cancellationToken);
        if (types.Missing > 0)
        {
            graph.Diagnostics.Add($"클래스 선언을 찾지 못함 {types.Missing}개 (템플릿·매크로로 만든 클래스일 수 있음)");
        }
    }

    // 메시지(패킷·레인) 보내는 곳·받는 곳, 이름 표시. 소스 텍스트만 본다.
    private static void LinkMessages(TargetConfig config, TraceGraph graph, Func<string, string[]> readLines,
                                     IProgress<AnalysisProgress>? progress)
    {
        progress?.Report(new AnalysisProgress("link", "메시지 보내는 곳·받는 곳 찾는 중"));
        var messages = MessagePass.Run(config, graph, readLines);
        graph.Diagnostics.Add($"메시지(추정): 보내는 곳 {messages.Sends}개, 받는 곳 {messages.Receives}개," +
            $" 같은 프로세스 안 메시지 연결 {messages.Linked}개 (설정 channels 의 정규식 기준)");
    }

    private static void AddWalkerDiagnostics(TargetConfig config, TraceGraph graph, CallTreeWalker walker)
    {
        if (walker.HasHitNodeLimit)
        {
            graph.Diagnostics.Add($"노드 수 제한({config.MaxNodes})에 걸려 일부를 펼치지 않았습니다.");
        }
        graph.Diagnostics.AddRange(walker.Failures.Take(MaxFailuresShown));
        if (walker.Failures.Count > MaxFailuresShown)
        {
            graph.Diagnostics.Add($"... 외 실패 {walker.Failures.Count - MaxFailuresShown}건");
        }
    }
}
