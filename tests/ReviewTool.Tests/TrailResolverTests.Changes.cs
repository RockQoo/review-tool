using ReviewTool.Core;
using ReviewTool.Cpp;
using ReviewTool.CSharp;

namespace ReviewTool.Tests;

// 트레일 정의 찾기: 파일·설정이 바뀐 뒤, 줄 밖 위치, C# 최상위 문(이름 없는 본문).
public partial class TrailResolverTests
{
    // 예제를 임시 폴더에 복사(파일을 고치는 테스트용)
    private static string CopyTrailFixture()
    {
        var src = Path.Combine(AppContext.BaseDirectory, "Fixtures", "trail");
        var dst = Directory.CreateTempSubdirectory("rt-trail-copy").FullName;
        foreach (var f in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
        {
            var to = Path.Combine(dst, Path.GetRelativePath(src, f));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(f, to);
        }
        return dst;
    }

    // 열어 둔 파일을 고친 뒤 누르면 지금 내용으로 묻는다(옛 내용의 같은 줄·열은 unit.Act 였다)
    [Fact]
    public async Task CPP_열어_둔_파일이_바뀌면_지금_내용으로_묻는다Async()
    {
        if (FindClangdOrNull() is not { } clangd)
        {
            return;
        }
        var root = CopyTrailFixture();
        var data = Directory.CreateTempSubdirectory("rt-trail-change").FullName;
        try
        {
            var game = Path.Combine(root, "Src", "Game.cpp");
            await using var resolver =
                new ClangdDefinitionResolver(TrailConfig(clangd, root), new WorkPaths(data, "trail"));
            var (l, c) = Find(game, "unit.Heal", "Heal");
            Assert.Equal("Unit::Heal",
                         Assert.Single((await resolver.ResolveAsync("Src/Game.cpp", l, c, default)).Targets).Name);

            File.WriteAllLines(game, File.ReadAllLines(game).Where(x => !x.Contains("unit.Act")));
            (l, c) = Find(game, "unit.Heal", "Heal");
            var again = await resolver.ResolveAsync("Src/Game.cpp", l, c, default);
            Assert.Equal(["Unit::Heal"], again.Targets.Select(t => t.Name));
        }
        finally
        {
            Directory.Delete(data, recursive: true);
            Directory.Delete(root, recursive: true);
        }
    }

    // 분석 뒤 설정을 바꾸면 정의 찾기가 시작할 때 compile_commands.json 을 지금 설정으로 다시 만든다
    [Fact]
    public async Task CPP_설정이_바뀌면_컴파일_옵션을_다시_만든다Async()
    {
        if (FindClangdOrNull() is not { } clangd)
        {
            return;
        }
        var root = CopyTrailFixture();
        var data = Directory.CreateTempSubdirectory("rt-trail-config").FullName;
        try
        {
            var db = Path.Combine(data, "trail", "clangd", "compile_commands.json");
            Assert.Contains("c++20", await ResolveOnceAndReadDbAsync(TrailConfig(clangd, root), root, data, db));
            var changed = TrailConfig(clangd, root);
            changed.Cpp.Standard = "c++17";
            Assert.Contains("c++17", await ResolveOnceAndReadDbAsync(changed, root, data, db));
        }
        finally
        {
            Directory.Delete(data, recursive: true);
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<string> ResolveOnceAndReadDbAsync(TargetConfig config, string root, string data,
                                                               string db)
    {
        await using var resolver = new ClangdDefinitionResolver(config, new WorkPaths(data, "trail"));
        var (l, c) = Find(Path.Combine(root, "Src", "Game.cpp"), "unit.Heal", "Heal");
        await resolver.ResolveAsync("Src/Game.cpp", l, c, default);
        // JSON 은 '+' 를 + 로 쓴다
        return System.Text.RegularExpressions.Regex.Unescape(await File.ReadAllTextAsync(db));
    }

    // 열이 줄 길이보다 크면 다음 줄의 이름(G)을 집지 않는다
    [Fact]
    public async Task CSharp_줄_밖_열은_묻지_않는다Async()
    {
        var root = Directory.CreateTempSubdirectory("rt-trail-col").FullName;
        try
        {
            WriteCsProject(root, "Library");
            File.WriteAllText(Path.Combine(root, "A.cs"),
                              "class A\n{\n    void F() { int x = 1;\nG(); }\n    void G() { }\n}\n");
            await using var resolver =
                new RoslynDefinitionResolver(new TargetConfig { Name = "cs", Root = root, Language = "csharp" });
            var r = await resolver.ResolveAsync("A.cs", 3, "    void F() { int x = 1;".Length + 1, default);
            Assert.Equal(DefinitionStatus.NotFound, r.Status);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void WriteCsProject(string root, string outputType) =>
        File.WriteAllText(Path.Combine(root, "App.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>" + outputType +
            "</OutputType></PropertyGroup></Project>");

    // 최상위 문 진입점(Program::Main)은 소스에 Main 이 없다: 그 자리의 최상위 문 범위로 다시 찾고, 위에 줄이 생기면 옮겨짐
    [Fact]
    public async Task CSharp_최상위_문에서_시작한_트레일을_다시_찾는다Async()
    {
        var root = Directory.CreateTempSubdirectory("rt-trail-top").FullName;
        var data = Directory.CreateTempSubdirectory("rt-trail-topd").FullName;
        try
        {
            var (node, config) = await TopLevelTrailRootAsync(root, data);
            await using var finder = new RoslynDefinitionResolver(config);
            static string[] Read(string p) => File.Exists(p) ? File.ReadAllLines(p) : [];

            var body = TrailLocator.Locate(node, root, finder, Read);
            Assert.Equal((TrailState.Same, 3, 4), (body.State, body.StartLine, body.EndLine));

            var program = Path.Combine(root, "Program.cs");
            File.WriteAllText(program, "using System.Linq;\n" + File.ReadAllText(program));
            var moved = TrailLocator.Locate(node, root, finder, Read);
            Assert.Equal((TrailState.Moved, 4, 5), (moved.State, moved.StartLine, moved.EndLine));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(data, recursive: true);
        }
    }

    // 최상위 문 프로그램을 분석해 Main 에서 트레일을 시작한다(뿌리 노드와 설정)
    private static async Task<(TrailNode Root, TargetConfig Config)> TopLevelTrailRootAsync(string root, string data)
    {
        WriteCsProject(root, "Exe");
        File.WriteAllText(Path.Combine(root, "Program.cs"),
                          "using System;\n\nvar x = Helper.Run();\nConsole.WriteLine(x);\n\n" +
                          "static class Helper\n{\n    public static int Run() => 1;\n}\n");
        var s = CSharpTargetDetector.Suggest(root, "top");
        var g = await new CSharpTraceAnalyzer().AnalyzeAsync(s.Config, new WorkPaths(data, "top"), null, default);
        var main = g.Nodes[Assert.Single(g.EntryPoints).NodeId];
        Assert.Equal("Program::Main", main.Name);
        return (Trail.Start(TrailSource.FromNode(main)).Root, s.Config);
    }
}
