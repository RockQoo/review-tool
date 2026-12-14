using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ReviewTool.Core;
using ReviewTool.Cpp.Lsp;

namespace ReviewTool.Cpp;

// 매크로가 만든 함수(gtest TEST 등)의 본문을 직접 훑어 호출 목록을 만든다.
internal sealed partial class CallTreeWalker
{
    // 매크로가 만든 함수의 호출 목록. 매크로 함수는 색인에 호출이 일부만 남고 이름으로도 찾을 수 없다(실측: gtest TEST 본문에서
    // 33개 중 본문 안 호출 3개, workspace/symbol 로 TestBody 0개). 본문은 진짜 코드라 호출 이름 위치를 물으면 잘 풀리므로,
    // 호출처럼 보이는 위치마다 clangd 에 그 자리의 함수를 물어 outgoingCalls 와 같은 모양({to, fromRanges})으로 만든다.
    private async Task<JsonArray> BodyCallsAsync(TraceNode node, CancellationToken ct)
    {
        // 정의 위치(PathUri.ToPath)와 같은 모양으로 맞춘다. 구분자가 섞이면 같은 파일을 다른 파일로 보고 열린 문서를 닫아 버린다.
        var path = Path.GetFullPath(Path.Combine(config.Root, node.File));
        var lines = ReadLines(path);
        var mergedCalls = new JsonArray();
        var calleeCalls = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        await session.OpenAsync(path, ct);
        try
        {
            foreach (var (line, code) in BodyLines(lines, node.StartLine, node.EndLine))
            {
                foreach (Match m in s_callSite.Matches(code))
                {
                    var at = m.Groups["at"];
                    if (s_nonCallNames.Contains(at.Value) || s_macroName.IsMatch(at.Value))
                    {
                        continue;
                    }
                    await AddBodyCallAsync(path, line, at, mergedCalls, calleeCalls, ct);
                }
            }
        }
        finally
        {
            await session.CloseAsync(path, ct);
        }
        return mergedCalls;
    }

    // 본문 한 위치(at)의 호출을 같은 함수끼리 묶어 호출 목록에 더한다.
    private async Task AddBodyCallAsync(string path, Int32 line, Group at, JsonArray mergedCalls,
                                        Dictionary<string, JsonObject> calleeCalls, CancellationToken ct)
    {
        var item = await CalleeAtAsync(path, line - 1, at.Index, at.Value, ct);
        if (item is null)
        {
            return;
        }
        await QualifyAsync(item, ct);
        // 심볼 ID 가 없는 item(범위 밖 합성)은 정의 위치까지 넣어 가른다. 같은 헤더의 left::Send / right::Send 가
        // 이름만으로 합쳐지지 않게. 범위 밖 노드를 한정 이름으로 합치는 것은 AddNodeAsync 가 한다.
        var start = (item["selectionRange"] ?? item["range"])?["start"];
        var key = item["data"]?.GetValue<string>() ??
                  $"{item["uri"]}|{start?["line"]}|{start?["character"]}|{item["name"]}";
        if (!calleeCalls.TryGetValue(key, out var call))
        {
            // 응답 배열에 붙어 있는 노드라 복사해서 넣는다(JsonNode 는 부모를 하나만 가진다)
            call = new JsonObject { ["to"] = item.DeepClone(), ["fromRanges"] = new JsonArray() };
            calleeCalls[key] = call;
            mergedCalls.Add(call);
        }
        call["fromRanges"]!.AsArray().Add(new JsonObject
        {
            ["start"] = new JsonObject { ["line"] = line - 1, ["character"] = at.Index },
            ["end"] = new JsonObject { ["line"] = line - 1, ["character"] = at.Index + at.Length },
        });
    }

    // 본문의 한 위치가 부르는 함수의 item. 호출 위치에서 바로 prepare 하면 연산자(<<)는 빈 답이고, 멤버 함수는 헤더 선언을 줘서
    // 소속을 가리기 어렵다(실측). 그래서 정의로 이동한 뒤 정의 위치에서 묻는다(색인 심볼 위치와 같아져 소속을 정확히 붙인다).
    // 범위 밖(표준 라이브러리 등) 정의는 그 헤더를 열지 않고 위치만으로 item 을 만든다(큰 헤더를 열면 느리다).
    private async Task<JsonObject?> CalleeAtAsync(string path, Int32 line0, Int32 col, string token,
                                                  CancellationToken ct)
    {
        var def = await session.DefinitionAsync(path, line0, col, ct);
        if (def is null)
        {
            return null;
        }
        // 테스트마다 같은 함수를 부른다. 정의 위치마다 한 번만 묻는다(정의 파일을 열 때마다 clangd 가 다시 해석해 느리다).
        var cacheKey = $"{def.Value.Path}|{def.Value.Line0}|{def.Value.Col}|{token}";
        if (_callees.TryGetValue(cacheKey, out var cached))
        {
            return cached?.DeepClone() as JsonObject;
        }
        var resolved = await ResolveCalleeAsync(path, def.Value, token, ct);
        _callees[cacheKey] = resolved?.DeepClone() as JsonObject;
        return resolved;
    }

    private async Task<JsonObject?> ResolveCalleeAsync(string path, (string Path, Int32 Line0, Int32 Col) def,
                                                       string token, CancellationToken ct)
    {
        if (!IsInside(def.Path, out _))
        {
            var at = new JsonObject { ["line"] = def.Line0, ["character"] = def.Col };
            var name = token is "<<" or ">>" ? $"operator{token}" : token;
            return new JsonObject
            {
                ["name"] = name,
                ["kind"] = LspSymbolKind.Function,
                ["uri"] = PathUri.ToUri(def.Path),
                ["range"] = new JsonObject { ["start"] = at.DeepClone(), ["end"] = at.DeepClone() },
                ["selectionRange"] = new JsonObject { ["start"] = at.DeepClone(), ["end"] = at.DeepClone() },
            };
        }
        // 이미 열려 있는 본문 파일이면 닫지 않도록 바로 묻는다
        return string.Equals(def.Path, path, StringComparison.OrdinalIgnoreCase)
            ? await session.PrepareCallHierarchyAsync(path, def.Line0, def.Col, ct)
            : await PrepareAtAsync(def.Path, def.Line0, def.Col, ct);
    }

    // prepare 결과에는 한정 이름(detail)이 없다. 같은 이름의 색인 심볼 중 위치가 같은 것의 소속(containerName)을 붙인다.
    // 못 찾으면 그대로 둔다(이름만 보이고, 같은 심볼이 다른 경로로 먼저 들어왔으면 그 노드로 합쳐진다).
    private async Task QualifyAsync(JsonObject item, CancellationToken ct)
    {
        if (item["detail"] is not null)
        {
            return;
        }
        var name = item["name"]!.GetValue<string>();
        var uri = item["uri"]!.GetValue<string>();
        var line = (item["selectionRange"] ?? item["range"])!["start"]!["line"]!.GetValue<Int32>();
        var key = $"{uri}|{line}|{name}";
        if (TryApplyCachedName(item, key))
        {
            return;
        }
        _qualifiedNames[key] = null;
        try
        {
            var symbols = await session.WorkspaceSymbolAsync(name, ct);
            if (ContainerAt(symbols, name, uri, line) is { } container)
            {
                item["detail"] = _qualifiedNames[key] = $"{container}::{name}";
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Failures.Add($"한정 이름 조회 실패 {name}: {ex.Message}");
        }
    }

    // 전에 물어본 위치면 그 결과(찾았으면 한정 이름)를 붙이고 true.
    private bool TryApplyCachedName(JsonObject item, string key)
    {
        if (!_qualifiedNames.TryGetValue(key, out var cached))
        {
            return false;
        }
        if (cached is not null)
        {
            item["detail"] = cached;
        }
        return true;
    }

    // 이름과 위치(uri, 줄)가 같은 첫 색인 심볼의 소속 이름. 없으면 null.
    private static string? ContainerAt(JsonArray symbols, string name, string uri, Int32 line)
    {
        foreach (var s in symbols.OfType<JsonObject>())
        {
            if (s["name"]?.GetValue<string>() == name && s["location"]?["uri"]?.GetValue<string>() == uri &&
                s["location"]?["range"]?["start"]?["line"]?.GetValue<Int32>() == line &&
                s["containerName"]?.GetValue<string>() is { Length: > 0 } container)
            {
                return container;
            }
        }
        return null;
    }
}
