using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ReviewTool.Core;
using ReviewTool.Cpp.Lsp;

namespace ReviewTool.Cpp;

// 흐름에 나온 클래스(와 그 부모)의 선언: 멤버는 clangd documentSymbol, 부모는 선언 줄의 소스 텍스트.
// 호출 조회가 모두 끝난 뒤에 돈다. 파일을 열면 동적 색인이 호출 기록을 가릴 수 있어서(CLAUDE.md) 순서가 중요하다.
internal static partial class TypePass
{
    public sealed record Result(Int32 Collected, Int32 Missing);

    private const Int32 KindClass = LspSymbolKind.Class, KindStruct = LspSymbolKind.Struct,
                        KindMethod = LspSymbolKind.Method, KindField = LspSymbolKind.Field,
                        KindConstructor = LspSymbolKind.Constructor, KindVariable = LspSymbolKind.Variable,
                        KindProperty = LspSymbolKind.Property, KindFunction = LspSymbolKind.Function;

    // 찾은 클래스 선언 위치
    private sealed record LocatedClass(string Name, string Path, string Rel, Int32 Line0, string Kind);

    public static async Task<Result> CollectAsync(TargetConfig config, TraceGraph graph, ClangdSession session,
                                                  Func<string, bool> filter, Func<string, string[]> readLines,
                                                  CancellationToken ct)
    {
        graph.Types.Clear();
        var wantedClasses = graph.Nodes.Values.Select(SystemMap.ClassOf)
            .Where(c => c.Length > 0 && !c.StartsWith('['))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var (locatedClasses, missing) =
            await LocateClassesAsync(config, session, filter, readLines, wantedClasses, ct);

        // 파일마다 한 번 열어 심볼을 받는다
        foreach (var fileClasses in locatedClasses.GroupBy(l => l.Path, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var symbols = await DocumentSymbolsAsync(session, fileClasses.Key, ct);
            var lines = readLines(fileClasses.Key);
            foreach (var located in fileClasses)
            {
                graph.Types.Add(TypeOf(located, lines, symbols));
            }
        }
        graph.Types = graph.Types.OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
        return new Result(graph.Types.Count, missing);
    }

    // 흐름의 클래스와 그 부모(범위 안에 있으면)의 선언 위치를 찾는다. 못 찾은 수도 돌려준다.
    private static async Task<(List<LocatedClass> Located, Int32 Missing)> LocateClassesAsync(
        TargetConfig config, ClangdSession session, Func<string, bool> filter, Func<string, string[]> readLines,
        List<string> wantedClasses, CancellationToken ct)
    {
        var pendingClasses = new Queue<string>(wantedClasses);
        var doneClasses = new HashSet<string>(StringComparer.Ordinal);
        var locatedClasses = new List<LocatedClass>();
        var missing = 0;
        while (pendingClasses.Count > 0 && locatedClasses.Count < TraceGraph.MaxTypes)
        {
            ct.ThrowIfCancellationRequested();
            var name = pendingClasses.Dequeue();
            if (!doneClasses.Add(name))
            {
                continue;
            }
            var found = await LocateAsync(config, session, filter, readLines, name, ct);
            if (found is null)
            {
                missing++;
                continue;
            }
            locatedClasses.Add(new LocatedClass(name, found.Value.Path, found.Value.Rel, found.Value.Line0,
                                                found.Value.Kind));
            EnqueueBases(name, readLines(found.Value.Path), found.Value.Line0, doneClasses, pendingClasses);
        }
        return (locatedClasses, missing);
    }

    // 부모도 그린다(분석 범위 안에 있으면). 부모 이름은 짧은 이름이라 같은 이름공간을 먼저 본다.
    private static void EnqueueBases(string name, string[] lines, Int32 line0, HashSet<string> doneClasses,
                                     Queue<string> pendingClasses)
    {
        foreach (var b in Bases(lines, line0, name.Split("::")[^1]))
        {
            var ns = name.Contains("::") ? name[..name.LastIndexOf("::", StringComparison.Ordinal)] : "";
            var candidate = ns.Length > 0 && !b.Contains("::") ? ns + "::" + b : b;
            if (!doneClasses.Contains(candidate) && !doneClasses.Contains(b))
            {
                pendingClasses.Enqueue(candidate);
            }
        }
    }

    // 파일을 열어 documentSymbol 을 받고 닫는다. 실패하면 빈 목록.
    private static async Task<JsonArray> DocumentSymbolsAsync(ClangdSession session, string path, CancellationToken ct)
    {
        try
        {
            await session.OpenAsync(path, ct);
            return await session.RawRequestAsync("textDocument/documentSymbol", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = PathUri.ToUri(path) },
            }, ct) as JsonArray ?? [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }
        finally
        {
            await session.CloseAsync(path, ct);
        }
    }

    // 선언 위치와 documentSymbol 로 클래스 정보(부모·멤버)를 만든다.
    private static TypeInfo TypeOf(LocatedClass located, string[] lines, JsonArray symbols)
    {
        var shortName = located.Name.Split("::")[^1];
        var symbol = FindSymbol(symbols, shortName, located.Line0);
        var type = new TypeInfo
        {
            Name = located.Name,
            Kind = located.Kind,
            File = located.Rel,
            Line = located.Line0 + 1,
            Bases = [.. Bases(lines, located.Line0, shortName)],
        };
        if (symbol?["children"] is JsonArray children)
        {
            foreach (var childFields in children.OfType<JsonObject>())
            {
                if (MemberOf(childFields) is { } member)
                {
                    type.Members.Add(member);
                }
            }
        }
        return type;
    }

    // 클래스 심볼의 자식 하나를 멤버(필드·메서드·생성자)로. 그 밖의 종류는 null.
    private static TypeMember? MemberOf(JsonObject child)
    {
        var memberKind = child["kind"]?.GetValue<Int32>() switch
        {
            KindField or KindVariable or KindProperty => "field",
            KindMethod or KindFunction => "method",
            KindConstructor => "ctor",
            _ => null,
        };
        if (memberKind is null)
        {
            return null;
        }
        return new TypeMember
        {
            Name = child["name"]?.GetValue<string>() ?? "",
            Kind = memberKind,
            Detail = child["detail"]?.GetValue<string>() ?? "",
        };
    }

    private static async Task<(string Path, string Rel, Int32 Line0, string Kind)?> LocateAsync(
        TargetConfig config, ClangdSession session, Func<string, bool> filter, Func<string, string[]> readLines,
        string name, CancellationToken ct)
    {
        var parts = name.Split("::");
        var shortName = parts[^1];
        var container = string.Join("::", parts[..^1]);
        JsonArray symbols;
        try
        {
            symbols = await session.WorkspaceSymbolAsync(shortName, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
        foreach (var s in symbols.OfType<JsonObject>())
        {
            if (ClassDefinitionAt(config, filter, readLines, s, shortName, container) is { } found)
            {
                return found;
            }
        }
        return null;
    }

    // 색인 심볼이 찾는 클래스(이름·소속 일치, 범위 안, 본문 있는 선언)면 그 위치, 아니면 null.
    private static (string Path, string Rel, Int32 Line0, string Kind)? ClassDefinitionAt(
        TargetConfig config, Func<string, bool> filter, Func<string, string[]> readLines, JsonObject s,
        string shortName, string container)
    {
        var kind = s["kind"]?.GetValue<Int32>();
        if (s["name"]?.GetValue<string>() != shortName || kind is not (KindClass or KindStruct))
        {
            return null;
        }
        var c = s["containerName"]?.GetValue<string>() ?? "";
        if (c != container && !(container.Length > 0 && c.EndsWith("::" + container, StringComparison.Ordinal)))
        {
            return null;
        }
        var loc = s["location"]!;
        var path = PathUri.ToPath(loc["uri"]!.GetValue<string>());
        var rel = Path.GetRelativePath(config.Root, path).Replace('\\', '/');
        if (rel.StartsWith("..", StringComparison.Ordinal) || !filter(rel))
        {
            return null;
        }
        var line0 = loc["range"]!["start"]!["line"]!.GetValue<Int32>();
        if (!IsDefinition(readLines(path), line0))
        {
            return null;
        }
        return (path, rel, line0, kind == KindStruct ? "struct" : "class");
    }

    // '{' 나 ';' 를 찾아 보는 줄 수
    private const Int32 MaxDeclarationLines = 40;

    // 전방 선언(class X;)이 아니라 본문이 있는 선언인지: '{' 가 ';' 보다 먼저 나온다
    private static bool IsDefinition(string[] lines, Int32 line0)
    {
        for (var l = line0; l < lines.Length && l < line0 + MaxDeclarationLines; l++)
        {
            foreach (var ch in lines[l])
            {
                if (ch == '{')
                {
                    return true;
                }
                if (ch == ';')
                {
                    return false;
                }
            }
        }
        return false;
    }

    // 클래스 이름 뒤 부모 목록을 찾는 줄 수
    private const Int32 MaxBaseListLines = 20;

    internal static IEnumerable<string> Bases(string[] lines, Int32 line0, string shortName)
    {
        var text = string.Join('\n', lines.Skip(line0).Take(MaxBaseListLines));
        var m = Regex.Match(text, $@"\b(?:class|struct)\s+(?:\w+\s+)*?{Regex.Escape(shortName)}" +
            $@"(?:\s+final)?\s*:(?!:)\s*(?<bases>[^{{;]+)\{{");
        return m.Success ? LinkPass.BaseNames(m.Groups["bases"].Value).Distinct() : [];
    }

    private static JsonObject? FindSymbol(JsonArray symbols, string name, Int32 line0)
    {
        foreach (var s in symbols.OfType<JsonObject>())
        {
            var start = s["range"]?["start"]?["line"]?.GetValue<Int32>() ?? -1;
            var end = s["range"]?["end"]?["line"]?.GetValue<Int32>() ?? -1;
            if (s["name"]?.GetValue<string>() == name && s["kind"]?.GetValue<Int32>() is KindClass or KindStruct &&
                start <= line0 && line0 <= end)
            {
                return s;
            }
            if (s["children"] is JsonArray children && start <= line0 && line0 <= end &&
                FindSymbol(children, name, line0) is { } innerFields)
            {
                return innerFields;
            }
        }
        return null;
    }
}
