using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ReviewTool.CSharp;

// .csproj 마다 컴파일 하나(ProjectReference 는 CompilationReference 로). 프로젝트마다 있는 Program 같은
// 같은 이름의 형식이 한 컴파일에 섞여 이름 풀기가 깨지지 않게 한다. .csproj 밖의 .cs 는 "프로젝트 없음" 하나로 묶는다.
internal sealed class ProjectSet
{
    // 프로젝트에 ImplicitUsings 가 켜져 있으면 컴파일러가 만들어 넣는 global using(Microsoft.NET.Sdk 기본값)
    private const string ImplicitUsings = """
        global using System;
        global using System.Collections.Generic;
        global using System.IO;
        global using System.Linq;
        global using System.Net.Http;
        global using System.Threading;
        global using System.Threading.Tasks;
        """;

    private readonly Dictionary<SyntaxTree, CSharpCompilation> _treeOwners = [];
    private readonly Dictionary<SyntaxTree, SemanticModel> _models = [];

    public List<CSharpCompilation> Compilations { get; } = [];
    // 분석 범위의 소스(implicit using 은 빼고)
    public List<SyntaxTree> Trees { get; } = [];
    // 분석 진단에 그대로 남길 것
    public List<string> Notes { get; } = [];

    public SemanticModel Model(SyntaxTree tree) =>
        _models.TryGetValue(tree, out var m) ? m : _models[tree] = _treeOwners[tree].GetSemanticModel(tree);

    public bool ContainsTree(SyntaxTree tree) => _treeOwners.ContainsKey(tree);

    // 프로젝트 참조를 따라가는 깊이 상한
    private const Int32 MaxReferenceDepth = 32;

    public static ProjectSet Build(string root, IReadOnlyList<string> sourceFiles, IEnumerable<string> projectFiles,
                                   CancellationToken ct)
    {
        var set = new ProjectSet();
        var parse = new CSharpParseOptions(LanguageVersion.Preview);
        var references = RuntimeReferences();
        var projects = GroupByFolder(projectFiles);
        foreach (var (dir, sameDirProjects) in projects.Where(kv => kv.Value.Count > 1))
        {
            set.Notes.Add($"한 폴더에 .csproj 가 {sameDirProjects.Count}개라 하나로 묶어 해석함: " +
                $"{string.Join(", ", sameDirProjects.Select(Path.GetFileName))}");
        }

        // 파일 → 가장 가까운 프로젝트 폴더("" = 프로젝트 없음)
        var projectDirFiles = sourceFiles.GroupBy(f => Owner(f, projects.Keys) ?? "", StringComparer.OrdinalIgnoreCase)
            .ToDictionary(ownedFiles => ownedFiles.Key, ownedFiles => ownedFiles.ToList(),
                          StringComparer.OrdinalIgnoreCase);
        var trees = sourceFiles.AsParallel().WithCancellation(ct)
            .Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), parse, path: f, cancellationToken: ct))
            .ToDictionary(t => t.FilePath, StringComparer.OrdinalIgnoreCase);

        var builder = new CompilationBuilder(set, parse, references, projects, projectDirFiles, trees, ct);
        foreach (var dir in projectDirFiles.Keys.OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            builder.Compile(dir, 0);
        }
        return set;
    }

    // 폴더 → 그 폴더의 .csproj 들. 한 폴더에 여럿이면(멀티 타기팅 변형 등) 소스를 나눌 수 없어 하나로 묶는다(참조는 합집합).
    private static Dictionary<string, List<string>> GroupByFolder(IEnumerable<string> projectFiles) =>
        projectFiles.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase)
            .GroupBy(p => Path.GetDirectoryName(p)!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(dirProjects => dirProjects.Key,
                          dirProjects => dirProjects.Order(StringComparer.OrdinalIgnoreCase).ToList(),
                          StringComparer.OrdinalIgnoreCase);

    // 프로젝트 폴더마다 컴파일을 만든다. 참조한 프로젝트를 먼저 만들어 CompilationReference 로 넣는다.
    private sealed class CompilationBuilder(ProjectSet set, CSharpParseOptions parse,
                                            List<MetadataReference> references,
                                            Dictionary<string, List<string>> projects,
                                            Dictionary<string, List<string>> projectDirFiles,
                                            Dictionary<string, SyntaxTree> trees, CancellationToken ct)
    {
        private readonly Dictionary<string, CSharpCompilation?> _compilations = new(StringComparer.OrdinalIgnoreCase);

        public CSharpCompilation? Compile(string dir, Int32 depth)
        {
            if (_compilations.TryGetValue(dir, out var done))
            {
                // null = 만드는 중(순환 참조)
                return done;
            }
            _compilations[dir] = null;
            var refs = References(dir, depth);
            var ownTrees = (projectDirFiles.GetValueOrDefault(dir) ?? []).Select(f => trees[f]).ToList();
            var allTrees =
                ownTrees.Append(CSharpSyntaxTree.ParseText(ImplicitUsings, parse, path: "", cancellationToken: ct))
                    .ToList();
            var ownProjects = projects.GetValueOrDefault(dir) ?? [];
            var name = ownProjects.Count == 0 ? "loose" : Path.GetFileNameWithoutExtension(ownProjects[0]);
            var compilation = CSharpCompilation.Create(name, allTrees, refs,
                new CSharpCompilationOptions(ownProjects.Any(IsExe)
                                                 ? OutputKind.ConsoleApplication
                                                 : OutputKind.DynamicallyLinkedLibrary,
                                             allowUnsafe: true, nullableContextOptions: NullableContextOptions.Enable));
            foreach (var t in ownTrees)
            {
                set._treeOwners[t] = compilation;
                set.Trees.Add(t);
            }
            set.Compilations.Add(compilation);
            _compilations[dir] = compilation;
            return compilation;
        }

        // 런타임 어셈블리 + 이 폴더 .csproj 가 참조하는 프로젝트의 컴파일(깊이 상한까지)
        private List<MetadataReference> References(string dir, Int32 depth)
        {
            var refs = new List<MetadataReference>(references);
            if (depth < MaxReferenceDepth && projects.TryGetValue(dir, out var csprojs))
            {
                foreach (var dep in csprojs.SelectMany(ProjectReferences).Select(Path.GetDirectoryName).OfType<string>()
                             .Distinct(StringComparer.OrdinalIgnoreCase)
                             .Where(d => !string.Equals(d, dir, StringComparison.OrdinalIgnoreCase)))
                {
                    if (projects.ContainsKey(dep) && Compile(dep, depth + 1) is { } c)
                    {
                        refs.Add(c.ToMetadataReference());
                    }
                }
            }
            return refs;
        }
    }

    private static string? Owner(string file, IEnumerable<string> projectDirs) =>
        projectDirs.Where(
            d => file.StartsWith(d.TrimEnd('\\', '/') + Path.DirectorySeparatorChar,
                                 StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(d => d.Length).FirstOrDefault();

    private static IEnumerable<string> ProjectReferences(string csproj)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Load(csproj);
        }
        catch (Exception ex) when (ex is IOException or System.Xml.XmlException or UnauthorizedAccessException)
        {
            yield break;
        }
        foreach (var r in doc.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
        {
            var include = (string?)r.Attribute("Include");
            if (!string.IsNullOrWhiteSpace(include) && !include.Contains("$("))
            {
                yield return Path.GetFullPath(
                    Path.Combine(Path.GetDirectoryName(csproj)!, include.Replace('\\', Path.DirectorySeparatorChar)));
            }
        }
    }

    private static bool IsExe(string csproj)
    {
        try
        {
            var text = File.ReadAllText(csproj);
            return text.Contains("<OutputType>Exe</OutputType>", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("<OutputType>WinExe</OutputType>", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException)
        {
            return false;
        }
    }

    // 이 도구가 도는 .NET 런타임의 어셈블리(System.*, 웹 화면에서 돌면 ASP.NET Core 도). 대상의 NuGet 패키지는 없다.
    private static List<MetadataReference> RuntimeReferences() =>
        ((AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string) ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToList();

    // 최상위 문(top-level statements) 진입점: 컴파일러가 만드는 Main. 있으면 프로젝트마다 하나.
    public IEnumerable<IMethodSymbol> TopLevelEntryPoints(CancellationToken ct)
    {
        // GetEntryPoint 는 컴파일 오류(풀지 못한 패키지 형식)가 있으면 비어서, 최상위 문이 있는 파일에 직접 묻는다
        foreach (var tree in Trees)
        {
            if (tree.GetRoot(ct) is CompilationUnitSyntax unit && unit.Members.OfType<GlobalStatementSyntax>().Any() &&
                Model(tree).GetDeclaredSymbol(unit, ct) is IMethodSymbol main)
            {
                yield return main;
            }
        }
    }

    public Int32 UnresolvedNames(CancellationToken ct) =>
        Compilations.Sum(c => c.GetDiagnostics(ct).Count(d => d.Id is "CS0246" or "CS0234" or "CS0103"));
}
