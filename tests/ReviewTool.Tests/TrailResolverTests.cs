using ReviewTool.Core;
using ReviewTool.Cpp;

namespace ReviewTool.Tests;

// 트레일 정의 찾기(8-A): 실제 clangd(C++)·Roslyn(C#)으로 호출·형식·필드·가상 함수 구현 후보·범위 밖 정의.
// clangd 가 없는 PC 에서 C++ 쪽은 아무것도 하지 않고 통과한다.
public partial class TrailResolverTests
{
    private static (Int32 Line, Int32 Col) Find(string file, string lineText, string token)
    {
        var lines = File.ReadAllLines(file);
        var i = Array.FindIndex(lines, l => l.Contains(lineText, StringComparison.Ordinal));
        Assert.True(i >= 0, $"줄을 못 찾음: {lineText}");
        return (i + 1, lines[i].IndexOf(token, StringComparison.Ordinal));
    }

    // clangd 를 찾지 못하면 null(그 PC 에서는 테스트를 건너뛴다)
    private static string? FindClangdOrNull()
    {
        try
        {
            return ClangdSession.FindClangd("");
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private static TargetConfig TrailConfig(string clangd, string fixture) =>
        new()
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

    [Fact]
    public async Task CPP_호출_형식_필드_가상_함수_외부_정의를_찾는다Async()
    {
        if (FindClangdOrNull() is not { } clangd)
        {
            return;
        }
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "trail");
        var data = Directory.CreateTempSubdirectory("rt-trail-cpp").FullName;
        var config = TrailConfig(clangd, fixture);
        var resolver = new ClangdDefinitionResolver(config, new WorkPaths(data, "trail"));
        try
        {
            Assert.False(resolver.IsReady);
            var game = Path.Combine(fixture, "Src", "Game.cpp");

            await AssertCppCallAsync(resolver, game);
            await AssertCppTypeAndFieldAsync(resolver, game);
            await AssertCppVirtualAsync(resolver, game);
            await AssertCppExternalAndKeywordAsync(resolver, fixture, game);
            AssertNothingWrittenToTarget(fixture, data);
        }
        finally
        {
            await resolver.DisposeAsync();
            Directory.Delete(data, recursive: true);
        }
    }

    // 대상 저장소에는 아무것도 쓰지 않는다(컴파일 옵션·색인은 data 쪽)
    private static void AssertNothingWrittenToTarget(string fixture, string data)
    {
        Assert.False(File.Exists(Path.Combine(fixture, "compile_commands.json")));
        Assert.False(Directory.Exists(Path.Combine(fixture, ".cache")));
        Assert.True(File.Exists(Path.Combine(data, "trail", "clangd", "compile_commands.json")));
    }

    // 호출: 헤더 선언이 아니라 .cpp 정의(본문 포함)
    private static async Task AssertCppCallAsync(ClangdDefinitionResolver resolver, string game)
    {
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
    }

    private static async Task AssertCppTypeAndFieldAsync(ClangdDefinitionResolver resolver, string game)
    {
        // 형식
        var (l, c) = Find(game, "Stats before", "Stats");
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
    }

    // 가상 함수: 구현이 둘 → 후보 여럿(화면이 고르게 한다)
    private static async Task AssertCppVirtualAsync(ClangdDefinitionResolver resolver, string game)
    {
        var (l, c) = Find(game, "unit.Act", "Act");
        var act = await resolver.ResolveAsync("Src/Game.cpp", l, c, CancellationToken.None);
        Assert.Equal(DefinitionStatus.Found, act.Status);
        Assert.True(act.Targets.Count >= 2, string.Join(", ", act.Targets.Select(t => t.Name)));
        Assert.Contains(act.Targets, t => t.Name == "Warrior::Act" && t.HasBody && t.Via == "구현");
        Assert.Contains(act.Targets, t => t.Name == "Mage::Act" && t.HasBody && t.Via == "구현");
    }

    private static async Task AssertCppExternalAndKeywordAsync(ClangdDefinitionResolver resolver, string fixture,
                                                               string game)
    {
        // 범위 밖 헤더(include: Src/**) → 외부 정의(절대 경로)
        var unit = Path.Combine(fixture, "Src", "Unit.cpp");
        var (l, c) = Find(unit, "ext::Clamp", "Clamp");
        var ext =
            Assert.Single((await resolver.ResolveAsync("Src/Unit.cpp", l, c, CancellationToken.None)).Targets);
        Assert.True(ext.IsExternal);
        Assert.EndsWith(Path.Combine("Lib", "Ext.h"), ext.File);

        // 키워드는 정의가 없다
        (l, c) = Find(game, "void Update", "void");
        Assert.Equal(DefinitionStatus.NotFound,
                     (await resolver.ResolveAsync("Src/Game.cpp", l, c, CancellationToken.None)).Status);
    }
}
