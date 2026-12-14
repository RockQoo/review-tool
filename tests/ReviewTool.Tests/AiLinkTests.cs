using System.Globalization;
using ReviewTool.Core;

namespace ReviewTool.Tests;

// 2단계: 문맥 복사(FlowContext), 조회(TraceQueries), AI CLI 출력 해석(AiStreamParser), MCP 서버.
public partial class AiLinkTests
{
    // E(진입점) → A → B(등록 연결, 추정) , A → ext:std::x(범위 밖), A → A(재귀)
    private static TraceGraph Sample()
    {
        var g = new TraceGraph
        {
            TargetName = "t",
            Language = "cpp",
            RootDirectory = @"C:\secret\repo",
            AnalyzedAt = new DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero),
        };
        AddSampleNodes(g);
        g.Nodes["B@1"].Stop = StopReason.NoDefinition;
        g.Edges.Add(Edge("E@1", "A@1", "src/Handler.cpp", 12));
        g.Edges.Add(Edge("A@1", "ext:std::x", "src/World.cpp", 22));
        g.Edges.Add(Edge("A@1", "B@1", "src/World.cpp", 23, "Registration"));
        g.Edges.Add(Edge("A@1", "A@1", "src/World.cpp", 24));
        g.EntryPoints.Add(new EntryPoint
        {
            NodeId = "E@1",
            Label = "C2SLogin",
            Group = "Server / Handler",
            RegisteredAt = new SourceRef { File = "src/Handler.cpp", Line = 3 },
        });
        g.Diagnostics.Add("진단 하나");
        return g;
    }

    private static void AddSampleNodes(TraceGraph g)
    {
        AddNode(g, "E@1", "Handler::OnLogin", "src/Handler.cpp", 10,
                "void Handler::OnLogin()\n{\n    world_.Enter();\n}");
        AddNode(g, "A@1", "World::Enter", "src/World.cpp", 20,
                "void World::Enter()\n{\n    std::x();\n    Dispatch();\n    Enter();\n}");
        AddNode(g, "B@1", "World::OnEnter", "src/World.cpp", 40, "void World::OnEnter()\n{\n}");
        AddNode(g, "ext:std::x", "std::x", "", 0, "", NodeKind.External);
    }

    private static void AddNode(TraceGraph g, string id, string name, string file, Int32 line, string code,
                                NodeKind kind = NodeKind.Method) =>
        g.Nodes[id] = new TraceNode
        {
            Id = id,
            Name = name,
            File = file,
            StartLine = line,
            EndLine = line + code.Split('\n').Length - 1,
            Code = code,
            Kind = kind
        };

    private static TraceEdge Edge(string from, string to, string file, Int32 line, string resolution = "Static") =>
        new()
        {
            From = from,
            To = to,
            Resolution = resolution,
            CallSites = [new SourceRef { File = file, Line = line }],
        };

    [Fact]
    public void 문맥은_경로_코드_근거_추정_못본것을_담고_절대경로는_뺀다()
    {
        var g = Sample();
        var md =
            FlowContext.ToMarkdown(g, ["E@1", "A@1", "B@1"],
                                   new FlowContext.Options { ChangedFiles = ["src/World.cpp"] });

        Assert.Contains("# 흐름: C2SLogin → World::OnEnter", md);
        Assert.Contains("- 경로: Handler::OnLogin → World::Enter → World::OnEnter", md);
        Assert.Contains("호출 근거: src/Handler.cpp:12", md);
        Assert.Contains("호출 근거: src/World.cpp:23 — **추정 연결**(Registration)", md);
        // 다음 함수를 부르는 줄 표시
        Assert.Contains(">12 | ", md);
        Assert.Contains("// → World::Enter", md);
        Assert.Contains("// → World::OnEnter(추정)", md);
        Assert.Contains("```cpp", md);
        Assert.Contains("이 파일은 분석 뒤 바뀌었다", md);
        // B 의 멈춤 이유
        Assert.Contains("정의(본문)를 찾지 못했습니다", md);
        Assert.Contains("분석 진단: 진단 하나", md);
        Assert.DoesNotContain(@"C:\secret", md);
    }

    [Fact]
    public void 코드를_빼면_구조만_남는다()
    {
        var md = FlowContext.ToMarkdown(Sample(), ["E@1", "A@1"],
                                        new FlowContext.Options { ShouldIncludeCode = false });

        Assert.DoesNotContain("```", md);
        Assert.DoesNotContain("world_.Enter", md);
        Assert.Contains("호출 근거: src/Handler.cpp:12", md);
    }

    [Fact]
    public void 질문_프롬프트는_문맥과_질문을_감싼다()
    {
        var p = FlowContext.Prompt("CTX", "왜?");
        Assert.Contains("CTX", p);
        Assert.EndsWith("왜?", p.TrimEnd());
        Assert.Contains("파일:줄", p);
    }

    [Fact]
    public void 함수_찾기는_id_정확한이름_끝이름_일부_순()
    {
        var g = Sample();
        Assert.Equal(["A@1"], TraceQueries.FindFunctions(g, "A@1").Select(n => n.Id));
        Assert.Equal(["A@1"], TraceQueries.FindFunctions(g, "World::Enter").Select(n => n.Id));
        // ::Enter 로 끝남(OnEnter 는 아님)
        Assert.Equal(["A@1"], TraceQueries.FindFunctions(g, "Enter").Select(n => n.Id));
        // 일부, 대소문자 무시
        Assert.Equal(["E@1"], TraceQueries.FindFunctions(g, "onlogin").Select(n => n.Id));
        Assert.Empty(TraceQueries.FindFunctions(g, "없음"));
        Assert.Empty(TraceQueries.FindFunctions(g, "  "));
    }

    [Fact]
    public void 경로와_트리()
    {
        var g = Sample();
        var index = new TraceIndex(g);
        Assert.Equal(["E@1", "A@1", "B@1"], TraceQueries.PathFrom(g, index, "E@1", "B@1"));
        Assert.Null(TraceQueries.PathFrom(g, index, "B@1", "E@1"));

        var tree = TraceQueries.CallTreeText(g, index, "E@1");
        Assert.Contains("- Handler::OnLogin  (src/Handler.cpp:10)", tree);
        Assert.Contains("[추정 연결: Registration]", tree);
        Assert.Contains("[범위 밖]", tree);
        Assert.Contains("[멈춤: NoDefinition]", tree);
        // 재귀는 다시 펼치지 않음
        Assert.Contains("(위에서 펼침)", tree);

        var shallow = TraceQueries.CallTreeText(g, index, "E@1", maxDepth: 1);
        Assert.Contains("깊이 1 에서 자름", shallow);
        Assert.DoesNotContain("std::x", shallow);
    }

    [Fact]
    public void 깊이_제한으로_못_펼친_노드는_더_얕은_경로에서_펼친다()
    {
        // R → A → B → C, R → B  (maxDepth 2: 첫 경로의 B 는 깊이 2 라 C 를 못 펼침, 두 번째 R → B 는 깊이 1 이라 펼침)
        var g = new TraceGraph();
        foreach (var id in new[] { "R", "A", "B", "C" })
        {
            g.Nodes[id] = new TraceNode { Id = id, Name = id, File = "f.cpp", StartLine = 1 };
        }
        foreach (var (f, t) in new[] { ("R", "A"), ("A", "B"), ("B", "C"), ("R", "B") })
        {
            g.Edges.Add(new TraceEdge { From = f, To = t });
        }

        var tree = TraceQueries.CallTreeText(g, new TraceIndex(g), "R", maxDepth: 2);

        Assert.Contains("깊이 2 에서 자름", tree);
        // R → B → C (깊이 2)
        Assert.Contains("    - C  (f.cpp:1)", tree);
        Assert.DoesNotContain("(위에서 펼침)", tree);
    }

    [Fact]
    public void 한_문장에서_이어_부른_호출은_같은_줄_묶음이_된다()
    {
        // 42: a.Move().Write()->RequestMove(...)  /  48: notify.Set(...)  /  50: A(); B();  (같은 줄 둘)
        TraceEdge E(string to, params Int32[] lines) =>
            new()
            {
                From = "H",
                To = to,
                CallSites = [.. lines.Select(l => new SourceRef { File = "h.cpp", Line = l })]
            };
        var children = new List<TraceEdge>
        {
            E("Move", 42), E("Write", 42), E("RequestMove", 42), E("Set", 48), E("A", 50), E("B", 50, 60),
            E("Push", 72), E("OnPush", 72), E("NoSite"),
        };
        // 72: Push(EMsg::X) → 등록 핸들러(추정)는 묶지 않는다
        children[7].Resolution = "Message";

        var groups = TraceQueries.GroupByLine(children);

        Assert.Equal(["42:Move,Write,RequestMove", "-:Set", "50:A,B", "-:Push", "-:OnPush", "-:NoSite"],
                     groups.Select(g => $"{g.Line?.ToString(CultureInfo.InvariantCulture) ?? "-"}:" +
                                        $"{string.Join(",", g.Edges.Select(e => e.To))}"));
        Assert.Empty(TraceQueries.GroupByLine([]));
    }

    [Fact]
    public void Claude_스트림_해석()
    {
        var lines = new[]
        {
            """{"type":"system","subtype":"init"}""",
            """{"type":"stream_event","event":""" +
            """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"안녕"}}}""",
            """{"type":"stream_event","event":""" +
            """{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{"}}}""",
            """{"type":"assistant","message":{"content":[{"type":"text","text":"안녕"},""" +
            """{"type":"tool_use","name":"Read","input":{"file_path":"src/a.cpp"}}]}}""",
            """{"type":"result","subtype":"success","is_error":false,"result":"안녕"}""",
            "깨진 줄",
            "{깨진 json",
        };
        var events = lines.SelectMany(AiStreamParser.ParseClaude).ToList();

        Assert.Equal(
            [new AiEvent(AiEventKind.Text, "안녕"), new AiEvent(AiEventKind.Tool, "Read: src/a.cpp"),
             new AiEvent(AiEventKind.Done, "")],
            events);
        Assert.Equal(AiEventKind.Error,
            AiStreamParser.ParseClaude("""{"type":"result","is_error":true,"result":"한도 초과"}""").Single().Kind);
    }

    [Fact]
    public void Codex_스트림_해석()
    {
        var lines = new[]
        {
            """{"type":"thread.started","thread_id":"x"}""",
            """{"type":"item.started","item":{"id":"i1","type":"command_execution","command":"rg Foo"}}""",
            """{"type":"item.completed","item":{"id":"i1","type":"command_execution","command":"rg Foo"}}""",
            """{"type":"item.completed","item":{"id":"i2","type":"agent_message","text":"답"}}""",
            """{"type":"turn.completed","usage":{}}""",
        };
        var events = lines.SelectMany(AiStreamParser.ParseCodex).ToList();

        Assert.Equal(
            [new AiEvent(AiEventKind.Tool, "명령: rg Foo"), new AiEvent(AiEventKind.Text, "답\n\n"),
             new AiEvent(AiEventKind.Done, "")],
            events);
        Assert.Equal("막힘",
                     AiStreamParser.ParseCodex("""{"type":"turn.failed","error":{"message":"막힘"}}""").Single().Text);
    }

    // 머리글·굵게·코드·목록·이어지는 줄·빈 줄·코드 블록·짝 없는 백틱이 섞인 답
    private const string MarkdownSample = """
        # 요약
        **굵게** 와 `a<b>` 그리고 <script>alert(1)</script>
        - 하나 `x`
          이어지는 줄
        1. 첫째



        ```
        if (a < b) { **x** }
        ```
        짝 없는 ` 백틱
        """;

    [Fact]
    public void 답_Markdown은_이스케이프한_뒤_일부만_태그로()
    {
        var html = MiniMarkdown.ToHtml(MarkdownSample);

        Assert.Contains("<h3>요약</h3>", html);
        Assert.Contains("<b>굵게</b>", html);
        Assert.Contains("<code>a&lt;b&gt;</code>", html);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html);
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("<ul><li>하나 <code>x</code></li><div class=\"cont\">이어지는 줄</div></ul><ol><li>첫째</li></ol>",
                        html);
        // 코드 블록 안은 굵게 처리 안 함
        Assert.Contains("<pre><code>if (a &lt; b) { **x** }\n</code></pre>", html);
        // 빈 줄은 문단 구분(CSS)
        Assert.DoesNotContain("<br>", html);
        Assert.Contains("<p>짝 없는 ` 백틱</p>", html);

        Assert.Equal("<p><b>굵게 <code>A</code> 호출</b> <code>**아님**</code></p><hr>",
                     MiniMarkdown.ToHtml("**굵게 `A` 호출** `**아님**`\n---"));
        // 자리표시 글자를 흉내 내도 무해
        Assert.Equal("<p>&lt;b&gt;\u0001</p>".Replace("\u0001", " "), MiniMarkdown.ToHtml("<b>\u0001"));
    }
}
