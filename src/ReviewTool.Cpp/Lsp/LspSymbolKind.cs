namespace ReviewTool.Cpp.Lsp;

// LSP SymbolKind 값 중 이 도구가 쓰는 것(documentSymbol·workspace/symbol·호출 계층 item 의 kind).
internal static class LspSymbolKind
{
    public const Int32 Class = 5;
    public const Int32 Method = 6;
    public const Int32 Property = 7;
    public const Int32 Field = 8;
    public const Int32 Constructor = 9;
    public const Int32 Enum = 10;
    public const Int32 Interface = 11;
    public const Int32 Function = 12;
    public const Int32 Variable = 13;
    public const Int32 Constant = 14;
    public const Int32 EnumMember = 22;
    public const Int32 Struct = 23;
    public const Int32 TypeParameter = 26;
}
