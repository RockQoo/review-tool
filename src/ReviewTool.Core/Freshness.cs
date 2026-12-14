using System.Security.Cryptography;

namespace ReviewTool.Core;

// 분석에 쓴 입력 파일 하나의 지문. 크기·수정 시각이 같으면 같은 것으로 보고, 다르면 내용 해시로 다시 확인한다
// (git checkout 처럼 시각만 바뀌는 경우를 "바뀜"으로 세지 않으려고).
public sealed class InputFile
{
    // 루트 기준 상대 경로
    public string File { get; set; } = "";
    public Int64 Size { get; set; }
    public Int64 LastWriteTicks { get; set; }
    public string Hash { get; set; } = "";

    public static InputFile Read(string root, string path)
    {
        var info = new FileInfo(path);
        return new InputFile
        {
            File = Path.GetRelativePath(root, path).Replace('\\', '/'),
            Size = info.Length,
            LastWriteTicks = info.LastWriteTimeUtc.Ticks,
            Hash = HashOf(path),
        };
    }

    public static string HashOf(string path)
    {
        using var stream = System.IO.File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream))[..Freshness.HashLength];
    }
}

public enum FreshnessState
{
    // 기록한 입력과 지금 파일이 모두 같다
    Fresh,
    // 바뀐 파일, 지운 파일, 새 파일, 설정 변경 중 하나 이상
    Stale,
    // 확인할 수 없다(입력 기록이 없는 옛 결과 등). Fresh 라고 하지 않는다
    Unknown,
}

public sealed record FreshnessReport(FreshnessState State, IReadOnlyList<string> ChangedFiles,
                                     IReadOnlyList<string> AddedFiles,
                                     IReadOnlyList<string> RemovedFiles, bool IsConfigChanged, string? Reason = null)
{
    public Int32 Count => ChangedFiles.Count + AddedFiles.Count + RemovedFiles.Count + (IsConfigChanged ? 1 : 0);

    public bool IsChanged(string relativeFile) =>
        ChangedFiles.Contains(relativeFile, StringComparer.OrdinalIgnoreCase) ||
        RemovedFiles.Contains(relativeFile, StringComparer.OrdinalIgnoreCase);
}

public static class Freshness
{
    // currentFiles: 지금 분석한다면 입력이 될 파일들(절대 경로). 언어 어댑터가 같은 규칙으로 만든다.
    public static FreshnessReport Evaluate(TraceGraph graph, IEnumerable<string> currentFiles,
                                           string? currentConfigHash)
    {
        if (graph.Inputs.Count == 0)
        {
            return new FreshnessReport(FreshnessState.Unknown, [], [], [], false, "입력 기록이 없는 결과입니다(이전 버전).");
        }
        var root = graph.RootDirectory;
        if (!Directory.Exists(root))
        {
            return new FreshnessReport(FreshnessState.Unknown, [], [], [], false, $"분석한 폴더가 없습니다: {root}");
        }

        var recordedInputs = graph.Inputs.ToDictionary(i => i.File, StringComparer.OrdinalIgnoreCase);
        var (seenFiles, changedFiles, addedFiles) = ScanCurrentFiles(root, currentFiles, recordedInputs);
        var removedFiles = recordedInputs.Keys.Where(k => !seenFiles.Contains(k)).ToList();
        var isConfigChanged = currentConfigHash is not null && graph.ConfigHash.Length > 0 &&
            currentConfigHash != graph.ConfigHash;
        var state = changedFiles.Count + addedFiles.Count + removedFiles.Count == 0 && !isConfigChanged
            ? FreshnessState.Fresh
            : FreshnessState.Stale;
        return new FreshnessReport(state, changedFiles.Order().ToList(), addedFiles.Order().ToList(),
                                   removedFiles.Order().ToList(),
                                   isConfigChanged);
    }

    // 지금 파일들을 기록과 맞춰 본 파일·바뀐 파일·새 파일(모두 상대 경로)을 가른다
    private static (HashSet<string> SeenFiles, List<string> ChangedFiles, List<string> AddedFiles) ScanCurrentFiles(
        string root, IEnumerable<string> currentFiles, Dictionary<string, InputFile> recordedInputs)
    {
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var changedFiles = new List<string>();
        var addedFiles = new List<string>();
        foreach (var path in currentFiles)
        {
            var rel = Path.GetRelativePath(root, path).Replace('\\', '/');
            seenFiles.Add(rel);
            if (!recordedInputs.TryGetValue(rel, out var before))
            {
                addedFiles.Add(rel);
                continue;
            }
            if (IsContentChanged(path, before))
            {
                changedFiles.Add(rel);
            }
        }
        return (seenFiles, changedFiles, addedFiles);
    }

    private static bool IsContentChanged(string path, InputFile before)
    {
        var info = new FileInfo(path);
        if (info.Length == before.Size && info.LastWriteTimeUtc.Ticks == before.LastWriteTicks)
        {
            return false;
        }
        return info.Length != before.Size || InputFile.HashOf(path) != before.Hash;
    }

    // 파일·설정 지문으로 남기는 SHA-256 16진수 앞자리 수
    internal const Int32 HashLength = 16;

    public static string HashText(string text) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..HashLength];
}
