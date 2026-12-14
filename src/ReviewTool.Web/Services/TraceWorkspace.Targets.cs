using ReviewTool.Core;
using ReviewTool.Cpp;

namespace ReviewTool.Web.Services;

// 대상 추가: 폴더 고르기 → 설정 제안 → 저장
public sealed partial class TraceWorkspace
{
    // C++ 소스가 없고 .csproj·.cs 가 있으면 C# 감지기
    public TargetSuggestion Suggest(string folder) =>
        ReviewTool.CSharp.CSharpTargetDetector.IsCSharpFolder(folder)
            ? ReviewTool.CSharp.CSharpTargetDetector.Suggest(folder)
            : CppTargetDetector.Suggest(folder);

    public string SaveTarget(TargetConfig config, bool shouldOverwrite)
    {
        config.Name = CppTargetDetector.SanitizeName(config.Name);
        var path = config.Save(TargetsDirectory, shouldOverwrite);
        lock (_lock)
        {
            _graphs.Remove(config.Name);
            _indexes.Remove(config.Name);
        }
        // 같은 이름으로 덮어쓰면 이전 설정(다른 폴더일 수 있음)의 결과는 버린다. 색인 캐시는 clangd 가 알아서 갱신한다.
        var trace = new WorkPaths(DataDirectory, config.Name).TraceFile;
        if (File.Exists(trace))
        {
            File.Delete(trace);
        }
        Changed?.Invoke();
        return path;
    }

    public bool HasTarget(string name) => File.Exists(ConfigPath(CppTargetDetector.SanitizeName(name)));

    // 브라우저는 내 PC 폴더를 못 보므로 서버가 목록을 대신 읽어 준다(이 서버는 127.0.0.1 전용).
    public static IReadOnlyList<FolderEntry> ListFolders(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return DriveInfo.GetDrives().Where(d => d.IsReady)
                .Select(d => new FolderEntry(d.Name.TrimEnd('\\'), d.RootDirectory.FullName, false)).ToList();
        }
        var dir = new DirectoryInfo(path);
        if (!dir.Exists)
        {
            return [];
        }
        try
        {
            return dir.EnumerateDirectories()
                .Where(d => !d.Attributes.HasFlag(FileAttributes.Hidden) && !d.Name.StartsWith('.') &&
                            d.Name is not ("bin" or "obj" or "node_modules"))
                .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .Select(d => new FolderEntry(d.Name, d.FullName, IsProjectFolder(d)))
                .ToList();
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool IsProjectFolder(DirectoryInfo dir)
    {
        try
        {
            return dir.EnumerateFiles().Any(f => f.Extension is ".sln" or ".slnx" or ".vcxproj" or ".csproj" ||
                                                 f.Name is "CMakeLists.txt" or "compile_flags.txt" or
                                                 "compile_commands.json");
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
