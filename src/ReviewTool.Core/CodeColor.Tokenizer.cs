using System.Text;

namespace ReviewTool.Core;

public static partial class CodeColor
{
    // 한 줄씩 토큰으로 나눈다. 여러 줄 주석·원시 문자열·축자 문자열 상태는 다음 줄로 이어진다.
    private sealed class LineTokenizer(bool isCSharp, HashSet<string> keywords)
    {
        private State _state = State.Normal;
        // RawString 이 끝나는 글자(C++: )delim", C#: """)
        private string _rawEnd = "";
        private List<Token> _tokens = [];
        private readonly StringBuilder _plain = new();

        public List<Token> Tokenize(string line)
        {
            _tokens = [];
            _plain.Clear();
            // 이전 줄에서 이어지는 것. -1 이면 이 줄을 다 썼다.
            var i = ContinueFromPrevious(line);
            if (i < 0)
            {
                return _tokens;
            }
            while (i < line.Length)
            {
                i = Next(line, i);
            }
            Flush();
            return _tokens;
        }

        private void Flush()
        {
            if (_plain.Length > 0)
            {
                _tokens.Add(new Token(_plain.ToString(), Kind.Plain));
                _plain.Clear();
            }
        }

        private void Add(string text, Kind kind)
        {
            Flush();
            if (text.Length > 0)
            {
                _tokens.Add(new Token(text, kind));
            }
        }

        // 줄 시작에서 이전 줄 상태를 마무리하거나 전처리 줄을 통째로. 다음에 볼 위치, 줄을 다 썼으면 -1.
        private Int32 ContinueFromPrevious(string line)
        {
            switch (_state)
            {
                case State.BlockComment:
                    return ContinueUntil(line, line.IndexOf("*/", StringComparison.Ordinal), 2, Kind.Comment);
                case State.RawString:
                    return ContinueUntil(line, line.IndexOf(_rawEnd, StringComparison.Ordinal), _rawEnd.Length,
                                         Kind.String);
                case State.VerbatimString:
                    return ContinueUntil(line, VerbatimEnd(line, 0), 0, Kind.String);
            }
            if (line.TrimStart().StartsWith('#'))
            {
                Add(line, Kind.Preprocessor);
                return -1;
            }
            return 0;
        }

        // 이전 줄에서 이어진 것이 end 에서 닫히면 그 뒤 위치. 이 줄에서도 닫히지 않으면 줄 전체를 kind 로 두고 -1.
        private Int32 ContinueUntil(string line, Int32 end, Int32 closeLength, Kind kind)
        {
            if (end < 0)
            {
                Add(line, kind);
                return -1;
            }
            Add(line[..(end + closeLength)], kind);
            _state = State.Normal;
            return end + closeLength;
        }

        // i 에서 토큰 하나를 읽고 다음 위치를 돌려준다
        private Int32 Next(string line, Int32 i)
        {
            var rest = line.AsSpan(i);
            if (rest.StartsWith("//"))
            {
                Add(line[i..], Kind.Comment);
                return line.Length;
            }
            if (rest.StartsWith("/*"))
            {
                var end = line.IndexOf("*/", i + 2, StringComparison.Ordinal);
                return OpenUntil(line, i, end, 2, Kind.Comment, State.BlockComment);
            }
            if (StringEnd(line, i) is var stringEnd && stringEnd >= 0)
            {
                return stringEnd;
            }
            return OtherToken(line, i);
        }

        // i 에서 여는 것이 end 에서 닫히면 그 뒤 위치. 이 줄에서 닫히지 않으면 줄 끝까지 kind 로 두고 다음 줄로 openState 를 넘긴다.
        private Int32 OpenUntil(string line, Int32 i, Int32 end, Int32 closeLength, Kind kind, State openState)
        {
            if (end < 0)
            {
                Add(line[i..], kind);
                _state = openState;
                return line.Length;
            }
            Add(line[i..(end + closeLength)], kind);
            return end + closeLength;
        }

        // 문자열이면 그 끝 다음 위치, 문자열이 아니면 -1
        private Int32 StringEnd(string line, Int32 i)
        {
            var c = line[i];
            var rest = line.AsSpan(i);
            if (!isCSharp && RawStart(line, i) is { } raw)
            {
                return CppRawString(line, i, raw.OpenLength, raw.Close);
            }
            if (isCSharp && rest.StartsWith("\"\"\""))
            {
                return CSharpRawString(line, i);
            }
            if (isCSharp && (rest.StartsWith("@\"") || rest.StartsWith("$@\"") || rest.StartsWith("@$\"")))
            {
                // C# 축자 문자열 @"..."(여러 줄 가능, "" 는 따옴표 하나)
                var open = rest.StartsWith("@\"") ? VerbatimOpenLength : InterpolatedVerbatimOpenLength;
                return OpenUntil(line, i, VerbatimEnd(line, i + open), 0, Kind.String, State.VerbatimString);
            }
            if (c == '"' || c == '\'' || (isCSharp && c == '$' && i + 1 < line.Length && line[i + 1] == '"'))
            {
                return QuotedString(line, i);
            }
            return -1;
        }

        // C++ R"delim( ... )delim"  (앞에 u8·L 등이 붙을 수 있다)
        private Int32 CppRawString(string line, Int32 i, Int32 openLen, string close)
        {
            var end = line.IndexOf(close, i + openLen, StringComparison.Ordinal);
            if (end < 0)
            {
                _rawEnd = close;
            }
            return OpenUntil(line, i, end, close.Length, Kind.String, State.RawString);
        }

        // C# 원시 문자열 """ ... """ (따옴표 수는 3개만 본다)
        private Int32 CSharpRawString(string line, Int32 i)
        {
            var end = line.IndexOf("\"\"\"", i + RawQuoteLength, StringComparison.Ordinal);
            if (end < 0)
            {
                _rawEnd = "\"\"\"";
            }
            return OpenUntil(line, i, end, RawQuoteLength, Kind.String, State.RawString);
        }

        private Int32 QuotedString(string line, Int32 i)
        {
            var c = line[i];
            var start = i;
            var quote = c == '$' ? '"' : c;
            i += c == '$' ? 2 : 1;
            while (i < line.Length && line[i] != quote)
            {
                i += line[i] == '\\' ? 2 : 1;
            }
            i = Math.Min(line.Length, i + 1);
            Add(line[start..i], Kind.String);
            return i;
        }

        // 숫자·이름(키워드)·그 밖의 글자 하나
        private Int32 OtherToken(string line, Int32 i)
        {
            var c = line[i];
            var start = i;
            if (char.IsDigit(c) && (i == 0 || !IsIdent(line[i - 1])))
            {
                return NumberToken(line, i);
            }
            if (!IsIdentStart(c))
            {
                _plain.Append(c);
                return i + 1;
            }
            while (i < line.Length && IsIdent(line[i]))
            {
                i++;
            }
            var word = line[start..i];
            if (keywords.Contains(word))
            {
                Add(word, Kind.Keyword);
            }
            else
            {
                _plain.Append(word);
            }
            return i;
        }

        private Int32 NumberToken(string line, Int32 i)
        {
            var start = i;
            while (i < line.Length && (char.IsLetterOrDigit(line[i]) || line[i] is '.' or '\'' or '_'))
            {
                i++;
            }
            Add(line[start..i], Kind.Number);
            return i;
        }
    }
}
