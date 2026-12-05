using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using LocalTranslator.PortableAssets;

namespace LocalTranslator.Service;

internal enum ServiceState { Starting, Running, Stopping, Stopped, Failed }
internal sealed record ControlReply(
    [property: JsonPropertyName("state")] string State, [property: JsonPropertyName("port")] int Port,
    [property: JsonPropertyName("error")] string? Error, [property: JsonPropertyName("processId")] int ProcessId,
    [property: JsonPropertyName("backendProcessId")] int? BackendProcessId,
    [property: JsonPropertyName("modelProfile")] string ModelProfile,
    [property: JsonPropertyName("queuedRequests")] int QueuedRequests, [property: JsonPropertyName("activeRequests")] int ActiveRequests,
    [property: JsonPropertyName("pendingModelProfile")] string? PendingModelProfile,
    [property: JsonPropertyName("switchError")] string? SwitchError);

/// <summary>Serializes request admission with model changes and drains each immutable backend generation.</summary>
internal sealed class ServiceLifecycle(ServiceOptions options, PortableAssetLayout assets) : IAsyncDisposable
{
    private sealed class Generation(string profile, LlamaBackend backend)
    {
        public string Profile { get; } = profile;
        public LlamaBackend Backend { get; } = backend;
        public TaskCompletionSource<bool> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? Failure;
        private int _disposed;
        public async Task DisposeOnceAsync() { if (Interlocked.Exchange(ref _disposed, 1) == 0) { await Backend.StopAsync(); await Backend.DisposeAsync(); } }
    }

    private readonly object _gate = new();
    private readonly CancellationTokenSource _forced = new();
    private readonly CancellationTokenSource _startup = new();
    private readonly SemaphoreSlim _slots = new(options.MaximumConcurrentRequests);
    private readonly ConcurrentDictionary<long, (Generation Generation, Task Task)> _active = new();
    private long _requestId;
    private ServiceState _state = ServiceState.Starting;
    private string? _error, _switchError;
    private Task? _shutdown;
    private Task? _startupTask, _transitionTask;
    private Generation? _current, _pending;
    private readonly List<Generation> _generations = new();
    private int _queuedRequests, _activeRequests;

    private LlamaBackend CreateBackend(string profile) => new(options, assets, profile);
    public ServiceState State { get { lock (_gate) return _state; } }
    public string? Error { get { lock (_gate) return _error; } }
    public ControlReply Snapshot() { lock (_gate) return new(_state.ToString().ToLowerInvariant(), options.Port, _error, Environment.ProcessId, (_current ?? _pending)?.Backend.ProcessId, _current?.Profile ?? options.ModelProfile, Volatile.Read(ref _queuedRequests), Volatile.Read(ref _activeRequests), _pending?.Profile, _switchError); }
    public IResult Health() { lock (_gate) return _state == ServiceState.Running ? Results.Json(new { status = "ok", model = _current?.Backend.ModelAlias, modelProfile = _current?.Profile, pendingModelProfile = _pending?.Profile, switchError = _switchError }) : Results.Json(new { status = _state.ToString().ToLowerInvariant(), modelProfile = _current?.Profile ?? options.ModelProfile, pendingModelProfile = _pending?.Profile, switchError = _switchError, error = _error }, statusCode: 503); }
    public Task Completion => _shutdown ?? Task.CompletedTask;

    public void EnsureAccepting() { if (State != ServiceState.Running) throw Unavailable(); }
    private static ServiceFailureException Unavailable() => new(503, "UNAVAILABLE", "TRANSLATION_SERVICE_UNAVAILABLE", "Translation service is not accepting requests.");
    public Task<IReadOnlyList<TranslationResult>> TranslateAsync(string[] contents, string? source, string target, CancellationToken clientToken) => ExecuteAsync(async (backend, ct) =>
    {
        var results = new List<TranslationResult>(contents.Length);
        foreach (var content in contents) results.Add(await backend.TranslateAsync(content, source, target, ct));
        return (IReadOnlyList<TranslationResult>)results;
    }, clientToken);

    public Task StartAsync(CancellationToken token)
    {
        lock (_gate)
        {
            if (_state != ServiceState.Starting) return Task.CompletedTask;
            var generation = new Generation(options.ModelProfile, CreateBackend(options.ModelProfile));
            _pending = generation; _generations.Add(generation); _startupTask = StartCoreAsync(generation, token); return _startupTask;
        }
    }

    private async Task StartCoreAsync(Generation generation, CancellationToken token)
    {
        string? error;
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _startup.Token)) error = await generation.Backend.StartAsync(linked.Token);
        lock (_gate)
        {
            if (_state != ServiceState.Starting) { generation.Failure = "Service is stopping."; generation.Ready.TrySetException(new InvalidOperationException(generation.Failure)); return; }
            if (error is null) { _current = generation; _pending = null; _state = ServiceState.Running; generation.Ready.TrySetResult(true); }
            else { _error = error; _state = ServiceState.Failed; generation.Failure = error; generation.Ready.TrySetException(new InvalidOperationException(error)); }
        }
    }

    public void Fail(string error) { lock (_gate) { _error = error; _state = ServiceState.Failed; } }
    public void FailUnexpectedBackendExit() { lock (_gate) { if (_state == ServiceState.Running && _pending is null) { _error = "llama-server exited unexpectedly."; _state = ServiceState.Failed; } } }
    public async Task WatchBackendsAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                Generation? observed; lock (_gate) observed = _current;
                if (observed is null) { await Task.Delay(250, token); continue; }
                await observed.Backend.WatchAsync(token);
                lock (_gate)
                {
                    if (token.IsCancellationRequested) return;
                    if (ReferenceEquals(_current, observed) && !observed.Backend.IsStopping && _pending is null)
                    { _error = "llama-server exited unexpectedly."; _state = ServiceState.Failed; return; }
                }
                await Task.Delay(100, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public string? SwitchModel(string profile)
    {
        lock (_gate)
        {
            if (profile is not ("standard" or "lightweight")) return _switchError = "modelProfile must be 'standard' or 'lightweight'.";
            if (_state != ServiceState.Running) return _switchError = "Service is not running.";
            if (_pending is not null) return _pending.Profile == profile ? null : _switchError = $"A switch to {_pending.Profile} is already pending.";
            if (_current!.Profile == profile) { _switchError = null; return null; }
            var path = profile == "lightweight" ? assets.LightweightModelPath : assets.ModelPath;
            if (!File.Exists(path)) return _switchError = $"The {profile} model file is missing: {path}";
            var backend = CreateBackend(profile);
            var next = new Generation(profile, backend);
            _pending = next; _generations.Add(next); _switchError = null;
            var old = _current;
            var oldTasks = _active.Values.Where(x => ReferenceEquals(x.Generation, old)).Select(x => x.Task).ToArray();
            _transitionTask = SwitchAsync(old!, next, oldTasks);
            return null;
        }
    }

    private async Task SwitchAsync(Generation old, Generation next, Task[] oldTasks)
    {
        try
        {
            await Task.WhenAll(oldTasks.Select(ObserveCompletion));
            if (_forced.IsCancellationRequested) throw new OperationCanceledException(_forced.Token);
            await old.DisposeOnceAsync();
            if (_forced.IsCancellationRequested) throw new OperationCanceledException(_forced.Token);
            var error = await next.Backend.StartAsync(_forced.Token);
            if (error is not null) { await next.DisposeOnceAsync(); lock (_gate) _generations.Remove(next); }
            lock (_gate)
            {
                if (error is null && _state is ServiceState.Running or ServiceState.Stopping && ReferenceEquals(_pending, next))
                { _current = next; _pending = null; _error = null; _switchError = null; _generations.Remove(old); next.Ready.TrySetResult(true); }
                else
                {
                    var message = error ?? "Model switch was cancelled because the service is stopping.";
                    next.Failure = message; _switchError = message; next.Ready.TrySetException(new InvalidOperationException(message));
                    if (ReferenceEquals(_pending, next)) _pending = null;
                    if (error is not null && _state == ServiceState.Running) { _error = message; _state = ServiceState.Failed; }
                }
            }
        }
        catch (Exception ex)
        {
            await next.DisposeOnceAsync();
            lock (_gate)
            {
                _generations.Remove(next); next.Failure = ex.Message; _switchError = ex.Message;
                next.Ready.TrySetException(new InvalidOperationException(ex.Message));
                if (ReferenceEquals(_pending, next)) _pending = null;
                if (!_forced.IsCancellationRequested && _state == ServiceState.Running)
                { _error = $"Model switch failed: {ex.Message}"; _state = ServiceState.Failed; }
            }
        }
    }

    private async Task<T> ExecuteAsync<T>(Func<LlamaBackend, CancellationToken, Task<T>> action, CancellationToken clientToken)
    {
        long id; CancellationTokenSource deadline, linked; Task<T> task; Generation generation;
        lock (_gate)
        {
            if (_state != ServiceState.Running) throw Unavailable();
            generation = _pending ?? _current ?? throw Unavailable();
            id = Interlocked.Increment(ref _requestId);
            deadline = new CancellationTokenSource(TimeSpan.FromSeconds(options.RequestTimeoutSeconds));
            linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, clientToken, _forced.Token);
            task = RunAsync(generation, action, linked.Token); _active[id] = (generation, task);
        }
        try { return await task; }
        catch (OperationCanceledException) when (clientToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) when (_forced.IsCancellationRequested) { throw new ServiceFailureException(499, "CANCELLED", "SERVICE_FORCE_STOPPED", "Translation was cancelled because the service was force-stopped."); }
        catch (OperationCanceledException) { throw new ServiceFailureException(504, "DEADLINE_EXCEEDED", "TRANSLATION_DEADLINE_EXCEEDED", "Translation exceeded the request deadline."); }
        catch (InvalidOperationException) when (generation.Failure is not null) { throw new ServiceFailureException(503, "UNAVAILABLE", "MODEL_UNAVAILABLE", $"The {generation.Profile} model could not be started: {generation.Failure}"); }
        finally { _active.TryRemove(id, out _); linked.Dispose(); deadline.Dispose(); }
    }

    private async Task<T> RunAsync<T>(Generation generation, Func<LlamaBackend, CancellationToken, Task<T>> action, CancellationToken token)
    {
        Interlocked.Increment(ref _queuedRequests);
        try { await generation.Ready.Task.WaitAsync(token); await _slots.WaitAsync(token); }
        finally { Interlocked.Decrement(ref _queuedRequests); }
        Interlocked.Increment(ref _activeRequests);
        try { return await action(generation.Backend, token); }
        finally { Interlocked.Decrement(ref _activeRequests); _slots.Release(); }
    }

    public void RequestStop(bool force)
    {
        lock (_gate)
        {
            if (_state == ServiceState.Stopped) return;
            if (_state == ServiceState.Starting) _startup.Cancel();
            _state = ServiceState.Stopping; if (force) _forced.Cancel();
            _shutdown ??= ShutdownAsync();
        }
    }
    private async Task ShutdownAsync()
    {
        await Task.Yield();
        Task? startup; Task? transition;
        lock (_gate) { startup = _startupTask; transition = _transitionTask; }
        if (startup is not null) await ObserveCompletion(startup);
        if (transition is not null) await ObserveCompletion(transition);
        await Task.WhenAll(_active.Values.Select(x => ObserveCompletion(x.Task)).ToArray());
        Generation[] generations; lock (_gate) generations = _generations.ToArray();
        foreach (var generation in generations) await generation.DisposeOnceAsync();
        lock (_gate) _state = ServiceState.Stopped;
    }
    private static async Task ObserveCompletion(Task task) { try { await task; } catch { } }
    public async ValueTask DisposeAsync() { RequestStop(force: true); if (_shutdown is not null) await _shutdown; _slots.Dispose(); _forced.Dispose(); _startup.Dispose(); }
}
