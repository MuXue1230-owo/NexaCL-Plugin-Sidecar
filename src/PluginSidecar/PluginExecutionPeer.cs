using System.Collections.Concurrent;
using Nexa.Sidecar.Protocol;
using Nexa.Sidecar.Transport;

namespace PluginSidecar;

/// <summary>
/// Hosts one registered Sidecar session. DEACTIVATE releases the active runtime (memory pressure,
/// quiescence) but keeps the session registered: a later ACTIVATE starts a fresh runtime from the
/// factory. Only UNREGISTER or SHUTDOWN retire the session for good.
/// </summary>
internal sealed class PluginExecutionPeer
{
    private readonly SidecarFrameTransport wire;
    private readonly Func<IPluginWorkerRuntime>? _create;
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _calls = new();
    private readonly List<Task> _workers = [];
    private readonly List<CancellationTokenSource> _scopes = [];
    private readonly TaskCompletionSource<Exception> _failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SidecarFeatures _runtimeFeatures;
    private readonly IReadOnlyList<SidecarRegistrationItem> _registrations;
    // A runtime that exists but is not owned by an activation (before the first ACTIVATE).
    private IPluginWorkerRuntime? _idle;
    private Activation? _current;
    private Task? _release;
    private bool _active, _unregistering, _requestsActive;
    private SidecarFeatures _features;
    internal static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(5);

    /// <summary>A single runtime instance: the session cannot be reactivated after DEACTIVATE.</summary>
    internal PluginExecutionPeer(SidecarFrameTransport wire, IPluginWorkerRuntime runtime) : this(wire, runtime, null) { }

    /// <summary>Each activation, including reactivation after DEACTIVATE, owns a runtime from <paramref name="create"/>.</summary>
    internal PluginExecutionPeer(SidecarFrameTransport wire, Func<IPluginWorkerRuntime> create) : this(wire, create(), create) { }

    private PluginExecutionPeer(SidecarFrameTransport wire, IPluginWorkerRuntime first, Func<IPluginWorkerRuntime>? create)
    {
        this.wire = wire;
        _create = create;
        _idle = first;
        _runtimeFeatures = first.Features;
        _registrations = [.. first.Registrations];
    }

    internal async Task RunAsync(CancellationToken cancellation)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        using var requests = new SidecarHostRequestClient(wire.SendAsync);
        Task<SidecarFrame>? receiving = null;
        try
        {
            using (var startup = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
            {
                startup.CancelAfter(TimeSpan.FromSeconds(15));
                await Register(startup.Token).ConfigureAwait(false);
            }
            while (!lifetime.IsCancellationRequested)
            {
                receiving = wire.ReceiveAsync(lifetime.Token).AsTask();
                if (await Task.WhenAny(receiving, _failure.Task).ConfigureAwait(false) == _failure.Task)
                    throw await _failure.Task.ConfigureAwait(false);
                var frame = await receiving.ConfigureAwait(false);
                receiving = null;
                _workers.RemoveAll(task => task.IsCompletedSuccessfully);
                switch (frame.MessageType)
                {
                    case SidecarMessageType.Activate:
                        // The Host reactivates a deactivated session (e.g. once memory pressure clears).
                        if (_active || _unregistering) throw new InvalidDataException("Duplicate activation.");
                        _active = true;
                        if (_features.HasFlag(SidecarFeatures.HostRequests) && !_requestsActive)
                        {
                            requests.Activate(_features);
                            _requestsActive = true;
                        }
                        Activate(requests, lifetime.Token);
                        break;
                    case SidecarMessageType.Deactivate:
                        _ = Retire(_current);
                        break;
                    case SidecarMessageType.HealthPing:
                        if (!_features.HasFlag(SidecarFeatures.Health)) throw new InvalidDataException("Health was not negotiated.");
                        await Send(SidecarMessageType.HealthPong, frame.Payload, frame.CorrelationId, lifetime.Token).ConfigureAwait(false);
                        break;
                    case SidecarMessageType.Cancel:
                        var cancelled = SidecarControlMessages.DecodeCancel(frame.Payload.Span);
                        if (_calls.TryGetValue(cancelled.CorrelationId, out var pending) && !pending.IsCancellationRequested)
                        {
                            Task cancelling = Cancel(pending);
                            _ = Start(() => cancelling);
                        }
                        break;
                    case SidecarMessageType.CommandRequest:
                    case SidecarMessageType.QueryRequest:
                        if (!_active || !frame.CorrelationId.IsAssigned || _calls.Count >= 32)
                            throw new InvalidDataException("Execution request not admitted.");
                        var admitted = _current!;
                        var stop = CancellationTokenSource.CreateLinkedTokenSource(admitted.Scope.Token);
                        stop.CancelAfter(TimeSpan.FromMinutes(5));
                        if (!_calls.TryAdd(frame.CorrelationId.Value, stop))
                        { stop.Dispose(); throw new InvalidDataException("Duplicate correlation."); }
                        _ = Start(() => Execute(frame, admitted, stop, lifetime.Token));
                        break;
                    case SidecarMessageType.CommandResult:
                    case SidecarMessageType.QueryResult:
                        if (!_features.HasFlag(SidecarFeatures.HostRequests)) throw new InvalidDataException("Host requests were not negotiated.");
                        // Unknown and late correlations do not create a new request or replay an effect.
                        requests.TryAcceptReply(frame);
                        break;
                    case SidecarMessageType.Unregister:
                        if (!_features.HasFlag(SidecarFeatures.Unregistration) || _unregistering || !frame.CorrelationId.IsAssigned)
                            throw new InvalidDataException("Unregistration not admitted.");
                        _ = SidecarControlMessages.DecodeUnregister(frame.Payload.Span);
                        _unregistering = true;
                        Task retirement = Release();
                        _ = Start(async () =>
                        {
                            await retirement.ConfigureAwait(false);
                            try
                            {
                                await Send(SidecarMessageType.Unregistered, SidecarControlMessages.EncodeUnregister("Retired"),
                                    frame.CorrelationId, lifetime.Token).ConfigureAwait(false);
                            }
                            catch (Exception error) when (lifetime.IsCancellationRequested && error is IOException or OperationCanceledException) { }
                        });
                        break;
                    case SidecarMessageType.Shutdown:
                        return;
                    default:
                        throw new InvalidDataException("Unexpected Host frame.");
                }
            }
        }
        finally
        {
            _active = false;
            // No reader remains after this point. Release reply waiters before draining the runtime.
            requests.Dispose();
            Task cancel = lifetime.CancelAsync();
            Task retirement = Release();
            if (receiving is not null)
            {
                try { await receiving.ConfigureAwait(false); }
                catch (Exception error) when (error is not OutOfMemoryException and not AccessViolationException) { }
            }
            try { await Task.WhenAll(cancel, retirement, Task.WhenAll(_workers)).WaitAsync(DrainTimeout).ConfigureAwait(false); }
            finally { foreach (var scope in _scopes) scope.Dispose(); }
        }
    }

    private Task Start(Func<Task> work)
    {
        // Even synchronous initialization/cleanup and cancellation callbacks must leave the reader free.
        Task task = Task.Run(async () =>
        {
            try { await work().ConfigureAwait(false); }
            catch (Exception error) when (error is not OutOfMemoryException and not AccessViolationException)
            { _failure.TrySetResult(error); throw; }
        });
        _workers.Add(task);
        return task;
    }

    private void Activate(SidecarHostRequestClient requests, CancellationToken lifetime)
    {
        // A reactivation never overlaps the release of the previous runtime.
        Task previous = _current?.Retirement ?? Task.CompletedTask;
        var scope = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _scopes.Add(scope);
        var activation = _current = new Activation(scope);
        activation.Started = Start(async () =>
        {
            try
            {
                await previous.ConfigureAwait(false);
                scope.Token.ThrowIfCancellationRequested();
                activation.Runtime = await AcquireAsync().ConfigureAwait(false);
                await activation.Runtime.ActivateAsync(requests, scope.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (scope.IsCancellationRequested) { }
        });
        _ = Start(async () =>
        {
            try
            {
                await activation.Started.ConfigureAwait(false);
                if (activation.Runtime is not IPluginWorkerBackground background) return;
                await background.Completion.WaitAsync(scope.Token).ConfigureAwait(false);
                if (!scope.IsCancellationRequested) throw new IOException("Worker background loop ended before retirement.");
            }
            catch (OperationCanceledException) when (scope.IsCancellationRequested) { }
        });
    }

    private async Task<IPluginWorkerRuntime> AcquireAsync()
    {
        var runtime = Interlocked.Exchange(ref _idle, null) ?? _create?.Invoke()
            ?? throw new InvalidOperationException("This worker runtime cannot be reactivated.");
        // The Host does not re-register on reactivation, so a fresh runtime must match the registered surface.
        if (runtime.Features != _runtimeFeatures || runtime.Registrations.Count != _registrations.Count
            || !runtime.Registrations.Zip(_registrations).All(pair =>
                SidecarRegistration.EncodeItem(pair.First).AsSpan().SequenceEqual(SidecarRegistration.EncodeItem(pair.Second))))
        {
            await runtime.DisposeAsync().ConfigureAwait(false);
            throw new InvalidDataException("A reactivated runtime changed its registrations.");
        }
        return runtime;
    }

    /// <summary>Ends one activation: cancels its work, drains admitted calls and releases its runtime.</summary>
    private Task Retire(Activation? activation)
    {
        _active = false;
        if (activation is null) return Task.CompletedTask;
        if (activation.Retirement is not null) return activation.Retirement;
        Task[] admitted = [.. _workers];
        activation.Retirement = Start(async () =>
        {
            Task drain = Task.Run(Drain);
            // Observe eventual failure even when a broken runtime exceeds the local limit.
            _ = ObserveLate(drain);
            await drain.WaitAsync(DrainTimeout).ConfigureAwait(false);
            async Task Drain()
            {
                try
                {
                    await activation.Scope.CancelAsync().ConfigureAwait(false);
                    await Task.WhenAll(admitted).ConfigureAwait(false);
                }
                finally
                {
                    // Deactivation always releases memory, even when it overtook the runtime's activation.
                    var runtime = activation.Runtime ?? Interlocked.Exchange(ref _idle, null);
                    if (runtime is not null) await runtime.DisposeAsync().ConfigureAwait(false);
                }
            }
        });
        return activation.Retirement;
    }

    /// <summary>Retires the session for good (UNREGISTER or end of connection), including a never-activated runtime.</summary>
    private Task Release()
    {
        Task retirement = Retire(_current);
        return _release ??= Start(async () =>
        {
            try { await retirement.ConfigureAwait(false); }
            finally
            {
                if (Interlocked.Exchange(ref _idle, null) is { } idle) await idle.DisposeAsync().ConfigureAwait(false);
            }
        });
    }

    private sealed class Activation(CancellationTokenSource scope)
    {
        internal readonly CancellationTokenSource Scope = scope;
        internal Task Started = Task.CompletedTask;
        internal IPluginWorkerRuntime? Runtime;
        internal Task? Retirement;
    }

    private static async Task ObserveLate(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException and not AccessViolationException) { }
    }

    private async Task Register(CancellationToken token)
    {
        var hello = await wire.ReceiveAsync(token).ConfigureAwait(false);
        if (hello.MessageType != SidecarMessageType.Hello) throw new InvalidDataException();
        var offered = SidecarHandshake.DecodeHelloDetails(hello.Payload.Span);
        if (offered.ProtocolVersion != SidecarProtocol.Version || !offered.Features.HasFlag(SidecarFeatures.BinaryPayloads))
            throw new InvalidDataException();
        _features = offered.Features & _runtimeFeatures;
        if (!_features.HasFlag(SidecarFeatures.BinaryPayloads)) throw new InvalidDataException("Binary execution is required.");
        await Send(SidecarMessageType.Welcome, SidecarHandshake.EncodeWelcome(SidecarProtocol.Version, Guid.NewGuid(), null, _features), hello.CorrelationId, token).ConfigureAwait(false);
        var registrations = _registrations;
        await Send(SidecarMessageType.RegisterBegin, SidecarRegistration.EncodeBegin(checked((uint)registrations.Count)), SidecarCorrelationId.Create(), token).ConfigureAwait(false);
        foreach (var item in registrations)
            await Send(SidecarMessageType.RegisterItem, SidecarRegistration.EncodeItem(item), SidecarCorrelationId.Create(), token).ConfigureAwait(false);
        await Send(SidecarMessageType.RegisterEnd, SidecarRegistration.EncodeEnd(), SidecarCorrelationId.Create(), token).ConfigureAwait(false);
        await Send(SidecarMessageType.StateSnapshotBegin, SidecarStateSnapshot.EncodeBegin(0), SidecarCorrelationId.Create(), token).ConfigureAwait(false);
        await Send(SidecarMessageType.StateSnapshotEnd, SidecarStateSnapshot.EncodeEnd(), SidecarCorrelationId.Create(), token).ConfigureAwait(false);
        if ((await wire.ReceiveAsync(token).ConfigureAwait(false)).MessageType != SidecarMessageType.Ready)
            throw new InvalidDataException("Host rejected registration.");
    }

    private async Task Execute(SidecarFrame frame, Activation activation, CancellationTokenSource stop, CancellationToken lifetime)
    {
        try
        {
            byte[] bytes = [];
            string? error = null;
            try
            {
                await activation.Started.WaitAsync(stop.Token).ConfigureAwait(false);
                stop.Token.ThrowIfCancellationRequested();
                var runtime = activation.Runtime ?? throw new OperationCanceledException();
                var input = SidecarDataMessages.DecodeBinaryRequestDetails(frame.Payload.Span);
                if (!input.IsBinary || input.Value.CodecId != SidecarWireCodecs.GeneratedDto
                    || input.Value.Length > SidecarWireCodecs.MaximumValueLength && !_features.HasFlag(SidecarFeatures.LargeGeneratedDtos))
                    throw new InvalidDataException();
                bytes = await (frame.MessageType == SidecarMessageType.QueryRequest
                    ? runtime.QueryAsync(input.ContractId, input.Value, stop.Token)
                    : runtime.ExecuteAsync(input.ContractId, input.Value, stop.Token)).ConfigureAwait(false);
                if (bytes.Length > SidecarWireCodecs.MaximumValueLength && !_features.HasFlag(SidecarFeatures.LargeGeneratedDtos))
                { bytes = []; throw new InvalidDataException("Large replies were not negotiated."); }
            }
            catch (OperationCanceledException) { error = "plugin.execution.cancelled"; }
            catch (Exception failure) when (failure is not OutOfMemoryException and not AccessViolationException)
            { error = "plugin.execution.failed"; }
            await Send(frame.MessageType == SidecarMessageType.QueryRequest ? SidecarMessageType.QueryResult : SidecarMessageType.CommandResult, SidecarDataMessages.EncodeBinaryResult(error is null,
                new(SidecarWireCodecs.GeneratedDto, bytes), error), frame.CorrelationId, lifetime).ConfigureAwait(false);
        }
        catch (Exception error) when (lifetime.IsCancellationRequested && error is IOException or OperationCanceledException) { }
        finally { _calls.TryRemove(frame.CorrelationId.Value, out _); stop.Dispose(); }
    }

    private ValueTask Send(SidecarMessageType type, ReadOnlyMemory<byte> bytes, SidecarCorrelationId correlation, CancellationToken token)
        => wire.SendAsync(new(SidecarProtocol.Version, type, SidecarFrameTraits.None, correlation, bytes), token);
    private static async Task Cancel(CancellationTokenSource source)
    {
        try { await source.CancelAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { }
    }
}
