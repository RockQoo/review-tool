using System.Globalization;
using ReviewTool.Core;
using ReviewTool.Cpp;

// 개발용: clangd 가 실제로 무엇을 돌려주는지 본다(정의 위치, 호출 계층, 색인 심볼).
//   review-tool probe <targets/이름.json> <상대경로> <줄(1부터)> <열(0부터)> [workspace 심볼 질의]
internal static class Probe
{
    public static async Task<Int32> RunAsync(TargetConfig config, WorkPaths paths, string[] args)
    {
        var file = Path.Combine(config.Root, args[2]);
        var line = Int32.Parse(args[3], CultureInfo.InvariantCulture) - 1;
        var col = Int32.Parse(args[4], CultureInfo.InvariantCulture);
        await using var session = await ClangdSession.StartAsync(ClangdSession.FindClangd(config.Cpp.Clangd),
                                                                 config.Root,
                                                                 paths.CompileDbDirectory, CancellationToken.None);
        await session.OpenAsync(file, CancellationToken.None);
        await session.WaitForIndexAsync(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5), CancellationToken.None);
        var definition = await session.RawRequestAsync("textDocument/definition", new System.Text.Json.Nodes.JsonObject
        {
            ["textDocument"] = new System.Text.Json.Nodes.JsonObject { ["uri"] = PathUri.ToUri(file) },
            ["position"] = new System.Text.Json.Nodes.JsonObject { ["line"] = line, ["character"] = col },
        }, CancellationToken.None);
        Console.WriteLine("definition: " + definition?.ToJsonString());
        lock (session.StderrTailLines)
        {
            foreach (var l in session.StderrTailLines.TakeLast(10))
            {
                Console.Error.WriteLine("clangd: " + l);
            }
        }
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
        if (args.Length > 5)
        {
            var symbols = await session.WorkspaceSymbolAsync(args[5], CancellationToken.None);
            Console.WriteLine($"symbols ({symbols.Count}):");
            foreach (var s in symbols.Take(10))
            {
                Console.WriteLine("  " + s?.ToJsonString());
            }
        }
        return 0;
    }
}
