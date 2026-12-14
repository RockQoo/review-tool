using System.Text;

namespace ReviewTool.Core;

// 정규식을 걸기 전에 주석과 문자열·문자 상수 안을 비운다(줄 수와 열 위치는 그대로).
public static class CodeText
{
    public static string[] Clean(IReadOnlyList<string> lines)
    {
        var cleanedLines = new string[lines.Count];
        var isInBlock = false;
        for (var li = 0; li < lines.Count; li++)
        {
            cleanedLines[li] = CleanLine(lines[li], ref isInBlock);
        }
        return cleanedLines;
    }

    // 한 줄을 비운다. 블록 주석이 줄을 넘어가면 isInBlock 으로 다음 줄에 이어 준다.
    private static string CleanLine(string src, ref bool isInBlock)
    {
        var sb = new StringBuilder(src.Length);
        var i = 0;
        while (i < src.Length)
        {
            if (isInBlock)
            {
                i = BlankBlockComment(src, i, sb, ref isInBlock);
                continue;
            }
            if (BlankCommentStart(src, i, sb, ref isInBlock) is var next && next >= 0)
            {
                i = next;
                continue;
            }
            if (src[i] is '"' or '\'')
            {
                i = BlankQuoted(src, i, sb);
                continue;
            }
            sb.Append(src[i]);
            i++;
        }
        return sb.ToString();
    }

    // i 에서 // 이면 줄 끝까지, /* 이면 여는 표시를 비우고 다음 위치. 주석 시작이 아니면 -1.
    private static Int32 BlankCommentStart(string src, Int32 i, StringBuilder sb, ref bool isInBlock)
    {
        if (src[i] != '/' || i + 1 >= src.Length)
        {
            return -1;
        }
        if (src[i + 1] == '/')
        {
            sb.Append(' ', src.Length - i);
            return src.Length;
        }
        if (src[i + 1] == '*')
        {
            isInBlock = true;
            sb.Append("  ");
            return i + 2;
        }
        return -1;
    }

    // 블록 주석 안의 한 글자(또는 닫는 */)를 비우고 다음 위치를 돌려준다
    private static Int32 BlankBlockComment(string src, Int32 i, StringBuilder sb, ref bool isInBlock)
    {
        if (src[i] == '*' && i + 1 < src.Length && src[i + 1] == '/')
        {
            isInBlock = false;
            sb.Append("  ");
            return i + 2;
        }
        sb.Append(' ');
        return i + 1;
    }

    // 따옴표는 남기고 그 안만 비운 뒤 닫는 따옴표 다음 위치를 돌려준다
    private static Int32 BlankQuoted(string src, Int32 i, StringBuilder sb)
    {
        var ch = src[i];
        sb.Append(ch);
        i++;
        while (i < src.Length && src[i] != ch)
        {
            var step = src[i] == '\\' && i + 1 < src.Length ? 2 : 1;
            sb.Append(' ', step);
            i += step;
        }
        if (i < src.Length)
        {
            sb.Append(ch);
            i++;
        }
        return i;
    }
}
