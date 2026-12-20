using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using WorkCtlNext.Core;
using WorkCtlNext.TerminalEngine;
using WorkCtlNext.Workspaces;
using WorkCtlTerminal.Surfaces;

namespace WorkCtlTerminal.Workspaces;

public enum PaneLifecycleState
{
    Created = 0,
    Mounted = 1,
    Active = 2,
    Inactive = 3,
    Closing = 4,
    Disposed = 5
}

public static class WpfReparentingHelper
{
    /// <summary>
    /// Safely detaches a live WPF control from its current visual/logical parent before
    /// mounting it into another host container without recreating the control or its session.
    /// </summary>
    public static void DetachFromVisualParent(FrameworkElement element)
    {
        DependencyObject? parent = element.Parent ?? VisualTreeHelper.GetParent(element);
        if (parent is null) return;

        if (parent is ContentControl cc && ReferenceEquals(cc.Content, element))
        {
            cc.Content = null;
        }
        else if (parent is Decorator dec && ReferenceEquals(dec.Child, element))
        {
            dec.Child = null;
        }
        else if (parent is Panel panel)
        {
            panel.Children.Remove(element);
        }
        else if (parent is ContentPresenter cp && ReferenceEquals(cp.Content, element))
        {
            cp.Content = null;
        }
    }
}

public interface IPaneRuntime : IDisposable
{
    string PaneId { get; }
    string WorkspaceId { get; }
    WorkspacePaneType PaneType { get; }
    PaneLifecycleState LifecycleState { get; set; }
    FrameworkElement VisualRoot { get; }
    string? SessionId { get; }
    void FocusContent();
}

public sealed class TerminalPaneRuntime : IPaneRuntime
{
    private int _disposed;
    private readonly Action<int>? _exitedHandler;
    private readonly Action<string>? _statusHandler;
    private readonly Action<string>? _outputHandler;

    public string PaneId { get; }
    public string WorkspaceId { get; }
    public WorkspacePaneType PaneType { get; }
    public bool IsEditor => PaneType == WorkspacePaneType.Editor;
    public PaneLifecycleState LifecycleState { get; set; } = PaneLifecycleState.Created;
    public int NumericTabId { get; }
    public string SessionId { get; }
    public TerminalShellProfile Profile { get; }
    public VtTerminalBuffer Buffer { get; }
    public ConPtyTerminalSession Session { get; }
    public TerminalCanvasControl Canvas { get; }
    public FrameworkElement VisualRoot => Canvas;
    public volatile bool Dirty = true;

    public string Label => IsEditor
        ? (!string.IsNullOrWhiteSpace(Session.EditorTargetFilePath)
            ? $"Neovim · {System.IO.Path.GetFileName(Session.EditorTargetFilePath)}"
            : $"Neovim #{NumericTabId}")
        : $"{Profile switch { TerminalShellProfile.PowerShell => "PS7", TerminalShellProfile.WindowsPowerShell => "WinPS", TerminalShellProfile.Neovim => "Neovim", _ => "CMD" }} #{NumericTabId}";
    public string? CurrentWorkingDirectory => Buffer.CurrentWorkingDirectory ?? Session.InitialWorkingDirectory;

    public TerminalPaneRuntime(
        string paneId,
        string workspaceId,
        int numericTabId,
        string sessionId,
        TerminalShellProfile profile,
        VtTerminalBuffer buffer,
        ConPtyTerminalSession session,
        TerminalCanvasControl canvas,
        Action<int>? onExited,
        Action<string>? onStatus,
        WorkspacePaneType paneType = WorkspacePaneType.Terminal)
    {
        PaneId = paneId;
        WorkspaceId = workspaceId;
        PaneType = paneType;
        NumericTabId = numericTabId;
        SessionId = sessionId;
        Profile = profile;
        Buffer = buffer;
        Session = session;
        Canvas = canvas;

        _outputHandler = chunk =>
        {
            Buffer.Feed(chunk);
            Dirty = true;
        };
        Session.OutputReceived += _outputHandler;

        if (onExited is not null)
        {
            _exitedHandler = onExited;
            Session.Exited += _exitedHandler;
        }

        if (onStatus is not null)
        {
            _statusHandler = onStatus;
            Canvas.StatusNotification += _statusHandler;
        }
    }

    public void FocusContent()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        Canvas.Focus();
        System.Windows.Input.Keyboard.Focus(Canvas);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        LifecycleState = PaneLifecycleState.Closing;

        if (_outputHandler is not null) Session.OutputReceived -= _outputHandler;
        if (_exitedHandler is not null) Session.Exited -= _exitedHandler;
        if (_statusHandler is not null) Canvas.StatusNotification -= _statusHandler;

        // Detach canvas first so no pending resize timer can fire into a disposed pseudoconsole.
        Canvas.Detach();
        WpfReparentingHelper.DetachFromVisualParent(Canvas);
        Session.Dispose();
        LifecycleState = PaneLifecycleState.Disposed;
    }
}

public sealed class SurfacePaneRuntime : IPaneRuntime
{
    private int _disposed;
    private readonly Action? _onDispose;

    public string PaneId { get; }
    public string WorkspaceId { get; }
    public WorkspacePaneType PaneType { get; }
    public PaneLifecycleState LifecycleState { get; set; } = PaneLifecycleState.Created;
    public FrameworkElement VisualRoot { get; }
    public string? SessionId => null;
    public FilesExplorerControl? FilesControl { get; }
    public ProjectsSurfaceControl? ProjectsControl { get; }
    public VisualPreviewPaneControl? PreviewControl { get; }
    public VerificationPaneControl? VerificationControl { get; }

    public SurfacePaneRuntime(
        string paneId,
        string workspaceId,
        WorkspacePaneType paneType,
        FrameworkElement visualRoot,
        FilesExplorerControl? filesControl = null,
        ProjectsSurfaceControl? projectsControl = null,
        VisualPreviewPaneControl? previewControl = null,
        VerificationPaneControl? verificationControl = null,
        Action? onDispose = null)
    {
        PaneId = paneId;
        WorkspaceId = workspaceId;
        PaneType = paneType;
        VisualRoot = visualRoot;
        FilesControl = filesControl;
        ProjectsControl = projectsControl;
        PreviewControl = previewControl;
        VerificationControl = verificationControl;
        _onDispose = onDispose;
    }

    public void FocusContent()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        VisualRoot.Focus();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        LifecycleState = PaneLifecycleState.Closing;
        WpfReparentingHelper.DetachFromVisualParent(VisualRoot);
        _onDispose?.Invoke();
        FilesControl?.Dispose();
        ProjectsControl?.Dispose();
        LifecycleState = PaneLifecycleState.Disposed;
    }
}

/// <summary>
/// Window-scoped runtime ownership registry separating live ConPTY sessions and WPF surface
/// instances from serializable layout metadata in DynamicWorkspaceEngine.
/// Guarantees single-wire subscription ownership and deterministic disposal.
/// </summary>
public sealed class PaneRuntimeRegistry : IDisposable
{
    private readonly Dictionary<string, IPaneRuntime> _runtimes = new(StringComparer.OrdinalIgnoreCase);
    private int _disposed;
    private int _nextNumericTabId;

    public string WindowId { get; }
    public int Count => _runtimes.Count;
    public int TotalTerminalCreations { get; private set; }
    public int TotalSurfaceCreations { get; private set; }

    public PaneRuntimeRegistry(string windowId)
    {
        WindowId = windowId;
    }

    public int AllocateNumericTabId() => Interlocked.Increment(ref _nextNumericTabId);

    public bool TryGet(string paneId, out IPaneRuntime? runtime)
        => _runtimes.TryGetValue(paneId, out runtime);

    public TerminalPaneRuntime? GetTerminal(string paneId)
        => _runtimes.TryGetValue(paneId, out IPaneRuntime? rt) ? rt as TerminalPaneRuntime : null;

    public SurfacePaneRuntime? GetSurface(string paneId)
        => _runtimes.TryGetValue(paneId, out IPaneRuntime? rt) ? rt as SurfacePaneRuntime : null;

    public IReadOnlyList<TerminalPaneRuntime> GetAllTerminals()
        => _runtimes.Values.OfType<TerminalPaneRuntime>().ToList();

    public IReadOnlyList<TerminalPaneRuntime> GetTerminalsInWorkspace(string workspaceId)
        => _runtimes.Values
            .OfType<TerminalPaneRuntime>()
            .Where(t => string.Equals(t.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase))
            .ToList();

    public IReadOnlyList<IPaneRuntime> GetRuntimesInWorkspace(string workspaceId)
        => _runtimes.Values
            .Where(r => string.Equals(r.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase))
            .ToList();

    public void Register(IPaneRuntime runtime)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            runtime.Dispose();
            return;
        }

        if (_runtimes.TryGetValue(runtime.PaneId, out IPaneRuntime? existing))
        {
            if (ReferenceEquals(existing, runtime)) return;
            existing.Dispose();
        }

        _runtimes[runtime.PaneId] = runtime;
        if (runtime is TerminalPaneRuntime) TotalTerminalCreations++;
        else TotalSurfaceCreations++;
    }

    public bool DisposePane(string paneId)
    {
        if (!_runtimes.Remove(paneId, out IPaneRuntime? runtime))
            return false;
        runtime.Dispose();
        return true;
    }

    public int DisposeWorkspace(string workspaceId)
    {
        List<IPaneRuntime> matching = GetRuntimesInWorkspace(workspaceId).ToList();
        foreach (IPaneRuntime rt in matching)
        {
            _runtimes.Remove(rt.PaneId);
            rt.Dispose();
        }
        return matching.Count;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        foreach (IPaneRuntime rt in _runtimes.Values.ToArray())
        {
            rt.Dispose();
        }
        _runtimes.Clear();
    }
}
