using ReviewTool.Core;
using ReviewTool.Cpp;

namespace ReviewTool.Tests;

// 8단계 트레일: 코드가 바뀐 뒤 노드를 지금 코드에서 다시 찾기(TrailLocator).
public partial class TrailTests
{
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
            var target = MoveTarget();
            TrailSource.Fill(target, ReadOrEmpty(file), finder);
            Assert.Equal((1, 4, true), (target.StartLine, target.EndLine, target.HasBody));
            var node = Trail.Start(target).Root;

            Assert.Equal(TrailState.Same, TrailLocator.Locate(node, root, finder, ReadOrEmpty).State);

            AssertMovedAndCommentOnly(node, root, finder, file);
            AssertChangedThenMissing(node, root, finder, file);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string[] ReadOrEmpty(string p) => File.Exists(p) ? File.ReadAllLines(p) : [];

    // A.cpp 1줄 5열의 Move
    private static DefinitionTarget MoveTarget() =>
        new()
        {
            Name = "Move",
            File = "A.cpp",
            NameLine = 1,
            NameColumn = 5,
            Kind = DefinitionKind.Function
        };

    private static void AssertMovedAndCommentOnly(TrailNode node, string root, ISourceSpanFinder finder, string file)
    {
        // 위에 다른 함수가 생겨 아래로 옮겨짐(본문 같음)
        File.WriteAllText(file, "void Other()\n{\n}\n\nvoid Move(int x)\n{\n    Step(x);\n}\n");
        var moved = TrailLocator.Locate(node, root, finder, ReadOrEmpty);
        Assert.Equal(TrailState.Moved, moved.State);
        Assert.Equal(5, moved.StartLine);

        // 주석만 바뀐 것은 바뀜이 아니다(지문은 공백·주석 무시)
        File.WriteAllText(file, "void Move(int x)\n{\n    Step(x); // 한 걸음\n}\n");
        Assert.Equal(TrailState.Same, TrailLocator.Locate(node, root, finder, ReadOrEmpty).State);
    }

    private static void AssertChangedThenMissing(TrailNode node, string root, ISourceSpanFinder finder, string file)
    {
        // 본문이 바뀜
        File.WriteAllText(file, "void Move(int x)\n{\n    Step(x + 1);\n}\n");
        var changed = TrailLocator.Locate(node, root, finder, ReadOrEmpty);
        Assert.Equal(TrailState.Changed, changed.State);
        Assert.Contains("x + 1", string.Join('\n', changed.Lines));
        node.Accept(changed);
        Assert.Equal(TrailState.Same, TrailLocator.Locate(node, root, finder, ReadOrEmpty).State);

        // 시그니처가 바뀌면 찾지 못함(조용히 다른 함수에 붙지 않는다)
        File.WriteAllText(file, "void Move(int x, int y)\n{\n    Step(x);\n}\n");
        Assert.Equal(TrailState.Missing, TrailLocator.Locate(node, root, finder, ReadOrEmpty).State);
    }
}
