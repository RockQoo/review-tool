using ReviewTool.Core;

namespace ReviewTool.Tests;

// 4단계: 안에서만(requireWithin)·순서(order)·의존 금지(dependency) 규칙.
public partial class CheckTests
{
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
        g.Graph.Inputs = DependencyInputs();

        var report = g.Run(Rule(Checks.Dependency), ReadDependencySource);

        var call = Assert.Single(report.Findings, f => f.NodeId == "A");
        Assert.Equal(Certainty.High, call.Certainty);
        Assert.Equal([3], call.EvidenceItems.Select(e => e.Site.Line));
        var includes = report.Findings.Where(f => f.NodeId == "").Select(f => (f.Site.File, f.Site.Line)).ToList();
        // pch.h 는 가까운 Common 쪽
        Assert.Equal([("Server/Common/Log.cpp", 1), ("Server/Common/Util.cpp", 2)], includes);
    }

    // Common 과 Content 두 영역의 입력 파일(각자 pch.h 가 있다)
    private static List<InputFile> DependencyInputs() =>
    [
        new InputFile { File = "Server/Common/Util.cpp" }, new InputFile { File = "Server/Common/Log.cpp" },
        new InputFile { File = "Server/Content/Quest.h" }, new InputFile { File = "Server/Content/Quest.cpp" },
        new InputFile { File = "Server/Common/pch.h" }, new InputFile { File = "Server/Content/pch.h" },
    ];

    private static string[]? ReadDependencySource(string file) => file switch
    {
        "Server/Common/Util.cpp" =>
            ["#include \"pch.h\"", "#include \"../Content/Quest.h\"", "#include \"Log.h\"", "#include <vector>"],
        "Server/Common/Log.cpp" => ["#include \"Content/Quest.h\""],
        _ => null,
    };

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
}
