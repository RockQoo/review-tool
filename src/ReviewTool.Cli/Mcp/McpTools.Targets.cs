using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using ReviewTool.Core;
using ReviewTool.Cpp;

namespace ReviewTool.Cli.Mcp;

// 대상 목록(list_targets)과 대상 설정·저장된 분석 결과 읽기
public sealed partial class McpTools
{
    // 대상마다 보이는 "못 본 것" 수
    private const Int32 MaxDiagnosticsShown = 3;

    private string ListTargets()
    {
        var sb = new StringBuilder();
        var names = TargetNames();
        if (names.Count == 0)
        {
            return $"대상이 없습니다. review-tool init <폴더> 로 만드세요. (찾은 곳: {targetsDirectory})";
        }
        foreach (var name in names)
        {
            AppendTarget(sb, name);
        }
        return sb.ToString();
    }

    // 대상 하나의 구역. 설정이나 결과를 읽지 못하면 그 까닭만 적고 끝낸다
    private void AppendTarget(StringBuilder sb, string name)
    {
        sb.Append("## ").Append(name).Append('\n');
        TargetConfig config;
        try
        {
            config = LoadConfig(name);
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or InvalidDataException)
        {
            sb.Append("- 설정을 읽지 못함: ").Append(ex.Message).Append("\n\n");
            return;
        }
        (TraceGraph Graph, TraceIndex Index)? loaded;
        try
        {
            loaded = TryGraph(name);
        }
        catch (ToolException ex)
        {
            sb.Append("- ").Append(ex.Message).Append("\n\n");
            return;
        }
        if (loaded is null)
        {
            sb.Append("- 분석 결과 없음(review-tool analyze 또는 화면의 다시 분석)\n\n");
            return;
        }
        AppendGraphSummary(sb, config, loaded.Value.Graph);
    }

    private void AppendGraphSummary(StringBuilder sb, TargetConfig config, TraceGraph g)
    {
        sb.Append("- 언어 ").Append(g.Language).Append(" · 분석 ")
          .Append(g.AnalyzedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))
          .Append(" · 진입점 ").Append(g.EntryPoints.Count).Append(" · 함수 ").Append(g.Nodes.Count).Append(" · 호출 ")
          .Append(g.Edges.Count).Append('\n');
        sb.Append("- 신선도: ").Append(FreshnessText(config, g)).Append('\n');
        var snaps = SnapshotStore.List(Paths(config));
        if (snaps.Count > 0)
        {
            sb.Append("- 비교 기준: ")
                .Append(string.Join(", ", snaps.Select(s => $"{s.Id}({s.AnalyzedAt.ToLocalTime():MM-dd HH:mm})")))
                .Append('\n');
        }
        if (g.Diagnostics.Count > 0)
        {
            sb.Append("- 못 본 것 ").Append(g.Diagnostics.Count).Append("개: ")
                .Append(string.Join(" / ", g.Diagnostics.Take(MaxDiagnosticsShown))).Append('\n');
        }
        sb.Append('\n');
    }

    // 바뀐 파일 이름을 보이는 수
    private const Int32 MaxChangedFilesShown = 5;

    private static string FreshnessText(TargetConfig config, TraceGraph g)
    {
        try
        {
            ITraceAnalyzer analyzer = config.Language switch
            {
                "cpp" => new CppTraceAnalyzer(),
                "csharp" => new ReviewTool.CSharp.CSharpTraceAnalyzer(),
                _ => throw new NotSupportedException(config.Language),
            };
            var r = Freshness.Evaluate(g, analyzer.EnumerateInputs(config), config.ContentHash());
            return r.State switch
            {
                FreshnessState.Fresh => "최신",
                FreshnessState.Stale => $"바뀜 {r.Count}개 — 결과의 코드·줄 번호가 지금과 다를 수 있음 " +
                    $"({string.Join(", ", r.ChangedFiles.Concat(r.AddedFiles).Take(MaxChangedFilesShown))})",
                _ => "확인 불가: " + r.Reason,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return "확인 불가: " + ex.Message;
        }
    }

    // ---- 대상·결과 읽기 ----

    private List<string> TargetNames() =>
        Directory.Exists(targetsDirectory)
            ? Directory.EnumerateFiles(targetsDirectory, "*.json").Select(f => Path.GetFileNameWithoutExtension(f)!)
                  .Order().ToList()
            : [];

    private TargetConfig LoadConfig(string name)
    {
        if (!TargetNames().Contains(name))
        {
            throw new ToolException($"대상 {name} 이 없습니다. 있는 대상: {string.Join(", ", TargetNames())}");
        }
        return TargetConfig.Load(Path.Combine(targetsDirectory, name + ".json"));
    }

    private WorkPaths Paths(TargetConfig config) => new(dataRoot, config.Name, shouldCreate: false);

    private (TraceGraph Graph, TraceIndex Index)? TryGraph(string name)
    {
        var config = LoadConfig(name);
        var file = Paths(config).TraceFile;
        if (!File.Exists(file))
        {
            return null;
        }
        if (LoadGraph(name, file) is not { } loaded)
        {
            return null;
        }
        var graph = loaded.Graph;
        // 설정의 root 를 다른 저장소로 바꾼 뒤 재분석 전이면, 옛 저장소의 결과를 이 대상의 것으로 내주지 않는다
        if (!HasSameRoot(graph.RootDirectory, config.Root))
        {
            throw new ToolException($"대상 {name} 의 설정 폴더({config.Root})와 분석 결과의 폴더({graph.RootDirectory})" +
                "가 다릅니다. 재분석이 필요합니다.");
        }
        return loaded;
    }

    // 파일 시각이 같으면 읽어 둔 결과를, 아니면 새로 읽어 기억한다. 읽지 못하면 null
    private (TraceGraph Graph, TraceIndex Index)? LoadGraph(string name, string file)
    {
        var stamp = File.GetLastWriteTimeUtc(file);
        TraceGraph? graph = null;
        TraceIndex? index = null;
        lock (_loadedGraphs)
        {
            if (_loadedGraphs.TryGetValue(name, out var c) && c.Stamp == stamp)
            {
                (graph, index) = (c.Graph, c.Index);
            }
        }
        if (graph is null)
        {
            graph = TraceStore.TryLoad(file);
            if (graph is null)
            {
                return null;
            }
            index = new TraceIndex(graph);
            lock (_loadedGraphs)
            {
                _loadedGraphs[name] = (stamp, graph, index);
            }
        }
        return (graph, index!);
    }

    private static bool HasSameRoot(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'),
                                 OperatingSystem.IsWindows()
                                     ? StringComparison.OrdinalIgnoreCase
                                     : StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private (TraceGraph G, TraceIndex I) Target(JsonObject args)
    {
        var name = Req(args, "target");
        return TryGraph(name) ?? throw new ToolException($"대상 {name} 의 분석 결과가 없습니다. 먼저 분석하세요.");
    }
}
