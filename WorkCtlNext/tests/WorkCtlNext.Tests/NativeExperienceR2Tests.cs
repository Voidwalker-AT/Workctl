using WorkCtlNext.Assistant;
using WorkCtlNext.Core;
using WorkCtlNext.TerminalEngine;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class NativeExperienceR2Tests
{
    [Theory]
    [InlineData(TerminalKeyCode.Up, TerminalKeyModifiers.None, false, "\x1b[A")]
    [InlineData(TerminalKeyCode.Up, TerminalKeyModifiers.None, true, "\x1bOA")]
    [InlineData(TerminalKeyCode.Down, TerminalKeyModifiers.Control, false, "\x1b[1;5B")]
    [InlineData(TerminalKeyCode.Down, TerminalKeyModifiers.Control, true, "\x1b[1;5B")]
    [InlineData(TerminalKeyCode.Right, TerminalKeyModifiers.Shift, false, "\x1b[1;2C")]
    [InlineData(TerminalKeyCode.Left, TerminalKeyModifiers.Alt, false, "\x1b[1;3D")]
    [InlineData(TerminalKeyCode.Left, TerminalKeyModifiers.Control | TerminalKeyModifiers.Shift, false, "\x1b[1;6D")]
    [InlineData(TerminalKeyCode.Home, TerminalKeyModifiers.None, false, "\x1b[H")]
    [InlineData(TerminalKeyCode.Home, TerminalKeyModifiers.None, true, "\x1bOH")]
    [InlineData(TerminalKeyCode.End, TerminalKeyModifiers.Control, false, "\x1b[1;5F")]
    [InlineData(TerminalKeyCode.Insert, TerminalKeyModifiers.None, false, "\x1b[2~")]
    [InlineData(TerminalKeyCode.Delete, TerminalKeyModifiers.None, false, "\x1b[3~")]
    [InlineData(TerminalKeyCode.Delete, TerminalKeyModifiers.Shift, false, "\x1b[3;2~")]
    [InlineData(TerminalKeyCode.PageUp, TerminalKeyModifiers.None, false, "\x1b[5~")]
    [InlineData(TerminalKeyCode.PageDown, TerminalKeyModifiers.Alt, false, "\x1b[6;3~")]
    [InlineData(TerminalKeyCode.F1, TerminalKeyModifiers.None, false, "\x1bOP")]
    [InlineData(TerminalKeyCode.F1, TerminalKeyModifiers.Control, false, "\x1b[1;5P")]
    [InlineData(TerminalKeyCode.F5, TerminalKeyModifiers.Shift, false, "\x1b[15;2~")]
    [InlineData(TerminalKeyCode.F12, TerminalKeyModifiers.None, false, "\x1b[24~")]
    [InlineData(TerminalKeyCode.Tab, TerminalKeyModifiers.None, false, "\t")]
    [InlineData(TerminalKeyCode.Tab, TerminalKeyModifiers.Shift, false, "\x1b[Z")]
    [InlineData(TerminalKeyCode.Backspace, TerminalKeyModifiers.None, false, "\x7f")]
    [InlineData(TerminalKeyCode.Backspace, TerminalKeyModifiers.Control, false, "\x17")]
    [InlineData(TerminalKeyCode.Backspace, TerminalKeyModifiers.Alt, false, "\x1b\x7f")]
    [InlineData(TerminalKeyCode.Enter, TerminalKeyModifiers.None, false, "\r")]
    [InlineData(TerminalKeyCode.Enter, TerminalKeyModifiers.Alt, false, "\x1b\r")]
    [InlineData(TerminalKeyCode.Escape, TerminalKeyModifiers.None, false, "\x1b")]
    [InlineData(TerminalKeyCode.Space, TerminalKeyModifiers.Control, false, "\0")]
    public void TerminalInputEncoder_EncodesSpecialAndModifiedKeys(
        TerminalKeyCode key,
        TerminalKeyModifiers modifiers,
        bool appCursor,
        string expected)
    {
        string? actual = TerminalInputEncoder.EncodeSpecialKey(key, modifiers, appCursor);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void TerminalInputEncoder_EncodesCtrlAndAltCharacterChords()
    {
        Assert.Equal("\x03", TerminalInputEncoder.EncodeLetterChord('c', TerminalKeyModifiers.Control));
        Assert.Equal("\x01", TerminalInputEncoder.EncodeLetterChord('A', TerminalKeyModifiers.Control));
        Assert.Equal("\x1b" + "b", TerminalInputEncoder.EncodeLetterChord('b', TerminalKeyModifiers.Alt));
        Assert.Equal("\x1b\x03", TerminalInputEncoder.EncodeLetterChord('c', TerminalKeyModifiers.Control | TerminalKeyModifiers.Alt));
    }

    [Fact]
    public void TerminalInputEncoder_BracketedPasteWrapsAndStripsSmugglingMarkers()
    {
        string plain = TerminalInputEncoder.FormatPastePayload("echo 1\r\necho 2\n", bracketedPasteEnabled: false);
        Assert.Equal("echo 1\recho 2\r", plain);

        string hostile = "safe\x1b[201~evil\x1b[200~tail";
        string wrapped = TerminalInputEncoder.FormatPastePayload(hostile, bracketedPasteEnabled: true);
        Assert.StartsWith("\x1b[200~", wrapped);
        Assert.EndsWith("\x1b[201~", wrapped);
        string inner = wrapped["\x1b[200~".Length..^"\x1b[201~".Length];
        Assert.DoesNotContain("\x1b[201~", inner);
        Assert.DoesNotContain("\x1b[200~", inner);
        Assert.Equal("safeeviltail", inner);

        // Nested smuggling & 8-bit C1 CSI bypass resistance
        string nestedHostile = "a\x1b[20\x1b[201~1~b\u009b201~c\u009b200~d";
        string nestedWrapped = TerminalInputEncoder.FormatPastePayload(nestedHostile, bracketedPasteEnabled: true);
        string nestedInner = nestedWrapped["\x1b[200~".Length..^"\x1b[201~".Length];
        Assert.DoesNotContain("\x1b[201~", nestedInner);
        Assert.DoesNotContain("\u009b201~", nestedInner);
        Assert.DoesNotContain("\u009b200~", nestedInner);
        Assert.Equal("abcd", nestedInner);
    }

    [Fact]
    public void TerminalInputEncoder_EncodesSgrMouseEvents()
    {
        Assert.Equal("\x1b[<0;1;1M", TerminalInputEncoder.EncodeSgrMouse(TerminalMouseButton.Left, 0, 0, isRelease: false));
        Assert.Equal("\x1b[<0;12;5m", TerminalInputEncoder.EncodeSgrMouse(TerminalMouseButton.Left, 11, 4, isRelease: true));
        Assert.Equal("\x1b[<64;10;20M", TerminalInputEncoder.EncodeSgrMouse(TerminalMouseButton.WheelUp, 9, 19, isRelease: false));
        Assert.Equal("\x1b[<20;2;3M", TerminalInputEncoder.EncodeSgrMouse(TerminalMouseButton.Left, 1, 2, isRelease: false, TerminalKeyModifiers.Shift | TerminalKeyModifiers.Control));
    }

    [Fact]
    public void WheelScrollAccumulator_HandlesHighResolutionFractionalAndReversalDeltas()
    {
        var acc = new WheelScrollAccumulator { LinesPerNotch = 3 };
        // Standard 120-unit detent -> 3 lines
        Assert.Equal(3, acc.ConsumeDelta(120));
        Assert.Equal(-3, acc.ConsumeDelta(-120));

        // High-resolution fractional touchpad deltas (15 units each, 3 lines per 120 => 1 line per 40 units)
        Assert.Equal(0, acc.ConsumeDelta(15));
        Assert.Equal(0, acc.ConsumeDelta(15));
        Assert.Equal(1, acc.ConsumeDelta(15)); // 45 => 1 line, remainder 5

        // Direction reversal clears positive remainder cleanly
        Assert.Equal(0, acc.ConsumeDelta(-20));
        Assert.Equal(-1, acc.ConsumeDelta(-20));

        acc.Reset();
        Assert.Equal(0, acc.ConsumeDelta(10));
    }

    [Fact]
    public void VtTerminalBuffer_QuietGraphiteDefaultsAndDecPrivateModes()
    {
        var buf = new VtTerminalBuffer(80, 24);
        Assert.Equal(0xE8E8E8u, VtTerminalBuffer.DefaultFg);
        Assert.Equal(0x101112u, VtTerminalBuffer.DefaultBg);

        Assert.False(buf.ApplicationCursorKeys);
        Assert.False(buf.BracketedPasteMode);
        Assert.Equal(TerminalMouseTrackingMode.None, buf.MouseTrackingMode);
        Assert.False(buf.SgrMouseMode);

        buf.Feed("\x1b[?1h\x1b[?2004h\x1b[?1002;1006h");
        Assert.True(buf.ApplicationCursorKeys);
        Assert.True(buf.BracketedPasteMode);
        Assert.Equal(TerminalMouseTrackingMode.ButtonMotion, buf.MouseTrackingMode);
        Assert.True(buf.SgrMouseMode);

        buf.Feed("\x1b[?1l\x1b[?2004l\x1b[?1002;1006l");
        Assert.False(buf.ApplicationCursorKeys);
        Assert.False(buf.BracketedPasteMode);
        Assert.Equal(TerminalMouseTrackingMode.None, buf.MouseTrackingMode);
        Assert.False(buf.SgrMouseMode);
    }

    [Theory]
    [InlineData("whats thw command to run workctl?", "workctl-terminal", "assist-context")]
    [InlineData("how do I open WorkCtl?", "workctl-terminal", "assist-context")]
    [InlineData("how do I run workctl CLI?", "workctl", "assist-context")]
    [InlineData("how do I launch WorkCtl desktop app?", "workctl-terminal", "assist-context")]
    [InlineData("how do I run ulvo?", "ulvo", "assist-context")]
    [InlineData("how do I run utavo?", "utavo", "assist-context")]
    [InlineData("how do I run wsctl?", "wsctl", "assist-context")]
    [InlineData("how do I start PowerShell 7?", "pwsh", "assist-context")]
    [InlineData("how do I open cmd?", "cmd", "assist-context")]
    [InlineData("how do I run script.py?", "script.py", "assist-context")]
    [InlineData("what is .env?", ".env", "assist-context")]
    [InlineData("how do I install something?", "winget", "assist-context")]
    public void Assistant_ResolvesR2OperationLaunchAndInstallQueriesCorrectly(
        string query,
        string expectedSubstring,
        string forbiddenSubstring)
    {
        WorkstationContextSnapshot ctx = WorkstationContextBuilder.Build(
            TerminalShellProfile.PowerShell,
            @"E:\Workspace\Active\WorkCtlNext");

        AssistantResponse resp = DeterministicWorkCtlAdvisor.Answer(query, ctx);

        Assert.False(resp.Refused);
        string combined = $"{resp.Answer}\n{resp.SuggestedCommand}\n{resp.Explanation}";
        Assert.Contains(expectedSubstring, combined, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(forbiddenSubstring, resp.SuggestedCommand ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }
}
