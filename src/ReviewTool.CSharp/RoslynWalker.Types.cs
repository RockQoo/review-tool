using Microsoft.CodeAnalysis;
using ReviewTool.Core;
using TypeInfo = ReviewTool.Core.TypeInfo;

namespace ReviewTool.CSharp;

// 클래스 선언 모으기(클래스 다이어그램)
internal sealed partial class RoslynWalker
{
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
            typeInfos.Add(TypeInfoOf(t, loc, loc.SourceTree));
        }
        return typeInfos;
    }

    private TypeInfo TypeInfoOf(INamedTypeSymbol t, Location loc, SyntaxTree tree)
    {
        var bases = new List<string>();
        if (t.BaseType is { SpecialType: not SpecialType.System_Object and not SpecialType.System_ValueType } b)
        {
            bases.Add(b.Name);
        }
        bases.AddRange(t.Interfaces.Select(i => i.Name));
        return new TypeInfo
        {
            Name = TypePath(t),
            Kind = t.IsRecord ? "record"
                : t.TypeKind == TypeKind.Struct ? "struct"
                : t.TypeKind == TypeKind.Interface ? "interface" : "class",
            File = Relative(tree.FilePath),
            Line = loc.GetLineSpan().StartLinePosition.Line + 1,
            Bases = bases,
            Members = t.GetMembers().Where(m => !m.IsImplicitlyDeclared).Select(Member).OfType<TypeMember>()
                          .Take(MaxMembersPerType).ToList(),
        };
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
