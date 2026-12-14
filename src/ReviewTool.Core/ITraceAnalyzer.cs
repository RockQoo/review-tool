namespace ReviewTool.Core;

// 언어 어댑터가 구현한다. C++ 은 clangd, C# 은 나중에 Roslyn.
public interface ITraceAnalyzer
{
    string Language { get; }

    Task<TraceGraph> AnalyzeAsync(TargetConfig config, WorkPaths paths, IProgress<AnalysisProgress>? progress,
                                  CancellationToken cancellationToken);

    // 분석 결과에 영향을 주는 파일들(절대 경로). 신선도 확인이 분석 때와 같은 규칙으로 다시 센다.
    IEnumerable<string> EnumerateInputs(TargetConfig config);
}

public sealed record AnalysisProgress(string Stage, string Message, Int32 Done = 0, Int32 Total = 0);

// 이 도구가 대상마다 쓰는 폴더. 원본 저장소가 아니라 이 도구 쪽(data/<이름>/)에 둔다.
public sealed class WorkPaths
{
    // create: false 면 폴더를 만들지 않는다(저장된 결과를 읽기만 하는 곳, 예: MCP).
    public WorkPaths(string dataRoot, string targetName, bool shouldCreate = true)
    {
        Directory = Path.Combine(dataRoot, targetName);
        if (shouldCreate)
        {
            System.IO.Directory.CreateDirectory(Directory);
        }
    }

    public string Directory { get; }
    public string TraceFile => Path.Combine(Directory, "trace.json");
    // clangd 용 compile_commands.json 과 색인 캐시(.cache/clangd)가 여기 생긴다.
    public string CompileDbDirectory => System.IO.Directory.CreateDirectory(Path.Combine(Directory, "clangd")).FullName;
}
