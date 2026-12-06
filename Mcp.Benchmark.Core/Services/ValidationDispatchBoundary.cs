namespace Mcp.Benchmark.Core.Services;

/// <summary>Serializes cancellation taking effect with initiation of an outbound attempt.</summary>
public sealed class ValidationDispatchBoundary : IDisposable
{
    // Leave the remainder of the command host's termination window for durable evidence and reports.
    public const int ShutdownResponseGraceMilliseconds = 500;
    private static readonly AsyncLocal<ValidationDispatchBoundary?> Current = new();
    private static readonly AsyncLocal<Action?> Observer = new();
    private readonly ValidationDispatchBoundary? _parent;
    private readonly object _sync = new();
    private readonly CancellationToken _token;
    private readonly CancellationToken _explicitCancellation;
    private readonly DateTimeOffset _deadline;
    private readonly TimeProvider _timeProvider;
    private readonly CancellationTokenRegistration _registration;
    private bool _stopped;

    private ValidationDispatchBoundary(CancellationToken token, DateTimeOffset deadline, TimeProvider? timeProvider)
    {
        _parent = Current.Value;
        _timeProvider = _parent?._timeProvider ?? timeProvider ?? TimeProvider.System;
        _token = token;
        _explicitCancellation = _parent?._explicitCancellation ?? token;
        _deadline = _parent != null && _parent._deadline < deadline ? _parent._deadline : deadline;
        _registration = token.Register(() => { lock (_sync) _stopped = true; });
        Current.Value = this;
    }

    public static ValidationDispatchBoundary Begin(CancellationToken token, DateTimeOffset? deadline = null, TimeProvider? timeProvider = null) =>
        new(token, deadline ?? DateTimeOffset.MaxValue, timeProvider);

    public static ResponseWindow CreateResponseWindow(CancellationToken operationToken) =>
        new(operationToken, Current.Value?._explicitCancellation ?? operationToken, Current.Value?._deadline ?? DateTimeOffset.MaxValue,
            Current.Value?._timeProvider ?? TimeProvider.System);
    public static IDisposable ObserveDispatch(Action observer)
    {
        var previous = Observer.Value;
        Observer.Value = observer;
        return new ObserverLease(() => Observer.Value = previous);
    }

    public static Task<T> Dispatch<T>(Func<Task<T>> start)
    {
        var scope = Current.Value;
        return scope == null ? start() : scope.DispatchWithin(start);
    }

    public static void NotifyDispatch() => Observer.Value?.Invoke();
    public static void Stop()
    {
        for (var scope = Current.Value; scope != null; scope = scope._parent)
            Volatile.Write(ref scope._stopped, true);
    }

    private Task<T> DispatchWithin<T>(Func<Task<T>> start) =>
        _parent == null ? DispatchOwn(start) : _parent.DispatchWithin(() => DispatchOwn(start));

    private Task<T> DispatchOwn<T>(Func<Task<T>> start)
    {
        lock (_sync)
        {
            if (Volatile.Read(ref _stopped) || _token.IsCancellationRequested)
                throw new OperationCanceledException(_token);
            return start();
        }
    }

    public static Task Dispatch(Func<Task> start) => Dispatch(async () => { await start().ConfigureAwait(false); return true; });

    public void Dispose()
    {
        lock (_sync) _stopped = true;
        _registration.Dispose();
        Current.Value = _parent;
    }
    private sealed class ObserverLease(Action restore) : IDisposable { public void Dispose() => restore(); }

    public sealed class ResponseWindow : IDisposable
    {
        private readonly CancellationTokenSource _source;
        private readonly CancellationTokenRegistration _registration;
        public CancellationToken Token => _source.Token;

        internal ResponseWindow(CancellationToken operation, CancellationToken explicitCancellation, DateTimeOffset deadline, TimeProvider timeProvider)
        {
            _source = new CancellationTokenSource(Timeout.InfiniteTimeSpan, timeProvider);
            var remaining = deadline - timeProvider.GetUtcNow();
            if (remaining <= TimeSpan.Zero) _source.Cancel();
            else if (remaining < TimeSpan.FromDays(1)) _source.CancelAfter(remaining);
            _registration = operation.Register(() =>
            {
                var grace = deadline - timeProvider.GetUtcNow();
                if (!explicitCancellation.IsCancellationRequested || grace <= TimeSpan.Zero) _source.Cancel();
                else _source.CancelAfter(grace < TimeSpan.FromMilliseconds(ShutdownResponseGraceMilliseconds)
                    ? grace : TimeSpan.FromMilliseconds(ShutdownResponseGraceMilliseconds));
            });
        }
        public void Dispose() { _registration.Dispose(); _source.Dispose(); }
    }
}
