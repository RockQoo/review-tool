using System.Text;

namespace ReviewTool.Core;

// ---- 문장 ----
public sealed partial class Journey
{
    public string StationText(JourneyNode n)
    {
        var name = _graph.Nodes.TryGetValue(n.NodeId, out var node) ? node.Name : n.NodeId;
        var where = n.ReceivedAt is { } at ? $" ({at}{(n.ReceivedHow.Length > 0 ? ", " + n.ReceivedHow : "")})" : "";
        var what = n.Key.Length > 0 ? $"{n.Key} 받음" : IsRaw(n.NodeId) ? "이름 없는 진입점(네트워크 수신 함수·main 등)" : "함수 전체";
        return $"{Proc(n.Process)}{name} — {what}{where}";
    }

    public string LinkText(JourneyNode n)
    {
        if (n.SenderId is null)
        {
            return n.PathIds.Count > 1 ? $"안쪽 호출로 이어짐: {PathText(n.PathIds)}" : "";
        }
        var sender = _graph.Nodes.TryGetValue(n.SenderId, out var s) ? s.Name : n.SenderId;
        var how = n.SentHow == "변수 타입" ? ", 변수 타입으로 추정" : "";
        return $"{Proc(n.SenderProcess)}{sender} 가 {n.LinkKey} 를 보냄 ({n.SentAt}{how})";
    }

    public string PathText(IReadOnlyList<string> pathIds) => string.Join(" → ",
        pathIds.Select(id => _graph.Nodes.TryGetValue(id, out var x) ? TraceQueries.ShortName(x.Name) : "?"));

    private string Proc(string process) => _processes.Names.Count == 0 ? "" : $"[{ProcessMap.Display(process)}] ";

    public static string OriginText(JourneyNode n) => n.Key.Length > 0
        ? $"{n.Key} 를 보내는 곳을 분석한 함수 안에서 찾지 못함 (클라이언트·툴·다른 저장소이거나 흐름 밖 함수)"
        : "더 거슬러 올라갈 수 없음 (이름 없는 진입점: 네트워크 수신 함수면 보낸 쪽은 분석 범위 밖, main 이면 시작점)";

    public string ExitText(JourneyNode n)
    {
        var sender = n.SenderId is not null && _graph.Nodes.TryGetValue(n.SenderId, out var s) ? s.Name : "?";
        return $"{Proc(n.SenderProcess)}{sender} 가 {n.LinkKey} 를 보냄 ({n.SentAt}) → 받는 곳을 찾지 못함 (클라이언트 등 분석 범위 밖)";
    }

    // MCP·문맥 복사용 텍스트
    public string ToText(JourneyResult result, string title)
    {
        var sb = new StringBuilder();
        sb.Append("# 패킷 여정: ").Append(title).Append("\n\n");
        if (!result.HasMessageData)
        {
            sb.Append("이 분석 결과에는 메시지 정보가 없습니다. 재분석하면 여정이 보입니다.\n");
            return sb.ToString();
        }
        sb.Append("## 여기까지 오는 길 (아래로 갈수록 앞 단계)\n\n");
        Write(sb, result.Upstream, 0, isUpward: true);
        sb.Append("\n## 여기서 나가는 길\n\n");
        Write(sb, result.Downstream, 0, isUpward: false);
        sb.Append("\n## 이 결과가 보여 주지 못하는 것\n\n");
        foreach (var l in Limits)
        {
            sb.Append("- ").Append(l).Append('\n');
        }
        return sb.ToString();
    }

    private void Write(StringBuilder sb, JourneyNode n, Int32 depth, bool isUpward)
    {
        var pad = new string(' ', depth * 2);
        switch (n.Kind)
        {
            case JourneyKind.Station:
                sb.Append(pad).Append("- ").Append(StationText(n)).Append('\n');
                if (LinkText(n) is { Length: > 0 } link)
                {
                    sb.Append(pad).Append("  ").Append(isUpward ? "↑ " : "↓ ").Append(link).Append('\n');
                }
                break;
            case JourneyKind.Origin:
                sb.Append(pad).Append("- (시작) ").Append(OriginText(n)).Append('\n');
                break;
            case JourneyKind.Exit:
                sb.Append(pad).Append("- (끝) ").Append(ExitText(n)).Append('\n');
                break;
            case JourneyKind.Repeat:
                sb.Append(pad).Append("- ").Append(StationText(n)).Append(" (위에서 펼침)\n");
                break;
            case JourneyKind.Cut:
                sb.Append(pad).Append("- … (깊이·개수 제한에서 자름)\n");
                break;
        }
        foreach (var c in n.Children)
        {
            Write(sb, c, depth + 1, isUpward);
        }
    }
}
