namespace ReviewTool.Core;

// 정의 찾기 결과를 분석 결과(trace.json)와 맞춘다. 분석 결과는 읽기만 한다.
// - 이름: 같은 파일·같은 시작 줄의 분석 노드가 있으면 그 한정 이름으로(검토 기록 열쇠 이름|시그니처와 같아지게)
// - 후보 더하기: 분석기가 소스 텍스트로 추정한 연결(디스패처 → 등록 핸들러, 같은 프로세스 메시지 → 받는 핸들러,
//   가상 함수 → 구현 후보)을 "추정" 표시와 함께 후보로 더한다. 하나로 정해지지 않으면 화면이 고르게 한다(조용히 고르지 않음).
public static class TrailLinks
{
    // 분석 결과에서 이 함수에 해당하는 노드: 이름|시그니처가 같은 것, 없으면 같은 파일·같은 시작 줄
    public static TraceNode? GraphNodeOf(TraceGraph graph, string name, string signature, string file, Int32 startLine)
    {
        TraceNode? byPlace = null;
        foreach (var n in graph.Nodes.Values)
        {
            if (n.Kind == NodeKind.External)
            {
                continue;
            }
            if (signature.Length > 0 && n.Name == name && n.Signature == signature)
            {
                return n;
            }
            if (byPlace is null && startLine > 0 && n.StartLine == startLine &&
                string.Equals(n.File, file, StringComparison.OrdinalIgnoreCase))
            {
                byPlace = n;
            }
        }
        return byPlace;
    }

    public static List<DefinitionTarget> Merge(DefinitionResult result, TraceGraph? graph, TrailNode parent,
                                               Int32 clickedLine, string root, ISourceSpanFinder finder,
                                               Func<string, string[]> readLines)
    {
        var targets = new List<DefinitionTarget>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(DefinitionTarget t)
        {
            if (seenKeys.Add(t.IsExternal ? t.Key : $"{t.File}:{t.StartLine}"))
            {
                targets.Add(t);
            }
        }
        foreach (var t in result.Targets)
        {
            if (graph is not null && !t.IsExternal &&
                GraphNodeOf(graph, t.Name, "", t.File, t.StartLine) is { } same && same.StartLine == t.StartLine)
            {
                t.Name = same.Name;
            }
            Add(t);
        }
        if (graph is null || result.Status != DefinitionStatus.Found)
        {
            return targets;
        }
        AddImplementationCandidates(result, graph, root, finder, readLines, Add);
        AddDispatchCandidates(result, graph, parent, clickedLine, Add);
        return targets;
    }

    // 가상 함수(선언만 있는 메서드)의 구현 후보(분석기 추정)
    private static void AddImplementationCandidates(DefinitionResult result, TraceGraph graph, string root,
                                                    ISourceSpanFinder finder, Func<string, string[]> readLines,
                                                    Action<DefinitionTarget> add)
    {
        foreach (var t in result.Targets.Where(t => !t.IsExternal &&
                                               t.Kind is DefinitionKind.Method or DefinitionKind.Function).ToList())
        {
            var node = GraphNodeOf(graph, t.Name, t.Signature, t.File, t.StartLine);
            foreach (var impl in node?.Implementations ?? [])
            {
                if (FromSource(impl.Name, impl.File, impl.Line, root, finder, readLines) is { } it)
                {
                    it.Via = "구현 후보(추정)";
                    it.IsGuess = true;
                    add(it);
                }
            }
        }
    }

    // 디스패처·메시지: 누른 줄에서 분석기가 등록 핸들러로 이은 선(추정). 함수를 눌렀을 때만.
    private static void AddDispatchCandidates(DefinitionResult result, TraceGraph graph, TrailNode parent,
                                              Int32 clickedLine, Action<DefinitionTarget> add)
    {
        if (!result.Targets.Any(t => t.Kind is DefinitionKind.Method or DefinitionKind.Function) ||
            GraphNodeOf(graph, parent.Name, parent.Signature, parent.File, parent.StartLine) is not { } from)
        {
            return;
        }
        foreach (var e in graph.Edges.Where(e => e.From == from.Id && TraceQueries.IsGuess(e) &&
                                            e.CallSites.Any(s => s.Line == clickedLine)))
        {
            if (graph.Nodes.TryGetValue(e.To, out var handler) && handler.Kind != NodeKind.External)
            {
                var t = TrailSource.FromNode(handler);
                t.Via = $"{TraceQueries.ResolutionText(e.Resolution)}(추정)";
                t.IsGuess = true;
                add(t);
            }
        }
    }

    // 소스의 파일:줄(이름이 있는 줄)로 정의를 만든다
    public static DefinitionTarget? FromSource(string name, string relativeFile, Int32 line, string root,
                                               ISourceSpanFinder finder, Func<string, string[]> readLines)
    {
        var lines = readLines(Path.GetFullPath(Path.Combine(root, relativeFile)));
        if (line < 1 || line > lines.Length)
        {
            return null;
        }
        var col = TrailText.Occurrences(lines[line - 1], TrailText.LastSegment(name)).DefaultIfEmpty(-1).First();
        if (col < 0)
        {
            return null;
        }
        var target = new DefinitionTarget
        {
            Name = name,
            Kind = DefinitionKind.Method,
            File = relativeFile,
            NameLine = line,
            NameColumn = col,
        };
        TrailSource.Fill(target, lines, finder);
        return target;
    }
}
