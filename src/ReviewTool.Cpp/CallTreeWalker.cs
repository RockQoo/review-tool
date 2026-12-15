using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ReviewTool.Core;
using ReviewTool.Cpp.Lsp;

namespace ReviewTool.Cpp;

// 진입점에서 호출 트리를 따라 내려가며 그래프를 채운다. 같은 함수는 한 번만 펼친다(여러 진입점이 공유).
//
// clangd 사용 요령(실측):
// - outgoingCalls 는 item 의 data(심볼 ID)로 색인을 조회하므로, item 위치가 헤더 선언이어도 동작한다.
// - 대신 item 의 range 는 이름 토큰뿐이고, 위치가 선언일 때도 있다. 그래서 정의 위치는
//   workspace/symbol 로 다시 찾고, 본문 범위는 FunctionBody 로 소스에서 직접 찾는다.
//
// 파일 나눔: 이 파일은 진입점과 너비 우선 순회, CallTreeWalker.Edges.cs 는 자식 노드·호출 선,
// CallTreeWalker.Nodes.cs 는 노드 만들기와 정의 찾기, CallTreeWalker.MacroBody.cs 는 매크로 본문 훑기,
// CallTreeWalker.SourceText.cs 는 소스 글자 다루기.
internal sealed partial class CallTreeWalker(TargetConfig config, TraceGraph graph, ClangdSession session,
                                             Func<string, bool> filter)
{
    private readonly Dictionary<string, JsonObject> _items = [];
    private readonly Dictionary<string, string> _symbolIds = [];
    // 심볼 ID 를 다른 정의와 나눠 가진 노드(여러 실행 파일의 main 등). 색인이 호출을 합쳐 주므로 제 본문 안 호출만 쓴다.
    private readonly HashSet<string> _sharedSymbols = [];
    // 매크로가 만든 진입점(gtest TEST 등). 색인에 이 함수의 호출이 일부만 남아(실측) outgoingCalls 대신 본문을 직접 훑는다.
    private readonly HashSet<string> _macroBodies = [];
    // 정의 위치(uri|줄|이름) → 한정 이름. 테스트마다 같은 함수를 부르므로 색인 조회를 한 번만 한다. 못 찾은 것은 null.
    private readonly Dictionary<string, string?> _qualifiedNames = new(StringComparer.Ordinal);
    // 정의 위치(파일|줄|열|호출 글자) → 그 함수의 item. 없으면 null(함수가 아닌 이름).
    private readonly Dictionary<string, JsonObject?> _callees = new(StringComparer.OrdinalIgnoreCase);
    // 펼친 노드와 그때의 깊이. 다른 진입점에서 더 얕게 닿으면 남은 깊이만큼 아래를 다시 따라간다
    // (진입점 처리 순서에 따라 결과가 달라지지 않게).
    private readonly Dictionary<string, Int32> _expandedDepths = [];
    private readonly Dictionary<string, List<string>> _children = [];
    private readonly Dictionary<(string, string), TraceEdge> _edges = [];
    private readonly Regex[] _hidePatterns = config.HideCallees.Select(p => new Regex(p)).ToArray();
    private readonly Dictionary<string, string[]> _fileLines = new(StringComparer.OrdinalIgnoreCase);
    // 선언 위치로 받은 item 을 정의 위치로 옮겨야 하는 노드. outgoingCalls 의 fromRanges 는 item 이
    // 가리키는 파일 기준으로만 나오므로, 헤더 선언 item 으로 물으면 호출 위치가 비어 버린다.
    private readonly Dictionary<string, (string Path, Int32 Line0, Int32 Col)> _relocations = [];

    public List<string> Failures { get; } = [];
    public bool HasHitNodeLimit { get; private set; }

    public async Task<string?> ResolveEntryAsync(CppTraceAnalyzer.EntryCandidate candidate, CancellationToken ct)
    {
        if (candidate.Rule.IsMacro)
        {
            return await AddMacroEntryAsync(candidate, ct);
        }
        await session.OpenAsync(candidate.File, ct);
        try
        {
            var itemFields =
                await session.PrepareCallHierarchyAsync(candidate.File, candidate.Line - 1, candidate.Column, ct);
            if (itemFields is null)
            {
                return null;
            }
            AddClassNameToDetail(itemFields, candidate);
            return await AddNodeAsync(itemFields, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Failures.Add($"진입점 해석 실패 {candidate.RelativeFile}:{candidate.Line}: {ex.Message}");
            return null;
        }
        finally
        {
            await session.CloseAsync(candidate.File, ct);
        }
    }

    // prepare 결과에는 detail(한정 이름)이 없어서 정규식으로 잡은 클래스 이름을 붙인다.
    // .cpp 의 "void C::M(...)" 정의 위치에서 받으면 name 이 이미 "C::M" 이다(그때는 붙이지 않는다).
    private static void AddClassNameToDetail(JsonObject item, CppTraceAnalyzer.EntryCandidate candidate)
    {
        if (item["detail"] is null && candidate.ClassName is not null)
        {
            var name = item["name"]!.GetValue<string>();
            item["detail"] = name.Contains("::") ? name : $"{candidate.ClassName}::{name}";
        }
    }

    // 매크로가 만드는 함수(gtest 의 TEST(Suite, Name) 등)는 clangd 에 물어도 답이 없다(실측: 매크로 이름·인자 위치 모두 빈 답,
    // 만들어진 TestBody 는 workspace/symbol 로도 0개). 그래서 노드를 소스에서 직접 만든다: 이름은 정규식이 잡은 Suite::Name,
    // 본문은 매크로 줄 뒤 중괄호. 호출은 WalkAsync 가 BodyCallsAsync 로 본문을 훑어 찾는다.
    private async Task<string?> AddMacroEntryAsync(CppTraceAnalyzer.EntryCandidate candidate, CancellationToken ct)
    {
        var position = new JsonObject { ["line"] = candidate.Line - 1, ["character"] = candidate.Column };
        var item = new JsonObject
        {
            ["name"] = candidate.Method,
            ["detail"] = candidate.ClassName is null ? candidate.Method : $"{candidate.ClassName}::{candidate.Method}",
            ["kind"] = LspSymbolKind.Function,
            ["uri"] = PathUri.ToUri(candidate.File),
            ["range"] = new JsonObject { ["start"] = position.DeepClone(), ["end"] = position.DeepClone() },
            ["selectionRange"] = new JsonObject { ["start"] = position.DeepClone(), ["end"] = position.DeepClone() },
        };
        var id = await AddNodeAsync(item, ct, isMacroDefined: true);
        if (graph.Nodes[id].Stop == StopReason.NoDefinition)
        {
            Failures.Add($"매크로 진입점의 본문을 찾지 못함: {candidate.RelativeFile}:{candidate.Line} {candidate.Method}");
        }
        return id;
    }

    public async Task WalkAsync(string rootId, CancellationToken ct)
    {
        // 너비 우선: 깊이 제한에 걸려도 얕은 쪽이 먼저 다 채워진다.
        var pendingNodes = new Queue<(string Id, Int32 Depth)>();
        pendingNodes.Enqueue((rootId, 0));
        while (pendingNodes.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (id, depth) = pendingNodes.Dequeue();
            var node = graph.Nodes[id];
            if (!TryBeginExpand(id, depth, node, pendingNodes))
            {
                continue;
            }
            var calls = await FetchCallsAsync(id, node, ct);
            if (calls is null)
            {
                continue;
            }
            var skipped = await AddChildrenAsync(id, depth, node, calls, pendingNodes, ct);
            if (skipped > 0)
            {
                node.Stop = StopReason.NodeLimit;
                HasHitNodeLimit = true;
                Failures.Add($"노드 수 제한으로 {node.Name} 의 호출 {skipped}개를 생략함");
            }
        }
    }

    // 이 노드를 지금 펼칠지 정한다. 펼치지 않으면 멈춘 이유를 남기거나, 더 얕게 닿은 경우 아래를 다시 큐에 넣는다.
    private bool TryBeginExpand(string id, Int32 depth, TraceNode node, Queue<(string Id, Int32 Depth)> pendingNodes)
    {
        if (node.Stop is StopReason.External or StopReason.Hidden or StopReason.NoDefinition or StopReason.Failed)
        {
            return false;
        }
        if (depth >= config.MaxDepth)
        {
            if (!_expandedDepths.ContainsKey(id))
            {
                // 다른 진입점에서 더 얕게 닿으면 그때 펼친다
                node.Stop = StopReason.DepthLimit;
            }
            return false;
        }
        if (_expandedDepths.TryGetValue(id, out var seenDepth))
        {
            RequeueIfShallower(id, depth, seenDepth, pendingNodes);
            return false;
        }
        if (graph.Nodes.Count >= config.MaxNodes)
        {
            node.Stop = StopReason.NodeLimit;
            HasHitNodeLimit = true;
            return false;
        }
        _expandedDepths[id] = depth;
        node.Stop = null;
        return true;
    }

    // 이미 펼쳤다. 이번이 더 얕으면 아래쪽을 남은 깊이만큼 다시 따라간다(호출 목록은 이미 있음).
    private void RequeueIfShallower(string id, Int32 depth, Int32 seenDepth,
                                    Queue<(string Id, Int32 Depth)> pendingNodes)
    {
        if (depth < seenDepth)
        {
            _expandedDepths[id] = depth;
            foreach (var child in _children.GetValueOrDefault(id) ?? [])
            {
                pendingNodes.Enqueue((child, depth + 1));
            }
        }
    }

    // 노드의 호출 목록. 실패하면 노드를 실패로 표시하고 null.
    private async Task<JsonArray?> FetchCallsAsync(string id, TraceNode node, CancellationToken ct)
    {
        try
        {
            if (_relocations.Remove(id, out var def))
            {
                await RelocateItemAsync(id, def, ct);
            }
            return _macroBodies.Contains(id) ? await BodyCallsAsync(node, ct)
                                             : await session.OutgoingCallsAsync(_items[id], ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            node.Stop = StopReason.Failed;
            Failures.Add($"호출 조회 실패 {node.Name}: {ex.Message}");
            return null;
        }
    }

    private async Task RelocateItemAsync(string id, (string Path, Int32 Line0, Int32 Col) def, CancellationToken ct)
    {
        var moved = await PrepareAtAsync(def.Path, def.Line0, def.Col, ct);
        if (moved is null)
        {
            return;
        }
        // 정의 위치에서 다시 받은 심볼이 원래 것과 같아야 한다(다른 오버로드로 바뀌면 안 됨)
        var original = _items[id]["data"]?.GetValue<string>();
        var relocated = moved["data"]?.GetValue<string>();
        if (original is not null && relocated is not null && original != relocated)
        {
            Failures.Add($"정의 위치의 심볼이 달라 옮기지 않음: {graph.Nodes[id].Name} ({def.Path}:{def.Line0 + 1})");
            return;
        }
        moved["detail"] ??= _items[id]["detail"]?.DeepClone();
        _items[id] = moved;
    }

    private async Task<JsonObject?> PrepareAtAsync(string path, Int32 line0, Int32 col, CancellationToken ct)
    {
        await session.OpenAsync(path, ct);
        try
        {
            return await session.PrepareCallHierarchyAsync(path, line0, col, ct);
        }
        finally
        {
            await session.CloseAsync(path, ct);
        }
    }
}
