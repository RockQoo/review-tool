using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using ReviewTool.Core;

namespace ReviewTool.CSharp;

// 트레일용 정의 찾기(C#). 분석과 같은 방식(.csproj 마다 Roslyn 컴파일, ProjectSet)으로 처음 누를 때 컴파일해 두고,
// 소스 파일이 바뀌면(파일 수·크기·수정 시각) 다시 컴파일한다. 분석 결과는 읽지도 바꾸지도 않는다.
// 가상·추상·인터페이스 멤버는 소스의 형식에서 구현을 찾아 후보로 낸다(Roslyn 이 상속 관계를 알아 이름 추측이 아니다).
public sealed class RoslynDefinitionResolver(TargetConfig config) : IDefinitionResolver
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<string, bool> _filter = GlobMatcher.Build(config.IncludePatterns, config.ExcludePatterns);
    private ProjectSet? _projects;
    private string _stamp = "";
    private List<INamedTypeSymbol>? _sourceTypes;

    public bool IsReady => _projects is not null;

    public SourceSpan? SpanAt(IReadOnlyList<string> lines, Int32 nameLine, Int32 nameColumn)
    {
        if (nameLine < 1 || nameLine > lines.Count)
        {
            return null;
        }
        var tree =
            CSharpSyntaxTree.ParseText(string.Join('\n', lines), new CSharpParseOptions(LanguageVersion.Preview));
        var text = tree.GetText();
        var position = text.Lines[nameLine - 1].Start + Math.Min(nameColumn, text.Lines[nameLine - 1].Span.Length);
        return Declaration(tree.GetRoot(), position) is { } d ? ToSpan(tree, d.Node, d.HasBody) : null;
    }

    private static SourceSpan ToSpan(SyntaxTree tree, SyntaxNode node, bool hasBody)
    {
        // 최상위 문(Main)은 파일 전체가 아니라 최상위 문만(분석기와 같은 범위)
        var globals = node is CompilationUnitSyntax cu ? cu.Members.OfType<GlobalStatementSyntax>().ToList() : [];
        var span = tree.GetLineSpan(globals.Count > 0
            ? Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(globals[0].SpanStart, globals[^1].Span.End)
            : node.Span);
        return new SourceSpan(span.StartLinePosition.Line + 1, span.EndLinePosition.Line + 1, hasBody);
    }

    // 이름 위치를 이름으로 가진 선언과 그 범위. 분석기(RoslynWalker)가 노드 코드로 쓰는 범위와 같다(메서드는 선언 전체).
    private static (SyntaxNode Node, bool HasBody)? Declaration(SyntaxNode root, Int32 position)
    {
        var token = root.FindToken(position);
        if (!token.IsKind(SyntaxKind.IdentifierToken))
        {
            return null;
        }
        return token.Parent switch
        {
            BaseMethodDeclarationSyntax m when NameOf(m) == token =>
                (m, m.Body is not null || m.ExpressionBody is not null),
            LocalFunctionStatementSyntax f when f.Identifier == token =>
                (f, f.Body is not null || f.ExpressionBody is not null),
            PropertyDeclarationSyntax p when p.Identifier == token => (p, true),
            EventDeclarationSyntax e when e.Identifier == token => (e, true),
            BaseTypeDeclarationSyntax t when t.Identifier == token => (t, true),
            DelegateDeclarationSyntax d when d.Identifier == token => (d, false),
            EnumMemberDeclarationSyntax em when em.Identifier == token => (em, false),
            VariableDeclaratorSyntax v when v.Identifier == token =>
                (v.Parent?.Parent is BaseFieldDeclarationSyntax or LocalDeclarationStatementSyntax
                     ? v.Parent.Parent
                     : v, false),
            ParameterSyntax p when p.Identifier == token => (p, false),
            SingleVariableDesignationSyntax s => (s.Parent is { } parent ? parent : s, false),
            ForEachStatementSyntax fe when fe.Identifier == token => (fe, false),
            _ => null,
        };
    }

    private static SyntaxToken NameOf(BaseMethodDeclarationSyntax m) => m switch
    {
        MethodDeclarationSyntax x => x.Identifier,
        ConstructorDeclarationSyntax x => x.Identifier,
        DestructorDeclarationSyntax x => x.Identifier,
        _ => default,
    };

    public async Task<DefinitionResult> ResolveAsync(string relativeFile, Int32 line, Int32 column,
                                                     CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run(() => Resolve(relativeFile, line, column, cancellationToken), cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
                                   ArgumentException)
        {
            return DefinitionResult.Failed($"Roslyn 해석 실패: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    private DefinitionResult Resolve(string relativeFile, Int32 line, Int32 column, CancellationToken ct)
    {
        var set = EnsureProjects(ct);
        var path = Path.GetFullPath(Path.Combine(config.Root, relativeFile));
        var tree =
            set.Trees.FirstOrDefault(
                t => string.Equals(Path.GetFullPath(t.FilePath), path, StringComparison.OrdinalIgnoreCase));
        if (tree is null)
        {
            return DefinitionResult.Failed($"분석 범위의 .cs 가 아닙니다: {relativeFile}");
        }
        var text = tree.GetText(ct);
        if (line < 1 || line > text.Lines.Count)
        {
            return DefinitionResult.NotFound("줄이 파일 밖입니다(코드가 바뀌었을 수 있음)");
        }
        var token = tree.GetRoot(ct).FindToken(text.Lines[line - 1].Start + column);
        if (!token.IsKind(SyntaxKind.IdentifierToken) || token.Parent is null)
        {
            return DefinitionResult.NotFound("이름이 아닙니다");
        }
        var model = set.Model(tree);
        var info = model.GetSymbolInfo(token.Parent, ct);
        var symbols = SymbolsOf(model, info, token.Parent, ct);
        if (symbols.Count == 0)
        {
            return DefinitionResult.NotFound("이름을 풀지 못함(패키지 형식·생성 코드이거나 dynamic)");
        }
        return DefinitionResult.Found(Targets(set, symbols, info.CandidateReason, ct));
    }

    // 이름이 가리키는 심볼(확정 하나, 아니면 후보들, 아니면 선언 자체)
    private static List<ISymbol> SymbolsOf(SemanticModel model, SymbolInfo info, SyntaxNode node, CancellationToken ct)
    {
        var symbols = info.Symbol is { } s ? [s]
            : info.CandidateSymbols.Length > 0 ? info.CandidateSymbols.ToList()
            : model.GetDeclaredSymbol(node, ct) is { } declared ? [declared]
            : [];
        return symbols.Select(Normalize).Distinct(SymbolEqualityComparer.Default).ToList()!;
    }

    private List<DefinitionTarget> Targets(ProjectSet set, List<ISymbol> symbols, CandidateReason reason,
                                           CancellationToken ct)
    {
        var targets = new List<DefinitionTarget>();
        var via = symbols.Count > 1 ? $"후보({reason})" : "정의";
        foreach (var symbol in symbols)
        {
            targets.Add(Describe(set, symbol, via, ct));
        }
        // 가상·추상·인터페이스 멤버면 구현들
        if (symbols.Count == 1 && symbols[0] is IMethodSymbol or IPropertySymbol &&
            (symbols[0].IsAbstract || symbols[0].IsVirtual || symbols[0].IsOverride ||
             symbols[0].ContainingType?.TypeKind == TypeKind.Interface))
        {
            foreach (var impl in Implementations(set, symbols[0], ct))
            {
                targets.Add(Describe(set, impl, "구현", ct));
            }
        }
        return targets.DistinctBy(t => t.Key).ToList();
    }

    private static ISymbol Normalize(ISymbol symbol) => symbol switch
    {
        IMethodSymbol m => (m.ReducedFrom ?? m).OriginalDefinition,
        IAliasSymbol a => a.Target,
        _ => symbol.OriginalDefinition,
    };

    private DefinitionTarget Describe(ProjectSet set, ISymbol symbol, string via, CancellationToken ct)
    {
        var target = new DefinitionTarget { Name = NameOf(symbol), Kind = KindOf(symbol), Via = via };
        // 본문이 있는 선언을 먼저(partial 메서드 등)
        var places = symbol.Locations
            .Where(l => l.IsInSource && l.SourceTree is { } t && set.ContainsTree(t) && _filter(Relative(t.FilePath)))
            .Select(l => (Location: l, Decl: Declaration(l.SourceTree!.GetRoot(ct), l.SourceSpan.Start)))
            .OrderByDescending(p => p.Decl?.HasBody == true)
            .ToList();
        if (places.Count == 0)
        {
            target.IsExternal = true;
            target.File = symbol.Locations.FirstOrDefault(l => l.IsInSource)?.SourceTree?.FilePath
                          ?? symbol.ContainingAssembly?.Name ?? "";
            var loc = symbol.Locations.FirstOrDefault(l => l.IsInSource)?.GetLineSpan();
            target.NameLine = target.StartLine = target.EndLine = loc is { } ls ? ls.StartLinePosition.Line + 1 : 0;
            return target;
        }
        var (location, _) = places[0];
        var lineSpan = location.GetLineSpan();
        target.File = Relative(location.SourceTree!.FilePath);
        target.NameLine = lineSpan.StartLinePosition.Line + 1;
        target.NameColumn = lineSpan.StartLinePosition.Character;
        var lines = location.SourceTree.GetText(ct).Lines.Select(l => l.ToString()).ToList();
        TrailSource.Fill(target, lines, this);
        return target;
    }

    private static string NameOf(ISymbol symbol) => symbol switch
    {
        IMethodSymbol m => RoslynWalker.QualifiedName(m),
        INamedTypeSymbol t => RoslynWalker.TypePath(t),
        ILocalSymbol or IParameterSymbol or IRangeVariableSymbol =>
            (symbol.ContainingSymbol is IMethodSymbol owner ? RoslynWalker.QualifiedName(owner) + "::" : "") +
            symbol.Name,
        _ when symbol.ContainingType is { } type => RoslynWalker.TypePath(type) + "::" + symbol.Name,
        _ => symbol.Name,
    };

    private static DefinitionKind KindOf(ISymbol symbol) => symbol switch
    {
        IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } =>
            DefinitionKind.Constructor,
        IMethodSymbol { MethodKind: MethodKind.LocalFunction } => DefinitionKind.Function,
        IMethodSymbol => DefinitionKind.Method,
        INamedTypeSymbol => DefinitionKind.Type,
        IFieldSymbol or IPropertySymbol or IEventSymbol => DefinitionKind.Field,
        ILocalSymbol or IParameterSymbol or IRangeVariableSymbol => DefinitionKind.Variable,
        _ => DefinitionKind.Other,
    };

    private List<ISymbol> Implementations(ProjectSet set, ISymbol member, CancellationToken ct)
    {
        _sourceTypes ??= set.Trees.Where(t => _filter(Relative(t.FilePath)))
            .SelectMany(t => t.GetRoot(ct).DescendantNodes().OfType<TypeDeclarationSyntax>()
                .Select(d => set.Model(t).GetDeclaredSymbol(d, ct)).OfType<INamedTypeSymbol>())
            .Distinct(SymbolEqualityComparer.Default).Cast<INamedTypeSymbol>().ToList();
        var matches = new List<ISymbol>();
        foreach (var type in _sourceTypes.Where(t => t.TypeKind is TypeKind.Class or TypeKind.Struct))
        {
            var impl = member.ContainingType?.TypeKind == TypeKind.Interface
                ? type.FindImplementationForInterfaceMember(member)
                : type.GetMembers(member.Name).FirstOrDefault(m => IsOverrideOf(m, member));
            if (impl is not null &&
                !SymbolEqualityComparer.Default.Equals(impl.ContainingType, member.ContainingType) &&
                !matches.Contains(impl, SymbolEqualityComparer.Default))
            {
                matches.Add(impl);
            }
        }
        return matches;
    }

    private static bool IsOverrideOf(ISymbol candidate, ISymbol baseMember)
    {
        for (var m = Overridden(candidate); m is not null; m = Overridden(m))
        {
            if (SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, baseMember.OriginalDefinition))
            {
                return true;
            }
        }
        return false;
    }

    private static ISymbol? Overridden(ISymbol s) => s switch
    {
        IMethodSymbol m => m.OverriddenMethod,
        IPropertySymbol p => p.OverriddenProperty,
        _ => null,
    };

    private string Relative(string path) => Path.GetRelativePath(config.Root, path).Replace('\\', '/');

    // 소스가 바뀌었으면 다시 컴파일한다(파일 목록·크기·수정 시각)
    private ProjectSet EnsureProjects(CancellationToken ct)
    {
        var files = SourceFiles.Enumerate(config.Root, CSharpTraceAnalyzer.IsSource, config.ExcludePatterns)
            .Where(f => _filter(Relative(f)))
            .ToList();
        var csprojs =
            SourceFiles.Enumerate(config.Root, f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase),
                                  config.ExcludePatterns).ToList();
        var stamp = string.Join('|', files.Concat(csprojs).Select(f =>
        {
            var info = new FileInfo(f);
            return $"{f}:{info.Length}:{info.LastWriteTimeUtc.Ticks}";
        }));
        if (_projects is null || stamp != _stamp)
        {
            _projects = ProjectSet.Build(config.Root, files, csprojs, ct);
            _sourceTypes = null;
            _stamp = stamp;
        }
        return _projects;
    }

    public ValueTask DisposeAsync()
    {
        _projects = null;
        _sourceTypes = null;
        return ValueTask.CompletedTask;
    }
}
