using ReviewTool.Core;

namespace ReviewTool.Tests;

// 3단계: 패킷 여정(Journey). 두 번 건너는 패킷 예제(TwoHops)로 거슬러 오르기·내려가기·상한을 본다.
public partial class GameServerViewTests
{
    // Gate(네트워크 수신) ─G2WRelay→ World.HandleRelay ─W2ZA→ Zone.Stream(case W2ZA / case W2ZB) → Player.HandleMove(C2ZMove)
    //                                               ─W2CResult→ (받는 곳 없음)
    private static TraceGraph TwoHops()
    {
        var g = new TraceGraph { Channels = [new ChannelInfo { Name = "패킷", IsCrossProcess = true }] };
        AddHopNode(g, "G", "Gate::OnPacket", "Gate/Src/Gate.cpp", 10, 5);
        AddHopNode(g, "W", "World::HandleRelay", "World/Src/World.cpp", 20, 15);
        AddHopNode(g, "S", "Zone::Stream", "Zone/Src/Zone.cpp", 40, 10);
        AddHopNode(g, "A", "Player::HandleMove", "Zone/Src/Player.cpp", 60, 5);
        AddHopNode(g, "B", "Player::HandleChat", "Zone/Src/Player.cpp", 70, 5);
        AddHopEntry(g, "G", "OnPacket", "Gate / Gate", 10);
        AddHopEntry(g, "W", "G2WRelay", "World / World", 5);
        AddHopEntry(g, "A", "C2ZMove", "Zone / Player", 3);
        AddHopEntry(g, "B", "C2ZChat", "Zone / Player", 4);
        AddHopMessages(g);
        AddHopCalls(g);
        return g;
    }

    private static void AddHopNode(TraceGraph g, string id, string name, string file, Int32 start, Int32 lines) =>
        g.Nodes[id] = new TraceNode
        {
            Id = id,
            Name = name,
            File = file,
            StartLine = start,
            EndLine = start + lines - 1,
            Kind = NodeKind.Method,
            Code = string.Join('\n',
                               Enumerable.Range(0, lines).Select(i => i == 0 ? $"void {name}()" : "    x();")),
        };

    private static void AddHopEntry(TraceGraph g, string id, string label, string group, Int32 line) =>
        g.EntryPoints.Add(new EntryPoint
        {
            NodeId = id,
            Label = label,
            Group = group,
            RegisteredAt = new SourceRef { File = g.Nodes[id].File, Line = line }
        });

    private static void AddHopMessages(TraceGraph g)
    {
        AddHopMessage(g, "G", "G2WRelay", MessageRole.Send, 12, "직접");
        AddHopMessage(g, "W", "G2WRelay", MessageRole.Receive, 5, "등록");
        AddHopMessage(g, "W", "W2ZA", MessageRole.Send, 25, "직접");
        AddHopMessage(g, "W", "W2CResult", MessageRole.Send, 30, "변수 타입");
        AddHopMessage(g, "S", "W2ZA", MessageRole.Receive, 41, "case");
        AddHopMessage(g, "S", "W2ZB", MessageRole.Receive, 45, "case");
        AddHopMessage(g, "A", "C2ZMove", MessageRole.Receive, 3, "등록");
        AddHopMessage(g, "B", "C2ZChat", MessageRole.Receive, 4, "등록");
    }

    private static void AddHopMessage(TraceGraph g, string id, string key, MessageRole role, Int32 line, string how) =>
        g.Messages.Add(new MessageSite
        {
            Channel = "패킷",
            Key = key,
            Role = role,
            NodeId = id,
            How = how,
            Site = new SourceRef { File = g.Nodes[id].File, Line = line }
        });

    // Zone.Stream 의 case W2ZA 다음 줄(43)에서 A, case W2ZB 다음 줄(47)에서 B 를 부른다
    private static void AddHopCalls(TraceGraph g)
    {
        g.Edges.Add(new TraceEdge
        {
            From = "S",
            To = "A",
            CallSites = [new SourceRef { File = "Zone/Src/Zone.cpp", Line = 43 }]
        });
        g.Edges.Add(new TraceEdge
        {
            From = "S",
            To = "B",
            CallSites = [new SourceRef { File = "Zone/Src/Zone.cpp", Line = 47 }]
        });
    }

    [Fact]
    public void 여정은_봉투를_연_곳과_보낸_곳을_거슬러_시작까지_간다()
    {
        var g = TwoHops();
        var journey = new Journey(g, new TraceIndex(g));
        var up = journey.Build("A").Upstream;

        Assert.Equal(("A", "C2ZMove"), (up.NodeId, up.Key));
        // C2ZMove 는 보낸 곳이 없다 → 부르는 쪽의 받는 곳
        var stream = Assert.Single(up.Children);
        // case W2ZA 다음 줄(43)에서 부름
        Assert.Equal(("S", "W2ZA", "Zone"), (stream.NodeId, stream.Key, stream.Process));
        Assert.Null(stream.SenderId);
        Assert.Equal(["S", "A"], stream.PathIds);

        var world = Assert.Single(stream.Children);
        Assert.Equal(("W", "G2WRelay", "W2ZA", "W"), (world.NodeId, world.Key, world.LinkKey, world.SenderId));
        Assert.Equal(25, world.SentAt!.Line);

        var gate = Assert.Single(world.Children);
        Assert.Equal(("G", "", "G2WRelay"), (gate.NodeId, gate.Key, gate.LinkKey));
        // 네트워크 수신 함수: 더 위는 범위 밖
        Assert.Equal(JourneyKind.Origin, Assert.Single(gate.Children).Kind);
    }

    [Fact]
    public void 여정은_보낸_패킷의_받는_곳으로_내려가고_case_범위만_따른다()
    {
        var g = TwoHops();
        var journey = new Journey(g, new TraceIndex(g));
        var down = journey.Build("G").Downstream;

        var world = Assert.Single(down.Children);
        Assert.Equal(("W", "G2WRelay"), (world.NodeId, world.Key));
        // 보낸 함수까지의 경로
        Assert.Equal(["G"], world.PathIds);

        var exit = Assert.Single(world.Children, c => c.Kind == JourneyKind.Exit);
        Assert.Equal("W2CResult", exit.LinkKey);
        var stream = Assert.Single(world.Children, c => c.Kind == JourneyKind.Station);
        Assert.Equal(("S", "W2ZA"), (stream.NodeId, stream.Key));

        var text = journey.ToText(journey.Build("G"), "OnPacket");
        Assert.Contains("[Gate] Gate::OnPacket", text);
        Assert.Contains("(끝) [World] World::HandleRelay 가 W2CResult 를 보냄 (World/Src/World.cpp:30) → 받는 곳을 찾지 못함", text);
        Assert.Contains("[Zone] Zone::Stream — W2ZA 받음 (Zone/Src/Zone.cpp:41, case)", text);
    }

    [Fact]
    public void 여정은_case_범위_밖_핸들러로_새지_않는다()
    {
        var g = TwoHops();
        // Zone.Stream 이 B(C2ZChat) 쪽에서 무언가 보낸다면, W2ZA 로 들어온 여정에는 나오면 안 된다
        g.Messages.Add(new MessageSite
        {
            Channel = "패킷",
            Key = "Z2WChatOut",
            Role = MessageRole.Send,
            NodeId = "B",
            Site = new SourceRef { File = "Zone/Src/Player.cpp", Line = 72 },
            How = "직접"
        });
        var journey = new Journey(g, new TraceIndex(g));
        var text = journey.ToText(journey.Build("G"), "OnPacket");
        Assert.DoesNotContain("Z2WChatOut", text);
        var up = journey.Build("B").Upstream;
        // B 는 case W2ZB 다음에서 불렸다
        Assert.Equal("W2ZB", Assert.Single(up.Children).Key);
    }

    [Fact]
    public void 메시지_정보가_없는_옛_결과는_재분석을_안내한다()
    {
        var g = TwoHops();
        g.Channels.Clear();
        var journey = new Journey(g, new TraceIndex(g));
        Assert.Contains("재분석하면", journey.ToText(journey.Build("A"), "x"));
    }

    [Fact]
    public void 같은_이름이라도_다른_통로의_받는_곳과는_잇지_않는다()
    {
        var g = TwoHops();
        g.Channels.Add(new ChannelInfo { Name = "다른 통로", IsCrossProcess = true });
        g.Messages.Add(new MessageSite
        {
            Channel = "다른 통로",
            Key = "W2ZA",
            Role = MessageRole.Receive,
            NodeId = "B",
            Site = new SourceRef { File = "Zone/Src/Player.cpp", Line = 70 },
            How = "등록"
        });
        var down = new Journey(g, new TraceIndex(g)).Build("W").Downstream;
        Assert.DoesNotContain(down.Children, c => c.NodeId == "B");
        Assert.Contains(down.Children, c => c.NodeId == "S");
    }

    [Fact]
    public void 여러_case_에서_부르는_공통_함수는_case_마다_따로_거슬러_올라간다()
    {
        var g = TwoHops();
        g.Nodes["H"] = new TraceNode
        {
            Id = "H",
            Name = "Zone::Helper",
            File = "Zone/Src/Zone.cpp",
            StartLine = 80,
            EndLine = 82,
            Kind = NodeKind.Method,
            Code = "a\nb\nc"
        };
        g.Edges.Add(new TraceEdge
        {
            From = "S",
            To = "H",
            CallSites = [new SourceRef { Line = 42 }, new SourceRef { Line = 46 }]
        });
        var up = new Journey(g, new TraceIndex(g)).Build("H").Upstream;
        Assert.Equal(["W2ZA", "W2ZB"], up.Children.Select(c => c.Key).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void 여정은_전체_상한을_넘지_않는다()
    {
        var g = FanOutGraph();
        Int32 Count(JourneyNode n) => 1 + n.Children.Sum(Count);
        var r = new Journey(g, new TraceIndex(g)).Build("R");
        Assert.True(Count(r.Downstream) <= Journey.MaxNodes + 5, $"{Count(r.Downstream)}");
        Assert.Equal(JourneyKind.Cut, r.Downstream.Children[^1].Kind);
    }

    // R 이 X0..X49 를 보내고, 각 Xi 를 받는 함수가 20개씩 → 1000개
    private static TraceGraph FanOutGraph()
    {
        var g = new TraceGraph { Channels = [new ChannelInfo { Name = "p", IsCrossProcess = true }] };
        g.Nodes["R"] = new TraceNode
        {
            Id = "R",
            Name = "Root::Go",
            File = "A/r.cpp",
            StartLine = 1,
            EndLine = 2,
            Kind = NodeKind.Method,
            Code = "x\ny"
        };
        g.EntryPoints.Add(new EntryPoint { NodeId = "R", Label = "Go", Group = "A / Root" });
        for (var i = 0; i < 50; i++)
        {
            AddRootSend(g, i);
            for (var j = 0; j < 20; j++)
            {
                AddReceiver(g, i, j);
            }
        }
        return g;
    }

    // R 이 X{i} 를 보낸다
    private static void AddRootSend(TraceGraph g, Int32 i) =>
        g.Messages.Add(new MessageSite
        {
            Channel = "p",
            Key = $"X{i}",
            Role = MessageRole.Send,
            NodeId = "R",
            Site = new SourceRef { File = "A/r.cpp", Line = 2 }
        });

    // X{i} 를 받는 함수 H{i}_{j}
    private static void AddReceiver(TraceGraph g, Int32 i, Int32 j)
    {
        var id = $"H{i}_{j}";
        g.Nodes[id] = new TraceNode
        {
            Id = id,
            Name = $"B::H{i}_{j}",
            File = "B/h.cpp",
            StartLine = 1,
            EndLine = 1,
            Kind = NodeKind.Method,
            Code = "x"
        };
        g.Messages.Add(new MessageSite
        {
            Channel = "p",
            Key = $"X{i}",
            Role = MessageRole.Receive,
            NodeId = id,
            How = "등록",
            Site = new SourceRef { File = "B/h.cpp", Line = 1 }
        });
    }
}
