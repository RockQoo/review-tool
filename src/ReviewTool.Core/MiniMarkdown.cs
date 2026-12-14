using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace ReviewTool.Core;

// AI 답을 화면에 보일 만큼만 Markdown → HTML. 먼저 전부 이스케이프하므로 답 안의 HTML·스크립트는 글자로만 보인다.
// 지원: 제목(#), 목록(-, *, 1.), 코드 블록(```), 굵게(**), 인라인 코드(`). 나머지는 글자 그대로.
public static partial class MiniMarkdown
{
    public static string ToHtml(string markdown)
    {
        var writer = new HtmlWriter();
        foreach (var raw in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            writer.AddLine(raw);
        }
        return writer.Finish();
    }

    // 줄을 차례로 받아 HTML 을 쌓는다. 코드 블록 안인지, 열린 목록 종류를 기억한다.
    private sealed class HtmlWriter
    {
        private readonly StringBuilder _sb = new();
        private bool _isInCode;
        // "ul" | "ol"
        private string? _list;

        public void AddLine(string raw)
        {
            if (raw.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                CloseList();
                _sb.Append(_isInCode ? "</code></pre>" : "<pre><code>");
                _isInCode = !_isInCode;
                return;
            }
            if (_isInCode)
            {
                _sb.Append(WebUtility.HtmlEncode(raw)).Append('\n');
                return;
            }
            AddTextLine(raw);
        }

        public string Finish()
        {
            CloseList();
            if (_isInCode)
            {
                _sb.Append("</code></pre>");
            }
            return _sb.ToString();
        }

        private void AddTextLine(string raw)
        {
            if (raw.Trim().Length == 0)
            {
                // 문단 간격은 CSS(p 여백)로
                CloseList();
                return;
            }
            if (HorizontalRule().IsMatch(raw))
            {
                CloseList();
                _sb.Append("<hr>");
                return;
            }
            if (TryAddHeading(raw) || TryAddListItem(raw))
            {
                return;
            }
            if (_list is not null && raw.StartsWith("  ", StringComparison.Ordinal))
            {
                // 목록 항목에 이어지는 줄
                _sb.Append("<div class=\"cont\">").Append(Inline(raw.Trim())).Append("</div>");
                return;
            }
            CloseList();
            _sb.Append("<p>").Append(Inline(raw)).Append("</p>");
        }

        private bool TryAddHeading(string raw)
        {
            var heading = Heading().Match(raw);
            if (!heading.Success)
            {
                return false;
            }
            CloseList();
            // # → h3 (화면 안 작은 제목)
            var level = Math.Min(heading.Groups[1].Length + 2, 6);
            _sb.Append("<h").Append(level).Append('>').Append(Inline(heading.Groups[2].Value)).Append("</h")
                .Append(level).Append('>');
            return true;
        }

        private bool TryAddListItem(string raw)
        {
            var item = ListItem().Match(raw);
            if (!item.Success)
            {
                return false;
            }
            var kind = char.IsDigit(item.Groups[1].Value[0]) ? "ol" : "ul";
            if (_list != kind)
            {
                CloseList();
                _sb.Append('<').Append(kind).Append('>');
                _list = kind;
            }
            _sb.Append("<li>").Append(Inline(item.Groups[2].Value)).Append("</li>");
            return true;
        }

        private void CloseList()
        {
            if (_list is not null)
            {
                _sb.Append("</").Append(_list).Append('>');
                _list = null;
            }
        }
    }

    // 이스케이프한 뒤 `코드` 와 **굵게** 만 태그로. 코드 조각은 자리표시로 빼 두고 굵게를 적용해서
    // "**`A` 를 부른다**" 처럼 굵게 안에 코드가 있어도 되고, 코드 안의 ** 는 굵게가 되지 않는다.
    private static string Inline(string text)
    {
        var parts = text.Split('`');
        var codes = new List<string>();
        var sb = new StringBuilder();
        for (var i = 0; i < parts.Length; i++)
        {
            var encoded = WebUtility.HtmlEncode(parts[i].Replace('\u0001', ' ').Replace('\u0002', ' '));
            // 짝이 맞는 백틱 안
            if (i % 2 == 1 && i < parts.Length - 1)
            {
                sb.Append('\u0001').Append(codes.Count).Append('\u0002');
                codes.Add("<code>" + encoded + "</code>");
                continue;
            }
            if (i % 2 == 1)
            {
                // 짝 없는 백틱은 글자로
                sb.Append('`');
            }
            sb.Append(encoded);
        }
        var html = Bold().Replace(sb.ToString(), "<b>$1</b>");
        return CodeSlot().Replace(html, m => codes[Int32.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)]);
    }

    [GeneratedRegex("\u0001(\\d+)\u0002")]
    private static partial Regex CodeSlot();

    [GeneratedRegex(@"^\s{0,3}(#{1,6})\s+(.*)$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"^\s{0,3}([-*]|\d+[.)])\s+(.*)$")]
    private static partial Regex ListItem();

    [GeneratedRegex(@"^\s{0,3}([-*_])(\s*\1){2,}\s*$")]
    private static partial Regex HorizontalRule();

    [GeneratedRegex(@"\*\*(.+?)\*\*")]
    private static partial Regex Bold();
}
