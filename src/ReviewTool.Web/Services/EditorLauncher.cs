using System.Diagnostics;

namespace ReviewTool.Web.Services;

// 보던 줄을 편집기에서 연다. 이 도구는 읽기 전용이라 고치는 일은 편집기에서 한다.
// 서버가 내 PC 에서 도는 로컬 도구라 편집기를 직접 실행할 수 있다(127.0.0.1 전용).
public sealed class EditorLauncher(ILogger<EditorLauncher> logger)
{
    public sealed record Editor(string Id, string Name, string Executable);

    private IReadOnlyList<Editor>? _editors;

    public IReadOnlyList<Editor> AvailableEditors => _editors ??= Detect();

    public string? Open(string editorId, string file, Int32 line)
    {
        var editor = AvailableEditors.FirstOrDefault(e => e.Id == editorId) ??
                     (AvailableEditors.Count > 0 ? AvailableEditors[0] : null);
        if (editor is null)
        {
            return "Visual Studio 나 VS Code 를 찾지 못했습니다.";
        }
        if (!File.Exists(file))
        {
            return $"파일이 없습니다: {file}";
        }
        var psi = new ProcessStartInfo(editor.Executable) { UseShellExecute = false, CreateNoWindow = true };
        ClearHostEnvironment(psi);
        AddGoToArguments(psi, editor.Id, file, line);
        try
        {
            Process.Start(psi)?.Dispose();
            return null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "편집기 실행 실패 {Editor}", editor.Name);
            return $"{editor.Name} 실행 실패: {ex.Message}";
        }
    }

    // 편집기마다 "이 파일의 이 줄로 가기" 인자
    private static void AddGoToArguments(ProcessStartInfo psi, string editorId, string file, Int32 line)
    {
        switch (editorId)
        {
            case "vs":
                // 열려 있는 VS 인스턴스가 있으면 거기서 연다
                psi.ArgumentList.Add("/edit");
                psi.ArgumentList.Add(file);
                psi.ArgumentList.Add("/command");
                psi.ArgumentList.Add($"Edit.GoTo {Math.Max(1, line)}");
                break;
            default:
                // 셸(cmd)을 거치지 않는다: 경로에 & 같은 문자가 있으면 명령으로 해석될 수 있다
                psi.ArgumentList.Add("--goto");
                psi.ArgumentList.Add($"{file}:{Math.Max(1, line)}");
                break;
        }
    }

    // 이 서버를 VS Code 확장(Claude Code 등) 안에서 띄우면 ELECTRON_RUN_AS_NODE=1 과 VSCODE_* 를 물려받는다.
    // 그대로 Code.exe 를 실행하면 창이 아니라 Node 로 돌아 아무 일 없이 끝난다(실측 2026-11-21). 편집기에는 넘기지 않는다.
    public static void ClearHostEnvironment(ProcessStartInfo psi)
    {
        foreach (var key in psi.Environment.Keys.ToList())
        {
            if (key.StartsWith("ELECTRON_", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("VSCODE_", StringComparison.OrdinalIgnoreCase))
            {
                psi.Environment.Remove(key);
            }
        }
    }

    private static List<Editor> Detect()
    {
        var editors = new List<Editor>();
        if (OperatingSystem.IsWindows() && FindVisualStudio() is { } devenv)
        {
            editors.Add(new Editor("vs", "Visual Studio", devenv));
        }
        if (FindVsCode() is { } exe)
        {
            editors.Add(new Editor("vscode", "VS Code", exe));
        }
        return editors;
    }

    // vswhere 로 찾은 최신 Visual Studio 의 devenv.exe
    private static string? FindVisualStudio()
    {
        var vswhere = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                                   @"Microsoft Visual Studio\Installer\vswhere.exe");
        if (!File.Exists(vswhere))
        {
            return null;
        }
        var devenv =
            RunFirstLine(vswhere, "-latest", "-prerelease", "-products", "*", "-property", "productPath");
        return devenv.EndsWith("devenv.exe", StringComparison.OrdinalIgnoreCase) && File.Exists(devenv) ? devenv : null;
    }

    // VS Code: PATH 의 <설치>\bin\code.cmd 옆 상위 폴더의 Code.exe 를 직접 실행한다
    private static string? FindVsCode()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (dir.Length == 0 || !File.Exists(Path.Combine(dir, "code.cmd")))
            {
                continue;
            }
            var exe = Path.GetFullPath(Path.Combine(dir, "..", "Code.exe"));
            if (File.Exists(exe))
            {
                return exe;
            }
        }
        return null;
    }

    private static string RunFirstLine(string exe, params string[] args)
    {
        var psi =
            new ProcessStartInfo(exe) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return output.Split('\n').FirstOrDefault()?.Trim() ?? "";
    }
}
