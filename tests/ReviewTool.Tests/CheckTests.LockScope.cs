using ReviewTool.Core;

namespace ReviewTool.Tests;

// 4단계: 락 안 I/O 규칙(forbidInScope) — 잠금 범위의 모양과 범위 밖 호출.
public partial class CheckTests
{
    // 주석 속 잠금, 블록 안 잠금, 블록이 닫힌 뒤 호출이 섞인 함수(10줄부터)
    private const string BroadcastCode = """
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
        """;

    [Fact]
    public void 락_범위_안의_직접_호출은_높음_블록이_닫힌_뒤와_주석은_뺀다()
    {
        var g = new G()
            .Node("F", "Net::Hub::Broadcast", "Core/Hub.cpp", 10, BroadcastCode)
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
