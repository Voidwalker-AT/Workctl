using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Windows;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Ipc;
using WorkCtlNext.TerminalEngine;

namespace WorkCtlTerminal.Ipc;

/// <summary>
/// Authoritative WPF-owned live command host for WorkCtlTerminal.
/// Executes all live state queries and controlled non-destructive mutations via
/// Application.Current.Dispatcher.InvokeAsync without holding any transport lock
/// across the UI hop, enforcing stateRevision concurrency, bounded requestId replay
/// deduplication (512 entries / 5-min TTL), and stale-target rejection.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class TerminalIpcActionHost : IWorkCtlLiveCommandHost
{
    private const int MaxDedupEntries = 512;
    private static readonly TimeSpan DedupTtl = TimeSpan.FromMinutes(5);

    private readonly AppServices _services;
    private readonly Func<TerminalShellProfile, string?, bool, MainWindow> _openNewWindowFunc;
    private readonly object _dedupLock = new();
    private readonly Dictionary<string, (DateTimeOffset SeenUtc, IpcResponseEnvelope Response)> _dedupCache = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _dedupOrder = new();
    private readonly LiveMutationAuthorizationGate _mutationGate;
    private long _stateRevision = 1;

    public string InstanceId => _services.InstanceId;
    public long CurrentStateRevision => Interlocked.Read(ref _stateRevision);
    public bool MutationsEnabled
    {
        get => _mutationGate.IsEnabled;
        set => _mutationGate.SetEnabled(value);
    }

    public TerminalIpcActionHost(
        AppServices services,
        Func<TerminalShellProfile, string?, bool, MainWindow> openNewWindowFunc,
        bool mutationsEnabled = false)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _openNewWindowFunc = openNewWindowFunc ?? throw new ArgumentNullException(nameof(openNewWindowFunc));
        _mutationGate = new LiveMutationAuthorizationGate(mutationsEnabled);
    }

    public long BumpStateRevision() => Interlocked.Increment(ref _stateRevision);

    public async Task<IpcResponseEnvelope> ExecuteAsync(
        IpcRequestEnvelope request,
        IpcClientIdentity client,
        CancellationToken cancellationToken)
    {
        // Fast path: read-only warm intelligence completion & opt-in structural feedback execute
        // directly on the threadpool against immutable per-session snapshots with ZERO WPF dispatcher hop
        // and NEVER require AllowMutations.
        if (IntelligenceIpcHandler.IsIntelligenceCommand(request.Command))
        {
            return await _services.IntelligenceIpcHandler.HandleAsync(request, cancellationToken).ConfigureAwait(false);
        }

        IpcCommandKind kind = IpcProtocol.ClassifyCommand(request.Command);
        long capturedPolicyEpoch = 0;
        if (kind == IpcCommandKind.Mutating)
        {
            if (!_mutationGate.TryBeginDispatch(out capturedPolicyEpoch))
            {
                return Error(request, IpcErrorCodes.MutationDisabled, $"Live mutating command '{request.Command}' is disabled.");
            }

            if (!request.ExpectedStateRevision.HasValue || request.ExpectedStateRevision.Value <= 0)
            {
                return Error(request, IpcErrorCodes.MissingStateRevision,
                    $"Live mutating command '{request.Command}' requires a positive expectedStateRevision.");
            }

            if (TryGetDuplicate(request.RequestId, out _))
            {
                return Error(request, IpcErrorCodes.DuplicateRequestId,
                    $"Request ID '{request.RequestId}' was already processed.");
            }
        }

        Application? app = Application.Current;
        if (app is null || app.Dispatcher.HasShutdownStarted || app.Dispatcher.HasShutdownFinished)
        {
            return Error(request, IpcErrorCodes.ServerShuttingDown, "WorkCtl UI dispatcher is shutting down.");
        }

        var op = app.Dispatcher.InvokeAsync(() => ExecuteOnUiThread(request, kind, capturedPolicyEpoch, client, cancellationToken));
        return await op.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private IpcResponseEnvelope ExecuteOnUiThread(
        IpcRequestEnvelope req,
        IpcCommandKind kind,
        long capturedPolicyEpoch,
        IpcClientIdentity client,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return Error(req, IpcErrorCodes.InternalError, "IPC request timed out or was cancelled before UI dispatch.");

        IReadOnlyList<MainWindow> windows = _services.GetOpenWindowsSnapshot();
        if (windows.Count == 0)
            return Error(req, IpcErrorCodes.ServerShuttingDown, "No open WorkCtl windows.");

        MainWindow? targetWindow = ResolveAndValidateTargetHierarchy(windows, req, out string? targetErr);
        if (targetErr is not null)
            return Error(req, IpcErrorCodes.StaleTarget, targetErr);

        string cmd = req.Command.Trim().ToLowerInvariant();

        if (kind == IpcCommandKind.ReadOnly)
        {
            return ExecuteReadOnlyOnUiThread(req, cmd, windows, targetWindow!);
        }

        // Revalidate mutation authorization ON THE UI THREAD immediately before mutating (closes queued-request race).
        if (!_mutationGate.AuthorizeOnExecutionThread(capturedPolicyEpoch, out string? authReject))
        {
            return Error(req, IpcErrorCodes.MutationDisabled, authReject ?? $"Live mutating command '{req.Command}' is disabled.");
        }

        // Double-check stateRevision ON THE UI THREAD before mutating (prevents TOCTOU races).
        long liveRev = CurrentStateRevision;
        if (req.ExpectedStateRevision != liveRev)
        {
            return Error(req, IpcErrorCodes.StaleStateRevision,
                $"Stale stateRevision: expected {req.ExpectedStateRevision}, current is {liveRev}. Refresh status/context and retry.");
        }

        // Re-check replay dedup on UI thread before mutating
        if (TryGetDuplicate(req.RequestId, out _))
        {
            return Error(req, IpcErrorCodes.DuplicateRequestId,
                $"Request ID '{req.RequestId}' was already processed.");
        }

        IpcResponseEnvelope mutationResult = ExecuteMutationOnUiThread(req, cmd, windows, targetWindow!);
        if (mutationResult.Ok)
        {
            // Record synchronously on the UI thread immediately after mutation to close replay TOCTOU window.
            RecordProcessed(req.RequestId, mutationResult);
        }
        return mutationResult;
    }

    private IpcResponseEnvelope ExecuteReadOnlyOnUiThread(
        IpcRequestEnvelope req,
        string cmd,
        IReadOnlyList<MainWindow> windows,
        MainWindow targetWindow)
    {
        switch (cmd)
        {
            case "status":
            {
                int totalWorkspaces = windows.Sum(w => w.GetLiveWorkspaces().Count);
                int totalPanes = windows.Sum(w => w.GetLivePanes().Count);
                int totalSessions = windows.Sum(w => w.GetLiveSessions().Count);
                return Ok(req, new
                {
                    instanceId = InstanceId,
                    pid = Environment.ProcessId,
                    protocolVersion = IpcProtocol.ProtocolVersion,
                    stateRevision = CurrentStateRevision,
                    liveControlEnabled = _services.IsLiveControlRunning,
                    mutationsEnabled = MutationsEnabled,
                    pipeName = _services.ActivePipeName,
                    windowCount = windows.Count,
                    workspaceCount = totalWorkspaces,
                    paneCount = totalPanes,
                    sessionCount = totalSessions,
                    activeWindowId = targetWindow.WindowId
                });
            }
            case "context":
            {
                return Ok(req, new
                {
                    instanceId = InstanceId,
                    pid = Environment.ProcessId,
                    protocolVersion = IpcProtocol.ProtocolVersion,
                    stateRevision = CurrentStateRevision,
                    activeWindow = targetWindow.GetLiveWindowSummary(),
                    workspaces = targetWindow.GetLiveWorkspaces(),
                    sessions = targetWindow.GetLiveSessions()
                });
            }
            case "window.list":
            {
                var items = windows.Select(w => w.GetLiveWindowSummary()).ToList();
                return Ok(req, new { count = items.Count, items });
            }
            case "workspace.list":
            {
                bool hasWs = string.IsNullOrWhiteSpace(req.TargetWindowId)
                    ? windows.Any(w => w.HasWorkspace(req.TargetWorkspaceId!))
                    : targetWindow.HasWorkspace(req.TargetWorkspaceId!);
                if (!string.IsNullOrWhiteSpace(req.TargetWorkspaceId) && !hasWs)
                    return Error(req, IpcErrorCodes.StaleTarget, $"Workspace '{req.TargetWorkspaceId}' not found.");
                IReadOnlyList<object> items = string.IsNullOrWhiteSpace(req.TargetWindowId)
                    ? windows.SelectMany(w => w.GetLiveWorkspaces()).ToList()
                    : targetWindow.GetLiveWorkspaces();
                return Ok(req, new { count = items.Count, items });
            }
            case "pane.list":
            {
                bool hasWs = string.IsNullOrWhiteSpace(req.TargetWindowId)
                    ? windows.Any(w => w.HasWorkspace(req.TargetWorkspaceId!))
                    : targetWindow.HasWorkspace(req.TargetWorkspaceId!);
                if (!string.IsNullOrWhiteSpace(req.TargetWorkspaceId) && !hasWs)
                    return Error(req, IpcErrorCodes.StaleTarget, $"Workspace '{req.TargetWorkspaceId}' not found.");
                IReadOnlyList<object> items = string.IsNullOrWhiteSpace(req.TargetWindowId)
                    ? windows.SelectMany(w => w.GetLivePanes(req.TargetWorkspaceId)).ToList()
                    : targetWindow.GetLivePanes(req.TargetWorkspaceId);
                return Ok(req, new { count = items.Count, items });
            }
            case "session.list":
            {
                bool hasWs = string.IsNullOrWhiteSpace(req.TargetWindowId)
                    ? windows.Any(w => w.HasWorkspace(req.TargetWorkspaceId!))
                    : targetWindow.HasWorkspace(req.TargetWorkspaceId!);
                if (!string.IsNullOrWhiteSpace(req.TargetWorkspaceId) && !hasWs)
                    return Error(req, IpcErrorCodes.StaleTarget, $"Workspace '{req.TargetWorkspaceId}' not found.");
                IReadOnlyList<object> items = string.IsNullOrWhiteSpace(req.TargetWindowId)
                    ? windows.SelectMany(w => w.GetLiveSessions(req.TargetWorkspaceId)).ToList()
                    : targetWindow.GetLiveSessions(req.TargetWorkspaceId);
                return Ok(req, new { count = items.Count, items });
            }
            case "session.inspect":
            {
                object? found = targetWindow.InspectLiveSession(req.TargetSessionId, req.TargetPaneId, req.TargetWorkspaceId);
                if (found is null && string.IsNullOrWhiteSpace(req.TargetWindowId))
                {
                    foreach (MainWindow w in windows)
                    {
                        found = w.InspectLiveSession(req.TargetSessionId, req.TargetPaneId, req.TargetWorkspaceId);
                        if (found is not null) break;
                    }
                }
                if (found is null)
                    return Error(req, IpcErrorCodes.StaleTarget, "Requested terminal session, pane, or workspace target was not found or mismatched.");
                return Ok(req, found);
            }
            case "capabilities":
            {
                return Ok(req, new
                {
                    protocolVersion = IpcProtocol.ProtocolVersion,
                    mutationsEnabled = MutationsEnabled,
                    readOnly = new[] { "context", "status", "window.list", "workspace.list", "pane.list", "session.list", "session.inspect", "capabilities", "version" },
                    mutating = MutationsEnabled
                        ? new[] { "window.new", "workspace.new", "workspace.switch", "workspace.save", "workspace.restore", "pane.split", "pane.focus", "pane.maximize", "pane.restore", "open.surface", "open.editor", "open.preview" }
                        : Array.Empty<string>(),
                    disallowed = new[] { "shell.exec", "stdin.write", "process.kill", "fs.delete" }
                });
            }
            case "version":
            {
                WorkCtlVersionSnapshot ver = WorkCtlVersionInfo.GetCurrent(typeof(MainWindow).Assembly);
                return Ok(req, ver);
            }
            default:
                return Error(req, IpcErrorCodes.UnknownCommand, $"Unknown read-only command '{req.Command}'.");
        }
    }

    private IpcResponseEnvelope ExecuteMutationOnUiThread(
        IpcRequestEnvelope req,
        string cmd,
        IReadOnlyList<MainWindow> windows,
        MainWindow targetWindow)
    {
        Dictionary<string, string> args = req.Arguments ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? Arg(string key) => args.TryGetValue(key, out string? v) ? v : null;

        switch (cmd)
        {
            case "window.new":
            {
                string? cwd = Arg("cwd");
                MainWindow created = _openNewWindowFunc(TerminalShellProfile.PowerShell, cwd, false);
                long newRev = BumpStateRevision();
                return Ok(req, new { windowId = created.WindowId, stateRevision = newRev });
            }
            case "workspace.new":
            {
                object data = targetWindow.IpcCreateWorkspace(Arg("name"), Arg("cwd"), Arg("preset"));
                BumpStateRevision();
                return Ok(req, data);
            }
            case "workspace.switch":
            {
                string? wsId = req.TargetWorkspaceId ?? Arg("workspaceId");
                string? wsName = Arg("name");
                (bool ok, string? err, object? data) = targetWindow.IpcSwitchWorkspace(wsId, wsName);
                if (!ok) return Error(req, IpcErrorCodes.StaleTarget, err ?? "Workspace not found.");
                BumpStateRevision();
                return Ok(req, data);
            }
            case "workspace.save":
            {
                string? name = Arg("name");
                if (string.IsNullOrWhiteSpace(name))
                    return Error(req, IpcErrorCodes.InvalidRequest, "workspace.save requires argument 'name'.");
                (bool ok, string? err, object? data) = targetWindow.IpcSaveWorkspaceLayout(name);
                if (!ok) return Error(req, IpcErrorCodes.InternalError, err ?? "Failed to save workspace layout.");
                BumpStateRevision();
                return Ok(req, data);
            }
            case "workspace.restore":
            {
                // Strictly append-only and non-destructive: appends restored workspaces with fresh
                // sessions while preserving all existing live workspaces and terminals untouched.
                // Client-controlled --confirm is never treated as operator approval for destructive actions.
                string? name = Arg("name");
                if (string.IsNullOrWhiteSpace(name))
                    return Error(req, IpcErrorCodes.InvalidRequest, "workspace.restore requires argument 'name'.");
                (bool ok, string? err, object? data) = targetWindow.IpcRestoreWorkspaceLayout(name);
                if (!ok) return Error(req, IpcErrorCodes.StaleTarget, err ?? "Failed to restore workspace layout.");
                BumpStateRevision();
                return Ok(req, data);
            }
            case "pane.split":
            {
                string dir = Arg("direction") ?? "right";
                if (!dir.Equals("right", StringComparison.OrdinalIgnoreCase) && !dir.Equals("down", StringComparison.OrdinalIgnoreCase))
                    return Error(req, IpcErrorCodes.InvalidRequest, "pane.split direction must be 'right' or 'down'.");
                (bool ok, string? err, object? data) = targetWindow.IpcSplitPane(dir, req.TargetPaneId, req.TargetWorkspaceId);
                if (!ok) return Error(req, IpcErrorCodes.StaleTarget, err ?? "Could not split pane.");
                BumpStateRevision();
                return Ok(req, data);
            }
            case "pane.focus":
            {
                string dir = Arg("direction") ?? string.Empty;
                if (dir.ToLowerInvariant() is not ("left" or "right" or "up" or "down"))
                    return Error(req, IpcErrorCodes.InvalidRequest, "pane.focus direction must be left, right, up, or down.");
                (bool ok, string? err, object? data) = targetWindow.IpcFocusDirection(dir, req.TargetWorkspaceId);
                if (!ok) return Error(req, IpcErrorCodes.StaleTarget, err ?? "Could not focus pane.");
                BumpStateRevision();
                return Ok(req, data);
            }
            case "pane.maximize":
            {
                (bool ok, string? err, object? data) = targetWindow.IpcSetPaneMaximize(true, req.TargetPaneId, req.TargetWorkspaceId);
                if (!ok) return Error(req, IpcErrorCodes.StaleTarget, err ?? "Could not maximize pane.");
                BumpStateRevision();
                return Ok(req, data);
            }
            case "pane.restore":
            {
                (bool ok, string? err, object? data) = targetWindow.IpcSetPaneMaximize(false, req.TargetPaneId, req.TargetWorkspaceId);
                if (!ok) return Error(req, IpcErrorCodes.StaleTarget, err ?? "Could not restore pane.");
                BumpStateRevision();
                return Ok(req, data);
            }
            case "open.surface":
            {
                string surface = Arg("surface") ?? string.Empty;
                (bool ok, string? err, object? data) = targetWindow.IpcOpenSurface(surface);
                if (!ok) return Error(req, IpcErrorCodes.InvalidRequest, err ?? "Could not open surface.");
                BumpStateRevision();
                return Ok(req, data);
            }
            case "open.editor":
            {
                (bool ok, string? err, object? data) = targetWindow.IpcOpenEditor(Arg("file"), Arg("cwd"), req.TargetWorkspaceId);
                if (!ok)
                {
                    return new IpcResponseEnvelope(
                        ProtocolVersion: IpcProtocol.ProtocolVersion,
                        RequestId: req.RequestId,
                        Ok: false,
                        Command: req.Command,
                        InstanceId: InstanceId,
                        StateRevision: CurrentStateRevision,
                        Data: data,
                        ErrorCode: IpcErrorCodes.InvalidRequest,
                        ErrorMessage: err ?? "Could not open Neovim editor.");
                }
                BumpStateRevision();
                return Ok(req, data);
            }
            case "open.preview":
            {
                string file = Arg("file") ?? string.Empty;
                if (string.IsNullOrWhiteSpace(file))
                    return Error(req, IpcErrorCodes.InvalidRequest, "open.preview requires argument 'file'.");
                (bool ok, string? err, object? data) = targetWindow.IpcOpenPreview(file, req.TargetWorkspaceId);
                if (!ok) return Error(req, IpcErrorCodes.InvalidRequest, err ?? "Could not open Visual Preview.");
                BumpStateRevision();
                return Ok(req, data);
            }
            default:
                return Error(req, IpcErrorCodes.UnknownCommand, $"Unknown mutating command '{req.Command}'.");
        }
    }

    private static MainWindow? ResolveAndValidateTargetHierarchy(
        IReadOnlyList<MainWindow> windows,
        IpcRequestEnvelope req,
        out string? error)
    {
        error = null;
        string? winId = string.IsNullOrWhiteSpace(req.TargetWindowId) ? null : req.TargetWindowId.Trim();
        string? wsId = string.IsNullOrWhiteSpace(req.TargetWorkspaceId) ? null : req.TargetWorkspaceId.Trim();
        string? paneId = string.IsNullOrWhiteSpace(req.TargetPaneId) ? null : req.TargetPaneId.Trim();
        string? sessId = string.IsNullOrWhiteSpace(req.TargetSessionId) ? null : req.TargetSessionId.Trim();

        MainWindow? targetWindow;
        if (winId is not null)
        {
            targetWindow = ResolveWindow(windows, winId, out error);
            if (error is not null || targetWindow is null)
                return null;
        }
        else if (wsId is not null)
        {
            List<MainWindow> matches = windows.Where(w => w.HasWorkspace(wsId)).ToList();
            if (matches.Count == 0)
            {
                error = $"Target workspace '{wsId}' was not found in any open window.";
                return null;
            }
            if (matches.Count > 1)
            {
                error = $"Target workspace '{wsId}' matched multiple open windows; specify --window explicitly.";
                return null;
            }
            targetWindow = matches[0];
        }
        else if (paneId is not null)
        {
            List<MainWindow> matches = windows.Where(w => w.HasPane(paneId)).ToList();
            if (matches.Count == 0)
            {
                error = $"Target pane '{paneId}' was not found in any open window.";
                return null;
            }
            if (matches.Count > 1)
            {
                error = $"Target pane '{paneId}' matched multiple open windows; specify --window explicitly.";
                return null;
            }
            targetWindow = matches[0];
        }
        else if (sessId is not null)
        {
            List<MainWindow> matches = windows.Where(w => w.HasSession(sessId)).ToList();
            if (matches.Count == 0)
            {
                error = $"Target session '{sessId}' was not found in any open window.";
                return null;
            }
            if (matches.Count > 1)
            {
                error = $"Target session '{sessId}' matched multiple open windows; specify --window explicitly.";
                return null;
            }
            targetWindow = matches[0];
        }
        else
        {
            targetWindow = ResolveWindow(windows, null, out error);
            if (error is not null || targetWindow is null)
                return null;
        }

        // Strict hierarchical containment validation: Window -> Workspace -> Pane -> Session
        if (wsId is not null && !targetWindow.HasWorkspace(wsId))
        {
            error = $"Workspace '{wsId}' does not belong to target window '{targetWindow.WindowId}'.";
            return null;
        }

        if (paneId is not null)
        {
            if (wsId is not null)
            {
                if (!targetWindow.HasPaneInWorkspace(wsId, paneId))
                {
                    error = $"Pane '{paneId}' does not belong to workspace '{wsId}' in window '{targetWindow.WindowId}'.";
                    return null;
                }
            }
            else if (!targetWindow.HasPane(paneId))
            {
                error = $"Pane '{paneId}' does not belong to target window '{targetWindow.WindowId}'.";
                return null;
            }
        }

        if (sessId is not null)
        {
            if (paneId is not null)
            {
                if (!targetWindow.HasSessionInPane(paneId, sessId))
                {
                    error = $"Session '{sessId}' does not belong to pane '{paneId}' in window '{targetWindow.WindowId}'.";
                    return null;
                }
            }
            else if (wsId is not null)
            {
                if (!targetWindow.HasSessionInWorkspace(wsId, sessId))
                {
                    error = $"Session '{sessId}' does not belong to workspace '{wsId}' in window '{targetWindow.WindowId}'.";
                    return null;
                }
            }
            else if (!targetWindow.HasSession(sessId))
            {
                error = $"Session '{sessId}' does not belong to target window '{targetWindow.WindowId}'.";
                return null;
            }
        }

        return targetWindow;
    }

    private static MainWindow? ResolveWindow(IReadOnlyList<MainWindow> windows, string? targetWindowId, out string? error)
    {
        error = null;
        if (!string.IsNullOrWhiteSpace(targetWindowId))
        {
            MainWindow? match = windows.FirstOrDefault(w => string.Equals(w.WindowId, targetWindowId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                error = $"Target window '{targetWindowId}' was not found.";
                return null;
            }
            return match;
        }

        return windows.FirstOrDefault(w => w.IsActive) ?? windows[0];
    }

    private bool TryGetDuplicate(string requestId, out IpcResponseEnvelope? cached)
    {
        cached = null;
        if (string.IsNullOrWhiteSpace(requestId)) return false;
        lock (_dedupLock)
        {
            PruneExpiredDedupLocked();
            if (_dedupCache.TryGetValue(requestId, out var entry))
            {
                cached = entry.Response;
                return true;
            }
            return false;
        }
    }

    private void RecordProcessed(string requestId, IpcResponseEnvelope response)
    {
        if (string.IsNullOrWhiteSpace(requestId)) return;
        lock (_dedupLock)
        {
            PruneExpiredDedupLocked();
            if (!_dedupCache.ContainsKey(requestId))
            {
                while (_dedupCache.Count >= MaxDedupEntries && _dedupOrder.First is not null)
                {
                    string oldest = _dedupOrder.First.Value;
                    _dedupOrder.RemoveFirst();
                    _dedupCache.Remove(oldest);
                }
                _dedupOrder.AddLast(requestId);
            }
            _dedupCache[requestId] = (DateTimeOffset.UtcNow, response);
        }
    }

    private void PruneExpiredDedupLocked()
    {
        DateTimeOffset cutoff = DateTimeOffset.UtcNow - DedupTtl;
        while (_dedupOrder.First is not null)
        {
            string key = _dedupOrder.First.Value;
            if (_dedupCache.TryGetValue(key, out var entry) && entry.SeenUtc >= cutoff)
                break;
            _dedupOrder.RemoveFirst();
            _dedupCache.Remove(key);
        }
    }

    private IpcResponseEnvelope Ok(IpcRequestEnvelope req, object? data) => new(
        ProtocolVersion: IpcProtocol.ProtocolVersion,
        RequestId: req.RequestId,
        Ok: true,
        Command: req.Command,
        InstanceId: InstanceId,
        StateRevision: CurrentStateRevision,
        Data: data);

    private IpcResponseEnvelope Error(IpcRequestEnvelope req, string code, string msg) => new(
        ProtocolVersion: IpcProtocol.ProtocolVersion,
        RequestId: req.RequestId,
        Ok: false,
        Command: req.Command,
        InstanceId: InstanceId,
        StateRevision: CurrentStateRevision,
        ErrorCode: code,
        ErrorMessage: msg);
}
