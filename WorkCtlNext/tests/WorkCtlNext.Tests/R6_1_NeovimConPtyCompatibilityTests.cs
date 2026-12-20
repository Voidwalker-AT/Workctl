using System.Text;
using WorkCtlNext.TerminalEngine;
using WorkCtlNext.Workspaces;
using Xunit;

namespace WorkCtlNext.Tests;

[Collection("ConPtySerial")]
public sealed class R6_1_NeovimConPtyCompatibilityTests
{
    private static string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"workctl_nvim_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, CancellationToken ct, int timeoutMs = 8000, int pollMs = 50)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs && !ct.IsCancellationRequested)
        {
            if (condition()) return true;
            await Task.Delay(pollMs, ct);
        }
        return condition();
    }

    [Fact]
    [Trait("Tier", "T3_HostIntegration")]
    public void NeovimLaunchPlan_ValidatesExactPaths_SupportsSpacesUnicode_AndBlocksUnc()
    {
        if (!OperatingSystem.IsWindows()) return;
        string? exe = NeovimEditorService.ResolveNeovimExecutable();
        Assert.False(string.IsNullOrWhiteSpace(exe));
        Assert.True(File.Exists(exe));

        Assert.False(NeovimEditorService.TryValidateEditorTargetPath(@"\\server\share\file.txt", out _, out _));
        Assert.False(NeovimEditorService.TryValidateEditorTargetPath(@"\\?\C:\file.txt", out _, out _));
        Assert.False(NeovimEditorService.TryValidateEditorTargetPath("relative/path.txt", out _, out _));

        string dir = CreateTempDir("plan");
        try
        {
            string trickyFile = Path.Combine(dir, "-dash file 日本語.txt");
            NeovimLaunchPlan plan = NeovimEditorService.BuildLaunchPlan(dir, trickyFile, useWorkCtlConfig: true);
            Assert.True(plan.Ready);
            Assert.Equal("workctl", plan.EnvironmentVariables["NVIM_APPNAME"]);
            Assert.Contains("--", plan.Arguments);
            Assert.Equal(Path.GetFullPath(trickyFile), plan.Arguments[^1]);

            string cmdLine = NeovimEditorService.BuildWin32CommandLine(plan.ExecutablePath!, plan.Arguments);
            Assert.Contains("\"" + Path.GetFullPath(trickyFile) + "\"", cmdLine);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    [Trait("Tier", "T3_HostIntegration")]
    public async Task LiveConPty_Neovim_EditUnicodeSave_AltScreen_Mouse_Resize_AndCleanExit()
    {
        if (!OperatingSystem.IsWindows()) return;
        CancellationToken ct = TestContext.Current.CancellationToken;
        string? exe = NeovimEditorService.ResolveNeovimExecutable();
        Assert.False(string.IsNullOrWhiteSpace(exe));

        string dir = CreateTempDir("live_edit");
        try
        {
            string subDir = Path.Combine(dir, "my project folder");
            Directory.CreateDirectory(subDir);
            string filePath = Path.Combine(subDir, "notes 日本語.txt");
            File.WriteAllText(filePath, "count=1\nline2\n", new UTF8Encoding(false));

            NeovimLaunchPlan plan = NeovimEditorService.BuildLaunchPlan(subDir, filePath, useWorkCtlConfig: true);
            Assert.True(plan.Ready);
            Assert.False(string.IsNullOrWhiteSpace(plan.WorkCtlInitLuaPath));

            var buffer = new VtTerminalBuffer(100, 30, 500);
            var exitTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

            using ConPtyTerminalSession session = ConPtyTerminalSession.StartNeovim(
                plan,
                cols: 100,
                rows: 30,
                onOutput: chunk => buffer.Feed(chunk));
            session.Exited += code => exitTcs.TrySetResult(code);

            Assert.True(session.IsEditorSession);
            Assert.True(session.ProcessId > 0);
            Assert.True(session.ProcessCreationTimeUtcTicks > 0);
            Assert.Equal(Path.GetFullPath(filePath), session.EditorTargetFilePath);

            bool enteredAltScreen = await WaitUntilAsync(() => buffer.IsAlternateScreen, ct, timeoutMs: 10000);
            Assert.True(enteredAltScreen, "Neovim did not enter alternate screen in ConPTY.");
            // Allow Neovim to complete init.lua + file load under heavy parallel CPU load before sending edits
            await Task.Delay(600, ct);

            // Test live resize while Neovim is running
            session.Resize(110, 34);
            buffer.Resize(110, 34);
            await Task.Delay(350, ct);

            // Ctrl+A in Normal mode increments count=1 -> count=2
            session.WriteInput("\x01");
            await Task.Delay(250, ct);
            // Arrow Down (respecting DECCKM application cursor keys) to line 2, column 0, Visual mode 'v' + 'l' + 'U' (uppercase 'LI')
            string downArrow = buffer.ApplicationCursorKeys ? "\x1bOB" : "\x1b[B";
            session.WriteInput(downArrow + "0vlU");
            await Task.Delay(250, ct);
            session.WriteInput("ohello 世界 café ");
            await Task.Delay(200, ct);
            // Bracketed paste sequence
            session.WriteInput("\x1b[200~PASTED_BLOCK\x1b[201~\x1b");
            await Task.Delay(300, ct);
            session.WriteInput(":wq\r");

            Task completed = await Task.WhenAny(exitTcs.Task, Task.Delay(8000, ct));
            bool procAlive = false;
            try { using var p = System.Diagnostics.Process.GetProcessById(session.ProcessId); procAlive = !p.HasExited; } catch { }
            string savedNow = File.ReadAllText(filePath, Encoding.UTF8);
            Assert.True(ReferenceEquals(exitTcs.Task, completed),
                $"Neovim did not signal Exited. procAlive={procAlive}, hasExited={session.HasExited}, altScreen={buffer.IsAlternateScreen}, fileNow=[{savedNow.Replace("\n", "\\n")}]");
            Assert.Equal(0, await exitTcs.Task);

            string saved = File.ReadAllText(filePath, Encoding.UTF8);
            Assert.Contains("count=2", saved);
            Assert.Contains("LIne2", saved);
            Assert.Contains("hello 世界 café PASTED_BLOCK", saved);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    [Trait("Tier", "T3_HostIntegration")]
    public async Task LiveConPty_Neovim_UnsavedBufferProtection_BlocksPlainQuit_AllowsForceQuit()
    {
        if (!OperatingSystem.IsWindows()) return;
        CancellationToken ct = TestContext.Current.CancellationToken;
        string dir = CreateTempDir("unsaved");
        try
        {
            string filePath = Path.Combine(dir, "unsaved.txt");
            File.WriteAllText(filePath, "original\n", new UTF8Encoding(false));

            NeovimLaunchPlan plan = NeovimEditorService.BuildLaunchPlan(dir, filePath, useWorkCtlConfig: true);
            Assert.True(plan.Ready);

            var buffer = new VtTerminalBuffer(90, 28, 500);
            var exitTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

            using ConPtyTerminalSession session = ConPtyTerminalSession.StartNeovim(
                plan,
                cols: 90,
                rows: 28,
                onOutput: chunk => buffer.Feed(chunk));
            session.Exited += code => exitTcs.TrySetResult(code);

            Assert.True(await WaitUntilAsync(() => buffer.IsAlternateScreen, ct, timeoutMs: 8000));
            await Task.Delay(250, ct);

            // Modify buffer without saving
            session.WriteInput("iUNSAVED_CHANGE\x1b");
            await Task.Delay(200, ct);

            // Attempt plain :q (with confirm=true or E37, Neovim must NOT silently exit)
            session.WriteInput(":q\r");
            await Task.Delay(700, ct);
            Assert.False(session.HasExited, "Neovim should not silently exit with unsaved buffer changes.");

            // Cancel confirm prompt and explicitly discard with :q!
            session.WriteInput("c");
            await Task.Delay(150, ct);
            session.WriteInput("\x1b:q!\r");

            Task completed = await Task.WhenAny(exitTcs.Task, Task.Delay(8000, ct));
            Assert.Same(exitTcs.Task, completed);
            Assert.Equal(0, await exitTcs.Task);

            Assert.Equal("original\n", File.ReadAllText(filePath, Encoding.UTF8).Replace("\r\n", "\n"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
