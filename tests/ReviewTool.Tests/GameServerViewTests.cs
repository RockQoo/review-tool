using ReviewTool.Core;
using ReviewTool.Cpp;

namespace ReviewTool.Tests;

// 3단계: 메시지 찾기(MessagePass), 패킷 여정(Journey), 흐름 요약, 전체 흐름도, 묶음(프로세스) 이름.
public partial class GameServerViewTests
{
    private static List<(Int32, string)> Body(Int32 start, string code) =>
        code.Split('\n').Select((t, i) => (start + i, t)).ToList();

    [Fact]
    public void 보내는_곳은_직접_이름과_변수_타입으로_찾고_받은_인자와_주석은_뺀다()
    {
        var node = new TraceNode { Id = "H@1", Name = "H::Handle", File = "a.cpp", StartLine = 10 };
        var bodyLines = Body(10, """
            void H::Handle(const Session& s, const C2SLogin& packet)
            {
                // SendPacket(PacketId::X2YFake)
                Common::W2ZLeave leave{};
                SendPacket(s, leave);
                session->SendPacket(
                    PacketId::W2GRelay, Wrap(packet));
                SendPacket(s, packet);
                switch (id) { case PacketId::C2ZMove: break; }
            }
            """);
        var sites = MessagePass.Scan(MessageChannel.DefaultPacket(), node, bodyLines);

        var sends = sites.Where(s => s.Role == MessageRole.Send).Select(s => (s.Key, s.Site.Line, s.How)).ToList();
        // 받은 인자(C2SLogin)·주석은 아님
        Assert.Equal([("W2ZLeave", 14, "변수 타입"), ("W2GRelay", 15, "직접")], sends);
        var receive = Assert.Single(sites, s => s.Role == MessageRole.Receive);
        Assert.Equal(("C2ZMove", 18, "case"), (receive.Key, receive.Site.Line, receive.How));
    }

    [Fact]
    public void 변수_타입은_return_같은_앞말이_아니라_이름_모양인_것()
    {
        Assert.Equal(["W2ZLeave", "return"], MessagePass.DeclaredTypes("W2ZLeave leave{};\nreturn leave;", "leave"));
    }

    [Fact]
    public void 함수_주소만_넘긴_줄은_호출이_아니다()
    {
        var g = new TraceGraph();
        g.Nodes["I"] = new TraceNode
        {
            Id = "I",
            Name = "C::Init",
            StartLine = 1,
            Code = "void C::Init()\n{\n    Register(this, &C::Handle);\n    Handle(1);\n}"
        };
        g.Nodes["H"] = new TraceNode { Id = "H", Name = "C::Handle" };
        var reg = new TraceEdge { From = "I", To = "H", CallSites = [new SourceRef { Line = 3 }] };
        Assert.True(TraceQueries.IsAddressOnly(g, reg));
        // 실제 호출도 있으면 호출
        reg.CallSites.Add(new SourceRef { Line = 4 });
        Assert.False(TraceQueries.IsAddressOnly(g, reg));
    }

    [Fact]
    public void 흐름_요약은_표시가_붙은_호출만_소스_순서와_깊이로()
    {
        var g = new TraceGraph();
        void Node(string id, string name, params string[] tags) =>
            g.Nodes[id] = new TraceNode
            {
                Id = id,
                Name = name,
                File = "a.cpp",
                StartLine = 1,
                EndLine = 5,
                Code = "void f()\n{\n    Db::Query(\"usp_x\");\n    Helper();\n}",
                Tags = [.. tags]
            };
        Node("E", "H::Handle");
        Node("D", "Db::Query", "DB");
        Node("Y", "H::Helper");
        Node("C", "Cache::Set", "캐시");
        g.Edges.Add(new TraceEdge { From = "E", To = "D", CallSites = [new SourceRef { Line = 3 }] });
        g.Edges.Add(new TraceEdge { From = "E", To = "Y", CallSites = [new SourceRef { Line = 4 }] });
        g.Edges.Add(new TraceEdge { From = "Y", To = "C", CallSites = [new SourceRef { Line = 3 }] });

        var r = FlowSummary.Build(g, new TraceIndex(g), "E");
        Assert.Equal([("D", 0), ("C", 1)], r.Items.Select(i => (i.CalleeId, i.Depth)).ToList());
        Assert.Equal("Db::Query(\"usp_x\");", r.Items[0].LineText);
        Assert.Equal(["E", "Y", "C"], r.Items[1].PathIds);
        Assert.Equal(["DB", "캐시"], r.AllTags);
        Assert.Contains("- [DB] Db::Query  (a.cpp:3)", FlowSummary.ToText(g, r, "H"));
    }

    [Fact]
    public void 흐름_요약은_본문_규칙에_걸린_줄을_호출_사이_제자리에_끼운다()
    {
        var g = new TraceGraph();
        g.Nodes["E"] = new TraceNode
        {
            Id = "E",
            Name = "H::Handle",
            File = "a.cpp",
            StartLine = 1,
            EndLine = 6,
            Code = "void f()\n{\n    A();\n    Add(DbCommand{\"dbo.usp_x\"});\n    B();\n}",
            TagLines = [new TaggedLine { Line = 4, Tags = ["DB"] }],
        };
        g.Nodes["A"] = new TraceNode { Id = "A", Name = "Cache::Get", Tags = ["캐시"] };
        g.Nodes["B"] = new TraceNode { Id = "B", Name = "Cache::Set", Tags = ["캐시"] };
        g.Edges.Add(new TraceEdge { From = "E", To = "A", CallSites = [new SourceRef { Line = 3 }] });
        g.Edges.Add(new TraceEdge { From = "E", To = "B", CallSites = [new SourceRef { Line = 5 }] });

        var r = FlowSummary.Build(g, new TraceIndex(g), "E");
        Assert.Equal([("A", 3), ("", 4), ("B", 5)], r.Items.Select(i => (i.CalleeId, i.Line)).ToList());
        Assert.Contains("- [DB] H::Handle 본문  (a.cpp:4)", FlowSummary.ToText(g, r, "H"));

        AssertTagLinesSkipComments();
    }

    private static void AssertTagLinesSkipComments()
    {
        var rules = new List<(string, System.Text.RegularExpressions.Regex)>
        {
            ("DB", new(TagRule.Defaults().Single(t => t.Name == "DB").Code)),
        };
        var lines =
            MessagePass.TagLines(rules,
                                 Body(1, "void f()\n{\n    // \"usp_comment\"\n    Add(DbCommand{\"dbo.usp_x\"});\n}"));
        // 주석은 빼고
        Assert.Equal([4], lines.Select(l => l.Line));
    }

    [Fact]
    public void 전체_흐름도는_프로세스별_클래스와_패킷_선()
    {
        var g = TwoHops();
        var map = SystemMap.Build(g, new TraceIndex(g));
        Assert.Equal(["Gate", "World", "Zone"], map.Processes);
        Assert.Contains(map.Classes, c => c.Id == "Player" && c.Process == "Zone" && c.Functions == 2 &&
                        c.Entries == 2);
        var packet = Assert.Single(map.Links, l => l.Kind == "packet" && l.From == "Gate" && l.To == "World");
        Assert.Equal(["G2WRelay"], packet.Keys);
        Assert.Contains(map.Links, l => l.Kind == "call" && l.From == "Zone" && l.To == "Player" && l.Count == 2);

        // Gate 에서 시작한 흐름이 패킷을 타고 World·Zone 까지 간다
        Assert.Equal(["Gate", "Player", "World", "Zone"],
                     SystemMap.ClassesOnFlow(g, new TraceIndex(g), "G").Order(StringComparer.Ordinal).ToList());
        Assert.Equal("[x/main.cpp]",
                     SystemMap.ClassOf(new TraceNode { Name = "main", File = "x/main.cpp", Kind = NodeKind.Function }));
        Assert.Equal("[main.cpp]", SystemMap.DisplayName("[x/main.cpp]"));
        Assert.Equal("Ns::Box", SystemMap.ClassOf(new TraceNode { Name = "Ns::Box<T>::Get", Kind = NodeKind.Method }));
    }

    [Fact]
    public void 프로세스는_진입점_묶음_이름이고_공용_코드는_빈_이름()
    {
        var g = TwoHops();
        var p = new ProcessMap(g);
        Assert.Equal("Zone", p.OfFile("Server/Zone/Src/x.h"));
        Assert.Equal("", p.OfFile("Server/Common/Src/x.h"));
        Assert.Equal("공용", ProcessMap.Display(""));
    }

    [Fact]
    public void 묶음은_가장_가까운_빌드_프로젝트_폴더_이름()
    {
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Server/ZoneServer", "Tool/StressClient" };
        Assert.Equal("ZoneServer / Player",
                     CppTraceAnalyzer.MakeGroup("Server/ZoneServer/Src/Player/Player.cpp", "Player", "", dirs));
        Assert.Equal("StressClient / main",
                     CppTraceAnalyzer.MakeGroup("Tool/StressClient/Src/main.cpp", null, "", dirs));
        // 프로젝트 폴더가 없으면 진입점 파일들의 공통 폴더 아래 첫 폴더
        Assert.Equal("Zone / Player",
                     CppTraceAnalyzer.MakeGroup("Server/Zone/Player.cpp", "Player", "Server/", new HashSet<string>()));
        Assert.Equal("Player", CppTraceAnalyzer.MakeGroup("Src/Player.cpp", "Player", "Src/", new HashSet<string>()));
    }

    [Fact]
    public void 같은_프로세스_메시지는_다른_프로세스의_핸들러로_잇지_않는다()
    {
        var root = Directory.CreateTempSubdirectory("rt-msg").FullName;
        try
        {
            var g = TwoServerGraph();
            var config = LaneOnlyConfig(root);
            var result = MessagePass.Run(config, g, _ => []);
            // AServer 의 Tick 을 BServer 핸들러로 잇지 않는다
            Assert.Equal(0, result.Linked);
            Assert.DoesNotContain(g.Edges, e => e.Resolution == "Message");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // AServer 의 A 가 EMsg::Tick 을 보내고, BServer 의 B 가 같은 이름의 레인 메시지 진입점이다
    private static TraceGraph TwoServerGraph()
    {
        var g = new TraceGraph();
        AddCodeNode(g, "A", "A::Send", "AServer/a.cpp", "void A::Send()\n{\n    PushMsg(EMsg::Tick, 1);\n}");
        AddCodeNode(g, "B", "B::OnTick", "BServer/b.cpp", "void B::OnTick()\n{\n}");
        g.EntryPoints.Add(new EntryPoint { NodeId = "A", Label = "Go", Group = "AServer / A" });
        g.EntryPoints.Add(
            new EntryPoint { NodeId = "B", Label = "EMsg::Tick", Group = "BServer / B", Detector = "lane" });
        return g;
    }

    private static void AddCodeNode(TraceGraph g, string id, string name, string file, string code) =>
        g.Nodes[id] = new TraceNode
        {
            Id = id,
            Name = name,
            File = file,
            StartLine = 1,
            EndLine = code.Split('\n').Length,
            Kind = NodeKind.Method,
            Code = code
        };

    private static TargetConfig LaneOnlyConfig(string root) =>
        new()
        {
            Root = root,
            Tags = [],
            Channels = [new MessageChannel
            {
                Name = "lane",
                IsCrossProcess = false,
                Send = @"\bPushMsg\b",
                Key = @"\b(?<key>E\w+::\w+)"
            }],
        };
}
