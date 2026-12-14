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

        var channel = Channel.CreateUnbounded<AiEvent>();
        var stderrLines = new Queue<string>();
        Process? process = null;
        try
        {
            process = Process.Start(psi) ?? throw new InvalidOperationException("프로세스를 시작하지 못함");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "AI CLI 실행 실패 {Provider}", provider.Name);
            channel.Writer.TryWrite(new AiEvent(AiEventKind.Error, $"{provider.Name} 실행 실패: {ex.Message}"));
            channel.Writer.TryComplete();
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(s_timeout);
        Task? pump = null;
        if (process is not null)
        {
            pump = PumpAsync(process, prompt, provider, channel.Writer, stderrLines, timeout.Token);
        }

        try
        {
            await foreach (var ev in channel.Reader.ReadAllAsync(CancellationToken.None))
            {
                yield return ev;
            }
        }
        finally
        {
            if (process is not null)
            {
                Kill(process);
                if (pump is not null)
                {
                    await pump;
                }
                process.Dispose();
            }
        }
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
        var errTask = Task.Run(async () =>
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
        var isFinished = false;
        // 입력 쓰기와 출력 읽기를 함께 진행한다. 입력(문맥)이 파이프보다 크고 CLI 가 먼저 출력을 채우면
        // 순서대로 하면 서로 기다리며 멈춘다.
        var inTask = Task.Run(async () =>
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
        try
        {
            while (await process.StandardOutput.ReadLineAsync(CancellationToken.None) is { } line)
            {
                foreach (var ev in provider.Parse(line))
                {
                    isFinished |= ev.Kind is AiEventKind.Done or AiEventKind.Error;
                    writer.TryWrite(ev);
                }
            }
            await process.WaitForExitAsync(CancellationToken.None);
            await errTask;
            await inTask;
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
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            writer.TryWrite(new AiEvent(AiEventKind.Error, ct.IsCancellationRequested ? "중단했습니다." : ex.Message));
        }
        finally
        {
            writer.TryComplete();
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

        string? Find(string file) => pathDirs.Select(d => Path.Combine(d, file)).FirstOrDefault(File.Exists);

        var claude = Find(OperatingSystem.IsWindows() ? "claude.exe" : "claude");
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

        // codex 는 npm 래퍼(codex.cmd)라 cmd 를 거치지 않게 node 로 스크립트를 직접 실행한다.
        var codexCmd = Find(OperatingSystem.IsWindows() ? "codex.cmd" : "codex");
        if (codexCmd is not null)
        {
            var dir = Path.GetDirectoryName(codexCmd)!;
            var script = Path.Combine(dir, "node_modules", "@openai", "codex", "bin", "codex.js");
            var node = File.Exists(Path.Combine(dir, "node.exe"))
                ? Path.Combine(dir, "node.exe")
                : Find(OperatingSystem.IsWindows() ? "node.exe" : "node");
            if (OperatingSystem.IsWindows() && File.Exists(script) && node is not null)
            {
                providers.Add(new Provider("codex", "Codex", node,
                    [script, "exec", "--json", "--sandbox", "read-only", "--skip-git-repo-check", "-"],
                    AiStreamParser.ParseCodex));
            }
            else if (!OperatingSystem.IsWindows())
            {
                providers.Add(new Provider("codex", "Codex", codexCmd,
                    ["exec", "--json", "--sandbox", "read-only", "--skip-git-repo-check", "-"],
                    AiStreamParser.ParseCodex));
            }
        }
        return providers;
    }
}
