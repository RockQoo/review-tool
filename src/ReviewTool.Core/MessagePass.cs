using System.Text.RegularExpressions;

namespace ReviewTool.Core;

// 분석 후처리(언어 무관, 소스 텍스트 기반):
//  1) 메시지 통로(설정 channels)마다 보내는 곳·받는 곳을 찾아 graph.Messages 에 남긴다.
//  2) 같은 프로세스 안 메시지(레인 등)는 보낸 함수 → 받는 핸들러를 호출 선(Resolution = Message)으로 잇는다.
//     다른 프로세스로 가는 패킷은 선으로 잇지 않는다(호출 트리·영향 분석이 프로세스를 넘지 않게). 여정(Journey)이 따로 잇는다.
//  3) 설정 tags 의 이름 규칙으로 함수에 표시를 붙인다.
// 찾은 것은 모두 추정이다. 보내는 곳은 분석한 함수(진입점에서 닿은 함수) 안에서만 찾는다.
public static partial class MessagePass
{
    public sealed record Result(Int32 Sends, Int32 Receives, Int32 Linked, Int32 Tagged);

    private sealed record Compiled(MessageChannel Channel, Regex? Send, Regex? Key, Regex? KeyName, Regex? Receive);

    public static Result Run(TargetConfig config, TraceGraph graph, Func<string, string[]> readLines)
    {
        var channels = config.Channels.Where(c => c.Name.Length > 0).Select(c => new Compiled(c,
            Make(c.Send), Make(c.Key), Make(c.KeyName), Make(c.Receive))).ToList();
        graph.Channels =
            channels.Select(c => new ChannelInfo { Name = c.Channel.Name, IsCrossProcess = c.Channel.IsCrossProcess })
                .ToList();
        graph.Messages.Clear();
        var codeTags = config.Tags.Where(t => t.Name.Length > 0 && !string.IsNullOrWhiteSpace(t.Code))
            .Select(t => (t.Name, Regex: new Regex(t.Code, RegexOptions.CultureInvariant))).ToList();

        ScanNodes(config, graph, channels, codeTags, readLines);
        AddRegisteredReceivers(graph, channels);

        var linked = LinkInProcess(graph);
        var tagged = ApplyTags(config, graph);
        return new Result(graph.Messages.Count(m => m.Role == MessageRole.Send),
                          graph.Messages.Count(m => m.Role == MessageRole.Receive), linked, tagged);
    }

    // 함수 본문마다 보내는 곳·받는 곳과 본문 규칙에 걸린 줄을 찾는다
    private static void ScanNodes(TargetConfig config, TraceGraph graph, List<Compiled> channels,
                                  List<(string Name, Regex Regex)> codeTags, Func<string, string[]> readLines)
    {
        foreach (var node in graph.Nodes.Values)
        {
            node.TagLines = [];
            if (node.Kind == NodeKind.External || node.File.Length == 0)
            {
                continue;
            }
            var bodyLines = BodyLines(config, node, readLines);
            foreach (var c in channels)
            {
                ScanBody(c, node, bodyLines, graph.Messages);
            }
            node.TagLines = TagLines(codeTags, bodyLines);
        }
    }

    // 진입점 표시 이름이 메시지 이름이면 그 진입점은 그 메시지를 받는 곳이다(등록 줄이 근거).
    private static void AddRegisteredReceivers(TraceGraph graph, List<Compiled> channels)
    {
        foreach (var entry in graph.EntryPoints)
        {
            var c = channels.FirstOrDefault(x => x.Channel.Name == entry.Detector)
                    ?? channels.FirstOrDefault(x => x.KeyName?.IsMatch(entry.Label) == true);
            if (c is null)
            {
                continue;
            }
            graph.Messages.Add(new MessageSite
            {
                Channel = c.Channel.Name,
                Key = entry.Label,
                Role = MessageRole.Receive,
                NodeId = entry.NodeId,
                Site = new SourceRef
                {
                    File = entry.RegisteredAt.File,
                    Line = entry.RegisteredAt.Line,
                    Column = entry.RegisteredAt.Column
                },
                How = "등록",
            });
        }
    }

    private static Regex? Make(string pattern) =>
        string.IsNullOrWhiteSpace(pattern) ? null : new Regex(pattern, RegexOptions.CultureInvariant);

    // 본문 줄(1부터 세는 줄 번호와 함께). 파일을 읽을 수 없으면 저장된 코드(잘렸을 수 있음).
    internal static List<(Int32 Line, string Text)> BodyLines(TargetConfig config, TraceNode node,
                                                              Func<string, string[]> readLines)
    {
        var lines = readLines(Path.Combine(config.Root, node.File));
        var bodyLines = new List<(Int32, string)>();
        if (lines.Length >= node.EndLine && node.StartLine >= 1 && node.EndLine >= node.StartLine)
        {
            for (var l = node.StartLine; l <= node.EndLine; l++)
            {
                bodyLines.Add((l, lines[l - 1]));
            }
            return bodyLines;
        }
        var codeLines = node.Code.Split('\n');
        for (var i = 0; i < codeLines.Length; i++)
        {
            bodyLines.Add((node.StartLine + i, codeLines[i].TrimEnd('\r')));
        }
        return bodyLines;
    }

    // 본문 규칙(tags[].code)에 걸린 줄. 첫 줄(시그니처)과 주석은 보지 않는다.
    internal static List<TaggedLine> TagLines(List<(string Name, Regex Regex)> rules,
                                              List<(Int32 Line, string Text)> bodyLines)
    {
        var taggedLines = new List<TaggedLine>();
        if (rules.Count == 0)
        {
            return taggedLines;
        }
        foreach (var (line, raw) in bodyLines.Skip(1))
        {
            var text = StripComment(raw);
            var tags = rules.Where(r => r.Regex.IsMatch(text)).Select(r => r.Name).ToList();
            if (tags.Count > 0)
            {
                taggedLines.Add(new TaggedLine { Line = line, Tags = tags });
            }
        }
        return taggedLines;
    }

    private static Int32 ApplyTags(TargetConfig config, TraceGraph graph)
    {
        var rules = config.Tags.Where(t => t.Name.Length > 0 && t.Pattern.Length > 0)
            .Select(t => (t.Name, Regex: new Regex(t.Pattern, RegexOptions.CultureInvariant))).ToList();
        var tagged = 0;
        foreach (var node in graph.Nodes.Values)
        {
            node.Tags = rules.Where(r => r.Regex.IsMatch(node.Name)).Select(r => r.Name).ToList();
            if (node.Tags.Count > 0 || node.TagLines.Count > 0)
            {
                tagged++;
            }
        }
        return tagged;
    }
}
