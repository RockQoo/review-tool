namespace ReviewTool.Core;

// 트레일(8단계): 함수 본문의 한 위치(파일·줄·열)에 있는 이름이 가리키는 정의를 찾는다.
// 언어 어댑터가 구현한다(C++: clangd 를 화면 서버가 따로 띄움, C#: Roslyn). 화면은 이 인터페이스만 안다.
// 분석 결과(trace.json)는 읽지도 바꾸지도 않는다. 분석과 별개로 사람이 누를 때만 묻는다.
public interface IDefinitionResolver : ISourceSpanFinder, IAsyncDisposable
{
    // relativeFile: 대상 루트 기준 상대 경로('/'), line: 1부터, column: 0부터(UTF-16 글자 단위, LSP 기본과 같다)
    Task<DefinitionResult> ResolveAsync(string relativeFile, Int32 line, Int32 column,
                                        CancellationToken cancellationToken);

    // 언어 서버·컴파일이 준비됐는지. false 면 첫 요청이 시작부터 하므로 오래 걸린다(화면이 그렇게 알린다).
    bool IsReady { get; }
}

// 소스 텍스트만으로 이름 위치의 본문(또는 선언) 범위를 찾는다. 언어 서버를 띄우지 않는다.
// 코드가 바뀐 뒤 트레일 노드를 다시 그릴 때(옮겨졌는지·바뀌었는지) 쓴다.
public interface ISourceSpanFinder
{
    // nameLine: 1부터, nameColumn: 0부터. 이름이 아니거나 범위를 못 찾으면 null.
    SourceSpan? SpanAt(IReadOnlyList<string> lines, Int32 nameLine, Int32 nameColumn);
}

// 1부터 세는 줄. HasBody: 본문 중괄호(또는 식 본문)가 있음. 선언만 있는 함수·필드는 false.
public sealed record SourceSpan(Int32 StartLine, Int32 EndLine, bool HasBody);

public enum DefinitionStatus
{
    // Targets 가 하나 이상
    Found,
    // 정의가 없다(매크로·템플릿 인자·키워드 등). Reason 에 이유
    NotFound,
    // 언어 서버 실패·시간 초과·분석 중. Reason 에 이유
    Failed,
}

public enum DefinitionKind
{
    Function,
    Method,
    Constructor,
    Type,
    Field,
    Variable,
    Other,
}

public sealed class DefinitionTarget
{
    // 한정 이름(World::Move). 이름을 못 풀면 짧은 이름
    public string Name { get; set; } = "";
    public DefinitionKind Kind { get; set; }
    // 분석 범위 밖(표준 라이브러리·SDK 헤더·메타데이터)
    public bool IsExternal { get; set; }
    // 범위 안: 루트 기준 상대 경로, 밖: 절대 경로(또는 어셈블리 이름)
    public string File { get; set; } = "";
    // 이름 위치(1부터). 모르면 0
    public Int32 NameLine { get; set; }
    // 0부터
    public Int32 NameColumn { get; set; }
    // 보여 줄 범위(본문 또는 선언). 1부터
    public Int32 StartLine { get; set; }
    public Int32 EndLine { get; set; }
    public bool HasBody { get; set; }
    // CodeFingerprint.Signature(분석기와 같은 방식이라 검토 기록 열쇠와 맞는다)
    public string Signature { get; set; } = "";
    public string BodyHash { get; set; } = "";
    // 어떻게 찾았나: "정의", "구현", "후보", 그리고 분석 결과의 추정 연결("등록 연결(추정)" 등). 후보 목록에 보인다.
    public string Via { get; set; } = "";
    // 소스 텍스트로 추정한 연결(확실하지 않음)
    public bool IsGuess { get; set; }

    public string ShortName => TrailText.LastSegment(Name);

    // 같은 정의인지(후보 목록 중복 제거, 같은 위치에 같은 것을 다시 붙이지 않기)
    public string Key => IsExternal ? $"ext:{Name}|{File}" : $"{File}:{StartLine}|{Name}";
}

public sealed record DefinitionResult(DefinitionStatus Status, IReadOnlyList<DefinitionTarget> Targets,
                                      string Reason = "")
{
    public static DefinitionResult Found(IReadOnlyList<DefinitionTarget> targets) =>
        targets.Count == 0 ? NotFound("정의를 찾지 못함") : new(DefinitionStatus.Found, targets);

    public static DefinitionResult NotFound(string reason) => new(DefinitionStatus.NotFound, [], reason);

    public static DefinitionResult Failed(string reason) => new(DefinitionStatus.Failed, [], reason);
}

// 소스 텍스트로 정의의 보여 줄 범위·지문을 채우는 도우미. 언어별 범위 찾기는 ISourceSpanFinder 가 한다.
public static class TrailSource
{
    // nameLine 의 이름 위치에서 범위를 찾아 target 을 채운다. 범위를 못 찾으면 그 줄 하나.
    public static void Fill(DefinitionTarget target, IReadOnlyList<string> lines, ISourceSpanFinder finder)
    {
        var span = target.NameLine >= 1 && target.NameLine <= lines.Count
            ? finder.SpanAt(lines, target.NameLine, target.NameColumn)
            : null;
        span ??= new SourceSpan(Math.Max(1, target.NameLine), Math.Max(1, target.NameLine), false);
        target.StartLine = span.StartLine;
        target.EndLine = Math.Min(span.EndLine, Math.Max(span.StartLine, lines.Count));
        target.HasBody = span.HasBody;
        var full = Text(lines, target.StartLine, target.EndLine);
        target.Signature = CodeFingerprint.Signature(full);
        target.BodyHash = CodeFingerprint.Body(full);
    }

    public static string Text(IReadOnlyList<string> lines, Int32 startLine, Int32 endLine)
    {
        var start = Math.Max(1, startLine);
        var end = Math.Min(endLine, lines.Count);
        return end < start ? "" : string.Join('\n', Enumerable.Range(start - 1, end - start + 1).Select(i => lines[i]));
    }

    // 분석 결과의 함수 노드를 트레일의 시작점으로(이름 위치는 본문 안에서 짧은 이름을 찾아 정한다)
    public static DefinitionTarget FromNode(TraceNode node)
    {
        var target = new DefinitionTarget
        {
            Name = node.Name,
            Kind = node.Kind switch
            {
                NodeKind.Method => DefinitionKind.Method,
                NodeKind.Constructor => DefinitionKind.Constructor,
                _ => DefinitionKind.Function,
            },
            IsExternal = node.Kind == NodeKind.External,
            File = node.File,
            StartLine = node.StartLine,
            EndLine = node.EndLine,
            HasBody = node.Stop != StopReason.NoDefinition && node.Kind != NodeKind.External,
            Signature = node.Signature,
            BodyHash = node.BodyHash.Length > 0 || node.Kind == NodeKind.External
                ? node.BodyHash
                : CodeFingerprint.Body(node.Code),
            Via = "분석 결과",
        };
        var codeLines = node.Code.Split('\n');
        var (line, col) = TrailText.FindName(codeLines, TrailText.LastSegment(node.Name));
        target.NameLine = line > 0 ? node.StartLine + line - 1 : node.StartLine;
        target.NameColumn = Math.Max(0, col);
        return target;
    }
}
