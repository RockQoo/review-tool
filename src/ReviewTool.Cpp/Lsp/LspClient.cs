using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReviewTool.Cpp.Lsp;

// 표준 입출력으로 언어 서버와 JSON-RPC(LSP)로 대화한다. 필요한 만큼만 구현했다.
public sealed class LspClient : IAsyncDisposable
{
    private readonly Process _process;
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<Int64, TaskCompletionSource<JsonNode?>> _pendingRequests = new();
    private readonly CancellationTokenSource _readerCts = new();
    private readonly Task _readerTask;
    private Int64 _nextId;

    // 서버가 보내는 알림($/progress 등). 읽기 스레드에서 불린다.
    public event Action<string, JsonNode?>? Notification;
    public event Action<string>? StandardError;

    public bool HasExited => _process.HasExited;

    private LspClient(Process process)
    {
        _process = process;
        _input = process.StandardInput.BaseStream;
        _output = process.StandardOutput.BaseStream;
        _readerTask = Task.Run(ReadLoopAsync);
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                StandardError?.Invoke(e.Data);
            }
        };
        process.BeginErrorReadLine();
    }

    public static LspClient Start(string executable, IEnumerable<string> arguments, string workingDirectory)
    {
        var psi = new ProcessStartInfo(executable)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory,
        };
        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }
        var process = Process.Start(psi) ?? throw new InvalidOperationException($"실행 실패: {executable}");
        return new LspClient(process);
    }

    // 요청에 시간 제한을 따로 주지 않을 때의 값
    private const Int32 DefaultTimeoutSeconds = 60;

    public async Task<JsonNode?> RequestAsync(string method, JsonNode? parameters, CancellationToken cancellationToken,
                                              TimeSpan? timeout = null)
    {
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        // 시간 제한은 쓰기 대기부터 건다. 호출자 취소와 시간 초과는 구분해서 알린다:
        // 시간 초과는 함수 하나의 실패(TimeoutException)이고, 분석 전체를 멈추는 취소가 아니다.
        using var timeoutCts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(DefaultTimeoutSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        _pendingRequests[id] = tcs;
        try
        {
            await WriteAsync(RequestMessage(id, method, parameters), linked.Token);
            await using (linked.Token.Register(() => tcs.TrySetCanceled(linked.Token)))
            {
                return await tcs.Task;
            }
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested &&
                                                 !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"언어 서버 응답 시간 초과: {method}");
        }
        finally
        {
            _pendingRequests.TryRemove(id, out _);
        }
    }

    private static JsonObject RequestMessage(Int64 id, string method, JsonNode? parameters) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["method"] = method,
        ["params"] = parameters,
    };

    public Task NotifyAsync(string method, JsonNode? parameters, CancellationToken cancellationToken)
    {
        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
            ["params"] = parameters,
        };
        return WriteAsync(message, cancellationToken);
    }

    private async Task WriteAsync(JsonNode message, CancellationToken cancellationToken)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(message.ToJsonString());
        var headerBytes = Encoding.ASCII.GetBytes($"Content-Length: {bodyBytes.Length}\r\n\r\n");
        // 취소는 잠금 대기까지만 받는다. 쓰는 도중에 끊으면 반쪽 메시지가 남아 이후 통신이 전부 깨진다.
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await _input.WriteAsync(headerBytes, CancellationToken.None);
            await _input.WriteAsync(bodyBytes, CancellationToken.None);
            await _input.FlushAsync(CancellationToken.None);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        var token = _readerCts.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var length = await ReadHeaderAsync(token);
                if (length < 0)
                {
                    break;
                }
                var bodyBytes = new Byte[length];
                await _output.ReadExactlyAsync(bodyBytes, token);
                Dispatch(JsonNode.Parse(bodyBytes));
            }
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
        }
        catch (EndOfStreamException)
        {
        }
        finally
        {
            FailPendingRequests();
        }
    }

    private void FailPendingRequests()
    {
        foreach (var tcs in _pendingRequests.Values)
        {
            tcs.TrySetException(new IOException("언어 서버 연결이 끊김"));
        }
    }

    // 머리글을 빈 줄까지 읽어 Content-Length 를 돌려준다. 스트림이 끝나면 -1.
    private async Task<Int32> ReadHeaderAsync(CancellationToken token)
    {
        var length = -1;
        var line = new StringBuilder();
        var nextBytes = new Byte[1];
        while (true)
        {
            var read = await _output.ReadAsync(nextBytes, token);
            if (read == 0)
            {
                return -1;
            }
            var c = (char)nextBytes[0];
            if (c != '\n')
            {
                line.Append(c);
                continue;
            }
            var text = line.ToString().TrimEnd('\r');
            line.Clear();
            if (text.Length == 0 && length >= 0)
            {
                return length;
            }
            length = ContentLengthOr(text, length);
        }
    }

    // 머리글 한 줄이 Content-Length 면 그 값, 아니면 지금 값 그대로.
    private static Int32 ContentLengthOr(string text, Int32 length)
    {
        const string prefix = "Content-Length:";
        return text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? Int32.Parse(text[prefix.Length..].Trim(), CultureInfo.InvariantCulture)
            : length;
    }

    private void Dispatch(JsonNode? message)
    {
        if (message is not JsonObject obj)
        {
            return;
        }
        var hasId = obj.TryGetPropertyValue("id", out var idNode) && idNode is not null;
        var method = obj["method"]?.GetValue<string>();

        if (method is null && hasId)
        {
            CompleteRequest(obj, idNode!);
            return;
        }

        if (method is not null && hasId)
        {
            ReplyEmpty(idNode!);
            return;
        }

        if (method is not null)
        {
            Notification?.Invoke(method, obj["params"]);
        }
    }

    // 서버가 보낸 요청: 진행률 토큰 생성, 설정 조회 등. 답하지 않으면 서버가 기다린다. 빈 결과로 답한다.
    private void ReplyEmpty(JsonNode idNode)
    {
        var reply = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idNode.DeepClone(),
            ["result"] = null,
        };
        _ = WriteAsync(reply, CancellationToken.None);
    }

    // 응답: 기다리는 요청을 결과나 오류로 끝낸다.
    private void CompleteRequest(JsonObject obj, JsonNode idNode)
    {
        var id = idNode.GetValue<Int64>();
        if (_pendingRequests.TryGetValue(id, out var tcs))
        {
            if (obj["error"] is JsonNode error)
            {
                tcs.TrySetException(new LspException(error["message"]?.GetValue<string>() ?? error.ToJsonString()));
            }
            else
            {
                tcs.TrySetResult(obj["result"]);
            }
        }
    }

    // 끝낼 때 shutdown·exit 를 기다리는 시간
    private const Int32 ShutdownTimeoutSeconds = 5;

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!_process.HasExited)
            {
                await TryShutdownAsync();
            }
        }
        finally
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
            await _readerCts.CancelAsync();
            try
            {
                await _readerTask;
            }
            catch (Exception)
            {
            }
            _process.Dispose();
            _readerCts.Dispose();
            _writeLock.Dispose();
        }
    }

    // shutdown·exit 로 정상 종료를 시도한다. 못 하면 DisposeAsync 가 프로세스를 끝낸다.
    private async Task TryShutdownAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(ShutdownTimeoutSeconds));
        try
        {
            await RequestAsync("shutdown", null, cts.Token, TimeSpan.FromSeconds(ShutdownTimeoutSeconds));
            await NotifyAsync("exit", null, cts.Token);
            await _process.WaitForExitAsync(cts.Token);
        }
        catch (Exception)
        {
            // 정상 종료를 못 하면 아래에서 끝낸다
        }
    }
}

public sealed class LspException(string message) : Exception(message);
