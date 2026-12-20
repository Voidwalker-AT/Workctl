namespace WorkCtlNext.Core;

/// <summary>
/// Owns the CancellationTokenSource lifetime for a single asynchronous request generation.
/// Workers MUST dispose their ticket in a finally block after completing so superseded
/// cancellation never disposes a CTS while an active worker still accesses its Token.
/// Disposal is strictly idempotent and thread-safe.
/// </summary>
public sealed class AsyncRequestTicket : IDisposable
{
    private readonly CancellationTokenSource _ownedCts;
    private int _disposed;

    internal AsyncRequestTicket(long generation, CancellationTokenSource ownedCts)
    {
        Generation = generation;
        _ownedCts = ownedCts;
        Token = ownedCts.Token;
    }

    public long Generation { get; }
    public CancellationToken Token { get; }
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal void CancelQuietly()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        try
        {
            _ownedCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Worker completed and disposed its ticket concurrently with supersession.
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try
        {
            _ownedCts.Dispose();
        }
        catch
        {
        }
    }
}

/// <summary>
/// Thread-safe monotonic request-generation and CancellationTokenSource coordinator for
/// asynchronous UI drawers (Files, Tasks, Packages, Projects, Assistant).
/// Guarantees stale responses never overwrite newer state, closed drawers, or disposed windows.
/// Begin(), CancelCurrent(), and Dispose() cancel superseded tickets outside the lock (preventing
/// callback reentrancy deadlocks) and never prematurely dispose a CTS still owned by an active worker.
/// </summary>
public sealed class AsyncRequestGate : IDisposable
{
    private readonly object _lock = new();
    private long _generation;
    private AsyncRequestTicket? _activeTicket;
    private bool _disposed;

    public long CurrentGeneration
    {
        get { lock (_lock) return _generation; }
    }

    public bool IsDisposed
    {
        get { lock (_lock) return _disposed; }
    }

    /// <summary>
    /// Starts a new request generation and cancels any prior in-flight ticket.
    /// Caller owns and MUST dispose the returned AsyncRequestTicket when its worker exits.
    /// </summary>
    public AsyncRequestTicket Begin(TimeSpan? timeout = null)
    {
        AsyncRequestTicket? previous;
        AsyncRequestTicket next;

        lock (_lock)
        {
            if (_disposed)
            {
                var cancelledCts = new CancellationTokenSource();
                cancelledCts.Cancel();
                return new AsyncRequestTicket(-1, cancelledCts);
            }

            previous = _activeTicket;
            _generation++;
            var cts = timeout.HasValue ? new CancellationTokenSource(timeout.Value) : new CancellationTokenSource();
            next = new AsyncRequestTicket(_generation, cts);
            _activeTicket = next;
        }

        // Cancel outside the lock to avoid callback reentrancy or deadlocks.
        previous?.CancelQuietly();
        return next;
    }

    /// <summary>
    /// Returns true only when the generation still matches the latest active request and the gate is not disposed.
    /// </summary>
    public bool IsCurrent(long generation)
    {
        lock (_lock)
            return !_disposed && generation > 0 && generation == _generation;
    }

    /// <summary>
    /// Invalidates and cancels all in-flight requests (e.g., on drawer close or tab switch).
    /// Active workers remain responsible for disposing their own tickets in their finally blocks.
    /// </summary>
    public void CancelCurrent()
    {
        AsyncRequestTicket? previous;
        lock (_lock)
        {
            _generation++;
            previous = _activeTicket;
            _activeTicket = null;
        }
        previous?.CancelQuietly();
    }

    public void Dispose()
    {
        AsyncRequestTicket? previous;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _generation++;
            previous = _activeTicket;
            _activeTicket = null;
        }
        previous?.CancelQuietly();
    }
}
