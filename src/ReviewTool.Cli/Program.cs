using ReviewTool.Core;
using ReviewTool.Cpp;

// 사용법:
//   review-tool analyze <targets/이름.json> [--data <폴더>]
//   review-tool show    <targets/이름.json> [--data <폴더>]   저장된 결과 요약
//   review-tool check   <targets/이름.json> [--data <폴더>] [--strict]   점검 규칙(checks). --strict 면 확실도 높음이 있을 때 종료 코드 3
//   review-tool report  <targets/이름.json> [--entry 이름]... [--source] [--abs-paths] [--out 파일]
//                       공유 보고서(Markdown). 기본은 소스 본문·절대 경로 뺌
//   review-tool init    <분석할 폴더> [--name 이름] [--force]   폴더를 보고 targets/<이름>.json 을 만든다
//   review-tool mcp     [--targets <폴더>] [--data <폴더>]      MCP 서버(stdio). Claude Code·Codex 에서 분석 결과 조회
return await CliMain.RunAsync(args);

internal static class CliMain
{
    // check --strict 에서 확실도 높은 지적이 있을 때의 종료 코드
    private const Int32 StrictFailureExitCode = 3;

    public static async Task<Int32> RunAsync(string[] args)
    {
        if (args.Length >= 2 && args[0] == "init")
        {
            return Init(args);
        }
        if (args.Length >= 1 && args[0] == "mcp")
        {
            return await RunMcpAsync(args);
        }
        if (args.Length < 2 || args[0] is not ("analyze" or "show" or "probe" or "check" or "report"))
        {
            PrintUsage();
            return 2;
        }

        var config = TargetConfig.Load(args[1]);
        var dataRoot = Option(args, "--data") ?? DefaultDataRoot(config);
        var paths = new WorkPaths(dataRoot, config.Name);

        return args[0] switch
        {
            "probe" => await Probe.RunAsync(config, paths, args),
            "report" => Report(config, paths, args),
            "check" => Check(config, paths, args),
            "show" => Show(paths),
            _ => await AnalyzeAsync(config, paths),
        };
    }

    private static void PrintUsage()
    {
        Console.Error.WriteLine("사용법: review-tool init <폴더> [--name 이름] [--force]");
        Console.Error.WriteLine(
            "        review-tool analyze|show|check <targets/이름.json> [--data <폴더>] [--strict]");
        Console.Error.WriteLine(
            "        review-tool report <targets/이름.json> [--entry 이름]... [--source] [--abs-paths] [--out 파일]");
    }

    private static Int32 Report(TargetConfig config, WorkPaths paths, string[] args)
    {
        var loaded = TraceStore.TryLoad(paths.TraceFile);
        if (loaded is null)
        {
            Console.Error.WriteLine($"저장된 결과가 없음: {paths.TraceFile}");
            return 1;
        }
        var index = new TraceIndex(loaded);
        var options = new ShareReport.Options
        {
            ShouldIncludeSource = args.Contains("--source"),
            ShouldIncludeAbsolutePaths = args.Contains("--abs-paths"),
        };
        if (!TryAddEntries(loaded, args, options.EntryNodeIds))
        {
            return 1;
        }
        var report = Checks.Run(config.Checks, loaded, index, Checks.ReadFrom(config.Root));
        var text = ShareReport.Build(loaded, index, options, report);
        WriteReport(text, Option(args, "--out"));
        return 0;
    }

    // --out 이 있으면 파일로, 없으면 표준 출력으로
    private static void WriteReport(string text, string? outFile)
    {
        if (outFile is not null)
        {
            File.WriteAllText(outFile, text);
            Console.WriteLine($"저장: {outFile} ({text.Length}자)");
        }
        else
        {
            Console.WriteLine(text);
        }
    }

    // --entry 이름(표시 이름 또는 함수 id)마다 맞는 진입점을 더한다. 못 찾은 것이 있으면 알리고 false
    private static bool TryAddEntries(TraceGraph loaded, string[] args, List<string> entryNodeIds)
    {
        for (var i = 0; i + 1 < args.Length; i++)
        {
            if (args[i] != "--entry")
            {
                continue;
            }
            var wanted = args[i + 1];
            var matchedIds =
                loaded.EntryPoints.Where(e => e.Label == wanted || e.NodeId == wanted).Select(e => e.NodeId)
                    .Distinct().ToList();
            if (matchedIds.Count == 0)
            {
                Console.Error.WriteLine($"진입점을 찾지 못함: {wanted}");
                return false;
            }
            entryNodeIds.AddRange(matchedIds);
        }
        return true;
    }

    private static Int32 Check(TargetConfig config, WorkPaths paths, string[] args)
    {
        var loaded = TraceStore.TryLoad(paths.TraceFile);
        if (loaded is null)
        {
            Console.Error.WriteLine($"저장된 결과가 없음: {paths.TraceFile}");
            return 1;
        }
        var report = Checks.Run(config.Checks, loaded, new TraceIndex(loaded), Checks.ReadFrom(config.Root));
        Console.WriteLine(Checks.ToText(loaded, report, config.Name));
        return args.Contains("--strict") && report.Findings.Any(f => f.Certainty == Certainty.High)
            ? StrictFailureExitCode
            : 0;
    }

    private static Int32 Show(WorkPaths paths)
    {
        var saved = TraceStore.TryLoad(paths.TraceFile);
        if (saved is null)
        {
            Console.Error.WriteLine($"저장된 결과가 없음: {paths.TraceFile}");
            return 1;
        }
        PrintSummary(saved);
        return 0;
    }

    private static async Task<Int32> AnalyzeAsync(TargetConfig config, WorkPaths paths)
    {
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        var progress = new Progress<AnalysisProgress>(p =>
        {
            var count = p.Total > 0 ? $" ({p.Done}/{p.Total})" : "";
            Console.WriteLine($"[{p.Stage}]{count} {p.Message}");
        });
        ITraceAnalyzer analyzer = config.Language switch
        {
            "cpp" => new CppTraceAnalyzer(),
            "csharp" => new ReviewTool.CSharp.CSharpTraceAnalyzer(),
            _ => throw new NotSupportedException($"지원하지 않는 언어: {config.Language}"),
        };
        var graph = await analyzer.AnalyzeAsync(config, paths, progress, cts.Token);
        SnapshotStore.KeepPrevious(paths);
        TraceStore.Save(graph, paths.TraceFile);
        PrintSummary(graph);
        Console.WriteLine($"저장: {paths.TraceFile}");
        return 0;
    }

    // MCP 서버(stdio). 표준 출력은 프로토콜 전용이라 안내·오류는 표준 오류로만 쓴다.
    private static async Task<Int32> RunMcpAsync(string[] args)
    {
        var repo = FindRepoRoot();
        var targets = Option(args, "--targets") ?? Path.Combine(repo, "targets");
        var data = Option(args, "--data") ?? Path.Combine(repo, "data");
        var utf8 = new System.Text.UTF8Encoding(false);
        using var input = new StreamReader(Console.OpenStandardInput(), utf8);
        await using var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = false };
        Console.Error.WriteLine($"[review-tool mcp] 대상 {targets} · 결과 {data}");
        var server =
            new ReviewTool.Cli.Mcp.McpServer(new ReviewTool.Cli.Mcp.McpTools(targets, data), input, output,
                                             Console.Error);
        await server.RunAsync(CancellationToken.None);
        return 0;
    }

    private static void PrintSummary(TraceGraph graph)
    {
        Console.WriteLine($"대상 {graph.TargetName} · 진입점 {graph.EntryPoints.Count} · 노드 {graph.Nodes.Count}" +
            $" · 호출 {graph.Edges.Count} · {graph.DurationMs / TraceGraph.MillisecondsPerSecond:F1}초");
        foreach (var groupEntries in graph.EntryPoints.GroupBy(e => e.Group))
        {
            Console.WriteLine($"  {groupEntries.Key}: {string.Join(", ", groupEntries.Select(e => e.Label))}");
        }
        foreach (var d in graph.Diagnostics)
        {
            Console.WriteLine($"  ! {d}");
        }
    }

    private static Int32 Init(string[] args)
    {
        // C++ 소스가 없고 .csproj·.cs 가 있으면 C# 감지기
        var suggestion = ReviewTool.CSharp.CSharpTargetDetector.IsCSharpFolder(args[1])
            ? ReviewTool.CSharp.CSharpTargetDetector.Suggest(args[1], Option(args, "--name"))
            : CppTargetDetector.Suggest(args[1], Option(args, "--name"));
        var config = suggestion.Config;
        var targets = Path.Combine(FindRepoRoot(), "targets");
        string path;
        try
        {
            path = config.Save(targets, shouldOverwrite: args.Contains("--force"));
        }
        catch (IOException ex)
        {
            Console.Error.WriteLine($"{ex.Message} (덮어쓰려면 --force, 다른 이름은 --name)");
            return 1;
        }
        PrintSuggestion(suggestion, path);
        return 0;
    }

    // 만든 대상 설정의 요약(언어·범위·진입점 규칙 후보·알림)과 다음 명령
    private static void PrintSuggestion(TargetSuggestion suggestion, string path)
    {
        var config = suggestion.Config;
        Console.WriteLine($"대상 {config.Name}: {config.Root}");
        var how = config.Language == "csharp" ? "언어 C# (Roslyn)" : $"컴파일 옵션: {config.Cpp.CompileFrom}";
        var ext = config.Language == "csharp" ? ".cs" : ".cpp";
        var scope = config.IncludePatterns.Count == 0 ? "전체" : string.Join(", ", config.IncludePatterns);
        var excluded = config.ExcludePatterns.Count > 0 ? " 제외 " + string.Join(", ", config.ExcludePatterns) : "";
        Console.WriteLine($"  {how} · 범위 {scope}" +
                          $"{excluded}" +
                          $" · {ext} {suggestion.SourceCount}개");
        foreach (var p in suggestion.Presets)
        {
            Console.WriteLine($"  [{(p.IsEnabled ? "x" : " ")}] {p.Preset.Name}: {p.Matches}개 " +
                $"{string.Join(", ", p.Samples)}");
        }
        foreach (var n in suggestion.Notes)
        {
            Console.WriteLine($"  - {n}");
        }
        Console.WriteLine($"저장: {path}");
        Console.WriteLine($"분석: review-tool analyze \"{path}\"");
    }

    // ReviewTool.slnx 가 있는 폴더. 없으면 현재 폴더.
    private static string FindRepoRoot()
    {
        foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "ReviewTool.slnx")))
                {
                    return dir.FullName;
                }
            }
        }
        return Environment.CurrentDirectory;
    }

    private static string? Option(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    // 설정 파일이 targets/ 아래에 있으면 그 옆의 data/ 를 쓴다.
    public static string DefaultDataRoot(TargetConfig config)
    {
        var dir = Path.GetDirectoryName(config.SourcePath!)!;
        var repo = Path.GetFileName(dir) == "targets" ? Path.GetDirectoryName(dir)! : dir;
        return Path.Combine(repo, "data");
    }
}
