using ReviewTool.Core;
using ReviewTool.Cpp;
using ReviewTool.CSharp;

namespace ReviewTool.Tests;

// 트레일 정의 찾기(8-A): 실제 clangd(C++)·Roslyn(C#)으로 호출·형식·필드·가상 함수 구현 후보·범위 밖 정의.
// clangd 가 없는 PC 에서 C++ 쪽은 아무것도 하지 않고 통과한다.
public class TrailResolverTests
{
    private static (Int32 Line, Int32 Col) Find(string file, string lineText, string token)
    {
        var lines = File.ReadAllLines(file);
        var i = Array.FindIndex(lines, l => l.Contains(lineText, StringComparison.Ordinal));
        Assert.True(i >= 0, $"줄을 못 찾음: {lineText}");
        return (i + 1, lines[i].IndexOf(token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task CPP_호출_형식_필드_가상_함수_외부_정의를_찾는다Async()
    {
        string clangd;
        try
        {
            clangd = ClangdSession.FindClangd("");
        }
        catch (FileNotFoundException)
        {
            return;
        }
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "trail");
        var data = Directory.CreateTempSubdirectory("rt-trail-cpp").FullName;
        var config = new TargetConfig
        {
            Name = "trail",
            Root = fixture,
            IncludePatterns = ["Src/**"],
            Cpp = new CppOptions
            {
                Clangd = clangd,
                CompileFrom = "flags",
                Standard = "c++20",
                ShouldDetectMsvc = false,
                IndexTimeoutSeconds = 120
            },
        };
        var resolver = new ClangdDefinitionResolver(config, new WorkPaths(data, "trail"));
        try
        {
            Assert.False(resolver.IsReady);
            var game = Path.Combine(fixture, "Src", "Game.cpp");

            // 호출: 헤더 선언이 아니라 .cpp 정의(본문 포함)
            var (l, c) = Find(game, "unit.Heal", "Heal");
            var heal = await resolver.ResolveAsync("Src/Game.cpp", l, c, CancellationToken.None);
            Assert.True(resolver.IsReady);
            Assert.Equal(DefinitionStatus.Found, heal.Status);
            var h = Assert.Single(heal.Targets);
            Assert.Equal("Unit::Heal", h.Name);
            Assert.Equal("Src/Unit.cpp", h.File);
            Assert.True(h.HasBody);
            Assert.Equal(DefinitionKind.Method, h.Kind);
            Assert.Equal(3, h.StartLine);
            Assert.Equal(7, h.EndLine);

            // 형식
            (l, c) = Find(game, "Stats before", "Stats");
            var stats =
                Assert.Single((await resolver.ResolveAsync("Src/Game.cpp", l, c, CancellationToken.None)).Targets);
            Assert.Equal(DefinitionKind.Type, stats.Kind);
            Assert.Equal("Src/Unit.h", stats.File);
            Assert.True(stats.HasBody);

            // 필드
            (l, c) = Find(game, "unit.stats_", "stats_");
            var field =
                Assert.Single((await resolver.ResolveAsync("Src/Game.cpp", l, c, CancellationToken.None)).Targets);
            Assert.Equal(DefinitionKind.Field, field.Kind);
            Assert.Equal("Unit::stats_", field.Name);
            Assert.False(field.HasBody);

            // 가상 함수: 구현이 둘 → 후보 여럿(화면이 고르게 한다)
            (l, c) = Find(game, "unit.Act", "Act");
            var act = await resolver.ResolveAsync("Src/Game.cpp", l, c, CancellationToken.None);
            Assert.Equal(DefinitionStatus.Found, act.Status);
            Assert.True(act.Targets.Count >= 2, string.Join(", ", act.Targets.Select(t => t.Name)));
            Assert.Contains(act.Targets, t => t.Name == "Warrior::Act" && t.HasBody && t.Via == "구현");
            Assert.Contains(act.Targets, t => t.Name == "Mage::Act" && t.HasBody && t.Via == "구현");

            // 범위 밖 헤더(include: Src/**) → 외부 정의(절대 경로)
            var unit = Path.Combine(fixture, "Src", "Unit.cpp");
            (l, c) = Find(unit, "ext::Clamp", "Clamp");
            var ext =
                Assert.Single((await resolver.ResolveAsync("Src/Unit.cpp", l, c, CancellationToken.None)).Targets);
            Assert.True(ext.IsExternal);
            Assert.EndsWith(Path.Combine("Lib", "Ext.h"), ext.File);

            // 키워드는 정의가 없다
            (l, c) = Find(game, "void Update", "void");
            Assert.Equal(DefinitionStatus.NotFound,
                         (await resolver.ResolveAsync("Src/Game.cpp", l, c, CancellationToken.None)).Status);

            // 대상 저장소에는 아무것도 쓰지 않는다(컴파일 옵션·색인은 data 쪽)
            Assert.False(File.Exists(Path.Combine(fixture, "compile_commands.json")));
            Assert.False(Directory.Exists(Path.Combine(fixture, ".cache")));
            Assert.True(File.Exists(Path.Combine(data, "trail", "clangd", "compile_commands.json")));
        }
        finally
        {
            await resolver.DisposeAsync();
            Directory.Delete(data, recursive: true);
        }
    }

    [Fact]
    public async Task CSharp_호출_형식_필드_인터페이스_구현_외부_정의를_찾는다Async()
    {
        var root = Directory.CreateTempSubdirectory("rt-trail-cs").FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, "App.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType>" +
                "</PropertyGroup></Project>");
            File.WriteAllText(Path.Combine(root, "Game.cs"), """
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
                """);
            var config = new TargetConfig { Name = "cs", Root = root, Language = "csharp" };
            await using var resolver = new RoslynDefinitionResolver(config);
            var file = Path.Combine(root, "Game.cs");

            // 인터페이스 메서드: 선언 + 구현 둘 → 후보 여럿
            var (l, c) = Find(file, "unit.Act(1)", "Act");
            var act = await resolver.ResolveAsync("Game.cs", l, c, CancellationToken.None);
            Assert.Equal(DefinitionStatus.Found, act.Status);
            Assert.Contains(act.Targets, t => t.Name == "Demo::IUnit::Act" && !t.HasBody);
            Assert.Contains(act.Targets, t => t.Name == "Demo::Warrior::Act" && t.HasBody && t.Via == "구현");
            Assert.Contains(act.Targets, t => t.Name == "Demo::Mage::Act" && t.HasBody && t.Via == "구현");

            // 보통 메서드 호출 → 하나(분석기와 같은 열쇠 이름|시그니처)
            (l, c) = Find(file, "Heal(tick)", "Heal");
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

            // 범위 밖(런타임 어셈블리) → 외부 정의
            (l, c) = Find(file, "Console.WriteLine", "WriteLine");
            var ext = Assert.Single((await resolver.ResolveAsync("Game.cs", l, c, CancellationToken.None)).Targets);
            Assert.True(ext.IsExternal);
            Assert.Equal("System::Console::WriteLine", ext.Name);

            // 소스 텍스트만으로 범위 찾기(언어 서버 없이)
            var span = resolver.SpanAt(File.ReadAllLines(file), heal.NameLine, heal.NameColumn);
            Assert.Equal((heal.StartLine, heal.EndLine, true), (span!.StartLine, span.EndLine, span.HasBody));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
