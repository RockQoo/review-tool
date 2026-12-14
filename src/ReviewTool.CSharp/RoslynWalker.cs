using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using ReviewTool.Core;

namespace ReviewTool.CSharp;

// 진입점에서 호출을 따라 내려가며 노드·선을 만든다. 한정 이름은 C++ 쪽과 같이 "::" 로 잇는다(Ns::Class::Method)
// — 화면·흐름도·표시 규칙이 이름을 언어와 무관하게 다루게.
internal sealed partial class RoslynWalker(TargetConfig config, TraceGraph graph, ProjectSet projects,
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

        // 1) 같은 파일: 정규식이 걸린 자리를 품은 선언, 없으면 가장 가까운 것
        BaseMethodDeclarationSyntax? decl = null;
        if (tree is not null)
        {
            var fileMethods = MethodsNamed(tree, candidate).ToList();
            decl = fileMethods.FirstOrDefault(m => m.FullSpan.Contains(candidate.Index)) ??
                   fileMethods.OrderBy(m => Math.Abs(m.SpanStart - candidate.Index)).FirstOrDefault();
        }
        // 2) 다른 파일(등록하는 줄만 이 파일에 있을 때): 이름(과 클래스)이 하나로 정해지면
        if (decl is null)
        {
            var allMethods = projects.Trees.Where(IsInScope).SelectMany(t => MethodsNamed(t, candidate)).ToList();
            decl = allMethods.Count == 1 ? allMethods[0] : null;
        }
        if (decl is null || Model(decl.SyntaxTree).GetDeclaredSymbol(decl) is not IMethodSymbol symbol)
        {
            return null;
        }
        return EnsureNode(symbol);
    }

    // 진입점 후보와 이름(과 클래스)이 같은 메서드·생성자 선언
    private static IEnumerable<BaseMethodDeclarationSyntax> MethodsNamed(SyntaxTree t,
                                                                        CSharpTraceAnalyzer.EntryCandidate candidate) =>
        t.GetRoot().DescendantNodes().OfType<BaseMethodDeclarationSyntax>()
            .Where(m => NameOf(m) == candidate.Method &&
                        (candidate.ClassName is null ||
                         m.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault()?.Identifier.Text ==
                         candidate.ClassName));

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
                !expandedIds.Add(id) || !CanExpand(node, depths[id]))
            {
                continue;
            }
            var (callees, isLimited) = Calls(id);
            if (isLimited)
            {
                // 새 노드를 더 만들 수 없어 일부 호출을 잇지 못했다
                node.Stop = StopReason.NodeLimit;
                HasHitNodeLimit = true;
            }
            EnqueueCallees(id, callees, depths, expandedIds, pendingIds);
        }
    }

    // 더 얕게 닿은 호출 대상은 깊이를 고치고 다시 펼치도록 줄에 넣는다
    private static void EnqueueCallees(string id, List<string> callees, Dictionary<string, Int32> depths,
                                       HashSet<string> expandedIds, Queue<string> pendingIds)
    {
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

    // 깊이 상한이면 멈춤 표시를 하고 false. 전에 깊이 상한으로 멈췄던 노드면 표시를 푼다
    private bool CanExpand(TraceNode node, Int32 depth)
    {
        if (depth >= config.MaxDepth)
        {
            node.Stop = StopReason.DepthLimit;
            return false;
        }
        if (node.Stop == StopReason.DepthLimit)
        {
            // 다른 진입점에서 더 얕게 닿았다
            node.Stop = null;
        }
        return true;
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
        foreach (var expr in BodyNodes(decl).Where(n => n is InvocationExpressionSyntax
                                                     or BaseObjectCreationExpressionSyntax
                                                     or ConstructorInitializerSyntax))
        {
            if (!TryLinkCall(fromId, decl, model, expr, calleeIds))
            {
                isLimited = true;
            }
        }
        return (calleeIds, isLimited);
    }

    // 최상위 문 진입점은 파일 전체가 아니라 최상위 문만(같은 파일의 클래스 안 호출은 그 메서드 것)
    private static IEnumerable<SyntaxNode> BodyNodes(SyntaxNode decl) =>
        decl is CompilationUnitSyntax unit
            ? unit.Members.OfType<GlobalStatementSyntax>().SelectMany(g => g.DescendantNodes())
            : decl.DescendantNodes();

    // 호출 하나를 선으로 잇는다. 노드 수 상한 때문에 잇지 못했으면 false(풀지 못했거나 코드가 없는 호출은 true)
    private bool TryLinkCall(string fromId, SyntaxNode decl, SemanticModel model, SyntaxNode expr,
                             List<string> calleeIds)
    {
        var info = model.GetSymbolInfo(expr);
        if ((info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) is not IMethodSymbol target)
        {
            UnresolvedCalls++;
            return true;
        }
        if (target.IsImplicitlyDeclared)
        {
            // 컴파일러가 만든 기본 생성자 등: 코드가 없다
            return true;
        }
        if (!graph.Nodes.ContainsKey(IdOf(target)) && graph.Nodes.Count >= config.MaxNodes)
        {
            // 상한은 노드를 만들기 "전"에 본다
            return false;
        }
        var toId = EnsureNode(target);
        if (!calleeIds.Contains(toId))
        {
            calleeIds.Add(toId);
        }
        AddCallSite(fromId, toId, expr, decl);
        return true;
    }

    // 선이 없으면 만들고, 같은 위치가 아직 없으면 호출 위치를 더한다
    private void AddCallSite(string fromId, string toId, SyntaxNode expr, SyntaxNode decl)
    {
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

}
