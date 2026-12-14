using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using ReviewTool.Core;

namespace ReviewTool.CSharp;

// 노드 만들기(이름·id·코드·지문)와 구현 후보 찾기
internal sealed partial class RoslynWalker
{
    // ---- 노드 ----

    private (IMethodSymbol Symbol, SyntaxNode? Decl, bool Inside, string Name, string Id) Identify(IMethodSymbol raw)
    {
        var symbol = (raw.ReducedFrom ?? raw).OriginalDefinition;
        var decl = Declaration(symbol);
        var isInside = decl is not null && IsInScope(decl.SyntaxTree);
        var name = QualifiedName(symbol);
        // 프로젝트마다 같은 이름이 있을 수 있어(최상위 문의 Program.<Main>$ 등) 어셈블리(프로젝트) 이름을 붙인다
        var id = isInside
            ? (symbol.GetDocumentationCommentId() ?? symbol.ToDisplayString()) + "@" + symbol.ContainingAssembly?.Name
            : "ext:" + name;
        return (symbol, decl, isInside, name, id);
    }

    private string IdOf(IMethodSymbol raw) => Identify(raw).Id;

    private string EnsureNode(IMethodSymbol raw)
    {
        var (symbol, decl, isInside, name, id) = Identify(raw);
        if (graph.Nodes.ContainsKey(id))
        {
            return id;
        }
        var node = NewNode(symbol, isInside, name, id);
        graph.Nodes[id] = node;
        if (!isInside)
        {
            node.Stop = StopReason.External;
            return id;
        }
        _symbols[id] = symbol;
        FillSource(node, decl!);
        var hasBody = decl is BaseMethodDeclarationSyntax b ? b.Body is not null || b.ExpressionBody is not null : true;
        if (!hasBody)
        {
            // 인터페이스·추상 메서드: 구현은 소스의 형식에서 찾는다(Roslyn 이 상속 관계를 알아 이름 추측이 아니다)
            node.Stop = StopReason.NoDefinition;
            node.Implementations = Implementations(symbol);
        }
        else if (_hidePatterns.Any(r => r.IsMatch(name)))
        {
            node.Stop = StopReason.Hidden;
        }
        return id;
    }

    private static TraceNode NewNode(IMethodSymbol symbol, bool isInside, string name, string id) => new()
    {
        Id = id,
        Name = name,
        Detail = symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
        Kind = !isInside ? NodeKind.External
            : symbol.MethodKind is MethodKind.Constructor or MethodKind.StaticConstructor ? NodeKind.Constructor
            : symbol.MethodKind == MethodKind.LocalFunction ? NodeKind.Function
            : NodeKind.Method,
    };

    // 파일·줄 범위·코드(최대 MaxCodeLines 줄)·시그니처와 본문 지문. 최상위 문은 최상위 문 범위만
    private void FillSource(TraceNode node, SyntaxNode decl)
    {
        var globals = decl is CompilationUnitSyntax cu ? cu.Members.OfType<GlobalStatementSyntax>().ToList() : [];
        var span = decl.SyntaxTree.GetLineSpan(globals.Count > 0
            ? Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(globals[0].SpanStart, globals[^1].Span.End)
            : decl.Span);
        node.File = Relative(decl.SyntaxTree.FilePath);
        node.StartLine = span.StartLinePosition.Line + 1;
        node.EndLine = span.EndLinePosition.Line + 1;
        var lines = decl.SyntaxTree.GetText().Lines;
        var nodeLines =
            Enumerable.Range(span.StartLinePosition.Line, node.EndLine - node.StartLine + 1)
                .Select(i => lines[i].ToString()).ToList();
        node.Code = string.Join('\n', nodeLines.Take(config.MaxCodeLines));
        node.IsCodeTruncated = nodeLines.Count > config.MaxCodeLines;
        var full = string.Join('\n', nodeLines);
        node.Signature = CodeFingerprint.Signature(full);
        node.BodyHash = CodeFingerprint.Body(full);
    }

    private List<ImplementationRef> Implementations(IMethodSymbol member)
    {
        _sourceTypes ??= projects.Trees.Where(IsInScope)
            .SelectMany(t => t.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>()
                .Select(d => Model(t).GetDeclaredSymbol(d)).OfType<INamedTypeSymbol>())
            .Distinct(SymbolEqualityComparer.Default).Cast<INamedTypeSymbol>().ToList();
        var implementations = new List<ImplementationRef>();
        foreach (var type in _sourceTypes.Where(t => t.TypeKind == TypeKind.Class || t.TypeKind == TypeKind.Struct))
        {
            var impl = member.ContainingType.TypeKind == TypeKind.Interface
                ? type.FindImplementationForInterfaceMember(member)
                : type.GetMembers(member.Name).OfType<IMethodSymbol>().FirstOrDefault(m => IsOverrideOf(m, member));
            if (impl is IMethodSymbol m &&
                !SymbolEqualityComparer.Default.Equals(m.ContainingType, member.ContainingType) &&
                m.Locations.FirstOrDefault(l => l.IsInSource) is { } loc && IsInScope(loc.SourceTree!))
            {
                var line = loc.GetLineSpan();
                _implTypes.Add(m.ContainingType);
                implementations.Add(new ImplementationRef
                {
                    Name = QualifiedName(m),
                    File = Relative(line.Path),
                    Line = line.StartLinePosition.Line + 1
                });
            }
        }
        return implementations.DistinctBy(f => (f.File, f.Line)).ToList();
    }

    private static bool IsOverrideOf(IMethodSymbol method, IMethodSymbol baseMethod)
    {
        for (var m = method.OverriddenMethod; m is not null; m = m.OverriddenMethod)
        {
            if (SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, baseMethod))
            {
                return true;
            }
        }
        return false;
    }

    internal static string QualifiedName(IMethodSymbol symbol)
    {
        var type = TypePath(symbol.ContainingType);
        // <Main>$ = 최상위 문
        var name = symbol.Name.StartsWith('<') ? "Main" : symbol.MethodKind switch
        {
            MethodKind.Constructor or MethodKind.StaticConstructor => symbol.ContainingType.Name,
            MethodKind.LocalFunction =>
                (symbol.ContainingSymbol is IMethodSymbol outer ? outer.Name + "::" : "") + symbol.Name,
            _ => symbol.Name,
        };
        return type.Length > 0 ? type + "::" + name : name;
    }

    internal static string TypePath(INamedTypeSymbol? type)
    {
        if (type is null)
        {
            return "";
        }
        var parts = new List<string>();
        for (var t = type; t is not null; t = t.ContainingType)
        {
            parts.Add(t.Name);
        }
        for (var ns = type.ContainingNamespace; ns is { IsGlobalNamespace: false }; ns = ns.ContainingNamespace)
        {
            parts.Add(ns.Name);
        }
        parts.Reverse();
        return string.Join("::", parts);
    }
}
