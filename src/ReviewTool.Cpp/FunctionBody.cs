namespace ReviewTool.Cpp;

// clangd 의 호출 계층은 함수 "이름" 위치만 준다. 본문 범위는 소스를 직접 읽어 중괄호 짝으로 찾는다.
// 완전한 C++ 파서가 아니라 화면에 코드를 보여 주기 위한 근사치다. 문자열·문자·주석은 건너뛴다.
// 매개변수 타입 뽑기는 FunctionBody.Parameters.cs.
public static partial class FunctionBody
{
    // 1부터 세는 줄
    public sealed record Span(Int32 StartLine, Int32 EndLine, bool HasBody);

    private const Int32 DefaultMaxBackLines = 3;

    // nameLine0/nameCol 은 0부터 센 이름 위치.
    public static Span Find(string[] lines, Int32 nameLine0, Int32 nameCol,
                            Int32 maxBackLines = DefaultMaxBackLines)
    {
        if (nameLine0 < 0 || nameLine0 >= lines.Length)
        {
            return new Span(nameLine0 + 1, nameLine0 + 1, false);
        }

        var start = ExtendBackward(lines, nameLine0, maxBackLines);
        var line = nameLine0;
        var col = nameCol;
        var state = new ScanState();
        var header = new HeaderState();

        // 1) 이름 뒤에서 본문 '{' 를 찾는다. 괄호 밖의 ';' 가 먼저 나오면 선언뿐이다.
        while (line < lines.Length)
        {
            if (ScanHeaderLine(lines, start, ref line, ref col, ref state, ref header) is { } span)
            {
                return span;
            }
            line++;
            col = 0;
        }
        return new Span(start + 1, nameLine0 + 1, false);
    }

    // 한 줄을 col 부터 읽는다. 선언 끝(';')이나 본문을 찾으면 그 범위, 아니면 null(다음 줄로).
    private static Span? ScanHeaderLine(string[] lines, Int32 start, ref Int32 line, ref Int32 col,
                                        ref ScanState state, ref HeaderState header)
    {
        var text = lines[line];
        for (; col < text.Length; col++)
        {
            if (state.TrySkip(text, ref col))
            {
                continue;
            }
            header.Track(text, col);
            if (header.ParenDepth == 0 && text[col] == ';')
            {
                return new Span(start + 1, line + 1, false);
            }
            if (header.ParenDepth == 0 && text[col] == '{')
            {
                // 2) 짝 맞는 '}' 를 찾는다.
                if (BodyFromBrace(lines, start, ref line, ref col, ref state, header.IsInInitList) is { } span)
                {
                    return span;
                }
                // 초기화 목록의 a_{x} 를 건너뛰었다. 그 '}' 자리에서 이어 읽는다.
                text = lines[line];
            }
        }
        return null;
    }

    // '{' 위치에서 짝 '}' 까지를 본문으로 본다. 생성자 초기화 목록의 a_{x} 면 null 을 돌려주고 line/col 을 그 '}' 로 옮긴다.
    private static Span? BodyFromBrace(string[] lines, Int32 start, ref Int32 line, ref Int32 col,
                                       ref ScanState state, bool isInInitList)
    {
        var (endLine, endCol) = MatchBrace(lines, line, col, ref state);
        if (endLine < 0)
        {
            return new Span(start + 1, lines.Length, true);
        }
        // 초기화 목록의 a_{x} 는 '{' 바로 앞이 멤버 이름이다. 본문 '{' 앞은 ')' 나 '}'.
        if (isInInitList && IsIdentifierEnd(PrevNonSpace(lines, line, col - 1)))
        {
            line = endLine;
            col = endCol;
            return null;
        }
        return new Span(start + 1, endLine + 1, true);
    }

    // 반환형이나 template<> 가 윗줄에 있는 경우를 포함한다.
    private static Int32 ExtendBackward(string[] lines, Int32 nameLine0, Int32 maxBackLines)
    {
        var start = nameLine0;
        for (var i = 0; i < maxBackLines && start > 0; i++)
        {
            var prev = lines[start - 1].Trim();
            if (prev.Length == 0 || prev.EndsWith(';') || prev.EndsWith('}') || prev.EndsWith('{') ||
                prev.StartsWith("//", StringComparison.Ordinal) || prev.StartsWith('#') ||
                prev.EndsWith("*/", StringComparison.Ordinal) || prev.EndsWith(':'))
            {
                break;
            }
            start--;
        }
        return start;
    }

    private static (Int32 Line, Int32 Col) MatchBrace(string[] lines, Int32 line, Int32 col, ref ScanState state)
    {
        var depth = 0;
        while (line < lines.Length)
        {
            var text = lines[line];
            for (; col < text.Length; col++)
            {
                if (state.TrySkip(text, ref col))
                {
                    continue;
                }
                if (text[col] == '{')
                {
                    depth++;
                }
                else if (text[col] == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        return (line, col);
                    }
                }
            }
            line++;
            col = 0;
        }
        return (-1, -1);
    }

    private static bool IsScope(string text, Int32 col) =>
        (col + 1 < text.Length && text[col + 1] == ':') || (col > 0 && text[col - 1] == ':');

    private static bool IsIdentifierEnd(char c) => char.IsLetterOrDigit(c) || c is '_' or '>';

    // 앞 글자를 찾아 거슬러 올라가는 줄 수
    private const Int32 PrevNonSpaceMaxLines = 3;

    private static char PrevNonSpace(string[] lines, Int32 line, Int32 col)
    {
        for (var l = line; l >= 0 && l > line - PrevNonSpaceMaxLines; l--)
        {
            var text = lines[l];
            for (var c = l == line ? col : text.Length - 1; c >= 0; c--)
            {
                if (!char.IsWhiteSpace(text[c]))
                {
                    return text[c];
                }
            }
        }
        return '\0';
    }

    // 이름 뒤 머리(매개변수 목록, 생성자 초기화 목록)를 읽는 상태.
    private struct HeaderState
    {
        // 매개변수 목록 ')' 를 지났나
        private bool _hasSeenParams;

        public Int32 ParenDepth { get; private set; }

        // 매개변수 목록 뒤 ':' 를 만나 생성자 초기화 목록 안인가
        public bool IsInInitList { get; private set; }

        // 괄호 깊이와 매개변수 목록·초기화 목록 상태를 한 글자만큼 갱신한다.
        public void Track(string text, Int32 col)
        {
            var c = text[col];
            if (c == '(')
            {
                ParenDepth++;
            }
            else if (c == ')')
            {
                ParenDepth--;
                if (ParenDepth == 0)
                {
                    _hasSeenParams = true;
                }
            }
            else if (ParenDepth == 0 && c == ':' && _hasSeenParams && !IsScope(text, col))
            {
                IsInInitList = true;
            }
        }
    }

    // 문자열·문자 리터럴·주석 안의 괄호를 세지 않기 위한 상태.
    private struct ScanState
    {
        private bool _isInBlockComment;

        // 건너뛸 문자면 col 을 그 끝으로 옮기고 true.
        public bool TrySkip(string text, ref Int32 col)
        {
            if (_isInBlockComment)
            {
                SkipBlockComment(text, ref col);
                return true;
            }
            var c = text[col];
            if (c == '/' && col + 1 < text.Length)
            {
                if (text[col + 1] == '/')
                {
                    col = text.Length;
                    return true;
                }
                if (text[col + 1] == '*')
                {
                    _isInBlockComment = true;
                    col++;
                    return true;
                }
            }
            if (c is '"' or '\'')
            {
                col = LiteralEnd(text, col);
                return true;
            }
            return false;
        }

        // 블록 주석 안: 이 줄에서 */ 를 찾으면 그 끝으로, 없으면 줄 끝으로 옮긴다.
        private void SkipBlockComment(string text, ref Int32 col)
        {
            var end = text.IndexOf("*/", col, StringComparison.Ordinal);
            if (end < 0)
            {
                col = text.Length;
            }
            else
            {
                col = end + 1;
                _isInBlockComment = false;
            }
        }

        // 따옴표 위치에서 닫는 따옴표 위치(못 찾으면 줄 끝). 원시 문자열 R"(...)" 은 드물어 단순 처리
        private static Int32 LiteralEnd(string text, Int32 col)
        {
            var quote = text[col];
            var i = col + 1;
            while (i < text.Length && text[i] != quote)
            {
                if (text[i] == '\\')
                {
                    i++;
                }
                i++;
            }
            return Math.Min(i, text.Length);
        }
    }
}
