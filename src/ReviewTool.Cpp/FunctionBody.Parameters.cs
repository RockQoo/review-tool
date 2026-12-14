namespace ReviewTool.Cpp;

// 이름 뒤 매개변수 목록에서 타입만 뽑는다(오버로드 가르기용).
public static partial class FunctionBody
{
    // 이름 뒤 매개변수 목록을 찾는 줄 수
    private const Int32 MaxParameterLines = 20;

    // 이름 뒤 괄호 안의 매개변수 "타입"만 뽑는다(이름·기본값·공백 차이 제거). 오버로드를 가르는 용도라 근사치다.
    // 예: "(const Common::C2ZMove& packet, int n = 0)" -> ["const Common::C2ZMove&", "int"]
    public static List<string>? ParameterTypes(string[] lines, Int32 nameLine0, Int32 nameCol)
    {
        if (nameLine0 < 0 || nameLine0 >= lines.Length)
        {
            return null;
        }
        // 이름 뒤 첫 '(' 부터 짝 ')' 까지 (최대 20줄)
        var text = string.Join('\n', lines.Skip(nameLine0).Take(MaxParameterLines));
        var open = text.IndexOf('(', Math.Min(nameCol, text.Length));
        if (open < 0)
        {
            return null;
        }
        var close = MatchingParen(text, open);
        if (close < 0)
        {
            return null;
        }
        var inner = CommentRegex().Replace(text[(open + 1)..close], " ");
        var paramTypes = new List<string>();
        foreach (var raw in SplitTopLevel(inner))
        {
            if (ParameterType(raw) is { } type)
            {
                paramTypes.Add(type);
            }
        }
        return paramTypes;
    }

    // open 위치의 '(' 와 짝이 맞는 ')' 위치. 없으면 -1.
    private static Int32 MatchingParen(string text, Int32 open)
    {
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            if (text[i] == '(')
            {
                depth++;
            }
            else if (text[i] == ')' && --depth == 0)
            {
                return i;
            }
        }
        return -1;
    }

    // 매개변수 하나("const T& name = x")의 타입 부분. 빈 매개변수와 void 는 null.
    private static string? ParameterType(string raw)
    {
        var p = raw;
        var eq = TopLevelIndexOf(p, '=');
        if (eq >= 0)
        {
            p = p[..eq];
        }
        p = SpaceRegex().Replace(p, " ").Trim();
        if (p.Length == 0 || p == "void")
        {
            return null;
        }
        // 끝의 식별자가 매개변수 이름이면 뗀다(타입 키워드거나 토큰이 하나뿐이면 이름이 없는 것)
        var m = TrailingName().Match(p);
        if (m.Success && m.Groups[1].Value.Length > 0 && !s_typeKeywords.Contains(m.Groups[2].Value))
        {
            p = m.Groups[1].Value.TrimEnd();
        }
        return SpaceRegex().Replace(p.Replace(" &", "&").Replace(" *", "*"), " ");
    }

    private static readonly HashSet<string> s_typeKeywords =
        ["int", "char", "bool", "float", "double", "long", "short", "unsigned", "signed", "void", "auto", "const",
         "volatile"];

    private static IEnumerable<string> SplitTopLevel(string s)
    {
        var depth = 0;
        var start = 0;
        for (var i = 0; i < s.Length; i++)
        {
            switch (s[i])
            {
                case '(' or '<' or '[' or '{':
                    depth++;
                    break;
                case ')' or '>' or ']' or '}':
                    depth--;
                    break;
                case ',' when depth == 0:
                    yield return s[start..i];
                    start = i + 1;
                    break;
            }
        }
        yield return s[start..];
    }

    private static Int32 TopLevelIndexOf(string s, char c)
    {
        var depth = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] is '(' or '<' or '[' or '{')
            {
                depth++;
            }
            else if (s[i] is ')' or '>' or ']' or '}')
            {
                depth--;
            }
            else if (s[i] == c && depth == 0)
            {
                return i;
            }
        }
        return -1;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"//[^\n]*|/\*.*?\*/",
                                                   System.Text.RegularExpressions.RegexOptions.Singleline)]
    private static partial System.Text.RegularExpressions.Regex CommentRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\s+")]
    private static partial System.Text.RegularExpressions.Regex SpaceRegex();

    // (타입 부분)(끝 식별자). 타입 부분은 공백·&·*·> 로 끝나야 한다.
    [System.Text.RegularExpressions.GeneratedRegex(@"^(.*[\s&\*>])([A-Za-z_]\w*)$")]
    private static partial System.Text.RegularExpressions.Regex TrailingName();
}
