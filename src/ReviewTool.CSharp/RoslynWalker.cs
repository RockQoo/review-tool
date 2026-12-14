using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using ReviewTool.Core;
using TypeInfo = ReviewTool.Core.TypeInfo;

namespace ReviewTool.CSharp;

// 진입점에서 호출을 따라 내려가며 노드·선을 만든다. 한정 이름은 C++ 쪽과 같이 "::" 로 잇는다(Ns::Class::Method)
// — 화면·흐름도·표시 규칙이 이름을 언어와 무관하게 다루게.
internal sealed class RoslynWalker(TargetConfig config, TraceGraph graph, ProjectSet projects,
                                   Func<string, bool> filter)
{
    private readonly Regex[] _hidePatterns = config.HideCallees.Select(p => new Regex(p)).ToArray();
    private readonly Dictionary<string, IMethodSymbol> _symbols = [];
    private readonly Dictionary<(string From, string To), TraceEdge> _edges = [];
    private List<INamedTypeSymbol>? _sourceTypes;
    // 구현 후보로 찾은 형식(호출 트리에 직접 안 나와도 클래스 다이어그램에 넣는다)
    private readonly HashSet<INamedTypeSymbol> _implTypes = new(SymbolEqualityComparer.Default);

    public bool HasHitNodeLimit { get; private set; }
    public Int32 UnresolvedCalls { get; private set; }

    private SemanticModel Model(SyntaxTree tree) => projects.Model(tree);

    private string Relative(string path) => Path.GetRelativePath(config.Root, path).Replace('\\', '/');

    private bool IsInScope(SyntaxTree tree) =>
        projects.ContainsTree(tree) && filter(Relative(tree.FilePath));

    // ---- 진입점 ----

    public string? ResolveEntry(CSharpTraceAnalyzer.EntryCandidate candidate)
    {
        var tree =
            projects.Trees.FirstOrDefault(
                t => string.Equals(t.FilePath, candidate.File, StringComparison.OrdinalIgnoreCase));
        IEnumerable<BaseMethodDeclarationSyntax> Methods(SyntaxTree t) =>
            t.GetRoot().DescendantNodes().OfType<BaseMethodDeclarationSyntax>()
                .Where(m => NameOf(m) == candidate.Method &&
                            (candidate.ClassName is null ||
                             m.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault()?.Identifier.Text ==
                             candidate.ClassName));

        // 1) 같은 파일: 정규식이 걸린 자리를 품은 선언, 없으면 가장 가까운 것
        BaseMethodDeclarationSyntax? decl = null;
        if (tree is not null)
        {
            var fileMethods = Methods(tree).ToList();
            decl = fileMethods.FirstOrDefault(m => m.FullSpan.Contains(candidate.Index)) ??
                   fileMethods.OrderBy(m => Math.Abs(m.SpanStart - candidate.Index)).FirstOrDefault();
        }
        // 2) 다른 파일(등록하는 줄만 이 파일에 있을 때): 이름(과 클래스)이 하나로 정해지면
        if (decl is null)
        {
            var allMethods = projects.Trees.Where(IsInScope).SelectMany(Methods).ToList();
            decl = allMethods.Count == 1 ? allMethods[0] : null;
        }
        if (decl is null || Model(decl.SyntaxTree).GetDeclaredSymbol(decl) is not IMethodSymbol symbol)
        {
            return null;
        }
        return EnsureNode(symbol);
    }

    private static string NameOf(BaseMethodDeclarationSyntax m) => m switch
    {
        MethodDeclarationSyntax x => x.Identifier.Text,
        ConstructorDeclarationSyntax x => x.Identifier.Text,
        _ => "",
    };

    public string EnsureEntry(IMethodSymbol symbol) => EnsureNode(symbol);

    // ---- 걷기 ----

    public void Walk(string rootId, CancellationToken ct)
    {
        var depths = new Dictionary<string, Int32> { [rootId] = 0 };
        var pendingIds = new Queue<string>();
        pendingIds.Enqueue(rootId);
        var expandedIds = new HashSet<string>();
        while (pendingIds.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var id = pendingIds.Dequeue();
            var node = graph.Nodes[id];
            if (node.Stop is StopReason.External or StopReason.Hidden or StopReason.NoDefinition ||
                !expandedIds.Add(id))
            {
                continue;
            }
            if (depths[id] >= config.MaxDepth)
            {
                node.Stop = StopReason.DepthLimit;
                continue;
            }
            if (node.Stop == StopReason.DepthLimit)
            {
                // 다른 진입점에서 더 얕게 닿았다
                node.Stop = null;
            }
            var (callees, isLimited) = Calls(id);
            if (isLimited)
            {
                // 새 노드를 더 만들 수 없어 일부 호출을 잇지 못했다
                node.Stop = StopReason.NodeLimit;
                HasHitNodeLimit = true;
            }
            foreach (var callee in callees)
            {
                if (depths.TryAdd(callee, depths[id] + 1) || depths[callee] > depths[id] + 1)
                {
                    depths[callee] = depths[id] + 1;
                    expandedIds.Remove(callee);
                    pendingIds.Enqueue(callee);
                }
            }
        }
    }

    // 함수 본문(람다·지역 함수 포함)의 호출과 객체 생성. 같은 대상을 여러 번 부르면 선 하나에 위치 여러 개.
    // 돌려주는 것은 이미 있던 선의 대상까지 전부(깊이 제한으로 멈췄던 노드를 다시 펼칠 때 빠지지 않게).
    // limited: 노드 수 상한 때문에 새 노드를 만들지 못한 호출이 있다.
    private (List<string> Callees, bool Limited) Calls(string fromId)
    {
        if (!_symbols.TryGetValue(fromId, out var from) || Declaration(from) is not { } decl)
        {
            return ([], false);
        }
        var model = Model(decl.SyntaxTree);
        var calleeIds = new List<string>();
        var isLimited = false;
        // 최상위 문 진입점은 파일 전체가 아니라 최상위 문만(같은 파일의 클래스 안 호출은 그 메서드 것)
        var bodyNodes = decl is CompilationUnitSyntax unit
            ? unit.Members.OfType<GlobalStatementSyntax>().SelectMany(g => g.DescendantNodes())
            : decl.DescendantNodes();
        foreach (var expr in bodyNodes.Where(n => n is InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax
                                                                   or ConstructorInitializerSyntax))
        {
            var info = model.GetSymbolInfo(expr);
            if ((info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) is not IMethodSymbol target)
            {
                UnresolvedCalls++;
                continue;
            }
            if (target.IsImplicitlyDeclared)
            {
                // 컴파일러가 만든 기본 생성자 등: 코드가 없다
                continue;
            }
            if (!graph.Nodes.ContainsKey(IdOf(target)) && graph.Nodes.Count >= config.MaxNodes)
            {
                // 상한은 노드를 만들기 "전"에 본다
                isLimited = true;
                continue;
            }
            var toId = EnsureNode(target);
            if (!calleeIds.Contains(toId))
            {
                calleeIds.Add(toId);
            }
            var pos = (NameToken(expr).GetLocation() ?? expr.GetLocation()).GetLineSpan().StartLinePosition;
            var key = (fromId, toId);
            if (!_edges.TryGetValue(key, out var edge))
            {
                edge = new TraceEdge { From = fromId, To = toId };
                _edges[key] = edge;
                graph.Edges.Add(edge);
            }
            var site = new SourceRef
            {
                File = Relative(decl.SyntaxTree.FilePath),
                Line = pos.Line + 1,
                Column = pos.Character
            };
            if (!edge.CallSites.Any(s => s.Line == site.Line && s.Column == site.Column))
            {
                edge.CallSites.Add(site);
            }
        }
        return (calleeIds, isLimited);
    }

    // 호출 위치 = 부르는 메서드 이름이 있는 곳(C++ 쪽 색인과 같은 기준)
    private static SyntaxNodeOrToken NameToken(SyntaxNode expr) => expr switch
    {
        InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax m } => m.Name,
        InvocationExpressionSyntax { Expression: MemberBindingExpressionSyntax b } => b.Name,
        InvocationExpressionSyntax i => i.Expression,
        ObjectCreationExpressionSyntax o => o.Type,
        _ => expr,
    };

    private static SyntaxNode? Declaration(IMethodSymbol symbol) =>
        symbol.DeclaringSyntaxReferences.Select(r => r.GetSyntax())
            .FirstOrDefault(s => s is BaseMethodDeclarationSyntax { Body: not null } or
                            BaseMethodDeclarationSyntax { ExpressionBody: not null }
                                     or LocalFunctionStatementSyntax or AccessorDeclarationSyntax)
        ?? symbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();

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
        var node = new TraceNode
        {
            Id = id,
            Name = name,
            Detail = symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
            Kind = !isInside ? NodeKind.External
                : symbol.MethodKind is MethodKind.Constructor or MethodKind.StaticConstructor ? NodeKind.Constructor
                : symbol.MethodKind == MethodKind.LocalFunction ? NodeKind.Function
                : NodeKind.Method,
        };
        graph.Nodes[id] = node;
        if (!isInside)
        {
            node.Stop = StopReason.External;
            return id;
        }
        _symbols[id] = symbol;
        var globals = decl is CompilationUnitSyntax cu ? cu.Members.OfType<GlobalStatementSyntax>().ToList() : [];
        var span = decl!.SyntaxTree.GetLineSpan(globals.Count > 0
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

    // ---- 클래스 선언(클래스 다이어그램) ----

    // 클래스 하나에 모으는 멤버 수
    private const Int32 MaxMembersPerType = 80;

    public List<TypeInfo> CollectTypes()
    {
        var types = _symbols.Values.Select(s => s.ContainingType).Concat(_implTypes).OfType<INamedTypeSymbol>()
            .Distinct(SymbolEqualityComparer.Default).Cast<INamedTypeSymbol>().ToList();
        var typeInfos = new List<TypeInfo>();
        foreach (var t in types.Take(TraceGraph.MaxTypes))
        {
            var loc = t.Locations.FirstOrDefault(l => l.IsInSource);
            if (loc?.SourceTree is null || !IsInScope(loc.SourceTree))
            {
                continue;
            }
            var bases = new List<string>();
            if (t.BaseType is { SpecialType: not SpecialType.System_Object and not SpecialType.System_ValueType } b)
            {
                bases.Add(b.Name);
            }
            bases.AddRange(t.Interfaces.Select(i => i.Name));
            typeInfos.Add(new TypeInfo
            {
                Name = TypePath(t),
                Kind = t.IsRecord ? "record"
                    : t.TypeKind == TypeKind.Struct ? "struct"
                    : t.TypeKind == TypeKind.Interface ? "interface" : "class",
                File = Relative(loc.SourceTree.FilePath),
                Line = loc.GetLineSpan().StartLinePosition.Line + 1,
                Bases = bases,
                Members = t.GetMembers().Where(m => !m.IsImplicitlyDeclared).Select(Member).OfType<TypeMember>()
                              .Take(MaxMembersPerType).ToList(),
            });
        }
        return typeInfos;
    }

    private static TypeMember? Member(ISymbol m) => m switch
    {
        IFieldSymbol f when !f.Name.StartsWith('<') => new TypeMember
        {
            Name = f.Name,
            Kind = "field",
            Detail = f.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)
        },
        IPropertySymbol p => new TypeMember
        {
            Name = p.Name,
            Kind = "field",
            Detail = p.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)
        },
        IMethodSymbol { MethodKind: MethodKind.Constructor } c => new TypeMember
        {
            Name = c.ContainingType.Name,
            Kind = "ctor",
            Detail = c.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)
        },
        IMethodSymbol { MethodKind: MethodKind.Ordinary } x => new TypeMember
        {
            Name = x.Name,
            Kind = "method",
            Detail = x.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)
        },
        _ => null,
    };
}
