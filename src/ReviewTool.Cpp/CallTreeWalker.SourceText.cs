using System.Text.RegularExpressions;

namespace ReviewTool.Cpp;

// 소스 글자를 다루는 도우미: 호출처럼 보이는 곳 찾기, 본문 중괄호 안쪽만 남기기, 문자열·주석 지우기.
internal sealed partial class CallTreeWalker
{
    // 호출처럼 보이는 곳: 이름(템플릿 인자 허용, 중첩 Box<Box<int>> 포함) 뒤 '(' , 또는 스트림 연산자 << >>.
    // 템플릿 인자는 균형 그룹으로 < > 짝을 맞춘다. 그래서 Foo<A<B>>( 의 닫는 >> 는 이름 쪽에 먹혀 연산자로 잡히지 않는다.
    private static readonly Regex s_callSite = new(
        @"(?<at>\b[A-Za-z_]\w*)\s*(?:<(?>[^<>()]+|<(?<d>)|>(?<-d>))*(?(d)(?!))>)?\s*\(|(?<at><<|>>)",
        RegexOptions.Compiled);

    // 대문자와 _ 만으로 된 이름은 매크로(EXPECT_EQ 등)로 보고 묻지 않는다. 인자 안의 호출은 따로 잡힌다.
    private static readonly Regex s_macroName = new(@"^[A-Z][A-Z0-9_]+$", RegexOptions.Compiled);
    private static readonly HashSet<string> s_nonCallNames =
        ["if", "for", "while", "switch", "return", "sizeof", "alignof", "decltype", "catch", "static_cast",
         "reinterpret_cast", "const_cast", "dynamic_cast", "noexcept", "requires", "co_await", "co_return"];

    // 본문 중괄호 { } 안쪽만 남긴 줄(1부터 세는 줄, 열 위치 그대로). 첫 줄은 매크로 부분을 지우고, 첫 '{' 앞과
    // 짝이 맞는 '}' 뒤(같은 줄에 이어지는 다른 함수 등)도 지운다. 문자열·주석(여러 줄 /* */ 포함) 속 중괄호는 CodeOnly 가 먼저 지운다.
    internal static IEnumerable<(Int32 Line, string Code)> BodyLines(string[] lines, Int32 startLine, Int32 endLine)
    {
        var depth = 0;
        var hasStarted = false;
        var isInBlockComment = false;
        for (var line = startLine; line <= Math.Min(endLine, lines.Length); line++)
        {
            var text = CodeOnly(lines[line - 1], ref isInBlockComment);
            var codeChars = (line == startLine ? BlankMacroHead(text) : text).ToCharArray();
            var isClosed = TryFindBodyEnd(codeChars, ref hasStarted, ref depth);
            yield return (line, new string(codeChars));
            if (isClosed)
            {
                yield break;
            }
        }
    }

    // 한 줄에서 본문 밖 글자를 공백으로 바꾼다: 첫 '{' 앞, 짝이 맞는 '}' 뒤. 본문이 이 줄에서 닫히면 true.
    private static bool TryFindBodyEnd(char[] codeChars, ref bool hasStarted, ref Int32 depth)
    {
        for (var i = 0; i < codeChars.Length; i++)
        {
            if (!hasStarted)
            {
                if (codeChars[i] == '{')
                {
                    hasStarted = true;
                    depth = 1;
                }
                else
                {
                    codeChars[i] = ' ';
                }
                continue;
            }
            if (codeChars[i] == '{')
            {
                depth++;
            }
            else if (codeChars[i] == '}' && --depth == 0)
            {
                Array.Fill(codeChars, ' ', i + 1, codeChars.Length - i - 1);
                return true;
            }
        }
        return false;
    }

    // 첫 줄의 매크로 부분: 첫 '(' 부터 짝이 맞는 ')' 까지와 그 앞을 지운다. 짝을 못 찾으면 줄 전체를 지운다.
    internal static string BlankMacroHead(string code)
    {
        var open = code.IndexOf('(');
        if (open < 0)
        {
            return new string(' ', code.Length);
        }
        var depth = 0;
        for (var i = open; i < code.Length; i++)
        {
            depth += code[i] switch { '(' => 1, ')' => -1, _ => 0 };
            if (depth == 0)
            {
                return new string(' ', i + 1) + code[(i + 1)..];
            }
        }
        return new string(' ', code.Length);
    }

    // 문자열·문자 리터럴과 주석(//, /* */)을 공백으로 바꾼다(열 위치는 그대로). 그 안의 "Foo(" 나 중괄호를 코드로 보지 않게.
    internal static string CodeOnly(string line)
    {
        var isInBlockComment = false;
        return CodeOnly(line, ref isInBlockComment);
    }

    // 여러 줄 블록 주석용: inBlockComment 는 앞 줄에서 열린 /* 가 아직 안 닫혔는지. 이 줄 끝의 상태로 바꿔 돌려준다.
    internal static string CodeOnly(string line, ref bool isInBlockComment)
    {
        var chars = line.ToCharArray();
        var quote = '\0';
        for (var i = 0; i < chars.Length; i++)
        {
            var c = chars[i];
            if (isInBlockComment)
            {
                i = BlankInBlockComment(chars, i, ref isInBlockComment);
                continue;
            }
            if (quote != '\0')
            {
                i = BlankInQuote(chars, i, ref quote);
            }
            else if (c == '/' && i + 1 < chars.Length && chars[i + 1] == '/')
            {
                Array.Fill(chars, ' ', i, chars.Length - i);
                break;
            }
            else
            {
                i = StartLiteralOrComment(chars, i, ref quote, ref isInBlockComment);
            }
        }
        return new string(chars);
    }

    // 코드 글자 하나: 따옴표면 리터럴을, /* 면 블록 주석을 시작한다(숫자 구분자 1'000 의 ' 는 아니다).
    // 마지막으로 본 위치를 돌려준다.
    private static Int32 StartLiteralOrComment(char[] chars, Int32 i, ref char quote, ref bool isInBlockComment)
    {
        var c = chars[i];
        if (c == '\'' && IsDigitSeparator(chars, i))
        {
            // 1'000 같은 숫자 구분자. 문자 리터럴이 아니다.
            return i;
        }
        if (c is '"' or '\'')
        {
            quote = c;
            return i;
        }
        if (c == '/' && i + 1 < chars.Length && chars[i + 1] == '*')
        {
            chars[i] = chars[i + 1] = ' ';
            isInBlockComment = true;
            return i + 1;
        }
        return i;
    }

    // 블록 주석 안의 한 글자를 지운다. 닫는 */ 면 두 글자를 지우고 주석을 끝낸다. 마지막으로 본 위치를 돌려준다.
    private static Int32 BlankInBlockComment(char[] chars, Int32 i, ref bool isInBlockComment)
    {
        if (chars[i] == '*' && i + 1 < chars.Length && chars[i + 1] == '/')
        {
            chars[i] = chars[i + 1] = ' ';
            isInBlockComment = false;
            return i + 1;
        }
        chars[i] = ' ';
        return i;
    }

    // 리터럴 안의 한 글자를 지운다. 이스케이프(\x)는 두 글자를 지우고, 닫는 따옴표면 리터럴을 끝낸다. 마지막으로 본 위치를 돌려준다.
    private static Int32 BlankInQuote(char[] chars, Int32 i, ref char quote)
    {
        var c = chars[i];
        if (c == '\\' && i + 1 < chars.Length)
        {
            chars[i] = chars[i + 1] = ' ';
            return i + 1;
        }
        if (c == quote)
        {
            quote = '\0';
        }
        else
        {
            chars[i] = ' ';
        }
        return i;
    }

    // 작은따옴표 앞 토큰이 숫자 리터럴(숫자로 시작: 1'000, 0xFF'FF, 0b1010'0101)이면 숫자 구분자다.
    // u8'a' 처럼 글자로 시작하는 토큰 뒤라면 문자 리터럴이다.
    private static bool IsDigitSeparator(char[] chars, Int32 quote)
    {
        if (quote + 1 >= chars.Length || !char.IsAsciiHexDigit(chars[quote + 1]))
        {
            return false;
        }
        var start = quote;
        while (start > 0 && (char.IsAsciiLetterOrDigit(chars[start - 1]) || chars[start - 1] is '\'' or '.'))
        {
            start--;
        }
        return start < quote && char.IsAsciiDigit(chars[start]);
    }
}
