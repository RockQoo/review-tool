using System.Text;
using System.Text.RegularExpressions;

namespace ReviewTool.Core;

// 루트 기준 상대 경로('/' 구분)에 쓰는 간단한 glob. ** = 폴더 여러 단계, * = 한 단계 안, ? = 한 글자.
public static class GlobMatcher
{
    public static Regex ToRegex(string glob)
    {
        var sb = new StringBuilder("^");
        var g = glob.Replace('\\', '/');
        for (var i = 0; i < g.Length; i++)
        {
            var c = g[i];
            if (c == '*')
            {
                i = AppendStar(sb, g, i);
            }
            else if (c == '?')
            {
                sb.Append("[^/]");
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }
        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    // g[i] 의 '*'(또는 "**", "**/")를 정규식으로 붙이고 마지막으로 읽은 글자 위치를 돌려준다
    private static Int32 AppendStar(StringBuilder sb, string g, Int32 i)
    {
        if (i + 1 < g.Length && g[i + 1] == '*')
        {
            i++;
            // "**/" 는 0단계 이상
            if (i + 1 < g.Length && g[i + 1] == '/')
            {
                i++;
                sb.Append("(?:.*/)?");
            }
            else
            {
                sb.Append(".*");
            }
        }
        else
        {
            sb.Append("[^/]*");
        }
        return i;
    }

    public static Func<string, bool> Build(IReadOnlyList<string> includePatterns, IReadOnlyList<string> excludePatterns)
    {
        var includeRegexes = includePatterns.Select(ToRegex).ToArray();
        var excludeRegexes = excludePatterns.Select(ToRegex).ToArray();
        return path =>
        {
            var p = path.Replace('\\', '/');
            if (includeRegexes.Length > 0 && !includeRegexes.Any(r => r.IsMatch(p)))
            {
                return false;
            }
            return !excludeRegexes.Any(r => r.IsMatch(p));
        };
    }
}
