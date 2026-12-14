using System.Text.Json;

namespace ReviewTool.Core;

public enum AiEventKind
{
    // 답 글자(이어 붙인다)
    Text,
    // AI 가 도구를 씀(파일 읽기 등). 진행 표시용
    Tool,
    Done,
    Error,
}

public sealed record AiEvent(AiEventKind Kind, string Text);

// AI CLI 의 JSON 줄 출력을 화면용 이벤트로. 모르는 줄은 무시한다(CLI 버전이 바뀌어도 깨지지 않게).
public static class AiStreamParser
{
    // claude -p --output-format stream-json --verbose --include-partial-messages
    public static IEnumerable<AiEvent> ParseClaude(string line)
    {
        if (!TryParse(line, out var root))
        {
            yield break;
        }
        var events = Str(root, "type") switch
        {
            "stream_event" => ClaudeTextDelta(root),
            "assistant" => ClaudeToolUses(root),
            "result" => [ClaudeResult(root)],
            _ => [],
        };
        foreach (var e in events)
        {
            yield return e;
        }
    }

    // codex exec --json
    public static IEnumerable<AiEvent> ParseCodex(string line)
    {
        if (!TryParse(line, out var root))
        {
            yield break;
        }
        var events = Str(root, "type") switch
        {
            "item.started" or "item.completed" => CodexItem(root),
            "turn.completed" => [new AiEvent(AiEventKind.Done, "")],
            "turn.failed" => [new AiEvent(AiEventKind.Error,
                root.TryGetProperty("error", out var fe) ? Str(fe, "message") : "실패")],
            "error" => [new AiEvent(AiEventKind.Error, Str(root, "message"))],
            _ => [],
        };
        foreach (var e in events)
        {
            yield return e;
        }
    }

    private static IEnumerable<AiEvent> ClaudeTextDelta(JsonElement root)
    {
        if (root.TryGetProperty("event", out var ev) && Str(ev, "type") == "content_block_delta"
            && ev.TryGetProperty("delta", out var delta) && Str(delta, "type") == "text_delta")
        {
            yield return new AiEvent(AiEventKind.Text, Str(delta, "text"));
        }
    }

    // 완성된 메시지. 글자는 위의 조각으로 이미 받았으니 도구 사용만 본다.
    private static IEnumerable<AiEvent> ClaudeToolUses(JsonElement root)
    {
        if (root.TryGetProperty("message", out var msg) && msg.TryGetProperty("content", out var content)
            && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                if (Str(block, "type") == "tool_use")
                {
                    yield return new AiEvent(AiEventKind.Tool, ToolText(Str(block, "name"), block));
                }
            }
        }
    }

    private static AiEvent ClaudeResult(JsonElement root) =>
        root.TryGetProperty("is_error", out var err) && err.ValueKind == JsonValueKind.True
            ? new AiEvent(AiEventKind.Error, Str(root, "result"))
            : new AiEvent(AiEventKind.Done, "");

    private static IEnumerable<AiEvent> CodexItem(JsonElement root)
    {
        if (!root.TryGetProperty("item", out var item))
        {
            yield break;
        }
        var itemType = Str(item, "type");
        var isCompleted = Str(root, "type") == "item.completed";
        if (isCompleted && itemType == "agent_message")
        {
            yield return new AiEvent(AiEventKind.Text, Str(item, "text") + "\n\n");
        }
        else if (!isCompleted && itemType == "command_execution")
        {
            yield return new AiEvent(AiEventKind.Tool, "명령: " + Str(item, "command"));
        }
    }

    private static string ToolText(string name, JsonElement block)
    {
        if (block.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in new[] { "file_path", "pattern", "path", "command" })
            {
                var v = Str(input, key);
                if (v.Length > 0)
                {
                    return $"{name}: {v}";
                }
            }
        }
        return name;
    }

    private static bool TryParse(string line, out JsonElement root)
    {
        root = default;
        if (string.IsNullOrWhiteSpace(line) || line[0] != '{')
        {
            return false;
        }
        try
        {
            using var doc = JsonDocument.Parse(line);
            root = doc.RootElement.Clone();
            return root.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";
}
