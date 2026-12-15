namespace ReviewTool.Core;

// 여정 트리 만들기: 거슬러 올라가기(BuildUp)와 따라 내려가기(BuildDown)
public sealed partial class Journey
{
    private JourneyNode Station(Rp rp, LinkInfo? info) => new()
    {
        Kind = JourneyKind.Station,
        Key = rp.Key,
        Channel = rp.Site?.Channel ?? "",
        NodeId = rp.NodeId,
        Process = _processes.Of(rp.NodeId),
        ReceivedAt = rp.Site?.Site,
        ReceivedHow = rp.Site?.How ?? "",
        LinkKey = info?.Key ?? "",
        SenderId = info?.Sender?.NodeId,
        SentAt = info?.Sender?.Site,
        SentHow = info?.Sender?.How ?? "",
        SenderProcess = info?.Sender is { } s ? _processes.Of(s.NodeId) : "",
        PathIds = info?.PathIds ?? [],
    };

    private sealed record LinkInfo(string Key, MessageSite? Sender, IReadOnlyList<string> PathIds);

    private JourneyNode Marker(JourneyKind kind, Rp? rp, LinkInfo? info) => CountMarker(new()
    {
        Kind = kind,
        Key = rp?.Key ?? "",
        NodeId = rp?.NodeId ?? info?.Sender?.NodeId ?? "",
        Process = rp is not null ? _processes.Of(rp.NodeId) : "",
        LinkKey = info?.Key ?? "",
        SenderId = info?.Sender?.NodeId,
        SentAt = info?.Sender?.Site,
        SentHow = info?.Sender?.How ?? "",
        SenderProcess = info?.Sender is { } s ? _processes.Of(s.NodeId) : "",
        PathIds = info?.PathIds ?? [],
    });

    private JourneyNode CountMarker(JourneyNode marker)
    {
        _count++;
        return marker;
    }

    // 자식 하나를 더한다. 전체 상한을 넘었으면 "자름" 하나만 남기고 false(형제 탐색을 멈춘다).
    private bool TryAdd(JourneyNode parent, Func<JourneyNode> make)
    {
        if (_count >= MaxNodes)
        {
            if (parent.Children.LastOrDefault()?.Kind != JourneyKind.Cut)
            {
                parent.Children.Add(new JourneyNode { Kind = JourneyKind.Cut });
            }
            return false;
        }
        parent.Children.Add(make());
        return true;
    }

    // 이 이름을 직접 보낸 곳을 펼치는 수
    private const Int32 MaxDirectSenders = 12;

    private JourneyNode BuildUp(Rp rp, LinkInfo? info, HashSet<string> onPathIds, Int32 depth,
                                HashSet<string> expandedIds)
    {
        _count++;
        var station = Station(rp, info);
        if (!expandedIds.Add(rp.Id))
        {
            return Marker(JourneyKind.Repeat, rp, info);
        }
        if (depth >= MaxDepth || _count >= MaxNodes)
        {
            station.Children.Add(Marker(JourneyKind.Cut, null, null));
            return station;
        }
        // 1) 이 이름을 직접 보낸 곳(클라이언트 도구·다른 프로세스)
        var senders = rp.Site is { Key.Length: > 0 } site
            ? _keySends.GetValueOrDefault((site.Channel, site.Key)) ?? []
            : [];
        if (!TryAddSenderStations(station, rp, senders, onPathIds, depth, expandedIds) ||
            !TryAddCallerStations(station, rp, senders.Count > 0, onPathIds, depth, expandedIds))
        {
            return station;
        }
        if (station.Children.Count == 0)
        {
            station.Children.Add(Marker(JourneyKind.Origin, rp, null));
        }
        return station;
    }

    // 직접 보낸 곳마다 그 위의 받는 곳을 자식으로. 상한에 걸리면 false.
    private bool TryAddSenderStations(JourneyNode station, Rp rp, List<MessageSite> senders, HashSet<string> onPathIds,
                                   Int32 depth, HashSet<string> expandedIds)
    {
        foreach (var s in senders.GroupBy(s => s.NodeId).Select(nodeSenders => nodeSenders.First())
                     .Take(MaxDirectSenders))
        {
            foreach (var (p, pathIds) in AboveOrSelf(s.NodeId, s.Site.Line))
            {
                var childInfo = new LinkInfo(rp.Key, s, pathIds);
                if (!TryAdd(station, () => onPathIds.Contains(p.Id)
                        ? Marker(JourneyKind.Repeat, p, childInfo)
                        : BuildUp(p, childInfo, [.. onPathIds, rp.Id], depth + 1, expandedIds)))
                {
                    return false;
                }
            }
        }
        return true;
    }

    // 2) 같은 프로세스에서 이 함수를 부르는 받는 곳(중계 봉투를 연 곳 등). 보낸 곳이 따로 있으면
    //    이름 있는 받는 곳만(이름 없는 네트워크 수신 함수까지 늘어놓으면 같은 길이 두 번 보인다). 상한에 걸리면 false.
    private bool TryAddCallerStations(JourneyNode station, Rp rp, bool hasSenders, HashSet<string> onPathIds,
                                   Int32 depth, HashSet<string> expandedIds)
    {
        foreach (var (p, pathIds) in Above(rp.NodeId))
        {
            if (hasSenders && p.Key.Length == 0)
            {
                continue;
            }
            var childInfo = new LinkInfo("", null, pathIds);
            if (!TryAdd(station, () => onPathIds.Contains(p.Id)
                    ? Marker(JourneyKind.Repeat, p, childInfo)
                    : BuildUp(p, childInfo, [.. onPathIds, rp.Id], depth + 1, expandedIds)))
            {
                return false;
            }
        }
        return true;
    }

    // 이 함수 아래에서 보내는 곳을 따라가는 수
    private const Int32 MaxSendsFollowed = 30;

    private JourneyNode BuildDown(Rp rp, LinkInfo? info, HashSet<string> onPathIds, Int32 depth,
                                  HashSet<string> expandedIds)
    {
        _count++;
        var station = Station(rp, info);
        if (!expandedIds.Add(rp.Id))
        {
            return Marker(JourneyKind.Repeat, rp, info);
        }
        if (depth >= MaxDepth || _count >= MaxNodes)
        {
            station.Children.Add(Marker(JourneyKind.Cut, null, null));
            return station;
        }
        var (sends, parents) = SendsBelow(rp);
        foreach (var s in sends.Take(MaxSendsFollowed))
        {
            var childInfo = new LinkInfo(s.Key, s, PathTo(parents, s.NodeId));
            if (!TryAddReceivers(station, rp, s, childInfo, onPathIds, depth, expandedIds))
            {
                return station;
            }
        }
        return station;
    }

    // rp 에서 닿는 함수들이 보내는 곳(함수·이름마다 하나, 닿는 순서). case 로 받은 곳이면 그 case 범위 안만.
    private (List<MessageSite> Sends, Dictionary<string, string?> Parents) SendsBelow(Rp rp)
    {
        var (orderedIds, parents) = Reach(rp);
        var range = CaseRange(rp);
        var sends = new List<MessageSite>();
        foreach (var id in orderedIds)
        {
            foreach (var s in _nodeSends.GetValueOrDefault(id) ?? [])
            {
                if (id == rp.NodeId && range is { } r && (s.Site.Line < r.From || s.Site.Line > r.To))
                {
                    continue;
                }
                if (!sends.Any(x => x.NodeId == s.NodeId && x.Key == s.Key))
                {
                    sends.Add(s);
                }
            }
        }
        return (sends, parents);
    }

    // 보낸 곳 s 를 받는 곳마다 자식으로(받는 곳이 없으면 "끝" 하나). 상한에 걸리면 false.
    private bool TryAddReceivers(JourneyNode station, Rp rp, MessageSite s, LinkInfo childInfo,
                              HashSet<string> onPathIds, Int32 depth, HashSet<string> expandedIds)
    {
        var receivers = _keyReceivers.GetValueOrDefault((s.Channel, s.Key)) ?? [];
        if (receivers.Count == 0)
        {
            return TryAdd(station, () => Marker(JourneyKind.Exit, null, childInfo));
        }
        foreach (var r in receivers)
        {
            var next = new Rp(r.NodeId, r);
            if (!TryAdd(station, () => onPathIds.Contains(next.Id)
                    ? Marker(JourneyKind.Repeat, next, childInfo)
                    : BuildDown(next, childInfo, [.. onPathIds, rp.Id], depth + 1, expandedIds)))
            {
                return false;
            }
        }
        return true;
    }
}
