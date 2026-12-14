using System.Text.RegularExpressions;

namespace ReviewTool.Core;

// 메시지 통로: 함수 본문에서 보내는 곳·받는 곳 찾기(소스 텍스트 기반 추정)
public static partial class MessagePass
{
    // 함수 하나의 보내는 곳·받는 곳(테스트용 입구)
    public static List<MessageSite> Scan(MessageChannel channel, TraceNode node,
                                         List<(Int32 Line, string Text)> bodyLines)
    {
        var sites = new List<MessageSite>();
        ScanBody(
            new Compiled(channel, Make(channel.Send), Make(channel.Key), Make(channel.KeyName), Make(channel.Receive)),
                 node, bodyLines, sites);
        return sites;
    }

    // 보내는 문장을 ';' 까지 이어 붙일 때 보는 줄 수
    private const Int32 MaxStatementLines = 8;

    private static void ScanBody(Compiled c, TraceNode node, List<(Int32 Line, string Text)> bodyLines,
                                 List<MessageSite> sites)
    {
        // 시그니처(첫 '{' 앞)는 받은 인자라 보내는 곳·변수 선언으로 보지 않는다
        var codeLines = bodyLines.Select(b => StripComment(b.Text)).ToList();
        var open = codeLines.FindIndex(t => t.Contains('{'));
        if (open < 0)
        {
            return;
        }
        var startCol = codeLines[open].IndexOf('{') + 1;
        for (var i = open; i < codeLines.Count; i++)
        {
            var text = i == open ? new string(' ', startCol) + codeLines[i][startCol..] : codeLines[i];
            AddReceives(c, node, text, bodyLines[i].Line, sites);
            if (c.Send is not null)
            {
                AddSends(c, c.Send, node, codeLines, open, i, text, bodyLines[i].Line, sites);
            }
        }
    }

    // codeLines[i](text) 의 보내는 문장에서 이름을 찾는다. 문장에 없으면 보낸 변수의 선언 타입으로.
    private static void AddSends(Compiled c, Regex sendRegex, TraceNode node, List<string> codeLines, Int32 open,
                                 Int32 i, string text, Int32 line, List<MessageSite> sites)
    {
        var send = sendRegex.Match(text);
        if (!send.Success)
        {
            return;
        }
        var statement = SendStatement(codeLines, i, text[send.Index..]);
        var keys = KeysIn(c, statement);
        var how = "직접";
        if (keys.Count == 0 && c.KeyName is not null)
        {
            // 문장에 이름이 없으면: 보낸 변수의 선언(이 함수 본문, 이 줄 앞) 타입이 이름 모양인지
            how = "변수 타입";
            var before = string.Join('\n', codeLines.Skip(open).Take(i - open + 1));
            AddVariableTypeKeys(c.KeyName, before, statement[send.Length..], keys);
        }
        foreach (var k in keys)
        {
            sites.Add(Site(c, k, MessageRole.Send, node, line, send.Index, how));
        }
    }

    private static void AddReceives(Compiled c, TraceNode node, string text, Int32 line, List<MessageSite> sites)
    {
        if (c.Receive is null)
        {
            return;
        }
        foreach (Match m in c.Receive.Matches(text))
        {
            var key = m.Groups["key"];
            if (key.Success && IsAccepted(c, key.Value))
            {
                sites.Add(Site(c, key.Value, MessageRole.Receive, node, line, key.Index, "case"));
            }
        }
    }

    // 문장 끝(;)까지 최대 8줄 이어 붙인다: SendPacket(\n PacketId::X, ...)
    private static string SendStatement(List<string> codeLines, Int32 i, string statement)
    {
        for (var j = i + 1; !statement.Contains(';') && j < codeLines.Count && j <= i + MaxStatementLines; j++)
        {
            statement += " " + codeLines[j];
        }
        var semi = statement.IndexOf(';');
        if (semi >= 0)
        {
            statement = statement[..semi];
        }
        return statement;
    }

    private static List<string> KeysIn(Compiled c, string statement)
    {
        var keys = new List<string>();
        if (c.Key is not null)
        {
            foreach (Match m in c.Key.Matches(statement))
            {
                var key = m.Groups["key"];
                if (key.Success && IsAccepted(c, key.Value) && !keys.Contains(key.Value))
                {
                    keys.Add(key.Value);
                }
            }
        }
        return keys;
    }

    private static void AddVariableTypeKeys(Regex keyName, string before, string arguments, List<string> keys)
    {
        foreach (Match v in Identifier().Matches(arguments))
        {
            var type = DeclaredTypes(before, v.Value).LastOrDefault(keyName.IsMatch);
            if (type is not null && !keys.Contains(type))
            {
                keys.Add(type);
            }
        }
    }

    private static bool IsAccepted(Compiled c, string key) => c.KeyName is null || c.KeyName.IsMatch(key);

    private static MessageSite Site(Compiled c, string key, MessageRole role, TraceNode node, Int32 line, Int32 column,
                                    string how) =>
        new()
        {
            Channel = c.Channel.Name,
            Key = key,
            Role = role,
            NodeId = node.Id,
            Site = new SourceRef { File = node.File, Line = line, Column = column },
            How = how,
        };

    // "Common::W2ZLeaveZone leave{}" 처럼 변수 이름 바로 앞에 오는 단어들(타입 후보, 마지막 :: 뒤). 순서대로.
    // "return leave;" 의 return 같은 것도 섞이므로 부르는 쪽이 이름 모양으로 거른다.
    internal static IEnumerable<string> DeclaredTypes(string text, string variable) =>
        Regex.Matches(text, $@"(?<type>[A-Za-z_]\w*)\s*[&*]?\s+{Regex.Escape(variable)}\s*(?:[{{=;(,)\[]|$)",
                      RegexOptions.Multiline)
             .Select(m => m.Groups["type"].Value);

    private static string StripComment(string line)
    {
        // 문자열 안의 // 는 드물어 단순하게 자른다(보내는 줄을 하나 놓칠 수는 있다)
        var i = line.IndexOf("//", StringComparison.Ordinal);
        return i >= 0 ? line[..i] : line;
    }

    [GeneratedRegex(@"\b[a-z_]\w*\b")]
    private static partial Regex Identifier();
}
