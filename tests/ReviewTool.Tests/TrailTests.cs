using ReviewTool.Core;
using ReviewTool.Cpp;

namespace ReviewTool.Tests;

// 트레일(8-A) 트리 규칙·저장·지금 코드에서 다시 찾기. 언어 서버 없이 돈다(범위 찾기는 C++ 의 소스 텍스트 규칙).
public class TrailTests
{
    private static DefinitionTarget Target(string name, string file = "Src/A.cpp", Int32 line = 1, string sig = "") =>
        new()
        {
            Name = name,
            Kind = DefinitionKind.Function,
            File = file,
            StartLine = line,
            EndLine = line + 2,
            NameLine = line,
            HasBody = true,
            Signature = sig.Length > 0 ? sig : $"void {name}()",
            BodyHash = "h-" + name,
        };

    private static TrailSite Site(Int32 offset, Int32 column, string text) =>
        new() { Offset = offset, Line = 10 + offset, Column = column, Text = text };

    [Fact]
    public void 같은_노드에서_누르면_형제_자식_안에서_누르면_손자()
    {
        var trail = Trail.Start(Target("Zone::Handle"));
        // 기본 이름 = 시작 함수
        Assert.Equal("Zone::Handle", trail.Name);

        var a = trail.Attach(trail.Root.Id, Site(2, 4, "Move"), Target("World::Move")).Node;
        var b = trail.Attach(trail.Root.Id, Site(3, 4, "Send"), Target("Net::Send")).Node;
        var c = trail.Attach(a.Id, Site(1, 8, "Broadcast"), Target("World::Broadcast")).Node;

        Assert.Equal([a.Id, b.Id], trail.ChildrenOf(trail.Root.Id).Select(n => n.Id));
        Assert.Equal(a.Id, c.ParentId);
        Assert.Equal(1, trail.NumberOf(a));
        Assert.Equal(2, trail.NumberOf(b));
        Assert.Equal(1, trail.NumberOf(c));
        Assert.Equal([trail.Root.Id, a.Id, c.Id], trail.PathTo(c.Id).Select(n => n.Id));
    }

    [Fact]
    public void 같은_자리를_다시_누르면_새로_만들지_않는다()
    {
        var trail = Trail.Start(Target("Zone::Handle"));
        var (first, isCreated1) = trail.Attach(trail.Root.Id, Site(2, 4, "Move"), Target("World::Move"));
        var (again, isCreated2) = trail.Attach(trail.Root.Id, Site(2, 4, "Move"), Target("World::Move"));
        Assert.True(isCreated1);
        Assert.False(isCreated2);
        Assert.Same(first, again);
        Assert.Same(first, trail.ChildAt(trail.Root.Id, Site(2, 4, "Move")));
        Assert.Null(trail.ChildAt(trail.Root.Id, Site(2, 5, "Move")));

        // 같은 자리에서 다른 후보(구현)를 고르면 형제로 붙는다
        var (other, isCreated3) = trail.Attach(trail.Root.Id, Site(2, 4, "Move"), Target("Mage::Move"));
        Assert.True(isCreated3);
        Assert.NotEqual(first.Id, other.Id);
        Assert.Equal(2, trail.ChildrenOf(trail.Root.Id).Count);
    }

    [Fact]
    public void 노드를_지우면_아래도_지워지고_뿌리는_지우지_않는다()
    {
        var trail = Trail.Start(Target("Root"));
        var a = trail.Attach(trail.Root.Id, Site(1, 0, "A"), Target("A")).Node;
        var b = trail.Attach(a.Id, Site(1, 0, "B"), Target("B")).Node;
        trail.Attach(b.Id, Site(1, 0, "C"), Target("C"));
        var d = trail.Attach(trail.Root.Id, Site(2, 0, "D"), Target("D")).Node;

        Assert.False(trail.Remove(trail.Root.Id));
        Assert.True(trail.Remove(a.Id));
        Assert.Equal(["Root", "D"], trail.Nodes.Select(n => n.Name));
        // 번호가 다시 매겨진다
        Assert.Equal(1, trail.NumberOf(d));
    }

    [Fact]
    public void 형제_순서는_누른_순서이고_옮길_수_있다()
    {
        var trail = Trail.Start(Target("Root"));
        var a = trail.Attach(trail.Root.Id, Site(5, 0, "A"), Target("A")).Node;
        // 본문 위쪽이어도 누른 순서가 뒤
        var b = trail.Attach(trail.Root.Id, Site(1, 0, "B"), Target("B")).Node;
        Assert.Equal(["A", "B"], trail.ChildrenOf(trail.Root.Id).Select(n => n.Name));
        Assert.True(trail.Move(b.Id, -1));
        Assert.Equal(["B", "A"], trail.ChildrenOf(trail.Root.Id).Select(n => n.Name));
        // 맨 앞
        Assert.False(trail.Move(b.Id, -1));
        Assert.Equal(2, trail.NumberOf(a));
    }

    [Fact]
    public void 저장하고_다시_읽고_이름을_바꾸고_지운다()
    {
        var data = Directory.CreateTempSubdirectory("rt-trail").FullName;
        try
        {
            var paths = new WorkPaths(data, "t");
            var trail =
                Trail.FromPath(
                    [(Target("Root"), null), (Target("A"), Site(2, 4, "A")), (Target("B"), Site(1, 0, "B"))]);
            trail.Rename("  로그인 흐름 ");
            TrailStore.Save(paths, trail);
            Assert.True(File.Exists(Path.Combine(data, "t", "trails", trail.Id + ".json")));

            var loaded = TrailStore.Load(paths, trail.Id)!;
            Assert.Equal("로그인 흐름", loaded.Name);
            Assert.Equal(["Root", "A", "B"], loaded.Nodes.Select(n => n.Name));
            Assert.Equal(loaded.Nodes[0].Id, loaded.Nodes[1].ParentId);
            Assert.Equal(loaded.Nodes[1].Id, loaded.Nodes[2].ParentId);
            Assert.Equal(4, loaded.Nodes[1].Site!.Column);
            Assert.Equal("A", loaded.Nodes[1].Site!.Text);
            Assert.Equal(trail.Nodes[2].Key, loaded.Nodes[2].Key);
            Assert.Single(TrailStore.List(paths));

            Assert.Throws<ArgumentException>(() => TrailStore.PathOf(paths, "../x"));
            Assert.Null(TrailStore.Load(paths, "..\\x"));
            Assert.True(TrailStore.Delete(paths, trail.Id));
            Assert.Empty(TrailStore.List(paths));
        }
        finally
        {
            Directory.Delete(data, recursive: true);
        }
    }

    // 다시 분석하거나 코드를 고친 뒤: 옮겨지면 Moved, 본문이 바뀌면 Changed("바뀜"), 없어지면 Missing. 노드는 지우지 않는다.
    [Fact]
    public void 코드가_바뀐_뒤_노드를_지금_코드에서_다시_찾는다()
    {
        var root = Directory.CreateTempSubdirectory("rt-trail-src").FullName;
        try
        {
            var file = Path.Combine(root, "A.cpp");
            File.WriteAllText(file, "void Move(int x)\n{\n    Step(x);\n}\n");
            var finder =
                new ClangdDefinitionResolver(new TargetConfig { Root = root },
                                             new WorkPaths(root, "w", shouldCreate: false));
            string[] Read(string p) => File.Exists(p) ? File.ReadAllLines(p) : [];

            var target = new DefinitionTarget
            {
                Name = "Move",
                File = "A.cpp",
                NameLine = 1,
                NameColumn = 5,
                Kind = DefinitionKind.Function
            };
            TrailSource.Fill(target, Read(file), finder);
            Assert.Equal((1, 4, true), (target.StartLine, target.EndLine, target.HasBody));
            var node = Trail.Start(target).Root;

            Assert.Equal(TrailState.Same, TrailLocator.Locate(node, root, finder, Read).State);

            // 위에 다른 함수가 생겨 아래로 옮겨짐(본문 같음)
            File.WriteAllText(file, "void Other()\n{\n}\n\nvoid Move(int x)\n{\n    Step(x);\n}\n");
            var moved = TrailLocator.Locate(node, root, finder, Read);
            Assert.Equal(TrailState.Moved, moved.State);
            Assert.Equal(5, moved.StartLine);

            // 주석만 바뀐 것은 바뀜이 아니다(지문은 공백·주석 무시)
            File.WriteAllText(file, "void Move(int x)\n{\n    Step(x); // 한 걸음\n}\n");
            Assert.Equal(TrailState.Same, TrailLocator.Locate(node, root, finder, Read).State);

            // 본문이 바뀜
            File.WriteAllText(file, "void Move(int x)\n{\n    Step(x + 1);\n}\n");
            var changed = TrailLocator.Locate(node, root, finder, Read);
            Assert.Equal(TrailState.Changed, changed.State);
            Assert.Contains("x + 1", string.Join('\n', changed.Lines));
            node.Accept(changed);
            Assert.Equal(TrailState.Same, TrailLocator.Locate(node, root, finder, Read).State);

            // 시그니처가 바뀌면 찾지 못함(조용히 다른 함수에 붙지 않는다)
            File.WriteAllText(file, "void Move(int x, int y)\n{\n    Step(x);\n}\n");
            Assert.Equal(TrailState.Missing, TrailLocator.Locate(node, root, finder, Read).State);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void 분석_결과의_함수로_시작하고_이름은_분석_결과에_맞춘다()
    {
        var node = new TraceNode
        {
            Id = "n1",
            Name = "World::Move",
            Kind = NodeKind.Method,
            File = "Src/World.cpp",
            StartLine = 3,
            EndLine = 5,
            Code = "void World::Move(int x)\n{\n}",
            Signature = "void World::Move(int x)",
            BodyHash = "abc",
        };
        var t = TrailSource.FromNode(node);
        Assert.Equal((3, 12), (t.NameLine, t.NameColumn));
        Assert.Equal("World::Move|void World::Move(int x)", Trail.Start(t).Root.Key);
        // 검토 기록과 같은 열쇠
        Assert.Equal(ReviewLog.KeyOf(node), Trail.Start(t).Root.Key);

        // 정의 찾기가 짧은 이름만 준 경우: 같은 파일·같은 줄 노드의 한정 이름으로
        var graph = new TraceGraph { Nodes = { ["n1"] = node } };
        var resolved =
            new DefinitionTarget { Name = "Move", File = "Src/World.cpp", StartLine = 3, Kind = DefinitionKind.Method };
        var mergedTargets =
            TrailLinks.Merge(DefinitionResult.Found([resolved]), graph, Trail.Start(t).Root, 1, "", new NoSpan(),
                             _ => []);
        Assert.Equal("World::Move", Assert.Single(mergedTargets).Name);
    }

    [Fact]
    public void 분석_결과의_추정_연결을_후보로_더한다()
    {
        var caller = new TraceNode
        {
            Id = "c",
            Name = "Zone::OnPacket",
            File = "Z.cpp",
            StartLine = 1,
            EndLine = 9,
            Signature = "void Zone::OnPacket()",
            Code = "void Zone::OnPacket()\n{\n}"
        };
        var dispatch = new TraceNode
        {
            Id = "d",
            Name = "Dispatcher::Dispatch",
            File = "D.cpp",
            StartLine = 1,
            EndLine = 3,
            Signature = "void Dispatcher::Dispatch()",
            Code = "x"
        };
        var handler = new TraceNode
        {
            Id = "h",
            Name = "Zone::HandleMove",
            File = "Z.cpp",
            StartLine = 20,
            EndLine = 25,
            Signature = "void Zone::HandleMove()",
            Code = "void Zone::HandleMove()\n{\n}"
        };
        var graph = new TraceGraph
        {
            Nodes = { ["c"] = caller, ["d"] = dispatch, ["h"] = handler },
            Edges =
            {
                new TraceEdge { From = "c", To = "d", CallSites = [new SourceRef { File = "Z.cpp", Line = 5 }] },
                new TraceEdge
                {
                    From = "c",
                    To = "h",
                    Resolution = "Registration",
                    CallSites = [new SourceRef { File = "Z.cpp", Line = 5 }]
                },
            },
        };
        var parent = Trail.Start(TrailSource.FromNode(caller)).Root;
        var resolved = new DefinitionTarget
        {
            Name = "Dispatcher::Dispatch",
            File = "D.cpp",
            StartLine = 1,
            Kind = DefinitionKind.Method,
            Via = "정의"
        };

        var lineTargets =
            TrailLinks.Merge(DefinitionResult.Found([resolved]), graph, parent, 5, "", new NoSpan(), _ => []);
        Assert.Equal(["Dispatcher::Dispatch", "Zone::HandleMove"], lineTargets.Select(t => t.Name));
        Assert.True(lineTargets[1].IsGuess);
        Assert.Contains("추정", lineTargets[1].Via);

        // 다른 줄에서 누르면 더하지 않는다
        Assert.Single(
            TrailLinks.Merge(DefinitionResult.Found([resolved]), graph, parent, 6, "", new NoSpan(), _ => []));
    }

    private sealed class NoSpan : ISourceSpanFinder
    {
        public SourceSpan? SpanAt(IReadOnlyList<string> lines, Int32 nameLine, Int32 nameColumn) => null;
    }

    [Fact]
    public void 줄의_이름_조각과_번호_표시()
    {
        Assert.Equal([(4, "unit"), (9, "Act"), (13, "tick")], TrailText.Identifiers("    unit.Act(tick);").ToList());
        Assert.Equal("①", TrailText.Circled(1));
        Assert.Equal("⑳", TrailText.Circled(20));
        Assert.Equal("(21)", TrailText.Circled(21));
        Assert.Equal("Move", TrailText.LastSegment("Game::World::Move"));
    }
}
