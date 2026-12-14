using ReviewTool.Core;

namespace ReviewTool.Tests;

// 4단계: 점검 규칙(Checks). 그래프를 손으로 만들어 규칙 종류마다 걸리는 것·안 걸리는 것을 본다.
public class CheckTests
{
    private sealed class G
    {
        public TraceGraph Graph { get; } = new();

        public G Node(string id, string name, string file, Int32 start, string code, NodeKind kind = NodeKind.Method)
        {
            var lines = code.Split('\n');
            Graph.Nodes[id] = new TraceNode
            {
                Id = id,
                Name = name,
                File = file,
                StartLine = start,
                EndLine = start + lines.Length - 1,
                Kind = kind,
                Code = code,
            };
            return this;
        }

        public G Ext(string id, string name)
        {
            Graph.Nodes[id] = new TraceNode { Id = id, Name = name, Kind = NodeKind.External };
            return this;
        }

        public G Call(string from, string to, Int32 line, string resolution = "Static")
        {
            Graph.Edges.Add(new TraceEdge
            {
                From = from,
                To = to,
                Resolution = resolution,
                CallSites = [new SourceRef
                {
                    File = Graph.Nodes[from].File,
                    Line = line,
                    Column = ColumnOf(from, to, line)
                }],
            });
            return this;
        }

        // 한 선에 호출 위치 여러 개(같은 함수를 여러 번 부름). (줄, 열)
        public G Sites(string from, string to, params (Int32 Line, Int32 Column)[] sites)
        {
            Graph.Edges.Add(new TraceEdge
            {
                From = from,
                To = to,
                CallSites = [.. sites.Select(
                    s => new SourceRef { File = Graph.Nodes[from].File, Line = s.Line, Column = s.Column })],
            });
            return this;
        }

        // 실제 색인처럼 호출 위치 열 =그 줄에서 부르는 함수 이름이 시작하는 곳(0부터). 못 찾으면 첫 글자.
        private Int32 ColumnOf(string from, string to, Int32 line)
        {
            var node = Graph.Nodes[from];
            var lines = node.Code.Split('\n');
            var text = line - node.StartLine is var i && i >= 0 && i < lines.Length ? lines[i] : "";
            var at = text.IndexOf(Graph.Nodes[to].Name.Split("::")[^1] + "(", StringComparison.Ordinal);
            return at >= 0 ? at : text.Length - text.TrimStart().Length;
        }

        public G Entry(string id, string label)
        {
            Graph.EntryPoints.Add(new EntryPoint { NodeId = id, Label = label, Group = "S / X", Detector = "패킷" });
            return this;
        }

        public Checks.Report Run(CheckRule rule, Func<string, string[]?>? read = null) =>
            Checks.Run([rule], Graph, new TraceIndex(Graph), read ?? (_ => null));
    }

    private static CheckRule Rule(string kind) => CheckRule.Defaults().First(r => r.Kind == kind) is var r
        ? new CheckRule
        {
            Name = r.Name,
            Kind = r.Kind,
            IsEnabled = true,
            ScopeOpen = r.ScopeOpen,
            ScopeClose = r.ScopeClose,
            Forbid = r.Forbid,
            ForbidTags = [.. r.ForbidTags],
            Subject = r.Subject,
            Within = r.Within,
            WithinEdges = [.. r.WithinEdges],
            First = r.First,
            Then = r.Then,
            Unless = r.Unless,
            FromPatterns = [.. r.FromPatterns],
            ToPatterns = [.. r.ToPatterns],
        }
        : throw new InvalidOperationException();

    [Fact]
    public void 락_범위_안의_직접_호출은_높음_블록이_닫힌_뒤와_주석은_뺀다()
    {
        var g = new G()
            .Node("F", "Net::Hub::Broadcast", "Core/Hub.cpp", 10, """
                void Hub::Broadcast()
                {
                    // std::lock_guard fake(m_);
                    Send(a);
                    {
                        std::lock_guard lock(mutex_);
                        session->Send(b);
                        Copy();
                    }
                    Send(c);
                }
                """)
            .Node("S", "Net::Session::Send", "Core/Session.cpp", 40, "void Session::Send() {}")
            .Node("C", "Net::Hub::Copy", "Core/Hub.cpp", 30, "void Hub::Copy() {}")
            .Call("F", "S", 13).Call("F", "S", 16).Call("F", "C", 17).Call("F", "S", 19)
            .Entry("F", "C2SBroadcast");

        var report = g.Run(Rule(Checks.ForbidInScope));

        var f = Assert.Single(report.Findings);
        Assert.Equal(Certainty.High, f.Certainty);
        Assert.Equal(15, f.Site.Line);
        Assert.Equal([16], f.EvidenceItems.Select(e => e.Site.Line));
        Assert.Equal(["F", "S"], f.PathIds);
        Assert.Equal(RuleState.Ran, report.Runs[0].State);
    }

    [Fact]
    public void 락_안에서_부른_함수_아래의_I_O는_보통_unlock_뒤는_뺀다()
    {
        var g = new G()
            .Node("F", "Log::Logger::Write", "Core/Log.cpp", 1, """
                void Logger::Write()
                {
                    mutex_.lock();
                    Format();
                    mutex_.unlock();
                    Flush();
                }
                """)
            .Node("M", "Log::Logger::Format", "Core/Log.cpp", 20, "void Logger::Format() { Db::Query(); }")
            .Node("Q", "Db::Query", "Core/Db.cpp", 30, "void Query() {}", NodeKind.Function)
            .Node("L", "Log::Logger::Flush", "Core/Log.cpp", 40, "void Logger::Flush() {}")
            .Call("F", "M", 4).Call("M", "Q", 20).Call("F", "L", 6);

        var f = Assert.Single(g.Run(Rule(Checks.ForbidInScope)).Findings);

        Assert.Equal(Certainty.Medium, f.Certainty);
        Assert.Contains("1단계 아래", f.EvidenceItems.Single().Note);
        // 진입점이 없으면 그 함수부터
        Assert.Equal(["F", "M", "Q"], f.PathIds);
    }

    [Fact]
    public void 문장_범위는_그_문장만_본다()
    {
        var rule = Rule(Checks.ForbidInScope);
        rule.ScopeOpen = @"\.Write\(\)->";
        rule.Scope = "statement";
        var g = new G()
            .Node("F", "Zone::Do", "Z/Zone.cpp", 1, """
                void Do()
                {
                    players.Write()->SendAll(
                        x);
                    SendAll(y);
                }
                """)
            .Node("S", "Zone::Players::SendAll", "Z/P.cpp", 10, "void SendAll() {}")
            .Call("F", "S", 3).Call("F", "S", 5);

        var f = Assert.Single(g.Run(rule).Findings);
        Assert.Equal([3], f.EvidenceItems.Select(e => e.Site.Line));
    }

    [Fact]
    public void 안에서만_규칙은_작업_단위를_거치지_않는_경로만_지적한다()
    {
        var g = new G()
            .Node("A", "Shop::OnBuy", "S/Shop.cpp", 1, "void OnBuy()\n{\n    Model::SetGold();\n}")
            .Node("B", "Shop::OnSafeBuy", "S/Shop.cpp", 10, "void OnSafeBuy()\n{\n    UnitOfWork::Run();\n}")
            .Node("U", "Db::UnitOfWork::Run", "S/Uow.cpp", 20, "void Run()\n{\n    Model::SetGold();\n}")
            .Node("M", "Game::PlayerModel::SetGold", "S/Model.cpp", 30, "void SetGold() {}")
            .Call("A", "M", 3).Call("B", "U", 12).Call("U", "M", 22)
            .Entry("A", "C2SBuy").Entry("B", "C2SSafeBuy");

        var report = g.Run(Rule(Checks.RequireWithin));

        var f = Assert.Single(report.Findings);
        Assert.Equal("M", f.NodeId);
        Assert.Equal(Certainty.High, f.Certainty);
        Assert.Equal(["A", "M"], f.PathIds);
        Assert.Equal(("S/Shop.cpp", 3), (f.Site.File, f.Site.Line));
        Assert.Single(f.EvidenceItems);
    }

    [Fact]
    public void 메시지_연결을_지나면_레인_안으로_본다()
    {
        var rule = Rule(Checks.RequireWithin);
        rule.Subject = @"ZoneState::\w+$";
        rule.Within = "";
        rule.WithinEdges = ["Message"];
        var g = new G()
            .Node("N", "Net::OnRecv", "Z/Net.cpp", 1, "void OnRecv()\n{\n    PushMsg();\n    ZoneState::Peek();\n}")
            .Node("H", "Zone::OnMove", "Z/Zone.cpp", 10, "void OnMove()\n{\n    ZoneState::Move();\n}")
            .Node("P", "Zone::ZoneState::Peek", "Z/State.cpp", 20, "void Peek() {}")
            .Node("V", "Zone::ZoneState::Move", "Z/State.cpp", 30, "void Move() {}")
            .Call("N", "H", 3, "Message").Call("N", "P", 4).Call("H", "V", 12)
            .Entry("N", "OnRecv");

        var report = g.Run(rule);

        Assert.Equal(["P"], report.Findings.Select(f => f.NodeId));
    }

    [Fact]
    public void 대상_함수가_없으면_그렇게_적는다()
    {
        var g = new G().Node("A", "X::Y", "a.cpp", 1, "void Y() {}").Entry("A", "Y");
        var run = g.Run(Rule(Checks.RequireWithin)).Runs.Single();
        Assert.Equal(RuleState.Ran, run.State);
        Assert.Contains("subject 에 맞는 함수가", run.Note);
    }

    [Fact]
    public void 차감_뒤_지급은_되돌리기가_없을_때만_지적한다()
    {
        var g = new G()
            .Node("A", "Shop::OnBuy", "S/Shop.cpp", 1, "void OnBuy()\n{\n    Wallet::Spend();\n    Grant();\n}")
            .Node("B", "Shop::OnBuySafe", "S/Shop.cpp", 10,
                  "void OnBuySafe()\n{\n    Wallet::Spend();\n    Grant();\n    if (!ok) Wallet::Refund();\n}")
            .Node("C", "Shop::OnGift", "S/Shop.cpp", 20, "void OnGift()\n{\n    Grant();\n    Wallet::Spend();\n}")
            .Node("S", "Wallet::Spend", "S/Wallet.cpp", 30, "void Spend() {}")
            .Node("R", "Wallet::Refund", "S/Wallet.cpp", 40, "void Refund() {}")
            .Node("G2", "Shop::Grant", "S/Shop.cpp", 50, "void Grant()\n{\n    Inventory::AddItem();\n}")
            .Node("I", "Inventory::AddItem", "S/Inv.cpp", 60, "void AddItem() {}")
            .Call("A", "S", 3).Call("A", "G2", 4).Call("G2", "I", 52)
            .Call("B", "S", 12).Call("B", "G2", 13).Call("B", "R", 14)
            .Call("C", "G2", 22).Call("C", "S", 23)
            .Entry("A", "C2SBuy").Entry("B", "C2SBuySafe").Entry("C", "C2SGift");

        var report = g.Run(Rule(Checks.Order));

        var f = Assert.Single(report.Findings);
        Assert.Equal("C2SBuy: Wallet::Spend 뒤 Shop::Grant", f.Title);
        Assert.Equal(Certainty.Medium, f.Certainty);
        Assert.Equal([3, 4], f.EvidenceItems.Select(e => e.Site.Line));
        Assert.Contains("넘긴 흐름 1개", report.Runs[0].Note);
    }

    [Fact]
    public void 의존_금지는_호출과_include_둘_다_본다()
    {
        var g = new G()
            .Node("A", "Common::Util::Do", "Server/Common/Util.cpp", 1,
                  "void Do()\n{\n    Quest::Give();\n    Common::Log();\n}")
            .Node("Q", "Quest::Give", "Server/Content/Quest.cpp", 10, "void Give() {}")
            .Node("L", "Common::Log", "Server/Common/Log.cpp", 20, "void Log() {}")
            .Call("A", "Q", 3).Call("A", "L", 4);
        g.Graph.Inputs =
        [
            new InputFile { File = "Server/Common/Util.cpp" }, new InputFile { File = "Server/Common/Log.cpp" },
            new InputFile { File = "Server/Content/Quest.h" }, new InputFile { File = "Server/Content/Quest.cpp" },
            new InputFile { File = "Server/Common/pch.h" }, new InputFile { File = "Server/Content/pch.h" },
        ];
        string[]? Read(string file) => file switch
        {
            "Server/Common/Util.cpp" =>
                ["#include \"pch.h\"", "#include \"../Content/Quest.h\"", "#include \"Log.h\"", "#include <vector>"],
            "Server/Common/Log.cpp" => ["#include \"Content/Quest.h\""],
            _ => null,
        };

        var report = g.Run(Rule(Checks.Dependency), Read);

        var call = Assert.Single(report.Findings, f => f.NodeId == "A");
        Assert.Equal(Certainty.High, call.Certainty);
        Assert.Equal([3], call.EvidenceItems.Select(e => e.Site.Line));
        var includes = report.Findings.Where(f => f.NodeId == "").Select(f => (f.Site.File, f.Site.Line)).ToList();
        // pch.h 는 가까운 Common 쪽
        Assert.Equal([("Server/Common/Log.cpp", 1), ("Server/Common/Util.cpp", 2)], includes);
    }

    [Fact]
    public void 꺼진_규칙과_잘못된_규칙은_돌지_않고_이유를_남긴다()
    {
        var g = new G().Node("A", "X::Y", "a.cpp", 1, "void Y() {}");
        var off = Rule(Checks.Order);
        off.IsEnabled = false;
        var bad = Rule(Checks.ForbidInScope);
        bad.ScopeOpen = "(";
        var unknown = new CheckRule { Name = "?", Kind = "nope" };

        var report = Checks.Run([off, bad, unknown], g.Graph, new TraceIndex(g.Graph), _ => null);

        Assert.Equal([RuleState.Off, RuleState.Error, RuleState.Error], report.Runs.Select(r => r.State));
        Assert.Contains("scopeOpen 정규식 오류", report.Runs[1].Note);
        Assert.Contains("모르는 종류", report.Runs[2].Note);
        var text = Checks.ToText(g.Graph, report, "t");
        Assert.Contains("| 꺼짐 |", text);
        Assert.Contains("증명하지 않는 것", text);
    }

    [Fact]
    public void 기본_규칙은_락_I_O만_켜져_있다()
    {
        var defaults = CheckRule.Defaults();
        Assert.Equal([Checks.ForbidInScope], defaults.Where(r => r.IsEnabled).Select(r => r.Kind));
        Assert.Equal(4, defaults.Select(r => r.Kind).Distinct().Count());
    }

    [Fact]
    public void 점검_규칙만_바꾸면_설정_지문은_그대로다()
    {
        var config = new TargetConfig { Name = "t", Root = "C:/x" };
        var before = config.ContentHash();
        config.Checks[0].IsEnabled = false;
        config.Checks.Add(new CheckRule { Name = "새 규칙" });
        Assert.Equal(before, config.ContentHash());
        config.MaxDepth++;
        Assert.NotEqual(before, config.ContentHash());
    }

    [Fact]
    public void 주석과_문자열_안은_비우고_위치는_그대로다()
    {
        var cleanLines =
            CodeText.Clean(["a(\"lock()\"); // b.lock()", "/* x.lock() */ c.lock(); '}'", "/* a", "b */ d"]);
        Assert.Equal(["a(\"      \");" + new string(' ', 12), new string(' ', 14) + " c.lock(); ' '", "    ", "     d"],
                     cleanLines);
    }

    [Fact]
    public void 같은_줄에서_잠그기_전과_푼_뒤의_호출은_범위_밖이다()
    {
        const string line = "    Send(a); { std::lock_guard l(m); Send(b); } Send(c);";
        var g = new G()
            .Node("F", "Net::Hub::Once", "Core/Hub.cpp", 1, "void Once()\n{\n" + line + "\n}")
            .Node("S", "Net::Session::Send", "Core/Session.cpp", 40, "void Send() {}")
            .Sites("F", "S", (3, line.IndexOf("Send(a)", StringComparison.Ordinal)),
                   (3, line.IndexOf("Send(b)", StringComparison.Ordinal)),
                   (3, line.IndexOf("Send(c)", StringComparison.Ordinal)));

        var f = Assert.Single(g.Run(Rule(Checks.ForbidInScope)).Findings);

        Assert.Equal([line.IndexOf("Send(b)", StringComparison.Ordinal)], f.EvidenceItems.Select(e => e.Site.Column));
    }

    [Fact]
    public void 같은_함수를_두_번_불러도_두_번째_호출이_순서에_남는다()
    {
        var g = new G()
            .Node("A", "Shop::OnBuy", "S/Shop.cpp", 1,
                  "void OnBuy()\n{\n    Grant();\n    Wallet::Spend();\n    Grant();\n}")
            .Node("S", "Wallet::Spend", "S/Wallet.cpp", 30, "void Spend() {}")
            .Node("G2", "Shop::Grant", "S/Shop.cpp", 50, "void Grant() {}")
            .Sites("A", "G2", (3, 4), (5, 4)).Call("A", "S", 4)
            .Entry("A", "C2SBuy");

        var f = Assert.Single(g.Run(Rule(Checks.Order)).Findings);

        Assert.Equal([4, 5], f.EvidenceItems.Select(e => e.Site.Line));
        Assert.Equal(["A"], f.Entries);
    }

    [Fact]
    public void 블록_주석_안의_include_는_의존이_아니다()
    {
        var g = new G().Node("A", "Common::Do", "Server/Common/A.cpp", 1, "void Do() {}");
        g.Graph.Inputs =
            [new InputFile { File = "Server/Common/A.cpp" }, new InputFile { File = "Server/Content/Quest.h" }];
        string[]? Read(string file) => file == "Server/Common/A.cpp"
            ? ["/*", "#include \"../Content/Quest.h\"", "*/", "#include \"../Content/Quest.h\""]
            : null;

        var f = Assert.Single(g.Run(Rule(Checks.Dependency), Read).Findings);

        Assert.Equal([4], f.EvidenceItems.Select(e => e.Site.Line));
    }

    [Fact]
    public void 여러_진입점이_지나는_함수의_지적은_진입점을_모두_가진다()
    {
        var g = new G()
            .Node("E1", "H::OnA", "a.cpp", 1, "void OnA()\n{\n    Hub::Flush();\n}")
            .Node("E2", "H::OnB", "a.cpp", 10, "void OnB()\n{\n    Mid();\n}")
            .Node("M", "H::Mid", "a.cpp", 20, "void Mid()\n{\n    Hub::Flush();\n}")
            .Node("F", "Hub::Flush", "hub.cpp", 1,
                  "void Flush()\n{\n    std::lock_guard l(m);\n    Session::Send();\n}")
            .Node("S", "Session::Send", "s.cpp", 1, "void Send() {}")
            .Call("E1", "F", 3).Call("E2", "M", 12).Call("M", "F", 22).Call("F", "S", 4)
            .Entry("E1", "C2SA").Entry("E2", "C2SB");

        var report = g.Run(Rule(Checks.ForbidInScope));

        var f = Assert.Single(report.Findings);
        Assert.Equal(["E1", "E2"], f.Entries.Order());
        // 대표 경로는 가까운 진입점
        Assert.Equal(["E1", "F", "S"], f.PathIds);
        Assert.Equal(["E2", "M", "F"], Checks.PathFrom(g.Graph, new TraceIndex(g.Graph), "E2", "F"));
    }

    [Theory]
    // C# lock 문: 뒤따르는 블록 또는 문장 하나만
    [InlineData("    lock (gate_)\n    {\n        Send();\n    }\n    Send();", new[] { 5 })]
    [InlineData("    lock (gate_) Send();\n    Send();", new[] { 3 })]
    // C++: RAII 는 둘러싼 블록 끝까지, m.lock(); 은 unlock 까지(다음 줄의 if 블록에 속지 않는다)
    [InlineData("    std::scoped_lock l{m};\n    Send();\n    if (x) { Send(); }", new[] { 4, 5 })]
    [InlineData("    m.lock();\n    if (x) { Send(); }\n    Send();\n    m.unlock();\n    Send();", new[] { 4, 5 })]
    public void 잠금_범위는_모양에_따라_다르다(string body, Int32[] insideLines)
    {
        var code = "void F()\n{\n" + body + "\n}";
        var g = new G()
            .Node("F", "Net::Hub::F", "Core/Hub.cpp", 1, code)
            .Node("S", "Net::Session::Send", "Core/Session.cpp", 40, "void Send() {}");
        var lines = code.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            for (var at = lines[i].IndexOf("Send(", StringComparison.Ordinal); at >= 0;
                 at = lines[i].IndexOf("Send(", at + 1, StringComparison.Ordinal))
            {
                g.Sites("F", "S", (i + 1, at));
            }
        }

        var f = Assert.Single(g.Run(Rule(Checks.ForbidInScope)).Findings);

        Assert.Equal(insideLines, f.EvidenceItems.Select(e => e.Site.Line).Order());
    }
}
