using System.Text.Json.Nodes;
using ReviewTool.Core;
using ReviewTool.Cpp.Lsp;

namespace ReviewTool.Cpp;

// 정의 위치를 화면 후보(DefinitionTarget)로 만든다: 이름으로 찾기, 선언 → 정의 옮기기, 한정 이름·종류 붙이기.
public sealed partial class ClangdDefinitionResolver
{
    private const Int32 MaxNameMatches = 12;

    // clangd 가 그 자리의 정의를 못 줄 때(실측: 헤더를 혼자 해석하면 그 헤더가 직접 include 하지 않은 std::span 같은 형식이
    // 안 풀려 같은 파일의 멤버 호출까지 빈 답). 색인에서 같은 이름의 심볼을 찾아 "이름으로 찾음(추정)" 후보로 낸다.
    // 하나여도 추정이라 화면이 고르게 한다. 그 파일의 해석 오류도 이유에 붙인다(못 본 것을 숨기지 않는다).
    private async Task<DefinitionResult> ByNameAsync(ClangdSession session, string path, Int32 line, Int32 column,
                                                     CancellationToken ct)
    {
        var lines = await File.ReadAllLinesAsync(path, ct);
        var token = line >= 1 && line <= lines.Length ? WordAt(lines[line - 1], column) : "";
        var why = ParseErrorsReason(session, path);
        if (token.Length == 0 || !char.IsLetter(token[0]) && token[0] != '_')
        {
            return DefinitionResult.NotFound("이름이 아닙니다");
        }
        var targets = await NameCandidatesAsync(session, token, ct);
        if (targets.Count == 0)
        {
            return DefinitionResult.NotFound(why.Length > 0
                                                 ? $"정의를 찾지 못함. {why}"
                                                 : "정의를 찾지 못함(키워드·매크로·템플릿 인자이거나 색인에 없음)");
        }
        return new DefinitionResult(DefinitionStatus.Found, targets, why.Length > 0
                                    ? $"clangd 가 이 자리의 정의를 주지 않아 이름으로 찾았습니다. {why}"
                                    : "clangd 가 이 자리의 정의를 주지 않아 이름으로 찾았습니다.");
    }

    // clangd 가 이 파일을 해석하며 낸 오류를 이유 문장으로. 오류가 없으면 빈 문자열.
    private static string ParseErrorsReason(ClangdSession session, string path)
    {
        var (errorCount, firstErrors) = session.ErrorsOf(path);
        return errorCount > 0
            ? $"clangd 가 이 파일을 해석하며 오류 {errorCount}개를 냈습니다(예: {string.Join(" / ", firstErrors)}). " +
                "헤더가 쓰는 형식을 직접 include 하지 않으면 혼자 해석할 때 이름이 안 풀릴 수 있습니다."
            : "";
    }

    // 색인에서 같은 이름의 심볼을 찾아 "이름으로 찾음(추정)" 후보로 만든다.
    private async Task<List<DefinitionTarget>> NameCandidatesAsync(ClangdSession session, string token,
                                                                   CancellationToken ct)
    {
        var symbols = await SymbolsNamedAsync(session, token, ct);
        var targets = new List<DefinitionTarget>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in symbols.OfType<JsonObject>().Where(s => s["name"]?.GetValue<string>() == token)
                              .Take(MaxNameMatches))
        {
            if (SymbolLocation(s) is not { } loc || !seenKeys.Add($"{loc.Path}|{loc.Line0}"))
            {
                continue;
            }
            var target = await DescribeAsync(session, loc, ct);
            target.Via = "이름으로 찾음(추정)";
            target.IsGuess = true;
            targets.Add(target);
        }
        // 분석 범위 안에 같은 이름이 있으면 범위 밖(표준 라이브러리의 end, size 등)은 빼서 후보를 줄인다
        if (targets.Any(t => !t.IsExternal))
        {
            targets.RemoveAll(t => t.IsExternal);
        }
        return targets;
    }

    // 색인에서 이름으로 심볼을 찾는다. 요청이 실패하면 빈 목록.
    private static async Task<JsonArray> SymbolsNamedAsync(ClangdSession session, string token, CancellationToken ct)
    {
        try
        {
            return await session.WorkspaceSymbolAsync(token, ct);
        }
        catch (Exception ex) when (ex is LspException or TimeoutException)
        {
            return [];
        }
    }

    // 색인 심볼의 위치(경로, 0부터 센 줄·열). 위치가 없으면 null.
    private static (string Path, Int32 Line0, Int32 Col)? SymbolLocation(JsonObject symbol)
    {
        var uri = symbol["location"]?["uri"]?.GetValue<string>();
        var start = symbol["location"]?["range"]?["start"];
        if (uri is null || start is null)
        {
            return null;
        }
        return (PathUri.ToPath(uri), start["line"]!.GetValue<Int32>(), start["character"]!.GetValue<Int32>());
    }

    private static List<(string Path, Int32 Line0, Int32 Col)> Locations(JsonNode? result)
    {
        var locations = new List<(string, Int32, Int32)>();
        var items = result switch
        {
            JsonArray results => results.OfType<JsonObject>(),
            JsonObject locationFields => [locationFields],
            _ => [],
        };
        foreach (var o in items)
        {
            // Location(uri, range) 또는 LocationLink(targetUri, targetSelectionRange)
            var uri = (o["uri"] ?? o["targetUri"])?.GetValue<string>();
            var start = (o["range"] ?? o["targetSelectionRange"])?["start"];
            if (uri is not null && start is not null)
            {
                locations.Add(
                    (PathUri.ToPath(uri), start["line"]!.GetValue<Int32>(), start["character"]!.GetValue<Int32>()));
            }
        }
        return locations;
    }

    private async Task<DefinitionTarget> DescribeAsync(ClangdSession session, (string Path, Int32 Line0, Int32 Col) loc,
                                                       CancellationToken ct)
    {
        var lines = File.Exists(loc.Path) ? await File.ReadAllLinesAsync(loc.Path, ct) : [];
        var token = loc.Line0 < lines.Length ? WordAt(lines[loc.Line0], loc.Col) : "";
        (loc, lines, token) = await MoveToBodyAsync(session, loc, lines, token, ct);
        var (qualified, kind) = await QualifyAsync(session, token, loc, ct);
        kind ??= GuessKind(lines, loc.Line0, loc.Col, token);
        var target = new DefinitionTarget
        {
            Name = qualified ?? token,
            Kind = kind.Value,
            NameLine = loc.Line0 + 1,
            NameColumn = loc.Col,
        };
        if (!IsInside(loc.Path, out var rel))
        {
            target.IsExternal = true;
            target.File = loc.Path;
            target.StartLine = target.EndLine = loc.Line0 + 1;
            return target;
        }
        target.File = rel;
        TrailSource.Fill(target, lines, this);
        return target;
    }

    // 구현(implementation)·정의가 헤더의 선언(본문 없음)을 주면, 그 선언 자리에서 다시 정의를 묻는다(실측: 구현 요청은
    // override 선언을 준다). 선언 파일을 여는 것은 이 정의 찾기용 clangd 안에서만이라 저장된 분석 결과와 무관하다.
    // 본문 있는 정의를 찾으면 그 위치·줄·이름으로, 아니면 받은 그대로 돌려준다.
    private async Task<((string Path, Int32 Line0, Int32 Col) Loc, string[] Lines, string Token)> MoveToBodyAsync(
        ClangdSession session, (string Path, Int32 Line0, Int32 Col) loc, string[] lines, string token,
        CancellationToken ct)
    {
        if (!IsInside(loc.Path, out _) || loc.Line0 >= lines.Length ||
            FunctionBody.Find(lines, loc.Line0, loc.Col).HasBody ||
            GuessKind(lines, loc.Line0, loc.Col, token) != DefinitionKind.Function)
        {
            return (loc, lines, token);
        }
        await OpenAsync(session, loc.Path, ct);
        var defs = Locations(await session.RawRequestAsync("textDocument/definition", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = PathUri.ToUri(loc.Path) },
            ["position"] = new JsonObject { ["line"] = loc.Line0, ["character"] = loc.Col },
        }, ct));
        foreach (var d in defs.Where(d => (d.Path, d.Line0) != (loc.Path, loc.Line0) && IsInside(d.Path, out _) &&
                                     File.Exists(d.Path)))
        {
            var defLines = await File.ReadAllLinesAsync(d.Path, ct);
            if (d.Line0 < defLines.Length && FunctionBody.Find(defLines, d.Line0, d.Col).HasBody)
            {
                return (d, defLines, WordAt(defLines[d.Line0], d.Col));
            }
        }
        return (loc, lines, token);
    }

    // 색인에서 같은 이름·같은 위치의 심볼을 찾아 소속(containerName)과 종류를 붙인다. 못 찾으면 (null, null).
    private static async Task<(string? Name, DefinitionKind? Kind)> QualifyAsync(
        ClangdSession session, string token, (string Path, Int32 Line0, Int32 Col) loc, CancellationToken ct)
    {
        if (token.Length == 0)
        {
            return (null, null);
        }
        var symbols = await SymbolsNamedAsync(session, token, ct);
        var uri = PathUri.ToUri(loc.Path);
        foreach (var s in symbols.OfType<JsonObject>())
        {
            var at = s["location"];
            if (s["name"]?.GetValue<string>() != token ||
                at?["range"]?["start"]?["line"]?.GetValue<Int32>() != loc.Line0 ||
                !string.Equals(at["uri"]?.GetValue<string>(), uri, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var container = s["containerName"]?.GetValue<string>() ?? "";
            return (container.Length > 0 ? $"{container}::{token}" : token, KindOf(s));
        }
        return (null, null);
    }

    // 색인 심볼 종류(LSP SymbolKind) → 화면의 정의 종류
    private static DefinitionKind KindOf(JsonObject symbol) => symbol["kind"]?.GetValue<Int32>() switch
    {
        LspSymbolKind.Class or LspSymbolKind.Enum or LspSymbolKind.Interface or LspSymbolKind.Struct
            or LspSymbolKind.TypeParameter => DefinitionKind.Type,
        LspSymbolKind.Method => DefinitionKind.Method,
        LspSymbolKind.Constructor => DefinitionKind.Constructor,
        LspSymbolKind.Property or LspSymbolKind.Field or LspSymbolKind.EnumMember => DefinitionKind.Field,
        LspSymbolKind.Function => DefinitionKind.Function,
        LspSymbolKind.Variable or LspSymbolKind.Constant => DefinitionKind.Variable,
        _ => DefinitionKind.Other,
    };

    // 색인에 없는 정의(지역 변수·매개변수 등): 이름 뒤가 '(' 면 함수, 앞이 class/struct 면 형식, 아니면 변수
    private static DefinitionKind GuessKind(string[] lines, Int32 line0, Int32 col, string token)
    {
        if (line0 >= lines.Length)
        {
            return DefinitionKind.Other;
        }
        var text = lines[line0];
        var after = text[Math.Min(text.Length, col + token.Length)..].TrimStart();
        var before = text[..Math.Min(col, text.Length)].TrimEnd();
        if (before.EndsWith("class", StringComparison.Ordinal) || before.EndsWith("struct", StringComparison.Ordinal) ||
            before.EndsWith("enum", StringComparison.Ordinal))
        {
            return DefinitionKind.Type;
        }
        return after.StartsWith('(') ? DefinitionKind.Function : DefinitionKind.Variable;
    }

    private static string WordAt(string text, Int32 col)
    {
        if (col < 0 || col >= text.Length)
        {
            return "";
        }
        var end = col;
        while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_' || text[end] == '~'))
        {
            end++;
        }
        return text[col..end];
    }
}
