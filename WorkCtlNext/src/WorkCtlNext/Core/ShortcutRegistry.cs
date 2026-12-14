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
    string? ConflictingActionId = null);

/// <summary>
/// Single authoritative shortcut registry shared across MainWindow, Tools menu,
/// Command Palette, Shortcut Quick Reference, and the Settings Shortcuts editor.
/// Enforces scoped conflict detection, AltGr international-keyboard safety,
/// OS-reserved shortcut rejection, and native shell input protection.
/// </summary>
public static class ShortcutRegistry
{
    public static IReadOnlyList<ShortcutActionDescriptor> Actions { get; } =
    [
        // Navigation & Application (Global)
        new("open.palette", "Open Command Palette", "Navigation", ShortcutScope.Global, "Ctrl+Shift+K", "Open the grouped Command Palette."),
        new("open.tools", "Open Tools Menu", "Navigation", ShortcutScope.Global, "Ctrl+Shift+M", "Open the compact workstation Tools menu."),
        new("open.settings", "Open Settings", "Navigation", ShortcutScope.Global, "Ctrl+,", "Open the WorkCtl Settings view without closing active shell tabs.", AllowEmpty: false),
        new("open.shortcut_reference", "Keyboard Shortcut Reference", "Navigation", ShortcutScope.Global, "Ctrl+Shift+/", "Open the searchable Keyboard Shortcut Quick Reference overlay."),
        new("terminal.focus", "Focus Active Terminal", "Navigation", ShortcutScope.Global, "Ctrl+Shift+Enter", "Close overlays and return keyboard focus to the active native shell."),

        // Modules (Global)
        new("open.tasks", "Open Task Manager", "Modules", ShortcutScope.Global, "Ctrl+Shift+T", "Toggle the guarded Task Manager drawer."),
        new("open.files", "Open Files Explorer", "Modules", ShortcutScope.Global, "Ctrl+Shift+E", "Toggle the Files Explorer drawer."),
        new("open.projects", "Open Development & Runtimes", "Modules", ShortcutScope.Global, "Ctrl+Shift+P", "Toggle the WSCTL / ULVO / UTAVO drawer."),
        new("open.packages", "Open Packages", "Modules", ShortcutScope.Global, "Ctrl+Shift+G", "Toggle the WinGet & Scoop Packages drawer."),
        new("open.assistant", "Open Local AI Assistant", "Modules", ShortcutScope.Global, "Ctrl+Shift+A", "Toggle the grounded Local AI Assistant panel."),
        new("open.guide", "Open Unified Command Guide", "Modules", ShortcutScope.Global, "Ctrl+Shift+H", "Toggle the verified Unified Command Guide."),

        // Terminal Tabs & Profile Picker (Global)
        new("terminal.new_tab", "New Default Shell Tab", "Terminal", ShortcutScope.Global, "Ctrl+Shift+N", "Open a new terminal tab using the configured default shell."),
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
        new("terminal.copy", "Copy Selection / Buffer", "Terminal", ShortcutScope.Terminal, "Ctrl+Shift+C", "Copy the active terminal selection or visible viewport."),
        new("terminal.paste", "Paste into Terminal", "Terminal", ShortcutScope.Terminal, "Ctrl+Shift+V", "Paste clipboard text into the active shell (with multiline guard)."),
        new("terminal.zoom_in", "Zoom In Font", "Terminal", ShortcutScope.Terminal, "Ctrl+=", "Increase terminal font size."),
        new("terminal.zoom_out", "Zoom Out Font", "Terminal", ShortcutScope.Terminal, "Ctrl+-", "Decrease terminal font size."),
        new("terminal.zoom_reset", "Reset Font Size", "Terminal", ShortcutScope.Terminal, "Ctrl+0", "Reset terminal font size to configured default."),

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
        new("window.new", "New WorkCtl Window", "Workspace", ShortcutScope.Global, "Alt+Shift+N", "Open a new independent WorkCtl window."),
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
        if (!normalizedChord.Contains("Ctrl+", StringComparison.OrdinalIgnoreCase) ||
            !normalizedChord.Contains("Alt+", StringComparison.OrdinalIgnoreCase))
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
                    conflicts.Add(new ShortcutConflict(action.ActionId, string.Empty, $"'{action.Label}' requires a shortcut binding.", IsShellProtected: false));
                continue;
            }

            string norm = NormalizeChord(raw);
            if (IsOsReservedChord(norm, out string osReason))
            {
                conflicts.Add(new ShortcutConflict(action.ActionId, norm, osReason, IsShellProtected: false, IsOsReserved: true));
                continue;
            }

            if (IsAltGrConflict(norm, out string altGrReason))
            {
                conflicts.Add(new ShortcutConflict(action.ActionId, norm, altGrReason, IsShellProtected: true, IsAltGrConflict: true));
                continue;
            }

            if (IsProtectedShellChord(norm, out string shellReason))
            {
                conflicts.Add(new ShortcutConflict(action.ActionId, norm, shellReason, IsShellProtected: true));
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
                        ConflictingActionId: existing.ActionId));
                }
            }

            activeEntries.Add((action, norm));
        }

        return conflicts;
    }

    private static readonly Dictionary<string, string> DefaultChordByAction =
        Actions.ToDictionary(a => a.ActionId, a => NormalizeChord(a.DefaultChord), StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<(ShortcutScope Scope, string Chord), string> DefaultActionLookup = BuildLookupTable(null);

    private const int MaxResolvedTableCacheEntries = 32;
    private static readonly object CacheLock = new();
    private static readonly LinkedList<ulong> CacheOrder = new();
    private static readonly Dictionary<ulong, Dictionary<(ShortcutScope Scope, string Chord), string>> ResolvedTableCache = new();

    public static void InvalidateResolutionCache()
    {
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

    private static ulong ComputeBindingsFingerprint(IReadOnlyDictionary<string, string> bindings)
    {
        // Zero-allocation O(N) pointer-identity fingerprint; detects any dictionary mutation immediately without string hashing
        ulong acc = (ulong)(uint)bindings.Count * 1099511628211UL;
        if (bindings is Dictionary<string, string> dict)
        {
            foreach (KeyValuePair<string, string> kv in dict)
            {
                uint hk = (uint)System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(kv.Key);
                uint hv = kv.Value is null ? 0u : (uint)System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(kv.Value);
                acc ^= (((ulong)hk << 32) | hv) * 1099511628211UL;
            }
            return acc;
        }

        foreach (KeyValuePair<string, string> kv in bindings)
        {
            uint hk = (uint)System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(kv.Key);
            uint hv = kv.Value is null ? 0u : (uint)System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(kv.Value);
            acc ^= (((ulong)hk << 32) | hv) * 1099511628211UL;
        }
        return acc;
    }

    private static Dictionary<(ShortcutScope Scope, string Chord), string> GetOrBuildLookup(IReadOnlyDictionary<string, string>? bindings)
    {
        if (bindings is null || bindings.Count == 0)
            return DefaultActionLookup;

        ulong key = ComputeBindingsFingerprint(bindings);
        lock (CacheLock)
        {
            if (ResolvedTableCache.TryGetValue(key, out Dictionary<(ShortcutScope Scope, string Chord), string>? cached))
                return cached;
        }

        Dictionary<(ShortcutScope Scope, string Chord), string> built = BuildLookupTable(bindings);
        lock (CacheLock)
        {
            if (!ResolvedTableCache.ContainsKey(key))
            {
                if (ResolvedTableCache.Count >= MaxResolvedTableCacheEntries && CacheOrder.First is not null)
                {
                    ulong oldest = CacheOrder.First.Value;
                    CacheOrder.RemoveFirst();
                    ResolvedTableCache.Remove(oldest);
                }
                ResolvedTableCache[key] = built;
                CacheOrder.AddLast(key);
            }
            return ResolvedTableCache[key];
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

    public static string? ResolveActionForChord(
        IReadOnlyDictionary<string, string>? bindings,
        string normalizedChord,
        ShortcutScope activeScope = ShortcutScope.Terminal,
        bool isTextInputFocused = false)
    {
        if (string.IsNullOrWhiteSpace(normalizedChord))
            return null;

        // Never steal AltGr printable combinations regardless of focus.
        if (IsAltGrConflict(normalizedChord, out _))
            return null;

        // When a text editor (Settings search, Assistant input, Drawer filter, PasswordBox)
        // has focus, never steal standard Windows text editing or cursor navigation chords.
        if (isTextInputFocused && IsTextEditingChord(normalizedChord))
            return null;

        Dictionary<(ShortcutScope Scope, string Chord), string> lookup = GetOrBuildLookup(bindings);

        // 1. Check active contextual scope first
        if (lookup.TryGetValue((activeScope, normalizedChord), out string? scopedAction))
            return scopedAction;

        // 2. Modal scope strictly traps focus: never fall back to Global shortcuts behind a modal surface.
        if (activeScope == ShortcutScope.Modal)
            return null;

        // 3. Fall back to Global scope for non-modal scopes
        if (activeScope != ShortcutScope.Global &&
            lookup.TryGetValue((ShortcutScope.Global, normalizedChord), out string? globalAction))
            return globalAction;

        return null;
    }
}
