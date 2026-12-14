using System.Text.Json.Nodes;

namespace ReviewTool.Cpp;

// clangd 알림 처리: 파일별 해석 오류(publishDiagnostics)와 백그라운드 색인 진행($/progress), 색인 끝 기다리기.
public sealed partial class ClangdSession
{
    // 연 파일마다 clangd 가 알린 오류(심각도 1) 수와 앞의 몇 줄. 트레일이 "정의를 찾지 못함"의 이유로 보인다
    // (헤더를 혼자 해석하면 그 헤더가 직접 include 하지 않은 형식 때문에 이름이 안 풀릴 수 있다).
    private readonly Dictionary<string, (Int32 Count, List<string> First)> _errors =
        new(StringComparer.OrdinalIgnoreCase);

    public (Int32 Count, IReadOnlyList<string> First) ErrorsOf(string path)
    {
        lock (_errors)
        {
            return _errors.TryGetValue(Path.GetFullPath(path), out var e) ? (e.Count, e.First) : (0, []);
        }
    }

    // 파일마다 남기는 오류 문구 수
    private const Int32 MaxErrorsKept = 3;

    private void OnDiagnostics(JsonNode? parameters)
    {
        var uri = parameters?["uri"]?.GetValue<string>();
        if (uri is null)
        {
            return;
        }
        var errors = (parameters!["diagnostics"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(d => d["severity"]?.GetValue<Int32>() == 1)
            .Select(d => $"{(d["range"]?["start"]?["line"]?.GetValue<Int32>() ?? -1) + 1}줄: " +
                $"{d["message"]?.GetValue<string>()}")
            .ToList();
        lock (_errors)
        {
            _errors[PathUri.ToPath(uri)] = (errors.Count, errors.Take(MaxErrorsKept).ToList());
        }
    }

    private void OnNotification(string method, JsonNode? parameters)
    {
        if (method == "textDocument/publishDiagnostics")
        {
            OnDiagnostics(parameters);
            return;
        }
        if (method != "$/progress" || parameters?["token"]?.ToString() != "backgroundIndexProgress")
        {
            return;
        }
        OnIndexProgress(parameters["value"]);
    }

    private void OnIndexProgress(JsonNode? value)
    {
        var kind = value?["kind"]?.GetValue<string>();
        lock (_indexLock)
        {
            if (kind == "begin")
            {
                _isIndexStarted = true;
                if (_indexDone.Task.IsCompleted)
                {
                    _indexDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }
            else if (kind == "end")
            {
                _indexDone.TrySetResult();
            }
        }
        var message = value?["message"]?.GetValue<string>() ?? value?["title"]?.GetValue<string>();
        if (message is not null)
        {
            IndexProgress?.Invoke(message);
        }
    }

    // 색인 상태를 다시 보는 간격
    private const Int32 IndexPollMs = 250;

    // 백그라운드 색인이 끝날 때까지 기다린다. outgoingCalls 는 색인으로 답하므로 끝나기 전에는 빈 답이 온다.
    // 캐시가 이미 최신이면 시작 알림조차 없으므로, quietPeriod 동안 시작이 없으면 끝난 것으로 본다.
    public async Task<bool> WaitForIndexAsync(TimeSpan quietPeriod, TimeSpan timeout,
                                              CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        var waitedQuiet = TimeSpan.Zero;
        while (DateTime.UtcNow < deadline)
        {
            var (done, isStarted) = IndexState();
            if (isStarted)
            {
                if (await WaitStartedIndexAsync(done, deadline, cancellationToken) is { } isIndexed)
                {
                    return isIndexed;
                }
                continue;
            }
            if (waitedQuiet >= quietPeriod)
            {
                return true;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(IndexPollMs), cancellationToken);
            waitedQuiet += TimeSpan.FromMilliseconds(IndexPollMs);
        }
        return false;
    }

    // 지금 기다릴 색인 끝 신호와 색인이 시작됐는지(한 잠금 안에서 함께 읽는다).
    private (Task Done, bool IsStarted) IndexState()
    {
        lock (_indexLock)
        {
            return (_indexDone.Task, _isIndexStarted);
        }
    }

    // 시작된 색인이 끝나기를 기다린다. 시간이 다 되면 false, 끝난 뒤 잠깐 지켜봐도 그대로면 true,
    // 그사이 다시 시작했으면 null(처음부터 다시 기다린다).
    private async Task<bool?> WaitStartedIndexAsync(Task done, DateTime deadline, CancellationToken cancellationToken)
    {
        var remain = deadline - DateTime.UtcNow;
        var isFinished = await Task.WhenAny(done, Task.Delay(remain, cancellationToken)) == done;
        if (!isFinished)
        {
            return false;
        }
        // 끝난 뒤 곧바로 다시 시작하는 경우(헤더 변경 등)를 잠깐 지켜본다
        await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        lock (_indexLock)
        {
            if (_indexDone.Task.IsCompleted)
            {
                return true;
            }
        }
        return null;
    }
}
