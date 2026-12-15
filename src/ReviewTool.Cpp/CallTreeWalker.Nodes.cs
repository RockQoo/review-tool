using System.Text.Json.Nodes;
using ReviewTool.Core;
using ReviewTool.Cpp.Lsp;

namespace ReviewTool.Cpp;

// clangd item 으로 그래프 노드를 만들고, 선언 위치로 받은 item 의 정의를 찾는다.
internal sealed partial class CallTreeWalker
{
    // clangd item 에서 읽은 이름·심볼·위치.
    private sealed record ItemInfo(string Name, string Qualified, string? Symbol, string Path, Int32 Line0, Int32 Col)
    {
        public static ItemInfo From(JsonObject item)
        {
            var name = item["name"]!.GetValue<string>();
            var qualified = item["detail"]?.GetValue<string>() is { Length: > 0 } d ? d : name;
            var symbol = item["data"]?.GetValue<string>();
            var path = PathUri.ToPath(item["uri"]!.GetValue<string>());
            var sel = (item["selectionRange"] ?? item["range"])!["start"]!;
            var line0 = sel["line"]!.GetValue<Int32>();
            var col = sel["character"]!.GetValue<Int32>();
            return new ItemInfo(name, qualified, symbol, path, line0, col);
        }
    }

    // macroDefined: 매크로가 만든 진입점. 심볼 ID 를 같은 매크로의 다른 함수와 나눠 가지므로 위치(파일:줄)로 노드를 가르고
    // 제 본문 안 호출만 쓴다(_sharedSymbols). 심볼 → 노드 표에는 넣지 않는다(다른 함수가 이 노드로 합쳐지지 않게).
    private async Task<string> AddNodeAsync(JsonObject itemFields, CancellationToken ct, bool isMacroDefined = false)
    {
        var info = ItemInfo.From(itemFields);
        var isInside = IsInside(info.Path, out var rel);

        var shouldSplit = isMacroDefined;
        if (!isMacroDefined && info.Symbol is not null && _symbolIds.TryGetValue(info.Symbol, out var known))
        {
            if (IsSameDefinition(known, info, isInside, rel))
            {
                return known;
            }
            shouldSplit = true;
            _sharedSymbols.Add(known);
        }

        var id = NodeIdOf(info, rel, isInside, isMacroDefined, shouldSplit);
        MarkSpecialNode(id, isMacroDefined, shouldSplit);
        if (graph.Nodes.ContainsKey(id))
        {
            return id;
        }
        await CreateNodeAsync(itemFields, id, info, isInside, rel, isMacroDefined, shouldSplit, ct);
        return id;
    }

    // 심볼을 나눠 가진 노드와 매크로 본문 노드를 표시한다.
    private void MarkSpecialNode(string id, bool isMacroDefined, bool shouldSplit)
    {
        // 매크로 노드는 BodyCallsAsync 가 처음부터 제 본문 호출만 만들므로 공유 심볼 후처리(간선 전체 재검색)에 넣지 않는다
        if (shouldSplit && !isMacroDefined)
        {
            _sharedSymbols.Add(id);
        }
        if (isMacroDefined)
        {
            _macroBodies.Add(id);
        }
    }

    // 이미 아는 심볼 ID 의 노드가 이 item 과 같은 함수인가. 프로세스마다 있는 main 처럼 다른 파일에 정의가 또 있으면
    // 심볼 ID 가 같아도 다른 함수다.
    private bool IsSameDefinition(string known, ItemInfo info, bool isInside, string rel)
    {
        var first = graph.Nodes[known];
        return !isInside || first.Kind == NodeKind.External ||
               string.Equals(first.File, rel, StringComparison.OrdinalIgnoreCase) ||
               !FunctionBody.Find(ReadLines(info.Path), info.Line0, info.Col).HasBody;
    }

    // 범위 밖 함수는 템플릿 인스턴스마다 심볼이 달라 같은 이름이 줄줄이 생긴다. 이름 하나로 합친다.
    private static string NodeIdOf(ItemInfo info, string rel, bool isInside, bool isMacroDefined, bool shouldSplit) =>
        !isInside ? $"ext:{info.Qualified}"
        : isMacroDefined ? $"{info.Qualified}@{rel}:{info.Line0 + 1}"
        : shouldSplit ? $"{info.Qualified}@{info.Symbol}@{rel}"
        : info.Symbol is not null ? $"{info.Qualified}@{info.Symbol}"
        : $"{info.Qualified}@{rel}:{info.Line0 + 1}";

    private async Task CreateNodeAsync(JsonObject itemFields, string id, ItemInfo info, bool isInside, string rel,
                                       bool isMacroDefined, bool shouldSplit, CancellationToken ct)
    {
        var node = new TraceNode
        {
            Id = id,
            Name = info.Qualified,
            Kind = KindOf(itemFields),
        };

        if (!isInside)
        {
            node.Kind = NodeKind.External;
            node.File = info.Path;
            node.StartLine = node.EndLine = info.Line0 + 1;
            node.Stop = StopReason.External;
        }
        else
        {
            await FillInsideNodeAsync(node, id, info, rel, isMacroDefined, ct);
        }

        graph.Nodes[id] = node;
        _items[id] = itemFields;
        if (info.Symbol is not null && !shouldSplit)
        {
            _symbolIds[info.Symbol] = id;
        }
    }

    // 범위 안 함수 노드의 파일·본문 범위·코드·지문·멈춤 이유를 채운다.
    private async Task FillInsideNodeAsync(TraceNode node, string id, ItemInfo info, string rel, bool isMacroDefined,
                                           CancellationToken ct)
    {
        var path = info.Path;
        var body = FunctionBody.Find(ReadLines(path), info.Line0, info.Col);
        // 선언 위치였다 → 색인에서 정의를 찾는다(매크로 진입점은 색인에 없으므로 찾지 않는다)
        if (!body.HasBody && !isMacroDefined && await DefinitionBodyAsync(id, info, ct) is { } moved)
        {
            (path, rel, body) = moved;
        }
        node.File = rel;
        node.StartLine = body.StartLine;
        node.EndLine = body.EndLine;
        FillCode(node, ReadLines(path), body);
        if (!body.HasBody)
        {
            node.Stop = StopReason.NoDefinition;
        }
        if (_hidePatterns.Any(r => r.IsMatch(info.Qualified)))
        {
            node.Stop = StopReason.Hidden;
        }
    }

    // 선언 item 의 정의를 색인에서 찾아, 범위 안이고 본문이 있으면 그 위치·본문(나중에 item 도 옮기도록 기록). 없으면 null.
    private async Task<(string Path, string Rel, FunctionBody.Span Body)?> DefinitionBodyAsync(
        string id, ItemInfo info, CancellationToken ct)
    {
        var def = await FindDefinitionAsync(info.Name, info.Qualified, (info.Path, info.Line0, info.Col), ct);
        if (def is null || !IsInside(def.Value.Path, out var defRel))
        {
            return null;
        }
        var defBody = FunctionBody.Find(ReadLines(def.Value.Path), def.Value.Line0, def.Value.Col);
        if (!defBody.HasBody)
        {
            return null;
        }
        _relocations[id] = def.Value;
        return (def.Value.Path, defRel, defBody);
    }

    // 본문 코드(설정의 최대 줄 수까지)와 시그니처·본문 지문(잘리기 전 전체 기준)을 채운다.
    private void FillCode(TraceNode node, string[] lines, FunctionBody.Span body)
    {
        var count = Math.Max(0, Math.Min(body.EndLine, lines.Length) - body.StartLine + 1);
        var take = Math.Min(count, config.MaxCodeLines);
        node.Code = string.Join('\n', lines.Skip(body.StartLine - 1).Take(take));
        node.IsCodeTruncated = take < count;
        var full = node.IsCodeTruncated ? string.Join('\n', lines.Skip(body.StartLine - 1).Take(count)) : node.Code;
        node.Signature = CodeFingerprint.Signature(full);
        node.BodyHash = CodeFingerprint.Body(full);
    }

    // 이름으로 색인을 찾으면 같은 이름의 오버로드·다른 클래스가 섞여 나온다. 범위가 맞는 후보가 하나면 그것을,
    // 여럿이면 선언과 매개변수 타입이 같은 후보 하나만 쓴다. 못 가르면 쓰지 않는다(진단에 남김).
    private async Task<(string Path, Int32 Line0, Int32 Col)?> FindDefinitionAsync(
        string name, string qualified, (string Path, Int32 Line0, Int32 Col) declaration, CancellationToken ct)
    {
        JsonArray symbols;
        try
        {
            symbols = await session.WorkspaceSymbolAsync(qualified, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Failures.Add($"정의 검색 실패 {qualified}: {ex.Message}");
            return null;
        }
        var candidates = DefinitionCandidates(symbols, name, qualified);
        if (candidates.Count <= 1)
        {
            return candidates.Count == 1 ? candidates[0] : null;
        }
        if (PickByParameters(candidates, declaration) is { } picked)
        {
            return picked;
        }
        Failures.Add($"정의 후보가 {candidates.Count}개라 고르지 못함(오버로드?): {qualified}");
        return null;
    }

    // 이름이 같고 범위(소속)가 맞는 색인 심볼의 위치들.
    private static List<(string Path, Int32 Line0, Int32 Col)> DefinitionCandidates(JsonArray symbols, string name,
                                                                                     string qualified)
    {
        var container = qualified.Contains("::")
            ? qualified[..qualified.LastIndexOf("::", StringComparison.Ordinal)]
            : "";
        var candidates = new List<(string Path, Int32 Line0, Int32 Col)>();
        foreach (var s in symbols.OfType<JsonObject>())
        {
            if (s["name"]?.GetValue<string>() != name ||
                !IsSameScope(container, s["containerName"]?.GetValue<string>() ?? ""))
            {
                continue;
            }
            var loc = s["location"]!;
            var start = loc["range"]!["start"]!;
            candidates.Add(
                (PathUri.ToPath(loc["uri"]!.GetValue<string>()), start["line"]!.GetValue<Int32>(),
                 start["character"]!.GetValue<Int32>()));
        }
        return candidates;
    }

    // 오버로드는 매개변수 목록(소스 텍스트)으로 가른다. clangd 에 파일을 열어 심볼 ID 로 확인하는 방법은 쓰지 않는다:
    // 연 파일의 동적 색인이 헤더 인라인 함수의 호출 기록을 가려 outgoingCalls 가 비는 것을 실측했다.
    private (string Path, Int32 Line0, Int32 Col)? PickByParameters(
        List<(string Path, Int32 Line0, Int32 Col)> candidates, (string Path, Int32 Line0, Int32 Col) declaration)
    {
        var wantedTypes = FunctionBody.ParameterTypes(ReadLines(declaration.Path), declaration.Line0, declaration.Col);
        if (wantedTypes is null)
        {
            return null;
        }
        var matches = candidates
            .Where(c => IsInside(c.Path, out _) &&
                        FunctionBody.ParameterTypes(ReadLines(c.Path), c.Line0, c.Col) is { } candidateTypes &&
                        candidateTypes.SequenceEqual(wantedTypes))
            .ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    // 범위 이름 비교. "A::B" 와 "B" 는 같은 것으로 보지만, 빈 범위는 빈 범위끼리만 같다.
    internal static bool IsSameScope(string expected, string actual)
    {
        if (expected.Length == 0 || actual.Length == 0)
        {
            return expected.Length == actual.Length;
        }
        return expected == actual ||
               expected.EndsWith("::" + actual, StringComparison.Ordinal) ||
               actual.EndsWith("::" + expected, StringComparison.Ordinal);
    }

    private bool IsInside(string path, out string rel)
    {
        rel = Path.GetRelativePath(config.Root, path).Replace('\\', '/');
        return !rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel) && filter(rel) &&
               !CompileDatabase.IsBuildOutput(rel);
    }

    private string[] ReadLines(string path)
    {
        if (!_fileLines.TryGetValue(path, out var lines))
        {
            lines = File.Exists(path) ? File.ReadAllLines(path) : [];
            _fileLines[path] = lines;
        }
        return lines;
    }

    private static NodeKind KindOf(JsonObject item) => item["kind"]?.GetValue<Int32>() switch
    {
        LspSymbolKind.Method => NodeKind.Method,
        LspSymbolKind.Constructor => NodeKind.Constructor,
        _ => NodeKind.Function,
    };
}
