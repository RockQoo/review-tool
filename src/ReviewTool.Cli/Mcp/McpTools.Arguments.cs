using System.Text.Json.Nodes;

namespace ReviewTool.Cli.Mcp;

// 도구 입력 스키마 만들기와 인자 읽기
public sealed partial class McpTools
{
    private static JsonObject Schema(params (string Name, string Type, string Description, bool Required)[] props)
    {
        var properties = new JsonObject();
        var requiredNames = new JsonArray();
        foreach (var p in props)
        {
            properties[p.Name] = new JsonObject { ["type"] = p.Type, ["description"] = p.Description };
            if (p.Required)
            {
                requiredNames.Add(p.Name);
            }
        }
        var schema = new JsonObject { ["type"] = "object", ["properties"] = properties };
        if (requiredNames.Count > 0)
        {
            schema["required"] = requiredNames;
        }
        return schema;
    }

    private static string? Opt(JsonObject args, string key) =>
        args[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    private static string Req(JsonObject args, string key) =>
        Opt(args, key) ?? throw new ToolException($"{key} 인자가 필요합니다.");

    private static Int32? Int(JsonObject args, string key) =>
        args[key] is JsonValue v ? v.TryGetValue<Int32>(out var i) ? i : v.TryGetValue<double>(out var d) ? (Int32)d
            : v.TryGetValue<string>(out var s) && Int32.TryParse(s, out var p) ? p : null : null;

    private static bool? Bool(JsonObject args, string key) =>
        args[key] is JsonValue v ? v.TryGetValue<bool>(out var isOn) ? isOn
            : v.TryGetValue<string>(out var s) && bool.TryParse(s, out var isOnText) ? isOnText : null : null;
}
