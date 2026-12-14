namespace WorkCtlNext.TerminalEngine;

public enum TerminalKeyCode
{
    None = 0,
    Enter,
    Backspace,
    Tab,
    Escape,
    Space,
    Up,
    Down,
    Right,
    Left,
    Home,
    End,
    Insert,
    Delete,
    PageUp,
    PageDown,
    F1,
    F2,
    F3,
    F4,
    F5,
    F6,
    F7,
    F8,
    F9,
    F10,
    F11,
    F12
}

[Flags]
public enum TerminalKeyModifiers
{
    None = 0,
    Shift = 1,
    Alt = 2,
    Control = 4
}

public enum TerminalMouseButton
{
    Left = 0,
    Middle = 1,
    Right = 2,
    None = 3,
    WheelUp = 64,
    WheelDown = 65
}

/// <summary>
/// Deterministic, platform-independent VT / xterm input encoder, high-resolution mouse/touchpad
/// wheel delta accumulator, bracketed-paste sanitizer, and SGR 1006 mouse event encoder.
/// </summary>
public static class TerminalInputEncoder
{
    private const string BracketedPasteStart = "\x1b[200~";
    private const string BracketedPasteEnd = "\x1b[201~";

    /// <summary>
    /// Computes the standard xterm modifier parameter (1 + Shift:1 + Alt:2 + Ctrl:4),
    /// or 0 when no modifiers are pressed.
    /// </summary>
    public static int ComputeXtermModifierParam(TerminalKeyModifiers modifiers)
    {
        if (modifiers == TerminalKeyModifiers.None)
            return 0;

        int bits = 0;
        if ((modifiers & TerminalKeyModifiers.Shift) != 0) bits |= 1;
        if ((modifiers & TerminalKeyModifiers.Alt) != 0) bits |= 2;
        if ((modifiers & TerminalKeyModifiers.Control) != 0) bits |= 4;
        return 1 + bits;
    }

    /// <summary>
    /// Encodes a special terminal key (arrows, navigation, F1-F12, Enter, Tab, Backspace, Escape)
    /// with full modifier awareness and DECCKM application-cursor-key mode support.
    /// </summary>
    public static string? EncodeSpecialKey(
        TerminalKeyCode key,
        TerminalKeyModifiers modifiers = TerminalKeyModifiers.None,
        bool applicationCursorKeys = false)
    {
        bool shift = (modifiers & TerminalKeyModifiers.Shift) != 0;
        bool alt = (modifiers & TerminalKeyModifiers.Alt) != 0;
        bool ctrl = (modifiers & TerminalKeyModifiers.Control) != 0;
        int modParam = ComputeXtermModifierParam(modifiers);

        switch (key)
        {
            case TerminalKeyCode.Enter:
                return alt ? "\x1b\r" : "\r";

            case TerminalKeyCode.Backspace:
                if (ctrl && alt) return "\x1b\x17";
                if (ctrl && !alt) return "\x17"; // Ctrl+W / word-erase compatible with PSReadLine/bash
                if (alt && !ctrl) return "\x1b\x7f";
                return "\x7f";

            case TerminalKeyCode.Tab:
                if (shift && !ctrl && !alt) return "\x1b[Z";
                return "\t";

            case TerminalKeyCode.Escape:
                return "\x1b";

            case TerminalKeyCode.Space:
                if (ctrl && !alt) return "\x00";
                return null;

            case TerminalKeyCode.Up:
                return EncodeCursorKey('A', modParam, applicationCursorKeys);
            case TerminalKeyCode.Down:
                return EncodeCursorKey('B', modParam, applicationCursorKeys);
            case TerminalKeyCode.Right:
                return EncodeCursorKey('C', modParam, applicationCursorKeys);
            case TerminalKeyCode.Left:
                return EncodeCursorKey('D', modParam, applicationCursorKeys);

            case TerminalKeyCode.Home:
                return modParam > 0 ? $"\x1b[1;{modParam}H" : (applicationCursorKeys ? "\x1bOH" : "\x1b[H");
            case TerminalKeyCode.End:
                return modParam > 0 ? $"\x1b[1;{modParam}F" : (applicationCursorKeys ? "\x1bOF" : "\x1b[F");

            case TerminalKeyCode.Insert:
                return EncodeTildeKey(2, modParam);
            case TerminalKeyCode.Delete:
                return EncodeTildeKey(3, modParam);
            case TerminalKeyCode.PageUp:
                return EncodeTildeKey(5, modParam);
            case TerminalKeyCode.PageDown:
                return EncodeTildeKey(6, modParam);

            case TerminalKeyCode.F1:
                return EncodeSs3FunctionKey('P', modParam);
            case TerminalKeyCode.F2:
                return EncodeSs3FunctionKey('Q', modParam);
            case TerminalKeyCode.F3:
                return EncodeSs3FunctionKey('R', modParam);
            case TerminalKeyCode.F4:
                return EncodeSs3FunctionKey('S', modParam);
            case TerminalKeyCode.F5:
                return EncodeTildeKey(15, modParam);
            case TerminalKeyCode.F6:
                return EncodeTildeKey(17, modParam);
            case TerminalKeyCode.F7:
                return EncodeTildeKey(18, modParam);
            case TerminalKeyCode.F8:
                return EncodeTildeKey(19, modParam);
            case TerminalKeyCode.F9:
                return EncodeTildeKey(20, modParam);
            case TerminalKeyCode.F10:
                return EncodeTildeKey(21, modParam);
            case TerminalKeyCode.F11:
                return EncodeTildeKey(23, modParam);
            case TerminalKeyCode.F12:
                return EncodeTildeKey(24, modParam);

            default:
                return null;
        }
    }

    /// <summary>
    /// Encodes Ctrl+letter or Alt+letter chords (A-Z). Returns null if not an encoded chord.
    /// </summary>
    public static string? EncodeLetterChord(char asciiLetter, TerminalKeyModifiers modifiers)
    {
        if (asciiLetter is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z')))
            return null;

        bool ctrl = (modifiers & TerminalKeyModifiers.Control) != 0;
        bool alt = (modifiers & TerminalKeyModifiers.Alt) != 0;
        bool shift = (modifiers & TerminalKeyModifiers.Shift) != 0;

        char upper = char.ToUpperInvariant(asciiLetter);
        if (ctrl && !shift)
        {
            char ctrlChar = (char)(upper - 'A' + 1);
            return alt ? $"\x1b{ctrlChar}" : ctrlChar.ToString();
        }

        if (alt && !ctrl)
        {
            char ch = shift ? upper : char.ToLowerInvariant(asciiLetter);
            return $"\x1b{ch}";
        }

        return null;
    }

    /// <summary>
    /// Formats clipboard text for terminal pasting. Normalizes line endings to CR and wraps
    /// in DECSET 2004 bracketed paste markers ONLY when the foreground application has enabled
    /// bracketed paste mode. Strips embedded end-bracket markers to prevent paste-escape smuggling.
    /// </summary>
    public static string FormatPastePayload(string clipboardText, bool bracketedPasteEnabled)
    {
        if (string.IsNullOrEmpty(clipboardText))
            return string.Empty;

        string normalized = clipboardText
            .Replace("\r\n", "\r", StringComparison.Ordinal)
            .Replace("\n", "\r", StringComparison.Ordinal);

        if (!bracketedPasteEnabled)
            return normalized;

        string sanitized = normalized;
        while (true)
        {
            string next = sanitized
                .Replace(BracketedPasteStart, string.Empty, StringComparison.Ordinal)
                .Replace(BracketedPasteEnd, string.Empty, StringComparison.Ordinal)
                .Replace("\u009b200~", string.Empty, StringComparison.Ordinal)
                .Replace("\u009b201~", string.Empty, StringComparison.Ordinal);
            if (next.Length == sanitized.Length)
                break;
            sanitized = next;
        }
        return $"{BracketedPasteStart}{sanitized}{BracketedPasteEnd}";
    }

    /// <summary>
    /// Encodes an SGR (mode 1006) mouse event when the foreground TUI application has requested it.
    /// Coordinates are 0-based cell indices and are converted to 1-based VT coordinates.
    /// When isMotion is true, sets the xterm motion flag (bit 32) and emits suffix 'M'.
    /// </summary>
    public static string EncodeSgrMouse(
        TerminalMouseButton button,
        int zeroBasedCol,
        int zeroBasedRow,
        bool isRelease,
        TerminalKeyModifiers modifiers = TerminalKeyModifiers.None,
        bool isMotion = false)
    {
        int cb = (int)button;
        if ((modifiers & TerminalKeyModifiers.Shift) != 0) cb |= 4;
        if ((modifiers & TerminalKeyModifiers.Alt) != 0) cb |= 8;
        if ((modifiers & TerminalKeyModifiers.Control) != 0) cb |= 16;
        if (isMotion) cb |= 32;

        int col1 = Math.Max(1, zeroBasedCol + 1);
        int row1 = Math.Max(1, zeroBasedRow + 1);
        char suffix = isMotion ? 'M' : (isRelease ? 'm' : 'M');
        return $"\x1b[<{cb};{col1};{row1}{suffix}";
    }

    /// <summary>
    /// Encodes SGR mouse motion for ?1002 (button-drag motion) and ?1003 (any-event hover motion).
    /// Returns null when motion reporting is inactive (?1000 or None) or when ?1002 has no pressed button.
    /// </summary>
    public static string? EncodeSgrMouseMotion(
        TerminalMouseTrackingMode trackingMode,
        TerminalMouseButton? pressedButton,
        int zeroBasedCol,
        int zeroBasedRow,
        TerminalKeyModifiers modifiers = TerminalKeyModifiers.None)
    {
        return trackingMode switch
        {
            TerminalMouseTrackingMode.ButtonMotion when pressedButton.HasValue
                => EncodeSgrMouse(pressedButton.Value, zeroBasedCol, zeroBasedRow, isRelease: false, modifiers, isMotion: true),
            TerminalMouseTrackingMode.AnyMotion
                => EncodeSgrMouse(pressedButton ?? TerminalMouseButton.None, zeroBasedCol, zeroBasedRow, isRelease: false, modifiers, isMotion: true),
            _ => null
        };
    }

    private static string EncodeCursorKey(char code, int modParam, bool appMode)
    {
        if (modParam > 0)
            return $"\x1b[1;{modParam}{code}";
        return appMode ? $"\x1bO{code}" : $"\x1b[{code}";
    }

    private static string EncodeSs3FunctionKey(char code, int modParam)
        => modParam > 0 ? $"\x1b[1;{modParam}{code}" : $"\x1bO{code}";

    private static string EncodeTildeKey(int code, int modParam)
        => modParam > 0 ? $"\x1b[{code};{modParam}~": $"\x1b[{code}~";
}

/// <summary>
/// High-resolution mouse wheel / precision touchpad delta accumulator.
/// Standard Windows mouse wheel notches emit WHEEL_DELTA = 120; precision touchpads emit
/// fractional deltas (e.g. +12, +18, -24). Accumulates sub-line deltas cleanly without
/// losing precision or jumping 3 lines per micro-tick, and resets remainder on direction reversal.
/// </summary>
public sealed class WheelScrollAccumulator
{
    public const int StandardWheelDelta = 120;
    private double _accumulatedDelta;

    public int LinesPerNotch { get; set; } = 3;

    public int ConsumeDelta(int wheelDelta)
    {
        if (wheelDelta == 0)
            return 0;

        // Reset fractional remainder when user reverses scroll direction for crisp response
        if ((_accumulatedDelta > 0 && wheelDelta < 0) || (_accumulatedDelta < 0 && wheelDelta > 0))
            _accumulatedDelta = 0;

        _accumulatedDelta += wheelDelta;
        double deltaPerLine = (double)StandardWheelDelta / Math.Clamp(LinesPerNotch, 1, 10);
        int lines = (int)Math.Truncate(_accumulatedDelta / deltaPerLine);
        if (lines != 0)
            _accumulatedDelta -= lines * deltaPerLine;
        return lines;
    }

    public void Reset() => _accumulatedDelta = 0;
}

public enum ModalKeyAction
{
    Block = 0,
    CancelDialog = 1,
    AllowDialogNavigation = 2,
    AllowDialogActivation = 3,
    AllowSystemCommand = 4,
    IgnoreModifierOnly = 5
}

/// <summary>
/// Pure modal keyboard isolation policy used by ConfirmDialogOverlay to prevent
/// modifier-chord escapes (Ctrl+Tab, Ctrl+Enter, Alt+Enter, Ctrl+Space, F1-F12)
/// while preserving standard dialog Tab/Shift+Tab/Enter/Space/Escape and OS Alt+Space/Alt+Tab.
/// </summary>
public static class ModalKeyboardPolicy
{
    public static ModalKeyAction Evaluate(
        TerminalKeyCode key,
        bool ctrl,
        bool alt,
        bool shift,
        bool isModifierOnlyKey = false)
    {
        if (isModifierOnlyKey)
            return ModalKeyAction.IgnoreModifierOnly;

        if (key == TerminalKeyCode.Escape && !ctrl && !alt)
            return ModalKeyAction.CancelDialog;

        // Preserve legitimate Windows OS shortcuts without firing app shortcuts.
        if (alt && !ctrl && key is TerminalKeyCode.Space or TerminalKeyCode.Tab)
            return ModalKeyAction.AllowSystemCommand;

        // Strict modifier guard for dialog navigation & activation.
        if (key == TerminalKeyCode.Tab && !ctrl && !alt)
            return ModalKeyAction.AllowDialogNavigation;

        if (key is TerminalKeyCode.Enter or TerminalKeyCode.Space && !ctrl && !alt && !shift)
            return ModalKeyAction.AllowDialogActivation;

        // Block everything else (Ctrl+Tab, Ctrl+Enter, Alt+Enter, Ctrl+Space, F1-F12, app shortcuts, typing).
        return ModalKeyAction.Block;
    }
}
