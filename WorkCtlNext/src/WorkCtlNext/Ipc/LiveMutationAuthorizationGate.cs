namespace WorkCtlNext.Ipc;

/// <summary>
/// Thread-safe, deadlock-free authorization gate for live IPC mutations.
/// Ensures mutations disabled on the UI/settings thread while a client request is
/// already queued for UI dispatch are deterministically rejected on the UI thread
/// immediately prior to execution with zero state mutation.
/// </summary>
public sealed class LiveMutationAuthorizationGate
{
    private int _enabled;
    private long _policyEpoch;

    public LiveMutationAuthorizationGate(bool initialEnabled = false)
    {
        _enabled = initialEnabled ? 1 : 0;
        _policyEpoch = 1;
    }

    public bool IsEnabled => Volatile.Read(ref _enabled) != 0;
    public long PolicyEpoch => Interlocked.Read(ref _policyEpoch);

    public void SetEnabled(bool enabled)
    {
        int next = enabled ? 1 : 0;
        int prev = Interlocked.Exchange(ref _enabled, next);
        if (prev != next)
            Interlocked.Increment(ref _policyEpoch);
    }

    /// <summary>
    /// Fast pre-check on the IPC transport thread before queuing onto the UI dispatcher.
    /// Captures the current policy epoch.
    /// </summary>
    public bool TryBeginDispatch(out long capturedEpoch)
    {
        capturedEpoch = Interlocked.Read(ref _policyEpoch);
        return Volatile.Read(ref _enabled) != 0;
    }

    /// <summary>
    /// Authoritative re-check executed on the UI thread immediately before mutating state.
    /// Rejects if mutations were disabled at any point after dispatch was queued.
    /// </summary>
    public bool AuthorizeOnExecutionThread(long capturedEpoch, out string? rejectionReason)
    {
        if (Volatile.Read(ref _enabled) == 0)
        {
            rejectionReason = "Live mutations were disabled before execution.";
            return false;
        }

        // If policy toggled off and back on while queued, reject stale authorization to prevent race bypass
        long liveEpoch = Interlocked.Read(ref _policyEpoch);
        if (liveEpoch != capturedEpoch)
        {
            rejectionReason = "Live mutation authorization changed while request was queued; retry with fresh state.";
            return false;
        }

        rejectionReason = null;
        return true;
    }
}
