using System.Text.RegularExpressions;

namespace ReviewTool.Core;

// 함수 본문의 줄 단위 전후 비교(최장 공통 부분열). 코드 칸에서 "바뀐 줄 보기"에 쓴다.
// 줄을 맞출 때는 앞뒤 공백과 연속 공백을 무시한다(들여쓰기만 바뀐 줄은 같은 줄로 본다). 보여 주는 글자는 원래 줄이다.
public static partial class LineDiff
{
    public enum Op { Same, Added, Removed }

    // Before/After: 그 줄의 파일 줄 번호(없는 쪽은 null)
    public sealed record Line(Op Op, string Text, Int32? Before, Int32? After);

    // 줄이 너무 많으면(분석 결과의 코드는 보통 200줄에서 잘려 있다) 표가 커지지 않게 앞에서 자른다
    public const Int32 MaxLines = 600;

    public static List<Line> Compare(IReadOnlyList<string> beforeLines, Int32 beforeStart,
                                     IReadOnlyList<string> afterLines,
                                     Int32 afterStart)
    {
        var oldLines = beforeLines.Take(MaxLines).ToList();
        var newLines = afterLines.Take(MaxLines).ToList();
        var oldKeys = oldLines.Select(Key).ToArray();
        var newKeys = newLines.Select(Key).ToArray();
        var diffLines = Align(oldLines, newLines, oldKeys, newKeys, beforeStart, afterStart);
        MoveRemovedBeforeAdded(diffLines);
        return diffLines;
    }

    // 최장 공통 부분열을 따라 같은 줄·더한 줄·지운 줄을 차례로 늘어놓는다
    private static List<Line> Align(List<string> oldLines, List<string> newLines, string[] oldKeys, string[] newKeys,
                                    Int32 beforeStart, Int32 afterStart)
    {
        var lcs = LcsTable(oldKeys, newKeys);
        var diffLines = new List<Line>(Math.Max(oldLines.Count, newLines.Count));
        Int32 x = 0, y = 0;
        while (x < oldKeys.Length || y < newKeys.Length)
        {
            if (x < oldKeys.Length && y < newKeys.Length && oldKeys[x] == newKeys[y])
            {
                diffLines.Add(new Line(Op.Same, newLines[y], beforeStart + x, afterStart + y));
                x++;
                y++;
            }
            else if (y < newKeys.Length && (x >= oldKeys.Length || lcs[x, y + 1] >= lcs[x + 1, y]))
            {
                diffLines.Add(new Line(Op.Added, newLines[y], null, afterStart + y));
                y++;
            }
            else
            {
                diffLines.Add(new Line(Op.Removed, oldLines[x], beforeStart + x, null));
                x++;
            }
        }
        return diffLines;
    }

    // lcs[i, j] = a[i..], b[j..] 의 최장 공통 부분열 길이
    private static Int32[,] LcsTable(string[] oldKeys, string[] newKeys)
    {
        var lcs = new Int32[oldKeys.Length + 1, newKeys.Length + 1];
        for (var i = oldKeys.Length - 1; i >= 0; i--)
        {
            for (var j = newKeys.Length - 1; j >= 0; j--)
            {
                lcs[i, j] = oldKeys[i] == newKeys[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
            }
        }
        return lcs;
    }

    // 같은 자리에서 지운 줄이 더한 줄보다 먼저 보이게(읽기 쉬운 순서: - 다음 +)
    private static void MoveRemovedBeforeAdded(List<Line> diffLines)
    {
        for (var i = 1; i < diffLines.Count; i++)
        {
            var j = i;
            while (j > 0 && diffLines[j].Op == Op.Removed && diffLines[j - 1].Op == Op.Added)
            {
                (diffLines[j - 1], diffLines[j]) = (diffLines[j], diffLines[j - 1]);
                j--;
            }
        }
    }

    public static (Int32 Added, Int32 Removed) Count(IEnumerable<Line> lines)
    {
        var allLines = lines.ToList();
        return (allLines.Count(l => l.Op == Op.Added), allLines.Count(l => l.Op == Op.Removed));
    }

    private static string Key(string line) => Spaces().Replace(line.Trim(), " ");

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
