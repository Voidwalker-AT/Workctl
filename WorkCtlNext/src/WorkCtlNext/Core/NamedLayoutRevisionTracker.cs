namespace WorkCtlNext.Core;

/// <summary>
/// Tracks per-named-layout revisions known to a single WorkCtl window instance.
/// Enforces F-01: saving or restoring layout X must NEVER advance the known revision
/// of unrelated layout Y that this window has not explicitly loaded or reviewed.
/// </summary>
public sealed class NamedLayoutRevisionTracker
{
    private readonly Dictionary<string, long> _knownRevisions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Initializes known revisions once on window startup from the initial settings load.
    /// </summary>
    public void InitializeFromStartupSettings(WorkCtlSettings settings)
    {
        _knownRevisions.Clear();
        if (settings.Layout?.NamedLayouts is null)
            return;

        foreach (var kv in settings.Layout.NamedLayouts)
        {
            _knownRevisions[kv.Key] = kv.Value.Revision > 0 ? kv.Value.Revision : 1;
        }
    }

    /// <summary>
    /// Records the confirmed saved revision for ONLY the specified layoutName.
    /// Unrelated layouts remain untouched so stale writes are still detected.
    /// </summary>
    public void RecordSavedLayout(string layoutName, long savedLayoutRevision)
    {
        if (string.IsNullOrWhiteSpace(layoutName) || savedLayoutRevision <= 0)
            return;
        _knownRevisions[layoutName.Trim()] = savedLayoutRevision;
    }

    /// <summary>
    /// Records the reviewed/restored revision for ONLY the specified layoutName.
    /// Unrelated layouts remain untouched.
    /// </summary>
    public void RecordLoadedOrRestoredLayout(string layoutName, long loadedLayoutRevision)
    {
        if (string.IsNullOrWhiteSpace(layoutName))
            return;
        _knownRevisions[layoutName.Trim()] = loadedLayoutRevision > 0 ? loadedLayoutRevision : 1;
    }

    public long GetExpectedRevision(string layoutName)
    {
        if (string.IsNullOrWhiteSpace(layoutName))
            return 0;
        return _knownRevisions.TryGetValue(layoutName.Trim(), out long rev) ? rev : 0;
    }

    public IReadOnlyDictionary<string, long> GetSnapshot()
        => new Dictionary<string, long>(_knownRevisions, StringComparer.OrdinalIgnoreCase);
}
