using System.Diagnostics;
using ReviewTool.Core;

namespace ReviewTool.CSharp;

// C# 어댑터. 분석 범위의 .cs 를 Roslyn 으로 한 번에 컴파일(참조는 이 도구가 도는 .NET 런타임 어셈블리만)하고,
// 진입점(설정 entryPoints 정규식)에서 호출을 따라 내려가 C++ 어댑터와 같은 TraceGraph 를 채운다.
// MSBuild·NuGet 복원을 하지 않으므로 패키지 안의 형식은 "외부"로 보이거나 이름을 풀지 못한다(진단에 수를 남긴다).
public sealed partial class CSharpTraceAnalyzer : ITraceAnalyzer
{
    public string Language => "csharp";

    public IEnumerable<string> EnumerateInputs(TargetConfig config)
    {
        var filter = GlobMatcher.Build(config.IncludePatterns, config.ExcludePatterns);
        foreach (var file in SourceFiles.Enumerate(config.Root, f => IsSource(f) || IsProjectFile(f),
                                                   config.ExcludePatterns))
        {
            var rel = Path.GetRelativePath(config.Root, file).Replace('\\', '/');
            if (IsProjectFile(file) || filter(rel))
            {
                yield return file;
            }
        }
    }

    internal static bool IsSource(string path) =>
        path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
        !path.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase);

    private static bool IsProjectFile(string path)
    {
        var name = Path.GetFileName(path);
        return name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("Directory.Build.props", StringComparison.OrdinalIgnoreCase);
    }

    public Task<TraceGraph> AnalyzeAsync(TargetConfig config, WorkPaths paths, IProgress<AnalysisProgress>? progress,
                                         CancellationToken cancellationToken) =>
        Task.Run(() => Analyze(config, progress, cancellationToken), cancellationToken);

    private TraceGraph Analyze(TargetConfig config, IProgress<AnalysisProgress>? progress, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        var graph = NewGraph(config, progress);
        var filter = GlobMatcher.Build(config.IncludePatterns, config.ExcludePatterns);
        var files = SourceFiles.Enumerate(config.Root, IsSource, config.ExcludePatterns)
            .Where(f => filter(Path.GetRelativePath(config.Root, f).Replace('\\', '/')))
            .ToList();
        progress?.Report(new AnalysisProgress("prepare", $"분석할 .cs {files.Count}개"));
        if (files.Count == 0)
        {
            graph.Diagnostics.Add("분석할 .cs 가 없습니다. include/exclude 설정을 확인하세요.");
            return graph;
        }

        progress?.Report(new AnalysisProgress("index", "Roslyn 으로 해석 중(.csproj 마다 컴파일)"));
        var csprojs = ProjectFiles(config);
        var projects = ProjectSet.Build(config.Root, files, csprojs, ct);
        var unresolvedNames = projects.UnresolvedNames(ct);
        graph.Diagnostics.AddRange(projects.Notes);

        var walker = new RoslynWalker(config, graph, projects, filter);
        TraceEntryPoints(config, graph, walker, projects, files, csprojs, progress, ct);
        LinkMessages(config, graph, progress);
        graph.Types = walker.CollectTypes();
        AddLimitNotes(config, graph, walker, unresolvedNames);
        Finish(graph, stopwatch, progress);
        return graph;
    }

    private static List<string> ProjectFiles(TargetConfig config) =>
        SourceFiles.Enumerate(config.Root, f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase),
                              config.ExcludePatterns).ToList();

    // 빈 결과에 대상 정보와 입력 파일 기록(신선도 비교용)을 채운다
    private TraceGraph NewGraph(TargetConfig config, IProgress<AnalysisProgress>? progress)
    {
        var graph = new TraceGraph
        {
            TargetName = config.Name,
            RootDirectory = config.Root,
            Language = Language,
            AnalyzedAt = DateTimeOffset.Now,
            AnalyzerVersion = typeof(CSharpTraceAnalyzer).Assembly.GetName().Version?.ToString() ?? "",
        };
        progress?.Report(new AnalysisProgress("prepare", "입력 파일 기록 중"));
        graph.Inputs = EnumerateInputs(config).Select(f => InputFile.Read(config.Root, f)).ToList();
        graph.ConfigHash = config.ContentHash();
        graph.FingerprintVersion = CodeFingerprint.Version;
        return graph;
    }

    // 메시지(패킷·메시지 이름)·표시(tags): 언어와 무관한 소스 텍스트 처리
    private static void LinkMessages(TargetConfig config, TraceGraph graph, IProgress<AnalysisProgress>? progress)
    {
        progress?.Report(new AnalysisProgress("link", "메시지 보내는 곳·받는 곳 찾는 중"));
        var lines = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        string[] ReadLines(string path) =>
            lines.TryGetValue(path, out var cachedLines)
                ? cachedLines
                : lines[path] = File.Exists(path) ? File.ReadAllLines(path) : [];
        var messages = MessagePass.Run(config, graph, ReadLines);
        graph.Diagnostics.Add($"메시지(추정): 보내는 곳 {messages.Sends}개, 받는 곳 {messages.Receives}개," +
            $" 같은 프로세스 안 메시지 연결 {messages.Linked}개 (설정 channels 의 정규식 기준)");
    }

    // 보지 못한 것(풀지 못한 이름·호출, 노드 수 제한)을 진단으로 남긴다
    private static void AddLimitNotes(TargetConfig config, TraceGraph graph, RoslynWalker walker, Int32 unresolvedNames)
    {
        if (unresolvedNames > 0)
        {
            graph.Diagnostics.Add($"이름을 풀지 못한 곳 {unresolvedNames}개: NuGet 패키지·생성 코드처럼 .cs 밖의 형식은 보지 않습니다" +
                "(그 호출은 빠지거나 외부로 보임).");
        }
        if (walker.UnresolvedCalls > 0)
        {
            graph.Diagnostics.Add($"대상 함수를 정하지 못한 호출 {walker.UnresolvedCalls}개 (dynamic·풀지 못한 형식의 메서드)");
        }
        if (walker.HasHitNodeLimit)
        {
            graph.Diagnostics.Add($"노드 수 제한({config.MaxNodes})에 걸려 일부를 펼치지 않았습니다.");
        }
    }

    private static void Finish(TraceGraph graph, Stopwatch stopwatch, IProgress<AnalysisProgress>? progress)
    {
        graph.EntryPoints = graph.EntryPoints.OrderBy(e => e.Group).ThenBy(e => e.Label).ToList();
        graph.DurationMs = stopwatch.ElapsedMilliseconds;
        progress?.Report(
            new AnalysisProgress(
                "done", $"노드 {graph.Nodes.Count}개, 호출 {graph.Edges.Count}개, " +
                        $"{graph.DurationMs / TraceGraph.MillisecondsPerSecond:F1}초"));
    }
}
