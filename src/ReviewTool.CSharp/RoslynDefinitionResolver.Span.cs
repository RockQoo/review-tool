using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using ReviewTool.Core;

namespace ReviewTool.CSharp;

// 소스 텍스트만으로 이름 위치의 선언 범위를 찾는다(트레일 노드를 지금 코드에서 다시 찾을 때). 컴파일하지 않는다.
public sealed partial class RoslynDefinitionResolver
{
    // 구문 트리 캐시에 두는 파일 수. 화면은 그릴 때마다 트레일의 모든 노드를 다시 찾으므로 노드가 걸친 파일 수보다 커야 한다
    // (실측: 443줄 파일 하나 약 0.7MB, 가득 차도 수십 MB 아래). 넘으면 가장 오래 안 쓴 것부터 버린다.
    private const Int32 MaxCachedTrees = 32;

    // 파일 내용 → 구문 트리(최근 쓴 것이 앞). 노드 다시 찾기는 같은 파일에서 SpanAt 을 수십 번 부르므로 파싱을 한 번만 한다.
    // 열쇠가 내용 전체라 파일이 바뀌면 새로 파싱한다.
    private readonly LinkedList<(string Text, SyntaxTree Tree)> _trees = new();
    private readonly Lock _treesLock = new();

    public SourceSpan? SpanAt(IReadOnlyList<string> lines, Int32 nameLine, Int32 nameColumn)
    {
        if (nameLine < 1 || nameLine > lines.Count)
        {
            return null;
        }
        var tree = ParsedTree(string.Join('\n', lines));
        var text = tree.GetText();
        var position = text.Lines[nameLine - 1].Start + Math.Min(nameColumn, text.Lines[nameLine - 1].Span.Length);
        var root = tree.GetRoot();
        if (Declaration(root, position) is { } d)
        {
            return ToSpan(tree, d.Node, d.HasBody);
        }
        // 최상위 문(Main)은 이름이 없다: 형식 선언 밖(using·최상위 문)의 자리면 최상위 문 범위(분석기와 같은 범위)
        return root is CompilationUnitSyntax cu && cu.Members.OfType<GlobalStatementSyntax>().Any() &&
               IsOutsideTypes(root.FindToken(position))
            ? ToSpan(tree, cu, hasBody: true)
            : null;
    }

    private SyntaxTree ParsedTree(string source)
    {
        lock (_treesLock)
        {
            for (var entry = _trees.First; entry is not null; entry = entry.Next)
            {
                if (string.Equals(entry.Value.Text, source, StringComparison.Ordinal))
                {
                    _trees.Remove(entry);
                    _trees.AddFirst(entry);
                    return entry.Value.Tree;
                }
            }
        }
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview));
        lock (_treesLock)
        {
            _trees.AddFirst((source, tree));
            while (_trees.Count > MaxCachedTrees)
            {
                _trees.RemoveLast();
            }
        }
        return tree;
    }

    private static bool IsOutsideTypes(SyntaxToken token) =>
        token.Parent is { } parent &&
        !parent.AncestorsAndSelf().Any(n => n is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax or
                                            BaseNamespaceDeclarationSyntax);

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
}
