using System.Globalization;

namespace ReviewTool.Core;

// 비교 기준 보관: data/<대상>/snapshots/
//  - previous.json : 재분석 직전 결과(자동, 항상 하나)
//  - <시각>.json   : 사용자가 "기준으로 저장"한 것
public static class SnapshotStore
{
    public const string PreviousId = "previous";

    public sealed record Snapshot(string Id, string Label, DateTimeOffset AnalyzedAt);

    // 읽기 전용 경로(만들지 않음)
    public static string DirectoryPath(WorkPaths paths) => Path.Combine(paths.Directory, "snapshots");

    // 쓰기용: 없으면 만든다
    public static string Directory(WorkPaths paths) =>
        System.IO.Directory.CreateDirectory(DirectoryPath(paths)).FullName;

    // 새 결과를 저장하기 직전에 부른다: 지금 trace.json 을 previous.json 으로 옮겨 둔다.
    public static void KeepPrevious(WorkPaths paths)
    {
        if (File.Exists(paths.TraceFile))
        {
            File.Copy(paths.TraceFile, Path.Combine(Directory(paths), PreviousId + ".json"), overwrite: true);
        }
    }

    public static Snapshot SaveBaseline(WorkPaths paths, TraceGraph graph)
    {
        var id = graph.AnalyzedAt.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        TraceStore.Save(graph, Path.Combine(Directory(paths), id + ".json"));
        return new Snapshot(id, Label(id, graph.AnalyzedAt), graph.AnalyzedAt);
    }

    public static IReadOnlyList<Snapshot> List(WorkPaths paths)
    {
        var snapshots = new List<Snapshot>();
        var dir = DirectoryPath(paths);
        if (!System.IO.Directory.Exists(dir))
        {
            return snapshots;
        }
        foreach (var file in System.IO.Directory.EnumerateFiles(dir, "*.json"))
        {
            // 목록에는 분석 시각만 필요하다. 그래프 전체(코드 포함)를 읽지 않고 앞부분의 analyzedAt 만 읽는다.
            var id = Path.GetFileNameWithoutExtension(file);
            if (ReadAnalyzedAt(file) is { } at)
            {
                snapshots.Add(new Snapshot(id, Label(id, at), at));
            }
        }
        // 직전 분석이 맨 앞, 나머지는 최신순
        return snapshots.OrderBy(s => s.Id == PreviousId ? 0 : 1).ThenByDescending(s => s.AnalyzedAt).ToList();
    }

    public static TraceGraph? Load(WorkPaths paths, string id) =>
        id.Any(c => c is '/' or '\\' or '.')
            ? null
            : TraceStore.TryLoad(Path.Combine(DirectoryPath(paths), id + ".json"));

    private static string Label(string id, DateTimeOffset analyzedAt) =>
        (id == PreviousId ? "직전 분석" : "저장한 기준") + $" ({analyzedAt.ToLocalTime():MM-dd HH:mm})";

    // analyzedAt 을 찾으려고 파일 앞에서 읽는 바이트 수
    private const Int32 HeadByteCount = 4096;

    // 최상위 "analyzedAt" 만 찾고 멈춘다(TraceGraph 직렬화에서 앞쪽에 있다). 형식이 다르면 null.
    internal static DateTimeOffset? ReadAnalyzedAt(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            var headBytes = new Byte[Math.Min(stream.Length, HeadByteCount)];
            var read = stream.Read(headBytes, 0, headBytes.Length);
            return FindAnalyzedAt(headBytes.AsSpan(0, read), isFinalBlock: read == stream.Length);
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or InvalidOperationException or
                                   FormatException)
        {
        }
        return null;
    }

    // 예외(JsonException 등)는 부르는 쪽이 받는다
    private static DateTimeOffset? FindAnalyzedAt(ReadOnlySpan<Byte> head, bool isFinalBlock)
    {
        var reader = new System.Text.Json.Utf8JsonReader(head, isFinalBlock: isFinalBlock, state: default);
        while (reader.Read())
        {
            if (reader.TokenType == System.Text.Json.JsonTokenType.PropertyName && reader.CurrentDepth == 1 &&
                reader.ValueTextEquals("analyzedAt") && reader.Read())
            {
                return reader.GetDateTimeOffset();
            }
            if (reader.CurrentDepth == 1 &&
                reader.TokenType is System.Text.Json.JsonTokenType.StartArray or
                System.Text.Json.JsonTokenType.StartObject)
            {
                reader.Skip();
            }
        }
        return null;
    }
}
