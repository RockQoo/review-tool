namespace ReviewTool.Core;

public enum TrailState
{
    // 붙일 때와 같은 본문, 같은 자리
    Same,
    // 본문은 같은데 자리(줄)가 옮겨짐
    Moved,
    // 본문 지문이 다름("바뀜")
    Changed,
    // 지금 코드에서 찾지 못함(파일·이름·시그니처가 바뀌었을 수 있음)
    Missing,
    // 범위 밖 정의(따라가지 않음)
    External,
}

// 그릴 때 지금 코드에서 다시 찾은 노드 본문
public sealed record TrailBody(TrailState State, Int32 StartLine, Int32 EndLine, Int32 NameLine, Int32 NameColumn,
                               IReadOnlyList<string> Lines, string Signature, string BodyHash, string Reason = "")
{
    public static TrailBody Of(TrailState state, string reason) => new(state, 0, 0, 0, 0, [], "", "", reason);
}

// 트레일 노드를 지금 코드에서 다시 찾는다. 분석 결과·언어 서버 없이 소스 텍스트만 본다.
// 1) 저장한 이름 위치에서 범위를 찾아 시그니처가 같으면 그 자리
// 2) 아니면 같은 파일에서 같은 이름이 나오는 곳 중 시그니처가 같은 곳(옛 자리에서 가까운 것)
// 3) 못 찾으면 Missing. 본문 지문이 붙일 때와 다르면 Changed.
public static class TrailLocator
{
    // 화면에 그릴 최대 줄 수(넘으면 잘라서 보인다)
    public const Int32 MaxLines = 400;

    // 같은 이름이 나오는 곳 중 시그니처를 맞춰 보는 수(옛 자리에서 가까운 순)
    private const Int32 MaxCandidates = 300;

    public static TrailBody Locate(TrailNode node, string root, ISourceSpanFinder finder,
                                   Func<string, string[]> readLines)
    {
        if (node.IsExternal)
        {
            return TrailBody.Of(TrailState.External, "분석 범위 밖 정의라 따라가지 않습니다");
        }
        if (node.File.Length == 0)
        {
            return TrailBody.Of(TrailState.Missing, "파일을 모릅니다");
        }
        var lines = readLines(Path.GetFullPath(Path.Combine(root, node.File)));
        if (lines.Length == 0)
        {
            return TrailBody.Of(TrailState.Missing, $"파일이 없거나 비었습니다: {node.File}");
        }
        var shortName = node.ShortName;
        if (AtSavedPlace(node, lines, finder, shortName) is { } here)
        {
            return here;
        }
        var candidates = NameOccurrences(lines, shortName);
        if (MovedPlace(node, lines, finder, candidates) is { } found)
        {
            return found;
        }
        return candidates.Count == 0 && NamelessPlace(node, lines, finder) is { } nameless
            ? nameless
            : TrailBody.Of(TrailState.Missing, MissingReason(node, shortName, candidates.Count));
    }

    private static string MissingReason(TrailNode node, string shortName, Int32 candidateCount) =>
        candidateCount == 0 ? $"{node.File} 에 {shortName} 이(가) 없습니다(이름이 바뀌었거나 옮겨졌을 수 있음)"
                            : $"{node.File} 에서 같은 시그니처를 찾지 못했습니다(시그니처가 바뀌었을 수 있음)";

    // 1) 저장한 이름 위치
    private static TrailBody? AtSavedPlace(TrailNode node, string[] lines, ISourceSpanFinder finder, string shortName)
    {
        if (node.NameLine >= 1 && node.NameLine <= lines.Length &&
            TrailText.Occurrences(lines[node.NameLine - 1], shortName).Contains(node.NameColumn) &&
            Try(node, lines, finder, node.NameLine, node.NameColumn) is { } here && here.Signature == node.Signature)
        {
            return here with { State = here.BodyHash == node.BodyHash ? TrailState.Same : TrailState.Changed };
        }
        return null;
    }

    private static List<(Int32 Line, Int32 Col)> NameOccurrences(string[] lines, string shortName)
    {
        var candidates = new List<(Int32 Line, Int32 Col)>();
        for (var i = 0; i < lines.Length; i++)
        {
            foreach (var col in TrailText.Occurrences(lines[i], shortName))
            {
                candidates.Add((i + 1, col));
            }
        }
        return candidates;
    }

    // 2) 같은 이름이 나오는 곳에서 시그니처가 같은 곳(옛 자리에서 가까운 순)
    private static TrailBody? MovedPlace(TrailNode node, string[] lines, ISourceSpanFinder finder,
                                         List<(Int32 Line, Int32 Col)> candidates)
    {
        foreach (var (line, col) in candidates.OrderBy(c => Math.Abs(c.Line - node.NameLine)).Take(MaxCandidates))
        {
            if (Try(node, lines, finder, line, col) is { } found && found.Signature == node.Signature)
            {
                return found with { State = found.BodyHash == node.BodyHash ? TrailState.Moved : TrailState.Changed };
            }
        }
        return null;
    }

    // 3) 이름이 파일에 없는 본문(C# 최상위 문 Main: 노드 이름은 Main 이지만 소스에는 없다). 저장한 자리를 품은 본문을
    //    언어 어댑터가 준다(최상위 문은 형식 선언 밖이면 어느 자리든 같은 범위). 시그니처가 같아야 하고, 시작 줄이 다르면 옮겨짐.
    private static TrailBody? NamelessPlace(TrailNode node, string[] lines, ISourceSpanFinder finder)
    {
        var line = Math.Clamp(node.NameLine, 1, lines.Length);
        if (Try(node, lines, finder, line, node.NameColumn) is not { } here || here.Signature != node.Signature)
        {
            return null;
        }
        var state = here.BodyHash != node.BodyHash ? TrailState.Changed
            : here.StartLine == node.StartLine ? TrailState.Same
            : TrailState.Moved;
        return here with { State = state };
    }

    private static TrailBody? Try(TrailNode node, string[] lines, ISourceSpanFinder finder, Int32 nameLine,
                                  Int32 nameCol)
    {
        var span = finder.SpanAt(lines, nameLine, nameCol);
        if (span is null || span.HasBody != node.HasBody)
        {
            return null;
        }
        var end = Math.Min(span.EndLine, lines.Length);
        var full = TrailSource.Text(lines, span.StartLine, end);
        var shownLines = lines.Skip(span.StartLine - 1).Take(Math.Min(end - span.StartLine + 1, MaxLines)).ToList();
        return new TrailBody(TrailState.Same, span.StartLine, end, nameLine, nameCol, shownLines,
                             CodeFingerprint.Signature(full), CodeFingerprint.Body(full));
    }
}
