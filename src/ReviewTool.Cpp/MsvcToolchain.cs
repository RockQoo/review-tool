using System.Diagnostics;

namespace ReviewTool.Cpp;

// clang 이 새 Visual Studio(18 등)를 스스로 못 찾으면 <cstddef> 부터 깨져서 호출 해석이 전부 무너진다.
// 그래서 vswhere 로 MSVC 와 Windows SDK 의 include 경로를 찾아 직접 넘긴다.
public sealed record MsvcToolchain(string ToolsVersion, IReadOnlyList<string> SystemIncludes)
{
    // 14.51 -> 19.51 (_MSC_VER 흉내)
    public string CompatibilityVersion => ToolsVersion.Split('.') is [_, var minor, ..] ? $"19.{minor}" : "19.40";

    // Windows SDK include 아래에서 넘길 하위 폴더
    private static readonly string[] s_sdkIncludeFolders = ["ucrt", "um", "shared", "winrt", "cppwinrt"];

    public static MsvcToolchain? Detect(List<string> diagnostics)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }
        var install = FindVisualStudio(diagnostics);
        if (install is null)
        {
            return null;
        }

        var msvcRoot = Path.Combine(install, @"VC\Tools\MSVC");
        var version = FindMsvcVersion(install, msvcRoot);
        if (version is null)
        {
            diagnostics.Add($"MSVC 도구 폴더가 비어 있음: {msvcRoot}");
            return null;
        }

        var includes = new List<string> { Path.Combine(msvcRoot, version!, "include") };
        includes.AddRange(WindowsSdkIncludes(diagnostics));
        return new MsvcToolchain(version!, includes);
    }

    // C++ 도구가 설치된 최신 Visual Studio 의 설치 폴더. 못 찾으면 이유를 남기고 null.
    private static string? FindVisualStudio(List<string> diagnostics)
    {
        var vswhere = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                                   @"Microsoft Visual Studio\Installer\vswhere.exe");
        if (!File.Exists(vswhere))
        {
            diagnostics.Add("vswhere 가 없어 MSVC 헤더 경로를 찾지 못했습니다(표준 라이브러리 해석이 깨질 수 있음).");
            return null;
        }

        var install = Run(vswhere, "-latest", "-prerelease", "-products", "*",
                          "-requires", "Microsoft.VisualStudio.Component.VC.Tools.x86.x64", "-property",
                          "installationPath");
        if (string.IsNullOrWhiteSpace(install))
        {
            diagnostics.Add("C++ 도구가 설치된 Visual Studio 를 찾지 못했습니다.");
            return null;
        }
        return install;
    }

    // 기본 도구 버전(Microsoft.VCToolsVersion.default.txt), 없거나 폴더가 없으면 가장 높은 버전 폴더.
    private static string? FindMsvcVersion(string install, string msvcRoot)
    {
        var defaultFile = Path.Combine(install, @"VC\Auxiliary\Build\Microsoft.VCToolsVersion.default.txt");
        var version = File.Exists(defaultFile) ? File.ReadAllText(defaultFile).Trim() : null;
        if (version is null || !Directory.Exists(Path.Combine(msvcRoot, version)))
        {
            version =
                Directory.EnumerateDirectories(msvcRoot).Select(Path.GetFileName)
                    .OrderByDescending(v => Version.TryParse(v, out var x) ? x : new Version()).FirstOrDefault();
        }
        return version;
    }

    // 가장 높은 Windows 10/11 SDK 의 include 하위 폴더들. SDK 가 없으면 이유를 남긴다.
    private static List<string> WindowsSdkIncludes(List<string> diagnostics)
    {
        var kits =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                         @"Windows Kits\10\Include");
        if (!Directory.Exists(kits))
        {
            diagnostics.Add("Windows SDK 를 찾지 못했습니다.");
            return [];
        }
        var sdk = Directory.EnumerateDirectories(kits)
            .Where(d => Directory.Exists(Path.Combine(d, "ucrt")))
            .OrderByDescending(d => Version.TryParse(Path.GetFileName(d), out var v) ? v : new Version())
            .FirstOrDefault();
        return sdk is null
            ? []
            : s_sdkIncludeFolders.Select(s => Path.Combine(sdk, s)).Where(Directory.Exists).ToList();
    }

    private static string Run(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return output.Trim().Split('\n').FirstOrDefault()?.Trim() ?? "";
    }
}
