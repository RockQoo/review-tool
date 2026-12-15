using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ReviewTool.Core;

// 트레일(8단계): 사람이 코드를 읽으며 고른 길을 여러 갈래 트리로 남긴다.
// 코드 스택은 분석기가 찾은 경로 하나지만, 트레일은 본문의 이름을 누를 때마다 그 정의가 "누른 노드의 자식"으로 붙는다.
// 같은 노드에서 누른 것끼리는 형제, 자식 안에서 누르면 손자. 저장: data/<대상>/trails/<id>.json (로컬 전용, 커밋 안 함).
//
// 열쇠는 검토 기록(ReviewLog)과 같이 이름|시그니처이고 파일·줄은 찾는 힌트다. 다시 분석하거나 코드를 고쳐도 노드는 남고,
// 그릴 때 지금 코드에서 다시 찾아(TrailLocator) 본문 지문이 다르면 "바뀜"으로 보인다(조용히 지우지 않는다).
// 노드 id 는 한 번 정하면 바뀌지 않으므로, 나중(8-C)에 메모를 노드 id + 본문 기준 줄 범위(Offset)로 붙일 수 있다.
public sealed class Trail
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    // 첫 노드가 뿌리(시작 함수). 순서는 만든 순서이고, 형제 순서는 TrailNode.Order 로 정한다.
    public List<TrailNode> Nodes { get; set; } = [];

    public TrailNode Root => Nodes[0];

    public TrailNode? Find(string id) => Nodes.FirstOrDefault(n => n.Id == id);

    public List<TrailNode> ChildrenOf(string id) => Nodes.Where(n => n.ParentId == id).OrderBy(n => n.Order).ToList();

    public TrailNode? ParentOf(TrailNode node) => node.ParentId is null ? null : Find(node.ParentId);

    // 형제 중 몇 번째인지(1부터). 부모 본문의 ①②… 번호와 자식 머리의 번호가 같다.
    public Int32 NumberOf(TrailNode node) => node.ParentId is null ? 0 : ChildrenOf(node.ParentId).IndexOf(node) + 1;

    public static Trail Start(DefinitionTarget target, string? name = null, DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.Now;
        var trail = new Trail
        {
            Id = TrailStore.NewId(at),
            Name = string.IsNullOrWhiteSpace(name) ? TraceQueries.ShortName(target.Name) : name.Trim(),
            CreatedAt = at,
            UpdatedAt = at,
        };
        trail.Nodes.Add(TrailNode.From(target, parentId: null, site: null, order: 0));
        return trail;
    }

    // 코드 스택 경로를 한 줄기 트레일로. steps[0] 이 뿌리, 나머지는 앞 단계 본문의 호출 위치(site)와 함께.
    public static Trail FromPath(IReadOnlyList<(DefinitionTarget Target, TrailSite? Site)> steps, string? name = null,
                                 DateTimeOffset? now = null)
    {
        if (steps.Count == 0)
        {
            throw new ArgumentException("경로가 비었습니다", nameof(steps));
        }
        var trail = Start(steps[0].Target, name, now);
        var parent = trail.Root;
        foreach (var (target, site) in steps.Skip(1))
        {
            parent = trail.Attach(parent.Id, site ?? new TrailSite(), target, now).Node;
        }
        return trail;
    }

    // 누른 자리에 이미 붙인 자식(다시 누르면 새로 만들지 않고 그 자식으로 간다)
    public TrailNode? ChildAt(string parentId, TrailSite site) =>
        ChildrenOf(parentId).FirstOrDefault(n => n.Site is { } s && s.IsSameSpot(site));

    // parent 본문의 site 에서 누른 이름의 정의를 parent 의 자식으로 붙인다. 같은 자리·같은 정의가 이미 있으면 그것을 돌려준다.
    public (TrailNode Node, bool Created) Attach(string parentId, TrailSite site, DefinitionTarget target,
                                                 DateTimeOffset? now = null)
    {
        if (Find(parentId) is null)
        {
            throw new ArgumentException($"없는 노드: {parentId}", nameof(parentId));
        }
        var key = TrailNode.KeyOf(target.Name, target.Signature, target.File);
        if (ChildrenOf(parentId)
                .FirstOrDefault(n => n.Site is { } s && s.IsSameSpot(site) && n.Key == key) is { } existing)
        {
            return (existing, false);
        }
        var order = Nodes.Where(n => n.ParentId == parentId).Select(n => n.Order).DefaultIfEmpty(-1).Max() + 1;
        var node = TrailNode.From(target, parentId, site, order);
        Nodes.Add(node);
        UpdatedAt = now ?? DateTimeOffset.Now;
        return (node, true);
    }

    // 노드와 그 아래 전부를 지운다. 뿌리는 지우지 않는다(트레일 삭제로).
    public bool TryRemove(string id)
    {
        var node = Find(id);
        if (node is null || node.ParentId is null)
        {
            return false;
        }
        var doomedIds = new HashSet<string>(Subtree(id));
        Nodes.RemoveAll(n => doomedIds.Contains(n.Id));
        UpdatedAt = DateTimeOffset.Now;
        return true;
    }

    public IEnumerable<string> Subtree(string id)
    {
        var pendingIds = new Stack<string>([id]);
        while (pendingIds.Count > 0)
        {
            var cur = pendingIds.Pop();
            yield return cur;
            foreach (var c in Nodes.Where(n => n.ParentId == cur))
            {
                pendingIds.Push(c.Id);
            }
        }
    }

    // 형제 사이에서 앞(-1)·뒤(+1)로 옮긴다. 기본 순서는 누른 순서다.
    public bool TryMove(string id, Int32 delta)
    {
        var node = Find(id);
        if (node?.ParentId is null || delta == 0)
        {
            return false;
        }
        var siblings = ChildrenOf(node.ParentId);
        var at = siblings.IndexOf(node);
        var to = at + Math.Sign(delta);
        if (to < 0 || to >= siblings.Count)
        {
            return false;
        }
        (siblings[at], siblings[to]) = (siblings[to], siblings[at]);
        for (var i = 0; i < siblings.Count; i++)
        {
            siblings[i].Order = i;
        }
        UpdatedAt = DateTimeOffset.Now;
        return true;
    }

    public void Rename(string name)
    {
        if (!string.IsNullOrWhiteSpace(name))
        {
            Name = name.Trim();
            UpdatedAt = DateTimeOffset.Now;
        }
    }

    // 뿌리에서 이 노드까지(뿌리가 먼저)
    public List<TrailNode> PathTo(string id)
    {
        var pathNodes = new List<TrailNode>();
        for (var n = Find(id); n is not null; n = ParentOf(n))
        {
            pathNodes.Insert(0, n);
            if (pathNodes.Count > Nodes.Count)
            {
                // 깨진 파일(부모 고리) 방어
                break;
            }
        }
        return pathNodes;
    }
}

public sealed class TrailNode
{
    public string Id { get; set; } = "";
    public string? ParentId { get; set; }
    // 형제 순서(기본: 누른 순서)
    public Int32 Order { get; set; }

    // 한정 이름
    public string Name { get; set; } = "";
    public DefinitionKind Kind { get; set; }
    // 범위 밖 정의: 따라가지 않는 잎
    [JsonPropertyName("External")]
    public bool IsExternal { get; set; }
    // 범위 안: 상대 경로, 밖: 절대 경로
    public string File { get; set; } = "";
    // 붙일 때의 위치(힌트). 그릴 때는 TrailLocator 가 지금 코드에서 다시 찾는다
    public Int32 StartLine { get; set; }
    public Int32 EndLine { get; set; }
    public Int32 NameLine { get; set; }
    public Int32 NameColumn { get; set; }
    public bool HasBody { get; set; }
    public string Signature { get; set; } = "";
    // 붙일 때(또는 "지금 코드로" 누를 때)의 본문 지문
    public string BodyHash { get; set; } = "";
    public string Via { get; set; } = "";
    [JsonPropertyName("Guess")]
    public bool IsGuess { get; set; }

    // 부모 본문에서 누른 자리. 뿌리는 null.
    public TrailSite? Site { get; set; }
    [JsonPropertyName("Collapsed")]
    public bool IsCollapsed { get; set; }

    // 검토 기록과 같은 열쇠(이름|시그니처, 시그니처가 없으면 이름|파일)
    public string Key => KeyOf(Name, Signature, File);

    public static string KeyOf(string name, string signature, string file) =>
        signature.Length > 0 ? $"{name}|{signature}" : $"{name}|{file}";

    public string ShortName => TrailText.LastSegment(Name);

    // 노드 id(Guid 16진수 앞자리) 길이
    private const Int32 IdLength = 12;

    public static TrailNode From(DefinitionTarget target, string? parentId, TrailSite? site, Int32 order) => new()
    {
        Id = Guid.NewGuid().ToString("N")[..IdLength],
        ParentId = parentId,
        Order = order,
        Site = site,
        Name = target.Name,
        Kind = target.Kind,
        IsExternal = target.IsExternal,
        File = target.File,
        StartLine = target.StartLine,
        EndLine = target.EndLine,
        NameLine = target.NameLine,
        NameColumn = target.NameColumn,
        HasBody = target.HasBody,
        Signature = target.Signature,
        BodyHash = target.BodyHash,
        Via = target.Via,
        IsGuess = target.IsGuess,
    };

    // 지금 코드 기준으로 위치·지문을 고친다("바뀜"을 사람이 확인했을 때)
    public void Accept(TrailBody body)
    {
        if (body.State is TrailState.Changed or TrailState.Moved)
        {
            StartLine = body.StartLine;
            EndLine = body.EndLine;
            NameLine = body.NameLine;
            NameColumn = body.NameColumn;
            Signature = body.Signature;
            BodyHash = body.BodyHash;
        }
    }
}

// 부모 본문에서 누른 자리. Offset 은 부모 본문 첫 줄 기준(함수가 파일 안에서 옮겨져도 맞게), Line 은 그때의 줄(참고용).
public sealed class TrailSite
{
    public Int32 Offset { get; set; }
    public Int32 Line { get; set; }
    public Int32 Column { get; set; }
    // 누른 이름(Move, world_)
    public string Text { get; set; } = "";

    public bool IsSameSpot(TrailSite other) => Offset == other.Offset && Column == other.Column && Text == other.Text;
}

// 트레일 파일 읽기·쓰기. data/<대상>/trails/<id>.json
public static partial class TrailStore
{
    private static readonly JsonSerializerOptions s_json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    public static string DirectoryOf(WorkPaths paths) => Path.Combine(paths.Directory, "trails");

    // 트레일 id 끝에 붙이는 Guid 16진수 앞자리 수
    private const Int32 IdSuffixLength = 6;

    public static string NewId(DateTimeOffset at) =>
        $"{at:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..IdSuffixLength]}";

    // id 는 파일 이름이 된다. 경로 문자를 막는다(../ 등).
    public static bool IsValidId(string id) => IdPattern().IsMatch(id);

    public static string PathOf(WorkPaths paths, string id) =>
        IsValidId(id)
            ? Path.Combine(DirectoryOf(paths), id + ".json")
            : throw new ArgumentException($"잘못된 트레일 id: {id}", nameof(id));

    // 최근에 고친 것이 먼저. 깨진 파일은 건너뛴다(목록에서 빠질 뿐 지우지 않는다).
    public static List<Trail> List(WorkPaths paths)
    {
        var dir = DirectoryOf(paths);
        if (!Directory.Exists(dir))
        {
            return [];
        }
        return Directory.EnumerateFiles(dir, "*.json")
            .Select(f => TryLoadFile(f))
            .OfType<Trail>()
            .OrderByDescending(t => t.UpdatedAt)
            .ToList();
    }

    public static Trail? Load(WorkPaths paths, string id) => IsValidId(id) ? TryLoadFile(PathOf(paths, id)) : null;

    private static Trail? TryLoadFile(string path)
    {
        try
        {
            var trail = File.Exists(path) ? JsonSerializer.Deserialize<Trail>(File.ReadAllText(path), s_json) : null;
            return trail is { Nodes.Count: > 0 } && IsValidId(trail.Id) && IsWellFormedTree(trail) ? trail : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // 손으로 고치거나 쓰다 깨진 파일 방어: 뿌리(첫 노드)만 부모가 없고, id 가 겹치지 않고, 모든 노드가 뿌리까지 고리 없이 닿는다.
    // 어기면 목록에서 뺀다(화면이 자식을 따라 재귀로 그리므로 고리가 있으면 끝나지 않는다).
    private static bool IsWellFormedTree(Trail trail)
    {
        var parentIds = new Dictionary<string, string?>();
        foreach (var n in trail.Nodes)
        {
            if (!parentIds.TryAdd(n.Id, n.ParentId))
            {
                return false;
            }
        }
        if (trail.Nodes[0].ParentId is not null || trail.Nodes.Skip(1).Any(n => n.ParentId is null))
        {
            return false;
        }
        foreach (var n in trail.Nodes)
        {
            var steps = 0;
            for (var id = n.ParentId; id is not null; id = parentIds[id])
            {
                if (!parentIds.ContainsKey(id) || ++steps > trail.Nodes.Count)
                {
                    return false;
                }
            }
        }
        return true;
    }

    // 임시 파일에 쓰고 바꿔치기(쓰다 끊겨도 기존 파일이 깨지지 않게)
    public static void Save(WorkPaths paths, Trail trail)
    {
        var path = PathOf(paths, trail.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(trail, s_json));
        File.Move(temp, path, overwrite: true);
    }

    public static bool TryDelete(WorkPaths paths, string id)
    {
        if (!IsValidId(id))
        {
            return false;
        }
        var path = PathOf(paths, id);
        if (!File.Exists(path))
        {
            return false;
        }
        File.Delete(path);
        return true;
    }

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex IdPattern();
}

// 코드 줄에서 누를 수 있는 이름 나누기·찾기. 화면이 줄을 그릴 때와 정의 위치를 정할 때 같은 규칙을 쓴다.
public static partial class TrailText
{
    public static string LastSegment(string name)
    {
        var cut = name.LastIndexOf("::", StringComparison.Ordinal);
        var tail = cut >= 0 ? name[(cut + 2)..] : name;
        var paren = tail.IndexOf('(');
        return paren > 0 ? tail[..paren] : tail;
    }

    // 줄 안의 이름 조각(열 위치, 글자). 키워드·숫자는 빼지 않는다(화면이 CodeColor 의 종류로 거른다).
    public static IEnumerable<(Int32 Column, string Text)> Identifiers(string text)
    {
        foreach (Match m in Word().Matches(text))
        {
            yield return (m.Index, m.Value);
        }
    }

    // lines 안에서 name 이 처음 나오는 곳(줄은 1부터, 열은 0부터). 주석·문자열 안은 대충 건너뛴다. 없으면 (0, -1).
    public static (Int32 Line, Int32 Column) FindName(IReadOnlyList<string> lines, string name)
    {
        if (name.Length == 0)
        {
            return (0, -1);
        }
        for (var i = 0; i < lines.Count; i++)
        {
            var text = lines[i];
            var comment = text.IndexOf("//", StringComparison.Ordinal);
            foreach (Match m in Word().Matches(text))
            {
                if (comment >= 0 && m.Index > comment)
                {
                    break;
                }
                if (m.Value == name)
                {
                    return (i + 1, m.Index);
                }
            }
        }
        return (0, -1);
    }

    // 한 줄에서 이름이 나오는 열들(코드가 옮겨졌을 때 다시 찾기용)
    public static IEnumerable<Int32> Occurrences(string text, string name)
    {
        foreach (Match m in Word().Matches(text))
        {
            if (m.Value == name)
            {
                yield return m.Index;
            }
        }
    }

    private const Int32 MaxCircledNumber = 20;

    // 원(①…⑳), 넘으면 (21)
    public static string Circled(Int32 n) =>
        n is >= 1 and <= MaxCircledNumber ? ((char)('①' + n - 1)).ToString() : $"({n})";

    [GeneratedRegex(@"[A-Za-z_]\w*")]
    private static partial Regex Word();
}
