using ReviewTool.Core;
using ReviewTool.CSharp;

namespace ReviewTool.Tests;

// 트레일 정의 찾기(8-A) C# 쪽: Roslyn 으로 호출·형식·필드·인터페이스 구현 후보·범위 밖 정의.
public partial class TrailResolverTests
{
    // 인터페이스 IUnit 과 구현 둘(Warrior, Mage), 그것을 부르는 Loop.Update
    private const string GameCs = """
        namespace Demo;

        public interface IUnit
        {
            void Act(int tick);
        }

        public sealed class Warrior : IUnit
        {
            public int Hp;
            public void Act(int tick) { Heal(tick); }
            private void Heal(int amount) { Hp += amount; }
        }

        public sealed class Mage : IUnit
        {
            public void Act(int tick) { System.Console.WriteLine(tick); }
        }

        public static class Loop
        {
            public static void Update(IUnit unit, Warrior w)
            {
                unit.Act(1);
                w.Act(w.Hp);
            }
        }
        """;

    [Fact]
    public async Task CSharp_호출_형식_필드_인터페이스_구현_외부_정의를_찾는다Async()
    {
        var root = Directory.CreateTempSubdirectory("rt-trail-cs").FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, "App.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType>" +
                "</PropertyGroup></Project>");
            File.WriteAllText(Path.Combine(root, "Game.cs"), GameCs);
            var config = new TargetConfig { Name = "cs", Root = root, Language = "csharp" };
            await using var resolver = new RoslynDefinitionResolver(config);
            var file = Path.Combine(root, "Game.cs");

            await AssertCSharpInterfaceAsync(resolver, file);
            var heal = await AssertCSharpMethodFieldTypeAsync(resolver, file);

            await AssertCSharpExternalAsync(resolver, file);

            // 소스 텍스트만으로 범위 찾기(언어 서버 없이)
            var span = resolver.SpanAt(File.ReadAllLines(file), heal.NameLine, heal.NameColumn);
            Assert.Equal((heal.StartLine, heal.EndLine, true), (span!.StartLine, span.EndLine, span.HasBody));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // 구문 트리 캐시: 같은 내용은 다시 쓰고, 내용이 바뀌면(위에 줄이 생김) 새로 파싱해 바뀐 범위를 준다.
    // 캐시 크기보다 많은 파일을 거친 뒤에도 결과가 같다.
    [Fact]
    public async Task CSharp_범위_찾기는_내용이_바뀌면_새로_파싱한다Async()
    {
        await using var resolver = new RoslynDefinitionResolver(new TargetConfig { Root = "." });
        string[] beforeLines = ["class A", "{", "    void Run()", "    {", "    }", "}"];
        Assert.Equal((3, 5, true), Span(resolver.SpanAt(beforeLines, 3, 9)));
        Assert.Equal((3, 5, true), Span(resolver.SpanAt(beforeLines, 3, 9)));

        string[] afterLines =
            ["class A", "{", "    int X;", "", "    void Run()", "    {", "        X++;", "    }", "}"];
        Assert.Equal((5, 8, true), Span(resolver.SpanAt(afterLines, 5, 9)));
        Assert.Null(resolver.SpanAt(afterLines, 3, 9));

        for (var i = 0; i < 20; i++)
        {
            resolver.SpanAt([$"class B{i}", "{", "}"], 1, 6);
        }
        Assert.Equal((3, 5, true), Span(resolver.SpanAt(beforeLines, 3, 9)));
        Assert.Equal((5, 8, true), Span(resolver.SpanAt(afterLines, 5, 9)));
    }

    private static (Int32, Int32, bool) Span(SourceSpan? span) => (span!.StartLine, span.EndLine, span.HasBody);

    // 범위 밖(런타임 어셈블리) → 외부 정의
    private static async Task AssertCSharpExternalAsync(RoslynDefinitionResolver resolver, string file)
    {
        var (l, c) = Find(file, "Console.WriteLine", "WriteLine");
        var ext = Assert.Single((await resolver.ResolveAsync("Game.cs", l, c, CancellationToken.None)).Targets);
        Assert.True(ext.IsExternal);
        Assert.Equal("System::Console::WriteLine", ext.Name);
    }

    // 인터페이스 메서드: 선언 + 구현 둘 → 후보 여럿
    private static async Task AssertCSharpInterfaceAsync(RoslynDefinitionResolver resolver, string file)
    {
        var (l, c) = Find(file, "unit.Act(1)", "Act");
        var act = await resolver.ResolveAsync("Game.cs", l, c, CancellationToken.None);
        Assert.Equal(DefinitionStatus.Found, act.Status);
        Assert.Contains(act.Targets, t => t.Name == "Demo::IUnit::Act" && !t.HasBody);
        Assert.Contains(act.Targets, t => t.Name == "Demo::Warrior::Act" && t.HasBody && t.Via == "구현");
        Assert.Contains(act.Targets, t => t.Name == "Demo::Mage::Act" && t.HasBody && t.Via == "구현");
    }

    // 보통 메서드·필드·형식. 메서드(Heal) 정의를 돌려준다.
    private static async Task<DefinitionTarget> AssertCSharpMethodFieldTypeAsync(RoslynDefinitionResolver resolver,
                                                                                 string file)
    {
        // 보통 메서드 호출 → 하나(분석기와 같은 열쇠 이름|시그니처)
        var (l, c) = Find(file, "Heal(tick)", "Heal");
        var heal = Assert.Single((await resolver.ResolveAsync("Game.cs", l, c, CancellationToken.None)).Targets);
        Assert.Equal("Demo::Warrior::Heal", heal.Name);
        Assert.Equal(DefinitionKind.Method, heal.Kind);
        Assert.Equal("private void Heal(int amount)", heal.Signature);

        // 필드
        (l, c) = Find(file, "w.Act(w.Hp)", "Hp");
        var hp = Assert.Single((await resolver.ResolveAsync("Game.cs", l, c, CancellationToken.None)).Targets);
        Assert.Equal(DefinitionKind.Field, hp.Kind);
        Assert.Equal("Demo::Warrior::Hp", hp.Name);

        // 형식
        (l, c) = Find(file, "Update(IUnit unit", "Warrior");
        var type = Assert.Single((await resolver.ResolveAsync("Game.cs", l, c, CancellationToken.None)).Targets);
        Assert.Equal(DefinitionKind.Type, type.Kind);
        Assert.True(type.HasBody);
        return heal;
    }
}
