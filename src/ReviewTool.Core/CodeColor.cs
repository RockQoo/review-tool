namespace ReviewTool.Core;

// 코드 문법 색칠(화면 표시용). C++·C# 의 키워드·문자열·주석·숫자·전처리 줄만 나눈다.
// 줄 단위로 그리는 코드 칸에 맞게 줄마다 토큰 목록을 돌려주고, 여러 줄 주석·원시 문자열은 이전 줄 상태를 이어받는다.
// 컴파일러가 아니라 눈으로 읽기 편하게 하는 것이 목적이라 매크로·템플릿 등에서 틀릴 수 있다(코드 글자는 그대로다).
public static partial class CodeColor
{
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1720:Identifier contains type name",
        Justification = "토큰 종류 '문자열'을 뜻하며 이름이 CSS 클래스 tk-string 으로 쓰인다")]
    public enum Kind { Plain, Keyword, String, Comment, Number, Preprocessor }

    public sealed record Token(string Text, Kind Kind);

    private enum State { Normal, BlockComment, RawString, VerbatimString }

    // C# 원시 문자열 따옴표(""") 길이
    private const Int32 RawQuoteLength = 3;

    // 축자 문자열 여는 표시 길이: @" 와 $@"·@$"
    private const Int32 VerbatimOpenLength = 2;
    private const Int32 InterpolatedVerbatimOpenLength = 3;

    public static List<List<Token>> Lines(IReadOnlyList<string> lines, string language)
    {
        var isCSharp = language.Equals("csharp", StringComparison.OrdinalIgnoreCase);
        var keywords = isCSharp ? s_csharpKeywords : s_cppKeywords;
        var tokenizer = new LineTokenizer(isCSharp, keywords);
        var tokenLines = new List<List<Token>>(lines.Count);
        foreach (var line in lines)
        {
            tokenLines.Add(tokenizer.Tokenize(line));
        }
        return tokenLines;
    }

    private static bool IsIdentStart(char c) => char.IsLetter(c) || c == '_';
    private static bool IsIdent(char c) => char.IsLetterOrDigit(c) || c == '_';

    // C++ 원시 문자열 구분자 최대 길이(표준: 16자)
    private const Int32 MaxRawDelimiterLength = 16;

    // C++ 원시 문자열 시작이면 (여는 부분 길이, 닫는 글자)
    private static (Int32 OpenLength, string Close)? RawStart(string line, Int32 i)
    {
        var p = i;
        foreach (var prefix in new[] { "u8R\"", "uR\"", "UR\"", "LR\"", "R\"" })
        {
            if (string.CompareOrdinal(line, p, prefix, 0, prefix.Length) == 0)
            {
                if (i > 0 && IsIdent(line[i - 1]))
                {
                    return null;
                }
                var delimStart = p + prefix.Length;
                var paren = line.IndexOf('(', delimStart);
                if (paren < 0 || paren - delimStart > MaxRawDelimiterLength)
                {
                    return null;
                }
                var delim = line[delimStart..paren];
                return (paren + 1 - i, ")" + delim + "\"");
            }
        }
        return null;
    }

    // 축자 문자열의 끝 다음 위치("" 는 건너뜀). 없으면 -1
    private static Int32 VerbatimEnd(string line, Int32 from)
    {
        for (var i = from; i < line.Length; i++)
        {
            if (line[i] != '"')
            {
                continue;
            }
            if (i + 1 < line.Length && line[i + 1] == '"')
            {
                i++;
                continue;
            }
            return i + 1;
        }
        return -1;
    }

    private static readonly HashSet<string> s_cppKeywords =
    [
        "alignas", "alignof", "asm", "auto", "bool", "break", "case", "catch", "char", "char8_t", "char16_t",
        "char32_t", "class", "co_await", "co_return", "co_yield", "concept", "const", "consteval", "constexpr",
        "constinit", "const_cast", "continue", "decltype", "default", "delete", "do", "double", "dynamic_cast", "else",
        "enum", "explicit", "export", "extern", "false", "final", "float", "for", "friend", "goto", "if", "inline",
        "int", "long", "mutable", "namespace", "new", "noexcept", "nullptr", "operator", "override", "private",
        "protected", "public", "register", "reinterpret_cast", "requires", "return", "short", "signed", "sizeof",
        "static", "static_assert", "static_cast", "struct", "switch", "template", "this", "thread_local", "throw",
        "true", "try", "typedef", "typeid", "typename", "union", "unsigned", "using", "virtual", "void", "volatile",
        "wchar_t", "while",
    ];

    private static readonly HashSet<string> s_csharpKeywords =
    [
        "abstract", "as", "async", "await", "base", "bool", "break", "byte", "case", "catch", "char", "checked",
        "class", "const", "continue", "decimal", "default", "delegate", "do", "double", "dynamic", "else", "enum",
        "event", "explicit", "extern", "false", "finally", "fixed", "float", "for", "foreach", "get", "global", "goto",
        "if", "implicit", "in", "init", "int", "interface", "internal", "is", "lock", "long", "nameof", "namespace",
        "new", "null", "object", "operator", "out", "override", "params", "partial", "private", "protected", "public",
        "readonly", "record", "ref", "required", "return", "sbyte", "sealed", "set", "short", "sizeof", "stackalloc",
        "static", "string", "struct", "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong", "unchecked",
        "unsafe", "ushort", "using", "var", "virtual", "void", "volatile", "when", "where", "while", "with", "yield",
    ];
}
