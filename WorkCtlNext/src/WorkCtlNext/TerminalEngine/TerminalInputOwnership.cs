namespace WorkCtlNext.TerminalEngine;

/// <summary>
/// Authoritative terminal keyboard/mouse input ownership classification.
/// Distinguishes active shell command-line editing (PSReadLine), terminal output selection,
/// scrollback navigation, foreground interactive applications, and alternate-screen apps
/// so shortcuts like Shift+Up/Down never steal keys from PSReadLine or Neovim while still
/// supporting predictable output selection extension and scrollback navigation.
/// </summary>
public enum TerminalInputOwner
{
    ActiveCommandLine,
    TerminalOutputSelection,
    ScrollbackNavigation,
    ForegroundApplication,
    AlternateScreen,
    Unknown
}

/// <summary>
/// Resolved action for a Shift-modified navigation keystroke.
/// </summary>
public enum TerminalShiftKeyAction
{
    ForwardToShell,
    ExtendSelectionUp,
    ExtendSelectionDown,
    ExtendSelectionLeft,
    ExtendSelectionRight,
    ExtendSelectionHome,
    ExtendSelectionEnd,
    ScrollLinesUp,
    ScrollLinesDown,
    ScrollPageUp,
    ScrollPageDown,
    NoOp
}

/// <summary>
/// Immutable snapshot of terminal runtime signals used to classify input ownership.
/// </summary>
public readonly record struct TerminalInputStateSnapshot(
    bool IsAlternateScreen,
    bool IsApplicationCursorKeys,
    bool IsMouseTrackingActive,
    ShellPromptState PromptState,
    bool HasActiveChildProcess,
    bool HasSelection,
    int ScrollOffsetFromBottom,
    bool IsSelectingWithMouse);

/// <summary>
/// Pure, deterministic classifier and router for terminal keyboard ownership and
/// bounded edge-drag auto-scroll velocity.
/// </summary>
public static class TerminalInputOwnership
{
    /// <summary>
    /// Classifies which layer owns keyboard navigation input right now.
    /// Precedence:
    /// 1. AlternateScreen (vim/nvim/htop/less) -> app always owns input.
    /// 2. ForegroundApplication (application cursor keys, mouse tracking, running command, or active child process) -> app owns input.
    /// 3. TerminalOutputSelection (active output selection or active mouse drag) -> terminal selection owns Shift+Arrow/Home/End.
    /// 4. ScrollbackNavigation (viewport scrolled away from live prompt) -> terminal scrollback owns Shift+Up/Down/PageUp/PageDown.
    /// 5. ActiveCommandLine (OSC 133 PromptReady or PromptEditing at live prompt) -> PSReadLine owns Shift+Arrow/Home/End.
    /// 6. Unknown -> fail conservatively without stealing Shift+Arrow/Home/End keys.
    /// </summary>
    public static TerminalInputOwner ClassifyOwner(TerminalInputStateSnapshot state)
    {
        if (state.IsAlternateScreen)
            return TerminalInputOwner.AlternateScreen;

        if (state.IsApplicationCursorKeys ||
            state.IsMouseTrackingActive ||
            state.PromptState == ShellPromptState.CommandRunning ||
            state.HasActiveChildProcess)
        {
            return TerminalInputOwner.ForegroundApplication;
        }

        if (state.HasSelection || state.IsSelectingWithMouse)
            return TerminalInputOwner.TerminalOutputSelection;

        if (state.ScrollOffsetFromBottom > 0)
            return TerminalInputOwner.ScrollbackNavigation;

        if (state.PromptState is ShellPromptState.CommandEditing or ShellPromptState.PromptReady)
            return TerminalInputOwner.ActiveCommandLine;

        return TerminalInputOwner.Unknown;
    }

    /// <summary>
    /// Resolves how a Shift-modified navigation key should be routed given the current input owner.
    /// Never steals Shift+Up/Down/Left/Right/Home/End when PSReadLine, a foreground app,
    /// an alternate-screen app, or an unknown owner is active.
    /// </summary>
    public static TerminalShiftKeyAction ResolveShiftNavigation(
        TerminalInputOwner owner,
        TerminalKeyCode key,
        bool ctrl,
        bool shift,
        bool alt)
    {
        if (!shift || ctrl || alt)
            return TerminalShiftKeyAction.ForwardToShell;

        if (owner is TerminalInputOwner.AlternateScreen or TerminalInputOwner.ForegroundApplication)
            return TerminalShiftKeyAction.ForwardToShell;

        if (owner == TerminalInputOwner.TerminalOutputSelection)
        {
            return key switch
            {
                TerminalKeyCode.Up => TerminalShiftKeyAction.ExtendSelectionUp,
                TerminalKeyCode.Down => TerminalShiftKeyAction.ExtendSelectionDown,
                TerminalKeyCode.Left => TerminalShiftKeyAction.ExtendSelectionLeft,
                TerminalKeyCode.Right => TerminalShiftKeyAction.ExtendSelectionRight,
                TerminalKeyCode.Home => TerminalShiftKeyAction.ExtendSelectionHome,
                TerminalKeyCode.End => TerminalShiftKeyAction.ExtendSelectionEnd,
                TerminalKeyCode.PageUp => TerminalShiftKeyAction.ScrollPageUp,
                TerminalKeyCode.PageDown => TerminalShiftKeyAction.ScrollPageDown,
                _ => TerminalShiftKeyAction.ForwardToShell
            };
        }

        if (owner == TerminalInputOwner.ScrollbackNavigation)
        {
            return key switch
            {
                TerminalKeyCode.Up => TerminalShiftKeyAction.ScrollLinesUp,
                TerminalKeyCode.Down => TerminalShiftKeyAction.ScrollLinesDown,
                TerminalKeyCode.PageUp => TerminalShiftKeyAction.ScrollPageUp,
                TerminalKeyCode.PageDown => TerminalShiftKeyAction.ScrollPageDown,
                _ => TerminalShiftKeyAction.ForwardToShell
            };
        }

        // ActiveCommandLine and Unknown:
        // PSReadLine remains authoritative for Shift+Arrow/Home/End.
        // Shift+PageUp / Shift+PageDown remain standard terminal scrollback shortcuts (matching Windows Terminal).
        return key switch
        {
            TerminalKeyCode.PageUp => TerminalShiftKeyAction.ScrollPageUp,
            TerminalKeyCode.PageDown => TerminalShiftKeyAction.ScrollPageDown,
            _ => TerminalShiftKeyAction.ForwardToShell
        };
    }

    /// <summary>
    /// Determines whether WorkCtl owns Ctrl+W (Close Focused Tab) in a terminal pane.
    /// Never intercepts inside Neovim/editor panes, alternate-screen apps, foreground apps,
    /// or Unknown ownership states (normal-screen mode alone is NOT proof WorkCtl owns input).
    /// Configurable via <paramref name="enableCtrlWCloseTabInTerminal"/> so PSReadLine Emacs
    /// users who rely on Ctrl+W (BackwardKillWord) can disable it without losing Alt+Shift+W/Q.
    /// </summary>
    public static bool ShouldWorkCtlHandleCloseTabShortcut(
        TerminalInputStateSnapshot state,
        bool isEditorPane,
        bool enableCtrlWCloseTabInTerminal = true)
    {
        if (!enableCtrlWCloseTabInTerminal || isEditorPane)
            return false;

        TerminalInputOwner owner = ClassifyOwner(state);
        return owner switch
        {
            TerminalInputOwner.AlternateScreen => false,
            TerminalInputOwner.ForegroundApplication => false,
            TerminalInputOwner.Unknown => false,
            TerminalInputOwner.TerminalOutputSelection => true,
            TerminalInputOwner.ScrollbackNavigation => true,
            TerminalInputOwner.ActiveCommandLine => true,
            _ => false
        };
    }

    /// <summary>
    /// Fail-closed window-level routing guard for Ctrl+W (Close Focused Tab).
    /// Enforces EnableCtrlWCloseTab and explicit active-pane presence up front, and requires
    /// verified terminal input ownership for Terminal/Editor panes regardless of whether focus
    /// is on workspace chrome, canvas is detached/missing, an overlay is open, or a context menu is open.
    /// </summary>
    public static bool ShouldWindowHandleCtrlWCloseTab(
        bool enableCtrlWCloseTab,
        bool isModalOrOverlayOpen,
        bool isTextInputFocused,
        bool isContextMenuOpen,
        bool isActivePaneTerminalOrEditor,
        bool isActivePaneEditor,
        TerminalInputStateSnapshot? activeTerminalSnapshot,
        bool hasActivePane = true)
    {
        if (!enableCtrlWCloseTab || !hasActivePane)
            return false;

        if (isModalOrOverlayOpen || isTextInputFocused || isContextMenuOpen)
            return false;

        if (isActivePaneTerminalOrEditor)
        {
            if (isActivePaneEditor)
                return false;

            if (activeTerminalSnapshot is null)
                return false;

            return ShouldWorkCtlHandleCloseTabShortcut(
                activeTerminalSnapshot.Value,
                isEditorPane: false,
                enableCtrlWCloseTabInTerminal: true);
        }

        // Non-terminal, non-editor surface pane (e.g. Files, Preview, Projects) with no modal/overlay/text/menu active.
        return true;
    }

    /// <summary>
    /// Computes bounded scrollback delta (in lines per timer tick) during mouse-drag selection
    /// when the pointer moves above or below the terminal viewport.
    /// Positive return scrolls UP into older scrollback; negative return scrolls DOWN toward live prompt;
    /// zero means pointer is inside the viewport (timer should stop).
    /// </summary>
    public static int ComputeEdgeAutoScrollStep(double pointerY, double viewportHeight, double cellHeight)
    {
        if (viewportHeight <= 0 || double.IsNaN(pointerY) || double.IsInfinity(pointerY))
            return 0;

        double safeCell = Math.Max(8.0, cellHeight);

        if (pointerY < 0)
        {
            double overshoot = -pointerY;
            return overshoot switch
            {
                <= 0 => 0,
                _ when overshoot <= safeCell => 1,
                _ when overshoot <= safeCell * 3.0 => 2,
                _ when overshoot <= safeCell * 6.0 => 3,
                _ => 4
            };
        }

        if (pointerY > viewportHeight)
        {
            double overshoot = pointerY - viewportHeight;
            return overshoot switch
            {
                <= 0 => 0,
                _ when overshoot <= safeCell => -1,
                _ when overshoot <= safeCell * 3.0 => -2,
                _ when overshoot <= safeCell * 6.0 => -3,
                _ => -4
            };
        }

        return 0;
    }
}

/// <summary>
/// Element kind classification for safe WPF visual/logical tree traversal during horizontal scroll hit-testing.
/// Prevents calling VisualTreeHelper.GetParent on ContentElement or non-Visual/non-Visual3D objects.
/// </summary>
public enum HitTestNodeKind
{
    Visual,
    Visual3D,
    ContentElement,
    Other
}

/// <summary>
/// Pure, deterministic ancestor-walk policy for horizontal scroll hit-testing on non-terminal overlays/chrome.
/// </summary>
public static class HorizontalScrollHitTestPolicy
{
    public const int MaxTraversalDepth = 128;

    public static TNode? ResolveScrollTarget<TNode>(
        TNode? startNode,
        Func<TNode, HitTestNodeKind> classifyNode,
        Func<TNode, bool> isExcludedTerminalCanvas,
        Func<TNode, bool> isScrollableHorizontalViewer,
        Func<TNode, TNode?> getVisualParent,
        Func<TNode, TNode?> getLogicalOrContentParent)
        where TNode : class
    {
        if (startNode is null)
            return null;

        var visited = new HashSet<TNode>(ReferenceEqualityComparer.Instance);
        TNode? current = startNode;
        int depth = 0;

        while (current is not null && depth < MaxTraversalDepth)
        {
            if (!visited.Add(current))
                return null;

            if (isExcludedTerminalCanvas(current))
                return null;

            if (isScrollableHorizontalViewer(current))
                return current;

            HitTestNodeKind kind = classifyNode(current);
            current = kind is HitTestNodeKind.Visual or HitTestNodeKind.Visual3D
                ? getVisualParent(current) ?? getLogicalOrContentParent(current)
                : getLogicalOrContentParent(current);
            depth++;
        }

        return null;
    }
}
