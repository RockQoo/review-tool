using ReviewTool.Core;
using ReviewTool.Cpp;
using ReviewTool.CSharp;

namespace ReviewTool.Web.Services;

// 트레일(8단계) 저장과 정의 찾기를 대상마다 들고 있는 싱글턴.
// - 정의 찾기(IDefinitionResolver)는 대상마다 하나를 처음 누를 때 만든다. C++ 은 그때 clangd 를 띄운다(분석용 clangd 와 별개).
// - 그 대상을 다시 분석하기 시작하면 끈다(같은 data/<대상>/clangd 색인 캐시를 두 clangd 가 같이 쓰지 않게). 다음에 누르면 다시 띄운다.
// - 화면 서버가 끝나면(싱글턴 정리) 모두 끈다.
// 저장은 탭이 여러 개여도 같은 파일을 쓰므로 잠그고, 읽을 때는 파일에서 새로 읽는다(검토 기록과 같은 방식).
public sealed class TrailService : IAsyncDisposable
{
    private readonly TraceWorkspace _workspace;
    private readonly ILogger<TrailService> _logger;
    private readonly object _lock = new();
    private readonly Dictionary<string, (string ConfigHash, IDefinitionResolver Resolver)> _resolvers = [];

    public TrailService(TraceWorkspace workspace, ILogger<TrailService> logger)
    {
        _workspace = workspace;
        _logger = logger;
        _workspace.Changed += OnWorkspaceChanged;
    }

    private void OnWorkspaceChanged()
    {
        if (_workspace.RunningTarget is { } running)
        {
            _ = StopAsync(running);
        }
    }

    private WorkPaths Paths(string target) => new(_workspace.DataDirectory, target);

    // ---- 저장 ----

    public IReadOnlyList<Trail> List(string target)
    {
        lock (_lock)
        {
            return TrailStore.List(Paths(target));
        }
    }

    public Trail? Load(string target, string id)
    {
        lock (_lock)
        {
            return TrailStore.Load(Paths(target), id);
        }
    }

    public void Save(string target, Trail trail)
    {
        lock (_lock)
        {
            TrailStore.Save(Paths(target), trail);
        }
    }

    // 다른 탭이 그사이 고친 것을 덮지 않게 파일에서 읽어 고친 뒤 쓴다. 트레일이 없으면 null.
    public Trail? Update(string target, string id, Action<Trail> change)
    {
        lock (_lock)
        {
            var trail = TrailStore.Load(Paths(target), id);
            if (trail is null)
            {
                return null;
            }
            change(trail);
            TrailStore.Save(Paths(target), trail);
            return trail;
        }
    }

    public bool TryDelete(string target, string id)
    {
        lock (_lock)
        {
            return TrailStore.TryDelete(Paths(target), id);
        }
    }

    // ---- 정의 찾기 ----

    // 범위 찾기(소스 텍스트만, 언어 서버를 띄우지 않는다)에도 같은 객체를 쓴다
    public IDefinitionResolver? Resolver(string target)
    {
        if (TryLoadConfig(target) is not { } config)
        {
            return null;
        }
        var hash = config.ContentHash();
        IDefinitionResolver? old = null;
        IDefinitionResolver created;
        lock (_lock)
        {
            if (_resolvers.TryGetValue(target, out var cached))
            {
                if (cached.ConfigHash == hash)
                {
                    return cached.Resolver;
                }
                // 설정이 바뀌었다: 새로 만든다
                old = cached.Resolver;
            }
            created = CreateResolver(config, target);
            _resolvers[target] = (hash, created);
        }
        if (old is not null)
        {
            _ = old.DisposeAsync().AsTask();
        }
        return created;
    }

    // 설정을 읽지 못하면(손으로 고치는 중 등) null
    private TargetConfig? TryLoadConfig(string target)
    {
        try
        {
            return _workspace.LoadConfig(target);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private IDefinitionResolver CreateResolver(TargetConfig config, string target) => config.Language switch
    {
        "csharp" => new RoslynDefinitionResolver(config),
        _ => new ClangdDefinitionResolver(config, Paths(target)),
    };

    public bool IsReady(string target)
    {
        lock (_lock)
        {
            return _resolvers.TryGetValue(target, out var r) && r.Resolver.IsReady;
        }
    }

    public async Task<DefinitionResult> ResolveAsync(string target, string relativeFile, Int32 line, Int32 column,
                                                     CancellationToken ct)
    {
        if (_workspace.RunningTarget == target)
        {
            return DefinitionResult.Failed("이 대상을 분석하는 중입니다. 끝난 뒤 다시 누르세요.");
        }
        var resolver = Resolver(target);
        if (resolver is null)
        {
            return DefinitionResult.Failed("대상 설정을 읽지 못했습니다.");
        }
        try
        {
            return await resolver.ResolveAsync(relativeFile, line, column, ct);
        }
        catch (ObjectDisposedException)
        {
            return DefinitionResult.Failed("정의 찾기가 꺼졌습니다(다시 분석 시작 등). 다시 누르세요.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return DefinitionResult.Failed("정의 찾기가 꺼졌습니다(다시 분석 시작 등). 다시 누르세요.");
        }
        catch (FileNotFoundException ex)
        {
            // clangd 를 못 찾음 등
            return DefinitionResult.Failed(ex.Message);
        }
    }

    public async Task StopAsync(string target)
    {
        IDefinitionResolver? resolver = null;
        lock (_lock)
        {
            if (_resolvers.Remove(target, out var r))
            {
                resolver = r.Resolver;
            }
        }
        if (resolver is not null)
        {
            try
            {
                await resolver.DisposeAsync();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                _logger.LogWarning(ex, "정의 찾기 종료 실패 {Target}", target);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _workspace.Changed -= OnWorkspaceChanged;
        List<string> targets;
        lock (_lock)
        {
            targets = [.. _resolvers.Keys];
        }
        foreach (var t in targets)
        {
            await StopAsync(t);
        }
    }
}
