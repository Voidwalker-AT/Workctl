namespace WorkCtlNext.Core;

public sealed record ShortcutActionDescriptor(
    string ActionId,
    string Label,
    string Category,
    string Scope,
    string DefaultChord,
    string Description);

public sealed record ShortcutConflict(
    string ActionId,
    string Chord,
    string Reason,
    bool IsShellProtected);

/// <summary>
/// Single authoritative shortcut registry shared across MainWindow, Command Palette,
/// Unified Command Guide, and the Settings Shortcuts page. Protects shell-owned chords
/// (normal typing, Tab, Ctrl+C, Enter, Escape) and detects conflicting WorkCtl bindings.
/// </summary>
public static class ShortcutRegistry
{
    public static IReadOnlyList<ShortcutActionDescriptor> Actions { get; } =
    [
        new("open.settings", "Open Settings", "Application", "Window", "Ctrl+,", "Open the WorkCtl Settings view without closing active shell tabs."),
        new("open.palette", "Open Command Palette", "Application", "Window", "Ctrl+Shift+K", "Open the grouped Command Palette."),
        new("open.assistant", "Open Local AI Assistant", "Intelligence", "Window", "Ctrl+Shift+A", "Toggle the grounded Local AI Assistant panel."),
        new("open.tasks", "Open Task Manager", "Machine", "Window", "Ctrl+Shift+T", "Toggle the guarded Task Manager drawer."),
        new("open.projects", "Open Projects & Runtimes", "Development", "Window", "Ctrl+Shift+P", "Toggle the WSCTL / ULVO / UTAVO drawer."),
        new("open.files", "Open Files Explorer", "Filesystem", "Window", "Ctrl+Shift+E", "Toggle the Files Explorer drawer."),
        new("open.packages", "Open Packages", "Packages", "Window", "Ctrl+Shift+G", "Toggle the WinGet & Scoop Packages drawer."),
        new("open.guide", "Open Unified Command Guide", "Reference", "Window", "Ctrl+Shift+H", "Toggle the verified Unified Command Guide."),
        new("terminal.new_tab", "New Terminal Tab", "Terminal", "Window", "Ctrl+Shift+N", "Open a new terminal tab using the configured default shell."),
        new("terminal.close_tab", "Close Active Tab", "Terminal", "Window", "Ctrl+Shift+W", "Close the active terminal tab (with confirmation if running)."),
        new("terminal.find", "Find in Terminal", "Terminal", "Terminal", "Ctrl+Shift+F", "Open the inline terminal scrollback search bar."),
        new("terminal.copy", "Copy Selection / Buffer", "Terminal", "Terminal", "Ctrl+Shift+C", "Copy the active terminal selection or visible viewport."),
        new("terminal.paste", "Paste into Terminal", "Terminal", "Terminal", "Ctrl+Shift+V", "Paste clipboard text into the active shell (with multiline guard)."),
        new("terminal.zoom_in", "Zoom In Font", "Appearance", "Terminal", "Ctrl+=", "Increase terminal font size."),
        new("terminal.zoom_out", "Zoom Out Font", "Appearance", "Terminal", "Ctrl+-", "Decrease terminal font size."),
        new("terminal.zoom_reset", "Reset Font Size", "Appearance", "Terminal", "Ctrl+0", "Reset terminal font size to configured default.")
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

    private static readonly HashSet<string> ProtectedChords = new(StringComparer.OrdinalIgnoreCase)
    {
        "Ctrl+C", "Tab", "Shift+Tab", "Enter", "Backspace", "Escape", "Space",
        "Ctrl+Z", "Ctrl+D", "Ctrl+L", "Ctrl+R", "Ctrl+A", "Ctrl+E", "Ctrl+K", "Ctrl+U", "Ctrl+W"
    };

    public static Dictionary<string, string> CreateDefaultBindings()
        => Actions.ToDictionary(a => a.ActionId, a => a.DefaultChord, StringComparer.OrdinalIgnoreCase);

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
        "OemPlus" or "Add" or "=" or "+" => "=",
        "OemMinus" or "Subtract" or "-" => "-",
        "D0" or "NumPad0" or "0" => "0",
        "D1" or "1" => "1",
        "D2" or "2" => "2",
        "D3" or "3" => "3",
        "D4" or "4" => "4",
        "D5" or "5" => "5",
        "D6" or "6" => "6",
        "D7" or "7" => "7",
        "D8" or "8" => "8",
        "D9" or "9" => "9",
        "Return" => "Enter",
        "Back" => "Backspace",
        var other when other.Length == 1 => other.ToUpperInvariant(),
        var other => other
    };

    public static bool IsProtectedShellChord(string normalizedChord, out string reason)
    {
        if (string.IsNullOrWhiteSpace(normalizedChord))
        {
            reason = "Shortcut cannot be empty.";
            return true;
        }

        if (ProtectedChords.Contains(normalizedChord))
        {
            reason = $"'{normalizedChord}' is reserved for native shell interaction (PSReadLine / SIGINT / editing).";
            return true;
        }

        // Unmodified single keys or Shift+single-letter would intercept normal typing!
        bool hasCtrlOrAlt = normalizedChord.StartsWith("Ctrl+", StringComparison.OrdinalIgnoreCase)
            || normalizedChord.StartsWith("Alt+", StringComparison.OrdinalIgnoreCase);
        bool isFunctionKey = normalizedChord.Length >= 2 && normalizedChord[0] == 'F' && int.TryParse(normalizedChord[1..], out int fn) && fn is >= 1 and <= 12;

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
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (ShortcutActionDescriptor action in Actions)
        {
            string raw = bindings.TryGetValue(action.ActionId, out string? v) ? v : action.DefaultChord;
            string norm = NormalizeChord(raw);
            if (IsProtectedShellChord(norm, out string shellReason))
            {
                conflicts.Add(new ShortcutConflict(action.ActionId, norm, shellReason, IsShellProtected: true));
                continue;
            }

            if (seen.TryGetValue(norm, out string? existingAction))
            {
                conflicts.Add(new ShortcutConflict(
                    action.ActionId,
                    norm,
                    $"Conflicts with '{existingAction}' which already uses '{norm}'.",
                    IsShellProtected: false));
            }
            else
            {
                seen[norm] = action.ActionId;
            }
        }

        return conflicts;
    }

    public static string GetChord(IReadOnlyDictionary<string, string>? bindings, string actionId)
    {
        if (bindings is not null && bindings.TryGetValue(actionId, out string? custom) && !string.IsNullOrWhiteSpace(custom))
            return NormalizeChord(custom);

        ShortcutActionDescriptor? desc = Actions.FirstOrDefault(a => a.ActionId.Equals(actionId, StringComparison.OrdinalIgnoreCase));
        return desc?.DefaultChord ?? string.Empty;
    }

    public static string? ResolveActionForChord(IReadOnlyDictionary<string, string>? bindings, string normalizedChord)
    {
        if (string.IsNullOrWhiteSpace(normalizedChord))
            return null;

        foreach (ShortcutActionDescriptor action in Actions)
        {
            string active = GetChord(bindings, action.ActionId);
            if (active.Equals(normalizedChord, StringComparison.OrdinalIgnoreCase))
                return action.ActionId;
        }

        return null;
    }
}
