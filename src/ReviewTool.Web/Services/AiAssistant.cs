using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using ReviewTool.Core;

namespace ReviewTool.Web.Services;

// 화면에서 받은 질문을 내 PC 의 AI CLI(Claude Code / Codex)로 헤드리스 실행하고 답을 흘려 보낸다.
// 사용자가 "보내기"를 누를 때만 실행한다. 보내는 내용은 화면에 보이는 문맥 + 질문뿐이고,
// AI 는 대상 폴더를 작업 폴더로 받아 읽기만 한다(Claude: 읽기 도구만, Codex: read-only 샌드박스).
public sealed class AiAssistant(ILogger<AiAssistant> logger)
{
    public sealed record Provider(string Id, string Name, string Executable, IReadOnlyList<string> Args,
                                  Func<string, IEnumerable<AiEvent>> Parse);

    private static readonly TimeSpan s_timeout = TimeSpan.FromMinutes(15);
    private IReadOnlyList<Provider>? _providers;

    public IReadOnlyList<Provider> AvailableProviders => _providers ??= Detect();

    public async IAsyncEnumerable<AiEvent> AskAsync(string providerId, string prompt, string workingDirectory,
                                                    [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var provider = AvailableProviders.FirstOrDefault(p => p.Id == providerId);
        if (provider is null)
        {
            yield return new AiEvent(AiEventKind.Error, "AI CLI 를 찾지 못했습니다(claude 또는 codex 가 PATH 에 있어야 합니다).");
            yield break;
        }
        var channel = Channel.CreateUnbounded<AiEvent>();
        var stderrLines = new Queue<string>();
        var process = TryStart(CreateStartInfo(provider, workingDirectory), provider, channel.Writer);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(s_timeout);
        var pump = process is null
            ? null
            : PumpAsync(process, prompt, provider, channel.Writer, stderrLines, timeout.Token);
        try
        {
            await foreach (var ev in channel.Reader.ReadAllAsync(CancellationToken.None))
            {
                yield return ev;
            }
        }
        finally
        {
            await StopAsync(process, pump);
        }
    }

    private static ProcessStartInfo CreateStartInfo(Provider provider, string workingDirectory)
    {
        var psi = new ProcessStartInfo(provider.Executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new System.Text.UTF8Encoding(false),
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
            WorkingDirectory = Directory.Exists(workingDirectory) ? workingDirectory : Path.GetTempPath(),
        };
        // 인자는 고정값만. 질문·코드는 표준 입력으로 넘긴다(명령줄로 해석될 일이 없게).
        foreach (var a in provider.Args)
        {
            psi.ArgumentList.Add(a);
        }
        return psi;
    }

    // 시작하지 못하면 오류를 채널에 쓰고 닫은 뒤 null
    private Process? TryStart(ProcessStartInfo psi, Provider provider, ChannelWriter<AiEvent> writer)
    {
        try
        {
            return Process.Start(psi) ?? throw new InvalidOperationException("프로세스를 시작하지 못함");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "AI CLI 실행 실패 {Provider}", provider.Name);
            writer.TryWrite(new AiEvent(AiEventKind.Error, $"{provider.Name} 실행 실패: {ex.Message}"));
            writer.TryComplete();
            return null;
        }
    }

    // 답 읽기를 마치거나 화면이 그만 읽으면 프로세스를 끝내고 흘려 보내기 작업을 기다린 뒤 정리한다
    private static async Task StopAsync(Process? process, Task? pump)
    {
        if (process is null)
        {
            return;
        }
        Kill(process);
        if (pump is not null)
        {
            await pump;
        }
        process.Dispose();
    }

    // 오류 안내에 남기는 표준 오류 끝 줄 수
    private const Int32 MaxStderrLines = 20;

    private static async Task PumpAsync(Process process, string prompt, Provider provider,
                                        ChannelWriter<AiEvent> writer,
                                 Queue<string> stderrLines, CancellationToken ct)
    {
        // 취소는 프로세스를 끝내는 것(reg)으로 처리한다. 작업 시작·출력 읽기에 토큰을 넘기면 취소 예외가 나서
        // 아래의 "중단했습니다." 알림과 정리 순서가 깨지므로 일부러 CancellationToken.None 을 넘긴다.
        using var reg = ct.Register(() => Kill(process));
        var errTask = ReadStderrAsync(process, stderrLines);
        // 입력 쓰기와 출력 읽기를 함께 진행한다. 입력(문맥)이 파이프보다 크고 CLI 가 먼저 출력을 채우면
        // 순서대로 하면 서로 기다리며 멈춘다.
        var inTask = WriteInputAsync(process, prompt, ct);
        try
        {
            var isFinished = await ForwardOutputAsync(process, provider, writer);
            await process.WaitForExitAsync(CancellationToken.None);
            await errTask;
            await inTask;
            WriteEnd(process, provider, writer, stderrLines, isFinished, ct);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            writer.TryWrite(new AiEvent(AiEventKind.Error, ct.IsCancellationRequested ? "중단했습니다." : ex.Message));
        }
        finally
        {
            writer.TryComplete();
        }
    }

    // 표준 출력의 줄마다 해석한 사건을 흘려 보낸다. CLI 가 끝(완료·오류)을 알렸으면 true
    private static async Task<bool> ForwardOutputAsync(Process process, Provider provider,
                                                       ChannelWriter<AiEvent> writer)
    {
        var isFinished = false;
        while (await process.StandardOutput.ReadLineAsync(CancellationToken.None) is { } line)
        {
            foreach (var ev in provider.Parse(line))
            {
                isFinished |= ev.Kind is AiEventKind.Done or AiEventKind.Error;
                writer.TryWrite(ev);
            }
        }
        return isFinished;
    }

    // 표준 오류는 끝 MaxStderrLines 줄만 남긴다
    private static Task ReadStderrAsync(Process process, Queue<string> stderrLines) => Task.Run(async () =>
    {
        while (await process.StandardError.ReadLineAsync() is { } line)
        {
            lock (stderrLines)
            {
                stderrLines.Enqueue(line);
                if (stderrLines.Count > MaxStderrLines)
                {
                    stderrLines.Dequeue();
                }
            }
        }
    }, CancellationToken.None);

    private static Task WriteInputAsync(Process process, string prompt, CancellationToken ct) => Task.Run(async () =>
    {
        try
        {
            await process.StandardInput.WriteAsync(prompt.AsMemory(), ct);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // 프로세스가 먼저 끝났거나 취소: 출력 쪽에서 결과로 알린다
        }
        finally
        {
            try
            {
                process.StandardInput.Close();
            }
            catch (IOException)
            {
            }
        }
    }, CancellationToken.None);

    // 프로세스가 끝난 뒤의 마지막 알림: 중단, 또는 CLI 가 끝을 알리지 않았으면 종료 코드로 성공·실패
    private static void WriteEnd(Process process, Provider provider, ChannelWriter<AiEvent> writer,
                                 Queue<string> stderrLines, bool isFinished, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            writer.TryWrite(new AiEvent(AiEventKind.Error, "중단했습니다."));
        }
        else if (!isFinished)
        {
            string tail;
            lock (stderrLines)
            {
                tail = string.Join("\n", stderrLines);
            }
            writer.TryWrite(process.ExitCode == 0
                ? new AiEvent(AiEventKind.Done, "")
                : new AiEvent(AiEventKind.Error, $"{provider.Name} 종료 코드 {process.ExitCode}\n{tail}".Trim()));
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private static List<Provider> Detect()
    {
        var providers = new List<Provider>();
        var pathDirs =
            (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Where(d => d.Length > 0)
                .ToList();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        pathDirs.Add(Path.Combine(home, ".local", "bin"));

        var claude = FindIn(pathDirs, OperatingSystem.IsWindows() ? "claude.exe" : "claude");
        if (claude is not null)
        {
            providers.Add(new Provider("claude", "Claude Code", claude,
            [
                "-p", "--output-format", "stream-json", "--verbose", "--include-partial-messages",
                // 읽기 도구만
                "--tools", "Read,Grep,Glob",
                // 사용자 MCP 서버는 붙이지 않는다
                "--strict-mcp-config",
                "--no-session-persistence",
            ], AiStreamParser.ParseClaude));
        }
        if (CodexProvider(pathDirs) is { } codex)
        {
            providers.Add(codex);
        }
        return providers;
    }

    private static string? FindIn(List<string> pathDirs, string file) =>
        pathDirs.Select(d => Path.Combine(d, file)).FirstOrDefault(File.Exists);

    // codex 는 npm 래퍼(codex.cmd)라 cmd 를 거치지 않게 node 로 스크립트를 직접 실행한다.
    private static Provider? CodexProvider(List<string> pathDirs)
    {
        var codexCmd = FindIn(pathDirs, OperatingSystem.IsWindows() ? "codex.cmd" : "codex");
        if (codexCmd is null)
        {
            return null;
        }
        var dir = Path.GetDirectoryName(codexCmd)!;
        var script = Path.Combine(dir, "node_modules", "@openai", "codex", "bin", "codex.js");
        var node = File.Exists(Path.Combine(dir, "node.exe"))
            ? Path.Combine(dir, "node.exe")
            : FindIn(pathDirs, OperatingSystem.IsWindows() ? "node.exe" : "node");
        if (OperatingSystem.IsWindows() && File.Exists(script) && node is not null)
        {
            return new Provider("codex", "Codex", node,
                [script, "exec", "--json", "--sandbox", "read-only", "--skip-git-repo-check", "-"],
                AiStreamParser.ParseCodex);
        }
        if (!OperatingSystem.IsWindows())
        {
            return new Provider("codex", "Codex", codexCmd,
                ["exec", "--json", "--sandbox", "read-only", "--skip-git-repo-check", "-"],
                AiStreamParser.ParseCodex);
        }
        return null;
    }
}
