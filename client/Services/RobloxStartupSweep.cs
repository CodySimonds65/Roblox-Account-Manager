namespace RobloxAltClient.Services;

/// <summary>
/// A stable player window lets the queue start its singleton quiet period
/// while the independent startup check is still running. A replacement or
/// ambiguous candidate must never inherit another player's sweep.
/// </summary>
internal sealed class RobloxStartupSweep<TIdentity>(
    Func<CancellationToken, Task<UnlockResult>> release,
    CancellationToken cancellationToken) : IAsyncDisposable where TIdentity : struct
{
    private TIdentity? _candidate;
    private nint _window;
    private TimeSpan _windowSince;
    private CancellationTokenSource? _stop;
    private Task<UnlockResult>? _pending;

    public async ValueTask ObserveAsync(TIdentity? candidate, nint window, TimeSpan elapsed)
    {
        if (!EqualityComparer<TIdentity?>.Default.Equals(candidate, _candidate))
        {
            await StopAsync();
            _candidate = candidate;
            _window = 0;
        }

        if (_pending is not null || candidate is null) return;
        if (_window != window)
        {
            _window = window;
            _windowSince = elapsed;
        }
        if (window == 0 || elapsed - _windowSince < TimeSpan.FromSeconds(2)) return;

        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _pending = release(_stop.Token);
    }

    // Without a stable window, start the normal sweep after registration.
    public Task<UnlockResult> FinishAsync() => _pending ?? release(cancellationToken);

    public ValueTask DisposeAsync() => StopAsync();

    private async ValueTask StopAsync()
    {
        if (_stop is null) return;
        using var stop = _stop;
        var pending = _pending;
        _pending = null;
        _stop = null;
        stop.Cancel();
        if (pending is null) return;
        try { await pending; }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }
}
