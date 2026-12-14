using System.Text.RegularExpressions;

namespace ReviewTool.Core;

// 잠근 범위의 끝 찾기(범위 안 금지 규칙이 쓴다)
public static partial class Checks
{
    private static Int32 Compare((Int32 Line, Int32 Column) a, (Int32 Line, Int32 Column) b) =>
        a.Line != b.Line ? a.Line.CompareTo(b.Line) : a.Column.CompareTo(b.Column);

    private enum LockScope
    {
        // lock_guard l(m); · m.lock(); — 그 줄이 속한 블록 끝까지
        Enclosing,
        // lock (x) { } · using (...) { } — 뒤따르는 블록 끝까지
        Block,
        // lock (x) Foo(); — 뒤따르는 문장 하나
        Statement,
    }

    // 여는 곳(match 끝)부터 중괄호를 세어, 범위가 끝나는 '}' 또는 같은 깊이에서 close 가 걸린 곳(둘 다 범위 밖 첫 위치)
    private static ((Int32 Line, Int32 Column) End, bool Reached) BlockEnd(string[] lines, Int32 start, Int32 column,
        Regex close)
    {
        var kind = Classify(lines, start, column);
        if (kind == LockScope.Statement)
        {
            return StatementEnd(lines, start, column);
        }
        var depth = 0;
        for (var i = start; i < lines.Length; i++)
        {
            if (BlockEndColumn(lines[i], i == start ? column : 0, close, kind, ref depth) is var k && k >= 0)
            {
                return ((i, k), true);
            }
        }
        return ((lines.Length - 1, Int32.MaxValue), false);
    }

    // 한 줄에서 범위가 끝나는 열. 이 줄에서 끝나지 않으면 -1(중괄호 깊이는 depth 로 다음 줄에 이어 준다).
    private static Int32 BlockEndColumn(string text, Int32 from, Regex close, LockScope kind, ref Int32 depth)
    {
        var closeAt = close.Match(text, from) is { Success: true } cm ? cm.Index : -1;
        for (var k = from; k < text.Length; k++)
        {
            if (k == closeAt && depth == 0)
            {
                return k;
            }
            if (text[k] == '{')
            {
                depth++;
            }
            else if (text[k] == '}' && (--depth < 0 || (kind == LockScope.Block && depth == 0)))
            {
                return k;
            }
        }
        return -1;
    }

    // 여는 곳부터 범위 종류를 정할 때 보는 줄 수
    private const Int32 ClassifyMaxLines = 4;

    // 괄호가 닫혀(깊이 0 이하) 끝난 바로 뒤의 첫 글자로 정한다: '{' 면 블록, ';' 면 둘러싼 블록, 그 밖(이름)이면 문장 하나.
    // 그 전에 ';' 를 만나면 둘러싼 블록. scoped_lock l{m}; 의 '{' 는 괄호가 닫히기 전이라 초기화로 지나간다.
    private static LockScope Classify(string[] lines, Int32 start, Int32 column)
    {
        if (column > 0 && column <= lines[start].Length && lines[start][..column].TrimEnd().EndsWith(';'))
        {
            // m.lock(); 처럼 여는 곳이 이미 문장 끝
            return LockScope.Enclosing;
        }
        var paren = 0;
        var isClosed = false;
        foreach (var ch in CharsFrom(lines, start, column, ClassifyMaxLines).Where(ch => !char.IsWhiteSpace(ch)))
        {
            if (isClosed)
            {
                return ch == '{' ? LockScope.Block : ch == ';' ? LockScope.Enclosing : LockScope.Statement;
            }
            if (ch == ';')
            {
                return LockScope.Enclosing;
            }
            if (ch == '(')
            {
                paren++;
            }
            else if (ch == ')' && --paren <= 0)
            {
                isClosed = true;
            }
        }
        return LockScope.Enclosing;
    }

    // start 줄의 column 부터 최대 maxLines 줄의 글자를 차례로(줄바꿈 없이)
    private static IEnumerable<char> CharsFrom(string[] lines, Int32 start, Int32 column, Int32 maxLines)
    {
        for (var i = start; i < lines.Length && i < start + maxLines; i++)
        {
            for (var k = i == start ? column : 0; k < lines[i].Length; k++)
            {
                yield return lines[i][k];
            }
        }
    }

    private const Int32 StatementMaxLines = 8;

    // 여는 곳 뒤 문장 끝 ';' 까지(최대 8줄)
    private static ((Int32 Line, Int32 Column) End, bool Reached) StatementEnd(string[] lines, Int32 start,
        Int32 column)
    {
        for (var i = start; i < lines.Length && i < start + StatementMaxLines; i++)
        {
            if (lines[i].IndexOf(';', i == start ? column : 0) is var k && k >= 0)
            {
                return ((i, k + 1), true);
            }
        }
        return ((Math.Min(lines.Length - 1, start + StatementMaxLines - 1), Int32.MaxValue), false);
    }
}
