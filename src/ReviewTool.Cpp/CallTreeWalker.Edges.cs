using System.Text.Json.Nodes;
using ReviewTool.Core;

namespace ReviewTool.Cpp;

// 호출 목록으로 자식 노드와 호출 선(간선)을 만들고, 공유 심볼 노드의 본문 밖 선을 걷어 낸다.
internal sealed partial class CallTreeWalker
{
    // 호출마다 자식 노드와 선을 만들고 큐에 넣는다. 노드 상한으로 건너뛴 호출 수를 돌려준다.
    private async Task<Int32> AddChildrenAsync(string id, Int32 depth, TraceNode node, JsonArray calls,
                                               Queue<(string Id, Int32 Depth)> pendingNodes, CancellationToken ct)
    {
        var orderedCalls = OrderBySourcePosition(calls);
        var kids = _children[id] = [];
        var skipped = 0;
        foreach (var call in orderedCalls)
        {
            if (call["to"] is not JsonObject calleeFields || (_sharedSymbols.Contains(id) && !IsInBody(call, node)))
            {
                continue;
            }
            // 노드 상한은 새 노드를 실제로 만들 때 검사한다(이미 있는 함수로 가는 선은 그대로 잇는다)
            if (!IsKnown(calleeFields) && graph.Nodes.Count >= config.MaxNodes)
            {
                skipped++;
                continue;
            }
            var childId = await AddNodeAsync(calleeFields, ct);
            if (!kids.Contains(childId))
            {
                kids.Add(childId);
            }
            AddCallSites(GetEdge(id, childId), call, node);
            pendingNodes.Enqueue((childId, depth + 1));
        }
        return skipped;
    }

    // 소스 순서대로 보이도록 첫 호출 위치로 정렬
    private static List<JsonObject> OrderBySourcePosition(JsonArray calls) =>
        calls.OfType<JsonObject>()
            .Select(callFields => (Call: callFields, First: FirstRange(callFields)))
            .OrderBy(c => c.First.Line).ThenBy(c => c.First.Character)
            .Select(c => c.Call)
            .ToList();

    private static void AddCallSites(TraceEdge edge, JsonObject call, TraceNode node)
    {
        foreach (var range in call["fromRanges"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            var start = range["start"]!;
            var site = new SourceRef
            {
                // fromRanges 는 호출하는 쪽 본문(정의 파일) 기준이다
                File = node.File,
                Line = start["line"]!.GetValue<Int32>() + 1,
                Column = start["character"]!.GetValue<Int32>(),
            };
            if (!edge.CallSites.Any(s => s.Line == site.Line && s.Column == site.Column))
            {
                edge.CallSites.Add(site);
            }
        }
    }

    private bool IsKnown(JsonObject item)
    {
        var symbol = item["data"]?.GetValue<string>();
        if (symbol is not null && _symbolIds.ContainsKey(symbol))
        {
            return true;
        }
        var path = PathUri.ToPath(item["uri"]!.GetValue<string>());
        var qualified = item["detail"]?.GetValue<string>() is { Length: > 0 } d ? d : item["name"]!.GetValue<string>();
        return !IsInside(path, out _) && graph.Nodes.ContainsKey($"ext:{qualified}");
    }

    // 심볼을 나눠 가진 노드 중 먼저 펼친 쪽은 그때 아직 몰랐으므로, 다 끝난 뒤 제 본문 밖 호출을 걷어 낸다.
    public Int32 PruneSharedSymbols()
    {
        var removed = 0;
        foreach (var id in _sharedSymbols)
        {
            var node = graph.Nodes[id];
            foreach (var edge in graph.Edges.Where(e => e.From == id).ToList())
            {
                edge.CallSites.RemoveAll(s => s.Line < node.StartLine || s.Line > node.EndLine);
                if (edge.CallSites.Count == 0)
                {
                    graph.Edges.Remove(edge);
                    _edges.Remove((edge.From, edge.To));
                    removed++;
                }
            }
        }
        return removed;
    }

    private static bool IsInBody(JsonObject call, TraceNode node) =>
        call["fromRanges"]?.AsArray().OfType<JsonObject>().Any(r =>
            r["start"]?["line"]?.GetValue<Int32>() + 1 is { } l && l >= node.StartLine && l <= node.EndLine) == true;

    private static (Int32 Line, Int32 Character) FirstRange(JsonObject call)
    {
        var start = call["fromRanges"]?.AsArray().FirstOrDefault()?["start"];
        return start is null
            ? (Int32.MaxValue, 0)
            : (start["line"]!.GetValue<Int32>(), start["character"]!.GetValue<Int32>());
    }

    private TraceEdge GetEdge(string from, string to)
    {
        if (!_edges.TryGetValue((from, to), out var edge))
        {
            edge = new TraceEdge { From = from, To = to };
            _edges[(from, to)] = edge;
            graph.Edges.Add(edge);
        }
        return edge;
    }
}
