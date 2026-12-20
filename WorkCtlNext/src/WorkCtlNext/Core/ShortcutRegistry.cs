using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace WorkCtlNext.Core;

public enum ShortcutScope
{
    Global = 0,
    Terminal = 1,
    Files = 2,
    Tasks = 3,
    Packages = 4,
    Development = 5,
    Assistant = 6,
    Settings = 7,
    Modal = 8
}

public enum ShortcutConflictKind
{
    None = 0,
    RequiredEmpty = 1,
    OsReserved = 2,
    AltGrPrintable = 3,
    ShellProtected = 4,
    ScopeCollision = 5
}

public enum ForegroundInputRoutingMode
{
    Auto = 0,
    TerminalPriority = 1,
    WorkCtlPriority = 2
}

public sealed record TerminalRoutingState(
    bool IsAlternateScreen,
    bool HasActiveForegroundChild,
    bool MouseTrackingActive = false,
    bool ApplicationCursorKeys = false);

public sealed record ShortcutActionDescriptor(
    string ActionId,
    string Label,
    string Category,
    ShortcutScope Scope,
    string DefaultChord,
    string Description,
    bool AllowEmpty = true);

public sealed record ShortcutConflict(
    string ActionId,
    string Chord,
    string Reason,
    bool IsShellProtected,
    bool IsAltGrConflict = false,
    bool IsOsReserved = false,
    string? ConflictingActionId = null,
    ShortcutConflictKind Kind = ShortcutConflictKind.ScopeCollision);

public sealed record ShortcutMigrationChange(
    string ActionId,
    string Label,
    string OldChord,
    string NewChord,
    bool PreservedCustomOverride);

public enum ShortcutMigrationResolution
{
    KeepLegacy = 0,
    AdoptNonConflictingOnly = 1,
    AdoptAndOverwriteConflictingCustom = 2
}

public sealed record ShortcutMigrationPreview(
    bool MigrationAvailable,
    int FromVersion,
    int ToVersion,
    IReadOnlyList<ShortcutMigrationChange> ProposedUpdates,
    IReadOnlyList<ShortcutMigrationChange> PreservedCustomizations,
    IReadOnlyDictionary<string, string>? ProposedBindings = null,
    IReadOnlyList<ShortcutConflict>? Conflicts = null,
    bool Applied = false);

/// <summary>
/// Single authoritative shortcut registry shared across MainWindow, Tools menu,
/// Command Palette, Shortcut Quick Reference, and the Settings Shortcuts editor.
/// Enforces scoped conflict detection, AltGr international-keyboard safety,
/// OS-reserved shortcut rejection, and native shell input protection.
/// </summary>
public static class ShortcutRegistry
{
    public const int CurrentDefaultsVersion = 5;

    public static IReadOnlyDictionary<string, string> LegacyR4Defaults { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["open.palette"] = "Ctrl+Shift+K",
        ["open.tasks"] = "Ctrl+Shift+T",
        ["open.projects"] = "Ctrl+Shift+P",
        ["open.assistant"] = "Ctrl+Shift+A",
        ["open.guide"] = "Ctrl+Shift+H",
        ["terminal.new_tab"] = "Ctrl+Shift+N",
        ["window.new"] = "Alt+Shift+N",
        ["terminal.select_all"] = "",
        ["terminal.release_focus_to_workctl"] = ""
    };

    public static ShortcutActionDescriptor? GetDescriptor(string actionId)
        => Actions.FirstOrDefault(a => a.ActionId.Equals(actionId, StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<ShortcutActionDescriptor> Actions { get; } =
    [
        // Navigation & Application (Global)
        new("open.palette", "Open Command Palette", "Navigation", ShortcutScope.Global, "Ctrl+Shift+P", "Open the grouped Command Palette."),
        new("open.tools", "Open Tools Menu", "Navigation", ShortcutScope.Global, "Ctrl+Shift+M", "Open the compact workstation Tools menu."),
        new("open.settings", "Open Settings", "Navigation", ShortcutScope.Global, "Ctrl+,", "Open the WorkCtl Settings view without closing active shell tabs.", AllowEmpty: false),
        new("open.shortcut_reference", "Keyboard Shortcut Reference", "Navigation", ShortcutScope.Global, "Ctrl+Shift+/", "Open the searchable Keyboard Shortcut Quick Reference overlay."),
        new("terminal.focus", "Focus Active Terminal", "Navigation", ShortcutScope.Global, "Ctrl+Shift+Enter", "Close overlays and return keyboard focus to the active native shell."),
        new("terminal.release_focus_to_workctl", "Release Focus to WorkCtl", "Navigation", ShortcutScope.Global, "Ctrl+Shift+Space", "Escape hatch: return keyboard focus from a foreground terminal app to WorkCtl chrome without disturbing the shell."),

        // Modules (Global)
        new("open.tasks", "Open Task Manager", "Modules", ShortcutScope.Global, "Ctrl+Shift+Y", "Toggle the guarded Task Manager drawer."),
        new("open.files", "Open Files Explorer", "Modules", ShortcutScope.Global, "Ctrl+Shift+E", "Toggle the Files Explorer drawer."),
        new("open.projects", "Open Development & Runtimes", "Modules", ShortcutScope.Global, "Ctrl+Shift+J", "Toggle the WSCTL / ULVO / UTAVO drawer."),
        new("open.packages", "Open Packages", "Modules", ShortcutScope.Global, "Ctrl+Shift+G", "Toggle the WinGet & Scoop Packages drawer."),
        new("open.assistant", "Open Local AI Assistant", "Modules", ShortcutScope.Global, "Ctrl+Shift+I", "Toggle the grounded Local AI Assistant panel."),
        new("open.guide", "Open Unified Command Guide", "Modules", ShortcutScope.Global, "Ctrl+Shift+H", "Toggle the verified Unified Command Guide."),

        // Terminal Tabs & Profile Picker (Global)
        new("terminal.new_tab", "New Default Shell Tab", "Terminal", ShortcutScope.Global, "Ctrl+Shift+T", "Open a new terminal tab using the configured default shell."),
        new("terminal.profile_picker", "Open Shell Profile Picker", "Terminal", ShortcutScope.Global, "Ctrl+Shift+O", "Open the shell profile picker (PowerShell 7, WinPS 5.1, CMD)."),
        new("terminal.close_tab", "Close Active Tab", "Terminal", ShortcutScope.Global, "Ctrl+Shift+W", "Close the active terminal tab (with confirmation if running)."),
        new("terminal.next_tab", "Next Terminal Tab", "Terminal", ShortcutScope.Global, "Ctrl+Tab", "Switch to the next open terminal tab."),
        new("terminal.prev_tab", "Previous Terminal Tab", "Terminal", ShortcutScope.Global, "Ctrl+Shift+Tab", "Switch to the previous open terminal tab."),
        new("terminal.tab_1", "Select Terminal Tab 1", "Terminal", ShortcutScope.Global, "Alt+1", "Switch directly to terminal tab #1."),
        new("terminal.tab_2", "Select Terminal Tab 2", "Terminal", ShortcutScope.Global, "Alt+2", "Switch directly to terminal tab #2."),
        new("terminal.tab_3", "Select Terminal Tab 3", "Terminal", ShortcutScope.Global, "Alt+3", "Switch directly to terminal tab #3."),
        new("terminal.tab_4", "Select Terminal Tab 4", "Terminal", ShortcutScope.Global, "Alt+4", "Switch directly to terminal tab #4."),

        // Terminal Viewport (Terminal scope)
        new("terminal.find", "Find in Terminal", "Terminal", ShortcutScope.Terminal, "Ctrl+Shift+F", "Open the inline terminal scrollback search bar."),
        new("terminal.select_all", "Select All Terminal Output", "Terminal", ShortcutScope.Terminal, "Ctrl+Shift+A", "Select all terminal scrollback and viewport content (or active alternate screen only)."),
        new("terminal.copy", "Copy Selected Text", "Terminal", ShortcutScope.Terminal, "Ctrl+Shift+C", "Copy the active terminal selection to clipboard (no-op when nothing is selected)."),
        new("terminal.paste", "Paste into Terminal", "Terminal", ShortcutScope.Terminal, "Ctrl+Shift+V", "Paste clipboard text into the active shell (with multiline guard)."),
        new("terminal.zoom_in", "Zoom In Font", "Terminal", ShortcutScope.Terminal, "Ctrl+=", "Increase terminal font size."),
        new("terminal.zoom_out", "Zoom Out Font", "Terminal", ShortcutScope.Terminal, "Ctrl+-", "Decrease terminal font size."),
        new("terminal.zoom_reset", "Reset Font Size", "Terminal", ShortcutScope.Terminal, "Ctrl+0", "Reset terminal font size to configured default."),
        new("terminal.prev_command", "Previous Command Block", "Terminal", ShortcutScope.Terminal, "Ctrl+Shift+Up", "Jump to the previous observed OSC 133 command block (suppressed in alternate screen)."),
        new("terminal.next_command", "Next Command Block", "Terminal", ShortcutScope.Terminal, "Ctrl+Shift+Down", "Jump to the next observed OSC 133 command block (suppressed in alternate screen)."),
        new("terminal.prev_failure", "Previous Failed Command", "Terminal", ShortcutScope.Terminal, "Ctrl+Shift+PageUp", "Jump to the previous observed failed command block (suppressed in alternate screen)."),
        new("terminal.next_failure", "Next Failed Command", "Terminal", ShortcutScope.Terminal, "Ctrl+Shift+PageDown", "Jump to the next observed failed command block (suppressed in alternate screen)."),

        // Dynamic Workspace & Diagnostics (Global, shell-safe Alt+Shift / Ctrl+Shift chords)
        new("workspace.split_right", "Split Pane Right", "Workspace", ShortcutScope.Global, "Alt+Shift+V", "Split the active workspace pane group vertically (side-by-side)."),
        new("workspace.split_down", "Split Pane Down", "Workspace", ShortcutScope.Global, "Alt+Shift+H", "Split the active workspace pane group horizontally (top/bottom)."),
        new("workspace.new_internal_tab", "New Internal Pane Tab", "Workspace", ShortcutScope.Global, "Alt+Shift+T", "Add a new internal tab inside the active pane group."),
        new("workspace.next_internal_tab", "Next Internal Pane Tab", "Workspace", ShortcutScope.Global, "Alt+Shift+]", "Switch to the next internal tab inside the active pane group."),
        new("workspace.prev_internal_tab", "Previous Internal Pane Tab", "Workspace", ShortcutScope.Global, "Alt+Shift+[", "Switch to the previous internal tab inside the active pane group."),
        new("workspace.close_internal_tab", "Close Internal Pane Tab", "Workspace", ShortcutScope.Global, "Alt+Shift+Q", "Close the active internal tab inside the active pane group."),
        new("workspace.close_pane", "Close Active Pane", "Workspace", ShortcutScope.Global, "Alt+Shift+W", "Close the active pane without disturbing unrelated sessions."),
        new("workspace.toggle_maximize", "Toggle Maximize Pane", "Workspace", ShortcutScope.Global, "Alt+Shift+Z", "Temporarily maximize or restore the active pane within the workspace."),
        new("workspace.equalize_splits", "Equalize Split Ratios", "Workspace", ShortcutScope.Global, "Alt+Shift+B", "Reset all split ratios in the active workspace to equal halves."),
        new("workspace.preset_picker", "Workspace & Preset Menu", "Workspace", ShortcutScope.Global, "Alt+Shift+P", "Open the workspace preset and layout menu."),
        new("workspace.coding_preset", "New Coding Workspace Preset", "Workspace", ShortcutScope.Global, "Alt+Shift+C", "Open an optional 4-role coding workspace preset (Editor, Shell, Assistant, Verification)."),
        new("window.new", "New WorkCtl Window", "Workspace", ShortcutScope.Global, "Ctrl+Shift+N", "Open a new independent WorkCtl window."),
        new("workspace.focus_left", "Focus Pane Left", "Workspace", ShortcutScope.Global, "Alt+Shift+Left", "Move keyboard focus to the workspace pane group on the left."),
        new("workspace.focus_right", "Focus Pane Right", "Workspace", ShortcutScope.Global, "Alt+Shift+Right", "Move keyboard focus to the workspace pane group on the right."),
        new("workspace.focus_up", "Focus Pane Up", "Workspace", ShortcutScope.Global, "Alt+Shift+Up", "Move keyboard focus to the workspace pane group above."),
        new("workspace.focus_down", "Focus Pane Down", "Workspace", ShortcutScope.Global, "Alt+Shift+Down", "Move keyboard focus to the workspace pane group below."),
        new("workspace.resize_left", "Resize Split Left", "Workspace", ShortcutScope.Global, "Ctrl+Alt+Shift+Left", "Move the enclosing vertical split divider left by 5%."),
        new("workspace.resize_right", "Resize Split Right", "Workspace", ShortcutScope.Global, "Ctrl+Alt+Shift+Right", "Move the enclosing vertical split divider right by 5%."),
        new("workspace.resize_up", "Resize Split Up", "Workspace", ShortcutScope.Global, "Ctrl+Alt+Shift+Up", "Move the enclosing horizontal split divider up by 5%."),
        new("workspace.resize_down", "Resize Split Down", "Workspace", ShortcutScope.Global, "Ctrl+Alt+Shift+Down", "Move the enclosing horizontal split divider down by 5%."),
        new("open.diagnostics", "Open Diagnostics & Telemetry", "Modules", ShortcutScope.Global, "Ctrl+Shift+L", "Open the local Diagnostics, Telemetry Logs, and Execution Receipts viewer."),

        // Contextual Module Scopes (mutually exclusive — never steal native shell typing)
        new("files.search", "Search Files Drawer", "Files", ShortcutScope.Files, "Ctrl+F", "Focus the Files Explorer filter box."),
        new("files.parent", "Parent Directory", "Files", ShortcutScope.Files, "Alt+Up", "Navigate to the parent directory in Files Explorer."),
        new("files.back", "Back Directory", "Files", ShortcutScope.Files, "Alt+Left", "Navigate back in Files Explorer history."),
        new("files.forward", "Forward Directory", "Files", ShortcutScope.Files, "Alt+Right", "Navigate forward in Files Explorer history."),
        new("files.address", "Focus Address Bar", "Files", ShortcutScope.Files, "Alt+D", "Switch Files Explorer breadcrumb bar to direct path entry."),
        new("files.new_folder", "New Folder", "Files", ShortcutScope.Files, "Ctrl+N", "Create a new folder in the current Files Explorer directory."),
        new("files.rename", "Rename Selected Item", "Files", ShortcutScope.Files, "F2", "Rename the selected file or folder in Files Explorer."),
        new("files.toggle_hidden", "Toggle Hidden Files", "Files", ShortcutScope.Files, "Ctrl+H", "Show or hide hidden files in Files Explorer."),
        new("files.refresh", "Refresh Directory", "Files", ShortcutScope.Files, "F5", "Reload the current Files Explorer directory."),

        new("tasks.search", "Search Processes", "Task Manager", ShortcutScope.Tasks, "Ctrl+F", "Focus the full-snapshot Task Manager process search."),
        new("tasks.refresh", "Refresh Processes", "Task Manager", ShortcutScope.Tasks, "F5", "Refresh the live Windows process snapshot."),
        new("tasks.sort_mem", "Sort Processes by RAM", "Task Manager", ShortcutScope.Tasks, "Alt+M", "Sort processes by working set memory."),
        new("tasks.sort_cpu", "Sort Processes by Sampled CPU", "Task Manager", ShortcutScope.Tasks, "Alt+C", "Sort processes by live sampled CPU%."),
        new("tasks.sort_pid", "Sort Processes by PID", "Task Manager", ShortcutScope.Tasks, "Alt+P", "Sort processes by numeric PID."),
        new("tasks.sort_name", "Sort Processes by Name", "Task Manager", ShortcutScope.Tasks, "Alt+N", "Sort processes alphabetically by name."),

        new("packages.search", "Search Packages", "Packages", ShortcutScope.Packages, "Ctrl+F", "Focus the WinGet & Scoop package filter."),
        new("packages.refresh", "Refresh Packages", "Packages", ShortcutScope.Packages, "F5", "Force-refresh live WinGet & Scoop inventory."),

        new("dev.search", "Search Projects & Runtimes", "Development", ShortcutScope.Development, "Ctrl+F", "Focus the WSCTL / ULVO / UTAVO filter."),
        new("dev.refresh", "Refresh Projects & Runtimes", "Development", ShortcutScope.Development, "F5", "Reload WSCTL projects and runtime status."),

        new("assistant.submit", "Submit Assistant Query", "Assistant", ShortcutScope.Assistant, "Ctrl+Enter", "Submit the current query to the grounded Assistant."),

        new("settings.search", "Focus Settings Search", "Settings", ShortcutScope.Settings, "Ctrl+F", "Focus the Settings search box."),
        new("settings.save", "Save Settings", "Settings", ShortcutScope.Settings, "Ctrl+S", "Validate and save the current Settings draft.")
    ];

    public static IReadOnlyList<(string Chord, string Owner, string Reason)> ShellOwnedShortcuts { get; } =
    [
        ("Ctrl+C", "Shell (SIGINT)", "Interrupts the foreground command in PowerShell and CMD."),
        ("Tab", "Shell (PSReadLine / CMD)", "Native command and path tab completion."),
        ("Shift+Tab", "Shell (PSReadLine)", "Reverse native completion."),
        ("Ctrl+Z", "Shell (EOF)", "Signals EOF in console applications."),
        ("Ctrl+D", "Shell (PSReadLine)", "Deletes character or exits interactive prompt."),
        ("Ctrl+R", "Shell (PSReadLine)", "Native reverse incremental history search."),
        ("Enter", "Shell", "Submits the current command line."),
        ("Escape", "Shell / Overlay", "Clears line in shell or dismisses overlays.")
    ];

    private static readonly HashSet<string> ProtectedShellChords = new(StringComparer.OrdinalIgnoreCase)
    {
        "Ctrl+C", "Tab", "Shift+Tab", "Enter", "Backspace", "Escape", "Space",
        "Ctrl+Z", "Ctrl+D", "Ctrl+L", "Ctrl+R", "Ctrl+A", "Ctrl+E", "Ctrl+K", "Ctrl+U", "Ctrl+W"
    };

    private static readonly HashSet<string> OsReservedChords = new(StringComparer.OrdinalIgnoreCase)
    {
        "Ctrl+Shift+Escape", "Ctrl+Shift+Esc", "Alt+F4", "Alt+Tab", "Ctrl+Alt+Delete", "Ctrl+Alt+Del"
    };

    public static Dictionary<string, string> CreateDefaultBindings()
        => Actions.ToDictionary(a => a.ActionId, a => a.DefaultChord, StringComparer.OrdinalIgnoreCase);

    public static bool ScopesOverlap(ShortcutScope a, ShortcutScope b)
        => a == b || a == ShortcutScope.Global || b == ShortcutScope.Global;

    public static string NormalizeChord(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        string[] parts = raw.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool ctrl = false, shift = false, alt = false;
        string? key = null;

        foreach (string part in parts)
        {
            if (part.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) || part.Equals("Control", StringComparison.OrdinalIgnoreCase))
                ctrl = true;
            else if (part.Equals("Shift", StringComparison.OrdinalIgnoreCase))
                shift = true;
            else if (part.Equals("Alt", StringComparison.OrdinalIgnoreCase))
                alt = true;
            else
                key = NormalizeKeyToken(part);
        }

        if (string.IsNullOrWhiteSpace(key))
            return string.Empty;

        var tokens = new List<string>(4);
        if (ctrl) tokens.Add("Ctrl");
        if (alt) tokens.Add("Alt");
        if (shift) tokens.Add("Shift");
        tokens.Add(key);
        return string.Join("+", tokens);
    }

    public static string NormalizeKeyToken(string token) => token.Trim() switch
    {
        "OemComma" or "," => ",",
        "OemPeriod" or "." => ".",
        "OemQuestion" or "Oem2" or "/" or "?" => "/",
        "OemPlus" or "Add" or "=" or "+" => "=",
        "OemMinus" or "Subtract" or "-" => "-",
        "OemOpenBrackets" or "Oem4" or "[" or "{" => "[",
        "OemCloseBrackets" or "Oem6" or "]" or "}" => "]",
        "OemPipe" or "Oem5" or "OemBackslash" or "Oem102" or "\\" or "|" => "\\",
        "OemTilde" or "Oem3" or "`" or "~" => "~",
        "OemSemicolon" or "Oem1" or ";" or ":" => ";",
        "OemQuotes" or "Oem7" or "'" or "\"" => "'",
        "D0" or "NumPad0" or "0" => "0",
        "D1" or "NumPad1" or "1" => "1",
        "D2" or "NumPad2" or "2" => "2",
        "D3" or "NumPad3" or "3" => "3",
        "D4" or "NumPad4" or "4" => "4",
        "D5" or "NumPad5" or "5" => "5",
        "D6" or "NumPad6" or "6" => "6",
        "D7" or "NumPad7" or "7" => "7",
        "D8" or "NumPad8" or "8" => "8",
        "D9" or "NumPad9" or "9" => "9",
        "Return" => "Enter",
        "Back" => "Backspace",
        "Esc" => "Escape",
        var other when other.Length == 1 => other.ToUpperInvariant(),
        var other => other
    };

    private static bool IsAltGrPrintableKey(string key)
    {
        if (string.IsNullOrEmpty(key))
            return false;
        if (key.Length == 1 && !char.IsControl(key[0]))
            return true;
        if (key.StartsWith("Oem", StringComparison.OrdinalIgnoreCase))
            return true;
        if (key.StartsWith("NumPad", StringComparison.OrdinalIgnoreCase))
            return true;
        if (key.Length == 2 && (key[0] == 'D' || key[0] == 'd') && char.IsDigit(key[1]))
            return true;
        return key.Equals("Space", StringComparison.OrdinalIgnoreCase)
            || key.Equals("Add", StringComparison.OrdinalIgnoreCase)
            || key.Equals("Subtract", StringComparison.OrdinalIgnoreCase)
            || key.Equals("Multiply", StringComparison.OrdinalIgnoreCase)
            || key.Equals("Divide", StringComparison.OrdinalIgnoreCase)
            || key.Equals("Decimal", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly HashSet<string> TextEditingChords = new(StringComparer.OrdinalIgnoreCase)
    {
        "Ctrl+C", "Ctrl+V", "Ctrl+X", "Ctrl+A", "Ctrl+Z", "Ctrl+Y", "Ctrl+Shift+Z",
        "Backspace", "Ctrl+Backspace", "Delete", "Ctrl+Delete", "Enter",
        "Left", "Right", "Up", "Down",
        "Ctrl+Left", "Ctrl+Right", "Shift+Left", "Shift+Right",
        "Ctrl+Shift+Left", "Ctrl+Shift+Right",
        "Home", "End", "Shift+Home", "Shift+End",
        "Ctrl+Home", "Ctrl+End", "Ctrl+Shift+Home", "Ctrl+Shift+End",
        "Shift+Insert", "Ctrl+Insert"
    };

    public static bool IsTextEditingChord(string normalizedChord)
        => !string.IsNullOrWhiteSpace(normalizedChord) && TextEditingChords.Contains(normalizedChord);

    /// <summary>
    /// On Windows international keyboard layouts, AltGr is delivered as Ctrl+Alt.
    /// Reject Ctrl+Alt (including Ctrl+Alt+Shift) combined with any printable, digit,
    /// numpad, or OEM key so WorkCtl never steals international characters such as
    /// @, €, {, }, [, ], ~, |, or \.
    /// </summary>
    public static bool IsAltGrConflict(string normalizedChord, out string reason)
    {
        reason = string.Empty;
        if (string.IsNullOrWhiteSpace(normalizedChord))
            return false;

        // Zero-allocation fast path: AltGr requires both Ctrl+ and Alt+
        if (!normalizedChord.Contains("Alt+", StringComparison.OrdinalIgnoreCase) ||
            !normalizedChord.Contains("Ctrl+", StringComparison.OrdinalIgnoreCase))
            return false;

        int lastPlus = normalizedChord.LastIndexOf('+');
        string key = lastPlus >= 0 && lastPlus + 1 < normalizedChord.Length
            ? normalizedChord[(lastPlus + 1)..]
            : normalizedChord;

        if (IsAltGrPrintableKey(key))
        {
            reason = $"'{normalizedChord}' conflicts with AltGr (Ctrl+Alt) printable character input on international keyboard layouts.";
            return true;
        }
        return false;
    }

    public static bool IsOsReservedChord(string normalizedChord, out string reason)
    {
        if (OsReservedChords.Contains(normalizedChord))
        {
            reason = $"'{normalizedChord}' is reserved by Windows (e.g., Task Manager / window management).";
            return true;
        }
        reason = string.Empty;
        return false;
    }

    public static bool IsProtectedShellChord(string normalizedChord, out string reason)
    {
        if (string.IsNullOrWhiteSpace(normalizedChord))
        {
            reason = "Shortcut cannot be empty.";
            return true;
        }

        if (ProtectedShellChords.Contains(normalizedChord))
        {
            reason = $"'{normalizedChord}' is reserved for native shell interaction (PSReadLine / SIGINT / editing).";
            return true;
        }

        bool hasCtrlOrAlt = normalizedChord.StartsWith("Ctrl+", StringComparison.OrdinalIgnoreCase)
            || normalizedChord.StartsWith("Alt+", StringComparison.OrdinalIgnoreCase);
        bool isFunctionKey = normalizedChord.Length >= 2 && normalizedChord[0] == 'F'
            && int.TryParse(normalizedChord[1..], out int fn) && fn is >= 1 and <= 12;

        if (!hasCtrlOrAlt && !isFunctionKey)
        {
            reason = $"'{normalizedChord}' must include Ctrl, Alt, or a Function key (F1–F12) so normal shell typing is never intercepted.";
            return true;
        }

        reason = string.Empty;
        return false;
    }

    public static IReadOnlyList<ShortcutConflict> ValidateBindings(IReadOnlyDictionary<string, string> bindings)
    {
        var conflicts = new List<ShortcutConflict>();
        var activeEntries = new List<(ShortcutActionDescriptor Action, string Chord)>();

        foreach (ShortcutActionDescriptor action in Actions)
        {
            string raw = bindings.TryGetValue(action.ActionId, out string? v) ? v : action.DefaultChord;
            if (string.IsNullOrWhiteSpace(raw))
            {
                if (!action.AllowEmpty)
                    conflicts.Add(new ShortcutConflict(action.ActionId, string.Empty, $"'{action.Label}' requires a shortcut binding.", IsShellProtected: false, Kind: ShortcutConflictKind.RequiredEmpty));
                continue;
            }

            string norm = NormalizeChord(raw);
            if (IsOsReservedChord(norm, out string osReason))
            {
                conflicts.Add(new ShortcutConflict(action.ActionId, norm, osReason, IsShellProtected: false, IsOsReserved: true, Kind: ShortcutConflictKind.OsReserved));
                continue;
            }

            if (IsAltGrConflict(norm, out string altGrReason))
            {
                conflicts.Add(new ShortcutConflict(action.ActionId, norm, altGrReason, IsShellProtected: true, IsAltGrConflict: true, Kind: ShortcutConflictKind.AltGrPrintable));
                continue;
            }

            if (IsProtectedShellChord(norm, out string shellReason))
            {
                conflicts.Add(new ShortcutConflict(action.ActionId, norm, shellReason, IsShellProtected: true, Kind: ShortcutConflictKind.ShellProtected));
                continue;
            }

            // Scope-aware conflict check: identical chords in mutually exclusive scopes are ALLOWED.
            foreach ((ShortcutActionDescriptor existing, string existingChord) in activeEntries)
            {
                if (existingChord.Equals(norm, StringComparison.OrdinalIgnoreCase) && ScopesOverlap(existing.Scope, action.Scope))
                {
                    conflicts.Add(new ShortcutConflict(
                        action.ActionId,
                        norm,
                        $"Conflicts with '{existing.Label}' ({existing.Scope} scope) which already uses '{norm}'.",
                        IsShellProtected: false,
                        ConflictingActionId: existing.ActionId,
                        Kind: ShortcutConflictKind.ScopeCollision));
                }
            }

            activeEntries.Add((action, norm));
        }

        return conflicts;
    }

    private static readonly Dictionary<string, string> DefaultChordByAction =
        Actions.ToDictionary(a => a.ActionId, a => NormalizeChord(a.DefaultChord), StringComparer.OrdinalIgnoreCase);

    private static long _snapshotRevisionCounter;

    /// <summary>
    /// Immutable normalized lookup snapshot for O(1), lock-free, allocation-free keyboard chord resolution.
    /// Rebuild whenever shortcut settings are loaded, saved, reset, or migrated.
    /// </summary>
    public static ShortcutLookupSnapshot DefaultLookupSnapshot { get; } = new(BuildLookupTable(null), 0);

    /// <summary>
    /// Fail-closed empty lookup snapshot used when a caller-owned mutable dictionary cannot be
    /// snapshotted safely due to concurrent mutation, so custom bindings never silently fall back
    /// to factory defaults.
    /// </summary>
    public static ShortcutLookupSnapshot EmptyLookupSnapshot { get; } = new(new Dictionary<(ShortcutScope, string), string>(ScopeChordComparer.Instance), -1);

    public static ShortcutLookupSnapshot CreateLookupSnapshot(IReadOnlyDictionary<string, string>? bindings)
    {
        if (bindings is null || bindings.Count == 0)
            return DefaultLookupSnapshot;

        return new ShortcutLookupSnapshot(BuildLookupTable(bindings), Interlocked.Increment(ref _snapshotRevisionCounter));
    }

    private const int MaxResolvedTableCacheEntries = 32;
    private static readonly object CacheLock = new();
    private static readonly LinkedList<ulong> CacheOrder = new();
    private static readonly Dictionary<ulong, ShortcutLookupSnapshot> ResolvedTableCache = new();
    private sealed record CachedFingerprintSnapshot(ulong Key, int Epoch, ShortcutLookupSnapshot Snapshot);
    private sealed class CachedDictSnapshot(Dictionary<string, string> dictRef, string[] keys, string?[] values, int epoch, ShortcutLookupSnapshot snapshot)
    {
        public readonly Dictionary<string, string> DictRef = dictRef;
        public readonly string[] Keys = keys;
        public readonly string?[] Values = values;
        public readonly int Epoch = epoch;
        public readonly ShortcutLookupSnapshot Snapshot = snapshot;
    }
    private static int _cacheEpoch;
    [ThreadStatic]
    private static CachedFingerprintSnapshot? _threadLastSnapshot;
    [ThreadStatic]
    private static CachedDictSnapshot? _threadLastDictSnapshot;

    public static void InvalidateResolutionCache()
    {
        Interlocked.Increment(ref _cacheEpoch);
        _threadLastSnapshot = null;
        _threadLastDictSnapshot = null;
        lock (CacheLock)
        {
            ResolvedTableCache.Clear();
            CacheOrder.Clear();
        }
    }

    private static Dictionary<(ShortcutScope Scope, string Chord), string> BuildLookupTable(IReadOnlyDictionary<string, string>? bindings)
    {
        var map = new Dictionary<(ShortcutScope Scope, string Chord), string>(Actions.Count, ScopeChordComparer.Instance);
        foreach (ShortcutActionDescriptor action in Actions)
        {
            string chord = GetChord(bindings, action.ActionId);
            if (!string.IsNullOrEmpty(chord))
                map.TryAdd((action.Scope, chord), action.ActionId);
        }
        return map;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong HashStringFast(string? s)
    {
        if (s is null) return 0UL;
        ulong h = 14695981039346656037UL ^ (ulong)(uint)s.Length;
        ReadOnlySpan<char> chars = s.AsSpan();
        ReadOnlySpan<uint> chunks = MemoryMarshal.Cast<char, uint>(chars);
        for (int i = 0; i < chunks.Length; i++)
        {
            h = (h ^ chunks[i]) * 1099511628211UL;
        }
        if ((chars.Length & 1) != 0)
        {
            h = (h ^ chars[^1]) * 1099511628211UL;
        }
        return h;
    }

    private static ulong ComputeBindingsFingerprint(IReadOnlyDictionary<string, string> bindings)
    {
        // Fast, zero-allocation, 100%-content-exact fingerprint (avoids per-string Marvin32 overhead);
        // detects any key/value mutation immediately with zero reflection.
        ulong acc = (ulong)(uint)bindings.Count * 1099511628211UL;
        if (bindings is Dictionary<string, string> dict)
        {
            foreach (KeyValuePair<string, string> kv in dict)
            {
                ulong entry = HashStringFast(kv.Key) ^ (HashStringFast(kv.Value) * 0x9E3779B97F4A7C15UL);
                acc = (acc ^ entry) * 1099511628211UL;
            }
            return acc;
        }

        foreach (KeyValuePair<string, string> kv in bindings)
        {
            ulong entry = HashStringFast(kv.Key) ^ (HashStringFast(kv.Value) * 0x9E3779B97F4A7C15UL);
            acc = (acc ^ entry) * 1099511628211UL;
        }
        return acc;
    }

    private static bool MatchesCachedDict(Dictionary<string, string> dict, CachedDictSnapshot cached)
    {
        string[] keys = cached.Keys;
        string?[] values = cached.Values;
        if (dict.Count != keys.Length)
            return false;

        int i = 0;
        foreach (KeyValuePair<string, string> kv in dict)
        {
            if ((uint)i >= (uint)keys.Length ||
                !ReferenceEquals(kv.Key, keys[i]) ||
                !ReferenceEquals(kv.Value, values[i]))
            {
                return false;
            }
            i++;
        }
        return i == keys.Length;
    }

    private static CachedDictSnapshot CaptureCachedDict(Dictionary<string, string> dict, int epoch, ShortcutLookupSnapshot snapshot)
    {
        int n = dict.Count;
        var keys = new string[n];
        var values = new string?[n];
        int i = 0;
        foreach (KeyValuePair<string, string> kv in dict)
        {
            if (i < n)
            {
                keys[i] = kv.Key;
                values[i] = kv.Value;
                i++;
            }
        }
        return new CachedDictSnapshot(dict, keys, values, epoch, snapshot);
    }

    private static ShortcutLookupSnapshot GetOrBuildSnapshot(IReadOnlyDictionary<string, string>? bindings)
    {
        if (bindings is null || bindings.Count == 0)
            return DefaultLookupSnapshot;

        int epoch = Volatile.Read(ref _cacheEpoch);

        // Lock-free, zero-allocation, zero-hashing reference-identity verification for Dictionary<string, string>.
        // Single-owner mutation contract: callers passing a mutable Dictionary<string, string> should not mutate it
        // concurrently while resolving; if concurrent mutation occurs, catch InvalidOperationException and fall back
        // to a defensive snapshot without poisoning the thread cache.
        if (bindings is Dictionary<string, string> dict)
        {
            try
            {
                CachedDictSnapshot? lastDict = _threadLastDictSnapshot;
                if (lastDict is not null &&
                    ReferenceEquals(lastDict.DictRef, dict) &&
                    lastDict.Epoch == epoch &&
                    MatchesCachedDict(dict, lastDict))
                {
                    return lastDict.Snapshot;
                }

                (ShortcutLookupSnapshot snap, ulong verifiedKey) = GetOrBuildByFingerprint(bindings, epoch);
                CachedDictSnapshot candidate = CaptureCachedDict(dict, epoch, snap);
                if (ComputeCachedDictFingerprint(candidate) == verifiedKey)
                    _threadLastDictSnapshot = candidate;
                return snap;
            }
            catch (InvalidOperationException)
            {
                // Bounded retry for concurrent mutation on a caller-owned mutable dictionary.
                // Never silently fall back to factory DefaultLookupSnapshot when custom bindings
                // exist — fall back to last verified snapshot for this dict/epoch, or fail-closed EmptyLookupSnapshot.
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        KeyValuePair<string, string>[] items = dict.ToArray();
                        if (items.Length == 0)
                            return EmptyLookupSnapshot;

                        var defensiveCopy = new Dictionary<string, string>(items.Length, StringComparer.OrdinalIgnoreCase);
                        foreach (KeyValuePair<string, string> kv in items)
                            defensiveCopy[kv.Key] = kv.Value;

                        return CreateLookupSnapshot(defensiveCopy);
                    }
                    catch (InvalidOperationException)
                    {
                        // Retry boundedly
                    }
                }

                CachedDictSnapshot? fallbackDict = _threadLastDictSnapshot;
                if (fallbackDict is not null &&
                    ReferenceEquals(fallbackDict.DictRef, dict) &&
                    fallbackDict.Epoch == epoch)
                {
                    return fallbackDict.Snapshot;
                }

                return EmptyLookupSnapshot;
            }
        }

        return GetOrBuildByFingerprint(bindings, epoch).Snapshot;
    }

    private static ulong ComputeCachedDictFingerprint(CachedDictSnapshot cached)
    {
        ulong acc = (ulong)(uint)cached.Keys.Length * 1099511628211UL;
        for (int i = 0; i < cached.Keys.Length; i++)
        {
            ulong entry = HashStringFast(cached.Keys[i]) ^ (HashStringFast(cached.Values[i]) * 0x9E3779B97F4A7C15UL);
            acc = (acc ^ entry) * 1099511628211UL;
        }
        return acc;
    }

    private static (ShortcutLookupSnapshot Snapshot, ulong VerifiedKey) GetOrBuildByFingerprint(IReadOnlyDictionary<string, string> bindings, int epoch)
    {
        ulong key = ComputeBindingsFingerprint(bindings);
        CachedFingerprintSnapshot? last = _threadLastSnapshot;
        if (last is not null && last.Key == key && last.Epoch == epoch)
            return (last.Snapshot, key);

        lock (CacheLock)
        {
            if (ResolvedTableCache.TryGetValue(key, out ShortcutLookupSnapshot? cached))
            {
                _threadLastSnapshot = new CachedFingerprintSnapshot(key, epoch, cached);
                return (cached, key);
            }
        }

        // Cold path: snapshot bindings ONCE into an isolated local dictionary so concurrent mutation
        // between fingerprinting and snapshot construction can never poison ResolvedTableCache.
        var frozenCopy = new Dictionary<string, string>(bindings.Count, StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string> kv in bindings)
            frozenCopy[kv.Key] = kv.Value;

        ulong verifiedKey = ComputeBindingsFingerprint(frozenCopy);
        ShortcutLookupSnapshot built = CreateLookupSnapshot(frozenCopy);
        lock (CacheLock)
        {
            if (!ResolvedTableCache.ContainsKey(verifiedKey))
            {
                if (ResolvedTableCache.Count >= MaxResolvedTableCacheEntries && CacheOrder.First is not null)
                {
                    ulong oldest = CacheOrder.First.Value;
                    CacheOrder.RemoveFirst();
                    ResolvedTableCache.Remove(oldest);
                }
                ResolvedTableCache[verifiedKey] = built;
                CacheOrder.AddLast(verifiedKey);
            }
            ShortcutLookupSnapshot snap = ResolvedTableCache[verifiedKey];
            _threadLastSnapshot = new CachedFingerprintSnapshot(verifiedKey, epoch, snap);
            return (snap, verifiedKey);
        }
    }

    private sealed class ScopeChordComparer : IEqualityComparer<(ShortcutScope Scope, string Chord)>
    {
        public static readonly ScopeChordComparer Instance = new();
        public bool Equals((ShortcutScope Scope, string Chord) x, (ShortcutScope Scope, string Chord) y)
            => x.Scope == y.Scope && StringComparer.OrdinalIgnoreCase.Equals(x.Chord, y.Chord);
        public int GetHashCode((ShortcutScope Scope, string Chord) obj)
            => HashCode.Combine(obj.Scope, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Chord));
    }

    public static string GetChord(IReadOnlyDictionary<string, string>? bindings, string actionId)
    {
        if (bindings is not null && bindings.TryGetValue(actionId, out string? custom))
            return string.IsNullOrWhiteSpace(custom) ? string.Empty : NormalizeChord(custom);

        return DefaultChordByAction.TryGetValue(actionId, out string? def) ? def : string.Empty;
    }

    /// <summary>
    /// Compatibility chord resolution entry point. Production hot paths should hold an immutable
    /// <see cref="ShortcutLookupSnapshot"/> via <see cref="CreateLookupSnapshot"/>. Callers passing a mutable
    /// dictionary must maintain single-owner mutation discipline (no concurrent writes during lookup).
    /// </summary>
    public static string? ResolveActionForChord(
        IReadOnlyDictionary<string, string>? bindings,
        string normalizedChord,
        ShortcutScope activeScope = ShortcutScope.Terminal,
        bool isTextInputFocused = false)
    {
        return GetOrBuildSnapshot(bindings).ResolveActionForChord(normalizedChord, activeScope, isTextInputFocused);
    }

    private static readonly HashSet<string> AlwaysWorkCtlInTerminalActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "terminal.release_focus_to_workctl"
    };

    private static readonly HashSet<string> TerminalPriorityAllowedActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "terminal.release_focus_to_workctl",
        "terminal.copy",
        "terminal.paste",
        "terminal.select_all"
    };

    private static readonly HashSet<string> AutoModeForegroundYieldActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "terminal.next_tab",
        "terminal.prev_tab",
        "terminal.tab_1",
        "terminal.tab_2",
        "terminal.tab_3",
        "terminal.tab_4"
    };

    /// <summary>
    /// Determines whether a resolved WorkCtl shortcut should be intercepted by WorkCtl or forwarded
    /// to the active terminal foreground application (e.g. Neovim, less, REPL, TUI).
    /// </summary>
    public static bool ShouldInterceptInTerminal(
        string actionId,
        string normalizedChord,
        ForegroundInputRoutingMode mode,
        TerminalRoutingState state)
    {
        if (string.IsNullOrWhiteSpace(actionId))
            return false;

        // Guaranteed escape hatch back to WorkCtl chrome without terminating the shell.
        if (AlwaysWorkCtlInTerminalActions.Contains(actionId))
            return true;

        if (mode == ForegroundInputRoutingMode.WorkCtlPriority)
            return true;

        bool foregroundAppActive = state.IsAlternateScreen || state.HasActiveForegroundChild;

        if (mode == ForegroundInputRoutingMode.TerminalPriority)
        {
            if (TerminalPriorityAllowedActions.Contains(actionId))
                return true;
            // In TerminalPriority mode, yield all other WorkCtl chords to the terminal.
            return false;
        }

        // Auto mode: yield navigation/single-modifier/function chords to interactive foreground apps
        // while preserving Ctrl+Shift+* workstation shortcuts and terminal clipboard/escape-hatch actions.
        if (!foregroundAppActive)
            return true;

        if (AutoModeForegroundYieldActions.Contains(actionId))
            return false;

        // Yield bare function keys (F1-F12) and Alt+<key> without Ctrl/Shift to interactive foreground apps.
        bool isBareFunctionKey = normalizedChord.Length >= 2 && normalizedChord[0] == 'F'
            && int.TryParse(normalizedChord[1..], out int fn) && fn is >= 1 and <= 12;
        if (isBareFunctionKey)
            return false;

        bool isAltOnly = normalizedChord.StartsWith("Alt+", StringComparison.OrdinalIgnoreCase)
            && !normalizedChord.Contains("Ctrl+", StringComparison.OrdinalIgnoreCase)
            && !normalizedChord.Contains("Shift+", StringComparison.OrdinalIgnoreCase);
        if (isAltOnly)
            return false;

        return true;
    }

    public static bool IsCustomized(IReadOnlyDictionary<string, string>? bindings, string actionId)
    {
        string effective = GetChord(bindings, actionId);
        string def = DefaultChordByAction.TryGetValue(actionId, out string? d) ? d : string.Empty;
        return !string.Equals(effective, def, StringComparison.OrdinalIgnoreCase);
    }

    public static ShortcutMigrationPreview PreviewR5Migration(WorkCtlSettings settings)
    {
        var proposed = new List<ShortcutMigrationChange>();
        var preserved = new List<ShortcutMigrationChange>();
        var proposedBindings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (ShortcutActionDescriptor action in Actions)
        {
            proposedBindings[action.ActionId] = settings.Shortcuts.TryGetValue(action.ActionId, out string? existing)
                ? (string.IsNullOrWhiteSpace(existing) ? string.Empty : NormalizeChord(existing))
                : NormalizeChord(action.DefaultChord);
        }

        if (settings.ShortcutDefaultsVersion >= CurrentDefaultsVersion)
            return new ShortcutMigrationPreview(false, settings.ShortcutDefaultsVersion, CurrentDefaultsVersion, proposed, preserved, proposedBindings, [], Applied: false);

        var overrideSet = new HashSet<string>(settings.ShortcutOverrides ?? [], StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string> legacy in LegacyR4Defaults)
        {
            ShortcutActionDescriptor? desc = Actions.FirstOrDefault(a => a.ActionId.Equals(legacy.Key, StringComparison.OrdinalIgnoreCase));
            if (desc is null) continue;

            bool hasExplicitKey = settings.Shortcuts.TryGetValue(desc.ActionId, out string? rawCurrent);
            string current = hasExplicitKey ? NormalizeChord(rawCurrent) : string.Empty;
            string legacyNorm = NormalizeChord(legacy.Value);
            string targetNorm = NormalizeChord(desc.DefaultChord);

            if (string.Equals(current, targetNorm, StringComparison.OrdinalIgnoreCase))
                continue;

            bool explicitlyDisabled = hasExplicitKey && string.IsNullOrEmpty(current) && !string.IsNullOrEmpty(legacyNorm);
            bool isExplicitUserCustom = overrideSet.Contains(desc.ActionId)
                || explicitlyDisabled
                || (!string.IsNullOrEmpty(current) && !string.Equals(current, legacyNorm, StringComparison.OrdinalIgnoreCase));

            if (isExplicitUserCustom)
            {
                preserved.Add(new ShortcutMigrationChange(desc.ActionId, desc.Label, current, targetNorm, PreservedCustomOverride: true));
            }
            else
            {
                proposed.Add(new ShortcutMigrationChange(desc.ActionId, desc.Label, current, targetNorm, PreservedCustomOverride: false));
                proposedBindings[desc.ActionId] = targetNorm;
            }
        }

        IReadOnlyList<ShortcutConflict> conflicts = ValidateBindings(proposedBindings);
        bool available = !settings.ShortcutMigrationDismissed && (proposed.Count > 0 || conflicts.Count > 0);
        return new ShortcutMigrationPreview(available, settings.ShortcutDefaultsVersion, CurrentDefaultsVersion, proposed, preserved, proposedBindings, conflicts, Applied: false);
    }

    public static ShortcutMigrationPreview ApplyR5RecommendedDefaults(
        WorkCtlSettings settings,
        ShortcutMigrationResolution resolution = ShortcutMigrationResolution.AdoptNonConflictingOnly)
    {
        ShortcutMigrationPreview preview = PreviewR5Migration(settings);

        if (resolution == ShortcutMigrationResolution.KeepLegacy)
        {
            settings.ShortcutMigrationDismissed = true;
            return preview with { MigrationAvailable = false, Applied = false };
        }

        var candidateBindings = new Dictionary<string, string>(
            preview.ProposedBindings ?? settings.Shortcuts,
            StringComparer.OrdinalIgnoreCase);
        var overridesToRemove = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (resolution == ShortcutMigrationResolution.AdoptNonConflictingOnly)
        {
            if (preview.Conflicts is { Count: > 0 })
            {
                // Atomic abort: zero mutations when the full proposed shortcut map has conflicts.
                return preview with { Applied = false };
            }
        }
        else if (resolution == ShortcutMigrationResolution.AdoptAndOverwriteConflictingCustom)
        {
            var conflictingIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (preview.Conflicts is not null)
            {
                foreach (ShortcutConflict c in preview.Conflicts)
                {
                    if (!string.IsNullOrWhiteSpace(c.ActionId))
                        conflictingIds.Add(c.ActionId);
                    if (!string.IsNullOrWhiteSpace(c.ConflictingActionId))
                        conflictingIds.Add(c.ConflictingActionId);
                }
            }

            foreach (ShortcutMigrationChange preserved in preview.PreservedCustomizations)
            {
                if (conflictingIds.Contains(preserved.ActionId))
                {
                    candidateBindings[preserved.ActionId] = preserved.NewChord;
                    overridesToRemove.Add(preserved.ActionId);
                }
            }

            // If any non-legacy action held a custom chord colliding with an R5 default, restore its R5 default too.
            foreach (string conflictId in conflictingIds)
            {
                if (DefaultChordByAction.TryGetValue(conflictId, out string? defChord))
                {
                    candidateBindings[conflictId] = defChord;
                    overridesToRemove.Add(conflictId);
                }
            }
        }

        IReadOnlyList<ShortcutConflict> finalConflicts = ValidateBindings(candidateBindings);
        if (finalConflicts.Count > 0)
        {
            // Atomic abort: never commit an invalid shortcut map.
            return preview with { ProposedBindings = candidateBindings, Conflicts = finalConflicts, Applied = false };
        }

        // Atomic commit: full proposed map is validated and conflict-free.
        foreach (KeyValuePair<string, string> kv in candidateBindings)
        {
            settings.Shortcuts[kv.Key] = kv.Value;
        }
        if (overridesToRemove.Count > 0)
        {
            settings.ShortcutOverrides.RemoveAll(id => overridesToRemove.Contains(id));
        }
        settings.ShortcutDefaultsVersion = CurrentDefaultsVersion;
        settings.ShortcutMigrationDismissed = true;
        InvalidateResolutionCache();

        return preview with
        {
            MigrationAvailable = false,
            ProposedBindings = candidateBindings,
            Conflicts = [],
            Applied = true
        };
    }

    public static ShortcutMigrationPreview ApplyR5RecommendedDefaults(WorkCtlSettings settings, bool overwriteUserCustomOverrides)
    {
        if (!overwriteUserCustomOverrides)
            return ApplyR5RecommendedDefaults(settings, ShortcutMigrationResolution.AdoptNonConflictingOnly);

        ShortcutMigrationPreview preview = PreviewR5Migration(settings);
        var candidateBindings = new Dictionary<string, string>(
            preview.ProposedBindings ?? settings.Shortcuts,
            StringComparer.OrdinalIgnoreCase);
        var overridesToRemove = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (ShortcutMigrationChange change in preview.PreservedCustomizations)
        {
            candidateBindings[change.ActionId] = change.NewChord;
            overridesToRemove.Add(change.ActionId);
        }

        IReadOnlyList<ShortcutConflict> finalConflicts = ValidateBindings(candidateBindings);
        if (finalConflicts.Count > 0)
        {
            return ApplyR5RecommendedDefaults(settings, ShortcutMigrationResolution.AdoptAndOverwriteConflictingCustom);
        }

        foreach (KeyValuePair<string, string> kv in candidateBindings)
        {
            settings.Shortcuts[kv.Key] = kv.Value;
        }
        if (overridesToRemove.Count > 0)
        {
            settings.ShortcutOverrides.RemoveAll(id => overridesToRemove.Contains(id));
        }
        settings.ShortcutDefaultsVersion = CurrentDefaultsVersion;
        settings.ShortcutMigrationDismissed = true;
        InvalidateResolutionCache();

        return preview with
        {
            MigrationAvailable = false,
            ProposedBindings = candidateBindings,
            Conflicts = [],
            Applied = true
        };
    }
}

/// <summary>
/// Immutable, pre-normalized lookup snapshot for O(1), lock-free, allocation-free shortcut dispatch.
/// </summary>
public sealed class ShortcutLookupSnapshot
{
    private readonly Dictionary<(ShortcutScope Scope, string Chord), string> _lookup;

    public long Revision { get; }
    public int EntryCount => _lookup.Count;

    internal ShortcutLookupSnapshot(Dictionary<(ShortcutScope Scope, string Chord), string> lookup, long revision)
    {
        _lookup = lookup;
        Revision = revision;
    }

    public string? ResolveActionForChord(
        string normalizedChord,
        ShortcutScope activeScope = ShortcutScope.Terminal,
        bool isTextInputFocused = false)
    {
        if (string.IsNullOrWhiteSpace(normalizedChord))
            return null;

        // Never steal AltGr printable combinations regardless of focus.
        if (ShortcutRegistry.IsAltGrConflict(normalizedChord, out _))
            return null;

        // When a text editor has focus, never steal standard Windows text editing or cursor navigation chords.
        if (isTextInputFocused && ShortcutRegistry.IsTextEditingChord(normalizedChord))
            return null;

        // 1. Check active contextual scope first
        if (_lookup.TryGetValue((activeScope, normalizedChord), out string? scopedAction))
            return scopedAction;

        // 2. Modal scope strictly traps focus: never fall back to Global shortcuts behind a modal surface.
        if (activeScope == ShortcutScope.Modal)
            return null;

        // 3. Fall back to Global scope for non-modal scopes
        if (activeScope != ShortcutScope.Global &&
            _lookup.TryGetValue((ShortcutScope.Global, normalizedChord), out string? globalAction))
            return globalAction;

        return null;
    }
}
