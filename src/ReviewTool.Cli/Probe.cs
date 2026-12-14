using System.Globalization;
using ReviewTool.Core;
using ReviewTool.Cpp;

// 개발용: clangd 가 실제로 무엇을 돌려주는지 본다(정의 위치, 호출 계층, 색인 심볼).
//   review-tool probe <targets/이름.json> <상대경로> <줄(1부터)> <열(0부터)> [workspace 심볼 질의]
internal static class Probe
{
    // 명령줄 인자 위치(위 사용법 순서)
    private const Int32 FileArgIndex = 2;
    private const Int32 LineArgIndex = 3;
    private const Int32 ColumnArgIndex = 4;
    private const Int32 SymbolQueryArgIndex = 5;
    // 색인을 기다리는 조용한 시간과 최대 시간
    private const Int32 IndexQuietSeconds = 5;
    private const Int32 IndexTimeoutMinutes = 5;
    // 출력에 보이는 clangd 표준 오류 줄 수와 심볼 수
    private const Int32 MaxStderrLinesShown = 10;
    private const Int32 MaxSymbolsShown = 10;

    public static async Task<Int32> RunAsync(TargetConfig config, WorkPaths paths, string[] args)
    {
        var file = Path.Combine(config.Root, args[FileArgIndex]);
        var line = Int32.Parse(args[LineArgIndex], CultureInfo.InvariantCulture) - 1;
        var col = Int32.Parse(args[ColumnArgIndex], CultureInfo.InvariantCulture);
        await using var session = await ClangdSession.StartAsync(ClangdSession.FindClangd(config.Cpp.Clangd),
                                                                 config.Root,
                                                                 paths.CompileDbDirectory, CancellationToken.None);
        await session.OpenAsync(file, CancellationToken.None);
        await session.WaitForIndexAsync(TimeSpan.FromSeconds(IndexQuietSeconds),
                                        TimeSpan.FromMinutes(IndexTimeoutMinutes), CancellationToken.None);
        var definition = await session.RawRequestAsync("textDocument/definition", new System.Text.Json.Nodes.JsonObject
        {
            ["textDocument"] = new System.Text.Json.Nodes.JsonObject { ["uri"] = PathUri.ToUri(file) },
            ["position"] = new System.Text.Json.Nodes.JsonObject { ["line"] = line, ["character"] = col },
        }, CancellationToken.None);
        Console.WriteLine("definition: " + definition?.ToJsonString());
        PrintStderrTail(session);
        await PrintOutgoingCallsAsync(session, file, line, col);
        if (args.Length > SymbolQueryArgIndex)
        {
            var symbols = await session.WorkspaceSymbolAsync(args[SymbolQueryArgIndex], CancellationToken.None);
            Console.WriteLine($"symbols ({symbols.Count}):");
            foreach (var s in symbols.Take(MaxSymbolsShown))
            {
                Console.WriteLine("  " + s?.ToJsonString());
            }
        }
        return 0;
    }

    private static void PrintStderrTail(ClangdSession session)
    {
        lock (session.StderrTailLines)
        {
            foreach (var l in session.StderrTailLines.TakeLast(MaxStderrLinesShown))
            {
                Console.Error.WriteLine("clangd: " + l);
            }
        }
    }

    private static async Task PrintOutgoingCallsAsync(ClangdSession session, string file, Int32 line, Int32 col)
    {
        var item = await session.PrepareCallHierarchyAsync(file, line, col, CancellationToken.None);
        Console.WriteLine("prepare: " + item?.ToJsonString());
        if (item is not null)
        {
            var calls = await session.OutgoingCallsAsync(item, CancellationToken.None);
            Console.WriteLine($"outgoing ({calls.Count}):");
            foreach (var c in calls)
            {
                Console.WriteLine("  " + c?["to"]?.ToJsonString());
            }
        }
    }
}
