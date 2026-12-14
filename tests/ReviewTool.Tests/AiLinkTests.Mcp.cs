using System.Text.Json.Nodes;
using ReviewTool.Cli.Mcp;
using ReviewTool.Core;

namespace ReviewTool.Tests;

// 2단계: MCP 서버(초기화·도구 목록·도구 호출·오류).
public partial class AiLinkTests
{
    private sealed class McpFixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("rt-mcp").FullName;
        public McpServer Server { get; }

        public McpFixture(bool hasResult = true)
        {
            var targets = Directory.CreateDirectory(Path.Combine(Root, "targets")).FullName;
            var data = Path.Combine(Root, "data");
            var repo = Directory.CreateDirectory(Path.Combine(Root, "repo")).FullName;
            new TargetConfig { Name = "t", Root = repo }.Save(targets, shouldOverwrite: true);
            if (hasResult)
            {
                var g = Sample();
                g.RootDirectory = repo;
                TraceStore.Save(g, new WorkPaths(data, "t").TraceFile);
            }
            Server = new McpServer(new McpTools(targets, data), TextReader.Null, TextWriter.Null, TextWriter.Null);
        }

        public JsonObject Rpc(string method, JsonObject? @params = null, Int32 id = 1) =>
            Server.Handle(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method,
                ["params"] = @params
            }.ToJsonString())!;

        public (string Text, bool IsError) CallTool(string name, JsonObject args)
        {
            var result = Rpc("tools/call", new JsonObject { ["name"] = name, ["arguments"] = args })["result"]!;
            return (result["content"]![0]!["text"]!.GetValue<string>(), result["isError"]!.GetValue<bool>());
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    [Fact]
    public void MCP_초기화와_도구_목록()
    {
        using var f = new McpFixture();
        var init = f.Rpc("initialize", new JsonObject { ["protocolVersion"] = "2025-03-26" })["result"]!;
        Assert.Equal("2025-03-26", init["protocolVersion"]!.GetValue<string>());
        Assert.NotNull(init["capabilities"]!["tools"]);

        // 알림엔 답하지 않음
        Assert.Null(f.Server.Handle("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""));

        var tools =
            f.Rpc("tools/list")["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToList();
        Assert.Equal(["list_targets", "get_entrypoints", "find_functions", "get_flow", "get_source", "get_flow_context",
                      "get_impact", "compare", "get_journey", "get_flow_summary", "get_system_map", "get_class",
                      "get_checks", "get_review"], tools);

        Assert.Equal(-32601, f.Rpc("nope")["error"]!["code"]!.GetValue<Int32>());
        Assert.Equal(-32700, f.Server.Handle("not json")!["error"]!["code"]!.GetValue<Int32>());
    }

    [Fact]
    public void MCP_요청_알림_응답_구분()
    {
        using var f = new McpFixture();
        // method 가 문자열이 아닌 요청 → -32600 (응답으로 착각해 무시하지 않음)
        Assert.Equal(-32600,
                     f.Server.Handle("""{"jsonrpc":"2.0","id":7,"method":42}""")!["error"]!["code"]!.GetValue<Int32>());
        Assert.Equal(-32600, f.Server.Handle("""{"jsonrpc":"2.0","id":8}""")!["error"]!["code"]!.GetValue<Int32>());
        // 알림은 실패해도 답하지 않는다
        Assert.Null(f.Server.Handle("""{"jsonrpc":"2.0","method":"tools/call","params":{}}"""));
        Assert.Null(f.Server.Handle("""{"jsonrpc":"2.0","method":42}"""));
        // 클라이언트가 보낸 응답은 무시
        Assert.Null(f.Server.Handle("""{"jsonrpc":"2.0","id":9,"result":{}}"""));
    }

    [Fact]
    public void MCP_는_폴더를_만들지_않고_루트가_바뀌면_거부()
    {
        using var f = new McpFixture();
        var targetData = Path.Combine(f.Root, "data", "t");
        f.CallTool("list_targets", []);
        Assert.True(f.CallTool("compare", new JsonObject { ["target"] = "t" }).IsError);
        Assert.False(Directory.Exists(Path.Combine(targetData, "snapshots")));

        // 설정의 root 를 다른 폴더로 바꿈(재분석 전)
        var other = Directory.CreateDirectory(Path.Combine(f.Root, "other")).FullName;
        new TargetConfig { Name = "t", Root = other }.Save(Path.Combine(f.Root, "targets"), shouldOverwrite: true);
        var (text, isError) = f.CallTool("get_entrypoints", new JsonObject { ["target"] = "t" });
        Assert.True(isError);
        Assert.Contains("재분석이 필요", text);
        Assert.Contains("재분석이 필요", f.CallTool("list_targets", []).Text);

        // 결과가 없는 대상: data/<대상> 폴더도 만들지 않음
        new TargetConfig { Name = "u", Root = other }.Save(Path.Combine(f.Root, "targets"), shouldOverwrite: true);
        f.CallTool("list_targets", []);
        Assert.False(Directory.Exists(Path.Combine(f.Root, "data", "u")));
    }

    [Fact]
    public void MCP_도구_호출()
    {
        using var f = new McpFixture();
        var (targets, _) = f.CallTool("list_targets", []);
        Assert.Contains("## t", targets);
        Assert.Contains("진입점 1 · 함수 4 · 호출 4", targets);

        AssertEntrypointKinds(f);
        Assert.Contains("id=A@1",
                        f.CallTool("find_functions", new JsonObject { ["target"] = "t", ["query"] = "Enter" }).Text);
        Assert.Contains("[추정 연결: Registration]",
                        f.CallTool("get_flow", new JsonObject { ["target"] = "t", ["function"] = "E@1", ["depth"] = 3 })
                            .Text);

        var source = f.CallTool("get_source", new JsonObject { ["target"] = "t", ["function"] = "World::Enter" }).Text;
        Assert.Contains("22 |     std::x();", source);
        // Handler::OnLogin, 자기 자신(재귀)
        Assert.Contains("부르는 곳 2개", source);

        var ctx =
            f.CallTool("get_flow_context", new JsonObject { ["target"] = "t", ["function"] = "World::OnEnter" }).Text;
        Assert.Contains("- 경로: Handler::OnLogin → World::Enter → World::OnEnter", ctx);

        Assert.Contains("C2SLogin",
                        f.CallTool("get_impact", new JsonObject { ["target"] = "t", ["function"] = "B@1" }).Text);
    }

    private static void AssertEntrypointKinds(McpFixture f)
    {
        // Detector 가 없는 진입점은 종류를 "함수"로 추정한다
        Assert.Contains("C2SLogin  [함수]  id=E@1",
                        f.CallTool("get_entrypoints", new JsonObject { ["target"] = "t" }).Text);
        Assert.Contains("진입점 1개",
                        f.CallTool("get_entrypoints", new JsonObject { ["target"] = "t", ["kind"] = "함수" }).Text);
        Assert.Contains("맞는 진입점이 없습니다",
                        f.CallTool("get_entrypoints", new JsonObject { ["target"] = "t", ["kind"] = "packet" }).Text);
        Assert.Contains("모르는 종류",
                        f.CallTool("get_entrypoints", new JsonObject { ["target"] = "t", ["kind"] = "zzz" }).Text);
    }

    [Fact]
    public void MCP_잘못된_인자는_도구_오류로()
    {
        using var f = new McpFixture();
        var (text, isError) = f.CallTool("get_flow", new JsonObject { ["target"] = "없는대상", ["function"] = "x" });
        Assert.True(isError);
        Assert.Contains("있는 대상: t", text);

        // function 없음
        Assert.True(f.CallTool("get_flow", new JsonObject { ["target"] = "t" }).IsError);
        Assert.True(f.CallTool("get_source", new JsonObject { ["target"] = "t", ["function"] = "없음" }).IsError);
        // 기준 없음
        Assert.True(f.CallTool("compare", new JsonObject { ["target"] = "t" }).IsError);
        Assert.True(
            f.CallTool("get_flow_context", new JsonObject { ["target"] = "t", ["function"] = "E@1", ["entry"] = "B@1" })
                .IsError);
        Assert.True(f.CallTool("없는도구", []).IsError);
    }

    [Fact]
    public void MCP_결과가_없으면_안내()
    {
        using var f = new McpFixture(hasResult: false);
        Assert.Contains("분석 결과 없음", f.CallTool("list_targets", []).Text);
        Assert.True(f.CallTool("get_entrypoints", new JsonObject { ["target"] = "t" }).IsError);
    }

    [Fact]
    public async Task MCP_stdio_한줄에_한메시지Async()
    {
        using var f = new McpFixture();
        var input = new StringReader(
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""" + "\n\n" +
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""" + "\n" +
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":""" +
            """{"name":"get_source","arguments":{"target":"t","function":"A@1"}}}""" + "\n");
        var output = new StringWriter();
        var targets = Path.Combine(f.Root, "targets");
        await new McpServer(new McpTools(targets, Path.Combine(f.Root, "data")), input, output,
                            TextWriter.Null).RunAsync(CancellationToken.None);

        var replies = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, replies.Length);
        // 한글·이름이 이스케이프 없이
        Assert.Contains("World::Enter", replies[1]);
        Assert.Equal(2, JsonNode.Parse(replies[1])!["id"]!.GetValue<Int32>());
    }

    [Fact]
    public void MCP_3단계_도구는_진입점_이름으로_찾고_옛_결과엔_재분석을_안내()
    {
        using var f = new McpFixture();
        // Sample 은 메시지·클래스 정보가 없는 결과(3단계 이전과 같음)
        Assert.Contains("재분석하면 여정이 보입니다",
                        f.CallTool("get_journey", new JsonObject { ["target"] = "t", ["entry"] = "C2SLogin" }).Text);
        Assert.Contains("# 흐름 요약: C2SLogin (Server / Handler)",
                        f.CallTool("get_flow_summary", new JsonObject { ["target"] = "t", ["entry"] = "C2SLogin" })
                            .Text);
        Assert.Contains("## 공용", f.CallTool("get_system_map", new JsonObject { ["target"] = "t" }).Text);
        var (text, isError) = f.CallTool("get_class", new JsonObject { ["target"] = "t", ["name"] = "World" });
        Assert.True(isError);
        Assert.Contains("재분석", text);
    }

    [Fact]
    public void MCP_점검은_규칙_상태와_꺼진_규칙을_보여_준다()
    {
        using var f = new McpFixture();
        var (text, isError) = f.CallTool("get_checks", new JsonObject { ["target"] = "t" });
        Assert.False(isError);
        Assert.Contains("| 락 안에서 I/O | 범위 안 금지 | 잠그는 곳", text);
        Assert.Contains("| 공용 코드가 콘텐츠에 의존 | 의존 금지 | 꺼짐 | - |", text);
        Assert.Contains("# 점검: t · C2SLogin",
                        f.CallTool("get_checks", new JsonObject { ["target"] = "t", ["entry"] = "C2SLogin" }).Text);
        var bad = f.CallTool("get_checks", new JsonObject { ["target"] = "t", ["rule"] = "없는 규칙" });
        Assert.True(bad.IsError);
        Assert.Contains("있는 규칙: 락 안에서 I/O", bad.Text);
    }

    [Fact]
    public void MCP_검토_기록은_표시와_남은_함수를_보여_준다()
    {
        using var f = new McpFixture();
        Assert.Contains("표시한 함수가 없습니다", f.CallTool("get_review", new JsonObject { ["target"] = "t" }).Text);

        var g = Sample();
        var log = new ReviewLog();
        log.Set(g.Nodes["A@1"], ReviewLog.Mark.Checked, "Enter 확인");
        log.Save(ReviewLog.PathOf(new WorkPaths(Path.Combine(f.Root, "data"), "t")));

        var text = f.CallTool("get_review", new JsonObject { ["target"] = "t", ["entry"] = "C2SLogin" }).Text;
        Assert.Contains("- [확인] `World::Enter` src/World.cpp:20 — Enter 확인", text);
        // E, A, B (외부 std::x 는 세지 않음)
        Assert.Contains(": 확인 1/3", text);
        Assert.Contains("- 남음: `Handler::OnLogin`", text);
        Assert.DoesNotContain("- 남음: `World::Enter`", text);
    }
}
