using System.Text.Json;
using WorkCtlNext.Cli;
using WorkCtlNext.Core;
using WorkCtlNext.Providers;
using WorkCtlNext.TerminalEngine;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class TerminalFoundationTests
{
    private static async Task<bool> WaitForBufferContainsAsync(
        VtTerminalBuffer buffer,
        string expectedSubstring,
        TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (buffer.GetAllTextWithScrollback().Contains(expectedSubstring, StringComparison.Ordinal))
                return true;
            await Task.Delay(100);
        }
        return buffer.GetAllTextWithScrollback().Contains(expectedSubstring, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Tier", "T3_HostIntegration")]
    public async Task PowerShellSession_PreservesVariablesWorkingDirPipelinesQuotingExternalAndWorkCtlCli()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"workctl-term-ps-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            WorkctlPathsConfig cfg = WorkctlPathsConfig.FromEnvironment();
            var buffer = new VtTerminalBuffer(120, 32);
            using var session = ConPtyTerminalSession.Start(
                TerminalShellProfile.PowerShell,
                cfg,
                tempDir,
                120,
                32,
                onOutput: chunk => buffer.Feed(chunk));

            CancellationToken ct = TestContext.Current.CancellationToken;
            // Wait for shell prompt readiness by emitting a startup marker
            await Task.Delay(500, ct);
            session.WriteInput("Write-Output 'PS_READY_MARKER'\r");
            Assert.True(await WaitForBufferContainsAsync(buffer, "PS_READY_MARKER", TimeSpan.FromSeconds(15)),
                $"PowerShell prompt did not become ready. Captured:\n{buffer.GetAllTextWithScrollback()}");

            // 1. Persistent shell variable across separate commands
            session.WriteInput("$workctlProbe = 42\r");
            await Task.Delay(250, ct);
            session.WriteInput("Write-Output \"VAR_CHECK=$workctlProbe\"\r");
            Assert.True(await WaitForBufferContainsAsync(buffer, "VAR_CHECK=42", TimeSpan.FromSeconds(10)),
                $"Variable did not persist. Captured:\n{buffer.GetAllTextWithScrollback()}");

            // 2. Quoted path & persistent working directory
            session.WriteInput("New-Item -ItemType Directory -Path 'sub dir' -Force | Out-Null; Set-Location 'sub dir'\r");
            await Task.Delay(300, ct);
            session.WriteInput("Write-Output \"CWD_CHECK=$((Get-Location).Path)\"\r");
            Assert.True(await WaitForBufferContainsAsync(buffer, "sub dir", TimeSpan.FromSeconds(10)),
                $"Working directory did not persist. Captured:\n{buffer.GetAllTextWithScrollback()}");

            // 3. Native pipeline + external tool + CMD invocation
            session.WriteInput("(Get-ChildItem .. | Select-Object -First 3 | Measure-Object).Count; git --version; cmd /c echo OK_FROM_CMD\r");
            Assert.True(await WaitForBufferContainsAsync(buffer, "OK_FROM_CMD", TimeSpan.FromSeconds(10)),
                $"Pipeline/external commands failed. Captured:\n{buffer.GetAllTextWithScrollback()}");
            Assert.Contains("git version", buffer.GetAllTextWithScrollback(), StringComparison.OrdinalIgnoreCase);

            // 4. WorkCtl capability core coexisting inside the live native shell (respects F-04 non-shadowing)
            string workctlCmd = session.CommandDiagnostics?.ShimPlan.CreateWorkctlShim == true ? "workctl" : "wctl";
            session.WriteInput($"{workctlCmd} capabilities --json\r");
            Assert.True(await WaitForBufferContainsAsync(buffer, "\"workctl.capabilities\"", TimeSpan.FromSeconds(10)),
                $"WorkCtl CLI capability did not run inside native shell. Captured:\n{buffer.GetAllTextWithScrollback()}");

            // 5. Dynamic ConPTY resize
            Assert.True(session.Resize(100, 28));
            buffer.Resize(100, 28);
            Assert.Equal((short)100, session.Columns);
            Assert.Equal((short)28, session.Rows);

            // 6. Clean exit
            session.WriteInput("exit\r");
            Assert.True(session.WaitForExit(10000), "PowerShell session did not exit cleanly.");
            Assert.Equal(0, session.ExitCode);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CmdSession_PreservesVariablesWorkingDirAndWorkCtlCli()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"workctl-term-cmd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            WorkctlPathsConfig cfg = WorkctlPathsConfig.FromEnvironment();
            var buffer = new VtTerminalBuffer(120, 32);
            using var session = ConPtyTerminalSession.Start(
                TerminalShellProfile.Cmd,
                cfg,
                tempDir,
                120,
                32,
                onOutput: chunk => buffer.Feed(chunk));

            CancellationToken ct = TestContext.Current.CancellationToken;
            await Task.Delay(400, ct);
            session.WriteInput("set WORKCTL_CMD_PROBE=99\r");
            await Task.Delay(200, ct);
            session.WriteInput("echo CMD_VAR=%WORKCTL_CMD_PROBE%\r");
            Assert.True(await WaitForBufferContainsAsync(buffer, "CMD_VAR=99", TimeSpan.FromSeconds(10)),
                $"CMD variable did not persist. Captured:\n{buffer.GetAllTextWithScrollback()}");

            session.WriteInput("mkdir \"sub cmd\" && cd \"sub cmd\"\r");
            await Task.Delay(250, ct);
            session.WriteInput("cd\r");
            Assert.True(await WaitForBufferContainsAsync(buffer, "sub cmd", TimeSpan.FromSeconds(10)),
                $"CMD working directory did not persist. Captured:\n{buffer.GetAllTextWithScrollback()}");

            string workctlCmd = session.CommandDiagnostics?.ShimPlan.CreateWorkctlShim == true ? "workctl" : "wctl";
            session.WriteInput($"{workctlCmd} capabilities --json\r");
            Assert.True(await WaitForBufferContainsAsync(buffer, "\"workctl.capabilities\"", TimeSpan.FromSeconds(10)),
                $"WorkCtl CLI did not run inside CMD session. Captured:\n{buffer.GetAllTextWithScrollback()}");

            session.WriteInput("exit\r");
            Assert.True(session.WaitForExit(10000), "CMD session did not exit cleanly.");
            Assert.Equal(0, session.ExitCode);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void VtTerminalBuffer_ScrollbackResizeAndAnsiColorParsing()
    {
        var buf = new VtTerminalBuffer(40, 6);
        buf.Feed("\u001b]0;Arch WorkCtl\a");
        Assert.Equal("Arch WorkCtl", buf.WindowTitle);

        for (int i = 1; i <= 15; i++)
        {
            buf.Feed($"\u001b[32mLINE_{i:D2}\u001b[0m\r\n");
        }

        Assert.True(buf.ScrollbackCount >= 8, $"Expected scrollback lines, got {buf.ScrollbackCount}");
        string all = buf.GetAllTextWithScrollback();
        Assert.Contains("LINE_01", all, StringComparison.Ordinal);
        Assert.Contains("LINE_15", all, StringComparison.Ordinal);

        buf.Resize(80, 12);
        Assert.Equal(80, buf.Columns);
        Assert.Equal(12, buf.Rows);
    }

    [Fact]
    public void VtTerminalBuffer_AltScreenScrollRegionsCharsetOscCwdSelectionAndSearch()
    {
        var buf = new VtTerminalBuffer(40, 6);

        // 1. Charset designator ESC ( B must not print stray 'B'
        buf.Feed("\u001b(BHELLO_MAIN\r\nSECOND_LINE");
        string mainBefore = buf.GetPlainText();
        Assert.Contains("HELLO_MAIN", mainBefore, StringComparison.Ordinal);
        Assert.DoesNotContain("BHELLO_MAIN", mainBefore, StringComparison.Ordinal);

        // 2. OSC 9;9 live CWD tracking
        buf.Feed("\u001b]9;9;E:\\Workspace\\Active\\WorkCtlNext\u001b\\");
        Assert.Equal(@"E:\Workspace\Active\WorkCtlNext", buf.CurrentWorkingDirectory);

        // 3. Alternate screen buffer (?1049h / ?1049l) preserves main grid & suppresses scrollback
        buf.Feed("\u001b[?1049h");
        Assert.True(buf.IsAlternateScreen);
        // DECRQM private query (CSI ? 1049 $ p / CSI ? 25 $ p) must NOT exit alt-screen or hide cursor
        buf.Feed("\u001b[?1049$p\u001b[?25$p");
        Assert.True(buf.IsAlternateScreen);
        Assert.True(buf.CursorVisible);
        buf.Feed("ALT_TUI_CONTENT");
        Assert.Contains("ALT_TUI_CONTENT", buf.GetPlainText(), StringComparison.Ordinal);
        Assert.DoesNotContain("HELLO_MAIN", buf.GetPlainText(), StringComparison.Ordinal);
        Assert.Equal(0, buf.ScrollbackCount);

        buf.Feed("\u001b[?1049l");
        Assert.False(buf.IsAlternateScreen);
        Assert.Contains("HELLO_MAIN", buf.GetPlainText(), StringComparison.Ordinal);
        Assert.DoesNotContain("ALT_TUI_CONTENT", buf.GetPlainText(), StringComparison.Ordinal);

        // Pending-wrap column (_cursorX == _cols) with ICH (CSI @) and DCH (CSI P) must not throw
        var wrapBuf = new VtTerminalBuffer(20, 5);
        wrapBuf.Feed(new string('A', 20));
        wrapBuf.Feed("\u001b[1@\u001b[1P");
        Assert.Contains("AAAA", wrapBuf.GetPlainText(), StringComparison.Ordinal);

        // 4. DECSTBM scroll region + DCH/ICH + reverse video
        var editBuf = new VtTerminalBuffer(20, 5);
        editBuf.Feed("HEADER\r\nROW1\r\nROW2\r\nROW3\r\nFOOTER");
        editBuf.Feed("\u001b[2;4r"); // scroll region rows 2..4 (1-based)
        editBuf.Feed("\u001b[4;1H\nNEWROW");
        string regionText = editBuf.GetPlainText();
        Assert.Contains("HEADER", regionText, StringComparison.Ordinal);
        Assert.Contains("FOOTER", regionText, StringComparison.Ordinal);
        Assert.Contains("NEWROW", regionText, StringComparison.Ordinal);

        // Reverse video swaps fg/bg
        var revBuf = new VtTerminalBuffer(20, 3);
        revBuf.Feed("\u001b[7mR\u001b[27mN");
        var (grid, _, _, _, _) = revBuf.Snapshot();
        Assert.Equal(VtTerminalBuffer.DefaultBg, grid[0, 0].ForegroundRgb);
        Assert.Equal(VtTerminalBuffer.DefaultFg, grid[0, 0].BackgroundRgb);
        Assert.Equal(VtTerminalBuffer.DefaultFg, grid[0, 1].ForegroundRgb);

        // 5. Selection + scrollback search
        var searchBuf = new VtTerminalBuffer(30, 4);
        for (int i = 1; i <= 10; i++)
            searchBuf.Feed($"LOG_ENTRY_{i:D2}\r\n");

        int offset = searchBuf.FindMatchScrollOffset("LOG_ENTRY_02", skipMatches: 0);
        Assert.True(offset > 0, $"Expected scrollback offset > 0, got {offset}");
        Assert.Contains("LOG_ENTRY_02", searchBuf.GetPlainText(offset), StringComparison.Ordinal);
        string selected = searchBuf.GetSelectionText(0, 0, 1, 11, offset);
        Assert.Contains("LOG_ENTRY_02", selected, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageProvider_ParsersAndActionPreviewSafety()
    {
        const string scoopSample = """
            Installed apps:

            Name      Version  Source  Updated             Info
            ----      -------  ------  -------             ----
            git       2.56.1   main    2026-12-01 10:00:00
            utavo     1.2.2    local   2026-12-05 12:00:00
            """;

        List<PackageEntry> scoopItems = PackageProvider.ParseScoopListOutput(scoopSample);
        Assert.Equal(2, scoopItems.Count);
        Assert.All(scoopItems, p => Assert.Equal(PackageManagerKind.Scoop, p.Manager));
        Assert.Equal("scoop/main/git", scoopItems[0].Id);

        const string wingetSample = """
            Name                  Id                    Version   Available  Source
            -----------------------------------------------------------------------
            Git                   Git.Git               2.56.1               winget
            Microsoft .NET SDK    Microsoft.DotNet.SDK  10.0.405  10.0.406   winget
            1 upgrades available.
            """;

        List<PackageEntry> wingetItems = PackageProvider.ParseWinGetListOutput(wingetSample);
        Assert.Equal(2, wingetItems.Count);
        Assert.All(wingetItems, p => Assert.Equal(PackageManagerKind.WinGet, p.Manager));
        Assert.Equal("Git.Git", wingetItems[0].Id);
        Assert.Equal("10.0.406", wingetItems[1].AvailableVersion);

        PackageActionPreview preview = PackageProvider.BuildActionPreview(PackageManagerKind.WinGet, "upgrade", "Git.Git");
        Assert.True(preview.RequiresExplicitConfirmation);
        Assert.Equal("winget upgrade --exact --id \"Git.Git\"", preview.ExactCommand);

        Assert.Throws<ArgumentException>(() => PackageProvider.BuildActionPreview(PackageManagerKind.Scoop, "install", "git && calc.exe"));
        Assert.Throws<ArgumentException>(() => PackageProvider.BuildActionPreview(PackageManagerKind.WinGet, "upgrade", "Git.Git\" --override evil"));
        Assert.Throws<ArgumentException>(() => PackageProvider.BuildActionPreview(PackageManagerKind.Scoop, "install", "git > out.txt"));
        Assert.Throws<ArgumentException>(() => PackageProvider.BuildActionPreview(PackageManagerKind.WinGet, "install", "%COMSPEC%"));
    }

    [Fact]
    public async Task AgentCli_GuideUtavoAndPackages_ReturnStructuredReadOnlyJson()
    {
        WorkctlPathsConfig cfg = WorkctlPathsConfig.FromEnvironment();
        // Deterministic stub runner so parallel unit tests never depend on external utavo.exe process startup latency
        var stubRunner = new StubUtavoProcessRunner();
        var dispatcher = new CapabilityDispatcher(cfg, stubRunner);
        CancellationToken ct = TestContext.Current.CancellationToken;

        // 1. Unified Command Guide
        using var guideOut = new StringWriter();
        using var guideErr = new StringWriter();
        var cli = new AgentCli(dispatcher, guideOut, guideErr);
        int guideExit = await cli.ExecuteAsync(["guide", "--query", "ulvo", "--json"], ct);
        Assert.Equal(0, guideExit);
        using (JsonDocument doc = JsonDocument.Parse(guideOut.ToString()))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("workctl.guide", doc.RootElement.GetProperty("capability").GetString());
            Assert.True(doc.RootElement.GetProperty("data").GetProperty("returned").GetInt32() >= 3);
        }

        // 2. Deterministic UTAVO adapter status (isolated from external process scheduling)
        if (UtavoProvider.ResolveUtavoExecutable() is not null)
        {
            using var utavoOut = new StringWriter();
            using var utavoErr = new StringWriter();
            var utavoCli = new AgentCli(dispatcher, utavoOut, utavoErr);
            int utavoExit = await utavoCli.ExecuteAsync(["utavo", "--json"], ct);
            Assert.Equal(0, utavoExit);
            using JsonDocument doc = JsonDocument.Parse(utavoOut.ToString());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("utavo.status", doc.RootElement.GetProperty("capability").GetString());
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("data").GetProperty("version").GetString()));
        }

        // 3. Capabilities catalog exposes new read-only capabilities
        using var capOut = new StringWriter();
        using var capErr = new StringWriter();
        var capCli = new AgentCli(dispatcher, capOut, capErr);
        int capExit = await capCli.ExecuteAsync(["capabilities", "--json"], ct);
        Assert.Equal(0, capExit);
        string capJson = capOut.ToString();
        Assert.Contains("\"packages.list\"", capJson, StringComparison.Ordinal);
        Assert.Contains("\"utavo.status\"", capJson, StringComparison.Ordinal);
        Assert.Contains("\"workctl.guide\"", capJson, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "LiveProvider")]
    public async Task AgentCli_LiveUtavoProvider_ReturnsStructuredVersionWithBoundedTimeout()
    {
        if (UtavoProvider.ResolveUtavoExecutable() is null)
            return;

        WorkctlPathsConfig cfg = WorkctlPathsConfig.FromEnvironment();
        var dispatcher = new CapabilityDispatcher(cfg, new ProcessRunner());
        CancellationToken ct = TestContext.Current.CancellationToken;

        using var utavoOut = new StringWriter();
        using var utavoErr = new StringWriter();
        var utavoCli = new AgentCli(dispatcher, utavoOut, utavoErr);
        int utavoExit = await utavoCli.ExecuteAsync(["utavo", "--json"], ct);
        Assert.Equal(0, utavoExit);
        using JsonDocument doc = JsonDocument.Parse(utavoOut.ToString());
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("utavo.status", doc.RootElement.GetProperty("capability").GetString());
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("data").GetProperty("version").GetString()));
    }

    private sealed class StubUtavoProcessRunner : IProcessRunner
    {
        public Task<SubprocessResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            string? workingDirectory,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            if (arguments.Contains("--version", StringComparer.OrdinalIgnoreCase))
                return Task.FromResult(new SubprocessResult(0, "utavo 1.3.0-stub", "", 2, false, false, false));
            return Task.FromResult(new SubprocessResult(0, "{\"status\":\"ok\",\"providers\":[\"ulvo\"]}", "", 2, false, false, false));
        }
    }

    [Fact]
    public void F01_PackageTargetValidation_AllowlistAndOptionPrefixRejection()
    {
        // Valid WinGet identifiers
        PackageActionPreview wg1 = PackageProvider.BuildActionPreview(PackageManagerKind.WinGet, "upgrade", "Git.Git");
        Assert.Equal("winget upgrade --exact --id \"Git.Git\"", wg1.ExactCommand);
        PackageActionPreview wg2 = PackageProvider.BuildActionPreview(PackageManagerKind.WinGet, "install", "Microsoft.DotNet.SDK.10");
        Assert.Equal("winget install --exact --id \"Microsoft.DotNet.SDK.10\"", wg2.ExactCommand);

        // Valid Scoop identifiers (including bucket/package and package@version)
        PackageActionPreview sc1 = PackageProvider.BuildActionPreview(PackageManagerKind.Scoop, "install", "main/ripgrep");
        Assert.Equal("scoop install main/ripgrep", sc1.ExactCommand);
        PackageActionPreview sc2 = PackageProvider.BuildActionPreview(PackageManagerKind.Scoop, "upgrade", "extras/fd@10.5.0");
        Assert.Equal("scoop update extras/fd@10.5.0", sc2.ExactCommand);

        // Reject empty, control chars, option prefixes, traversal, quotes, whitespace, shell metacharacters
        string[] invalidTargets =
        [
            "", "   ", "--override", "-f", "..\\evil", "main/../git",
            "git\r\ncalc", "git\0null", "Git.Git\" --override x", "git 'quoted'",
            "git && calc", "git | findstr", "git;whoami", "git > out.txt",
            "git < in.txt", "%COMSPEC%", "git^calc", "git $(id)", "git `id`", "pkg with space"
        ];
        foreach (string bad in invalidTargets)
        {
            Assert.Throws<ArgumentException>(() => PackageProvider.BuildActionPreview(PackageManagerKind.WinGet, "upgrade", bad));
            Assert.Throws<ArgumentException>(() => PackageProvider.BuildActionPreview(PackageManagerKind.Scoop, "upgrade", bad));
        }

        // WinGet disallows '/' and '@' (Scoop-only syntax)
        Assert.Throws<ArgumentException>(() => PackageProvider.BuildActionPreview(PackageManagerKind.WinGet, "install", "main/ripgrep"));
    }

    [Fact]
    public async Task F02_DirectoryNavigationGuard_PowerShellCmdSpecialCharsAndForegroundSafety()
    {
        string root = Path.Combine(Path.GetTempPath(), $"workctl-f02-{Guid.NewGuid():N}");
        string specialDir = Path.Combine(root, "O'Brien $var & (test)");
        string pctDir = Path.Combine(root, "dir_%TEMP%_test");
        Directory.CreateDirectory(specialDir);
        Directory.CreateDirectory(pctDir);

        try
        {
            // PowerShell valid literal path with spaces, apostrophe, $, &, ()
            Assert.True(ConPtyTerminalSession.TryBuildDirectoryNavigationCommand(
                specialDir, TerminalShellProfile.PowerShell, false, false, out string? psCmd, out string? psErr), psErr);
            Assert.StartsWith("Set-Location -LiteralPath '", psCmd!, StringComparison.Ordinal);
            Assert.Contains("O''Brien $var & (test)", psCmd!, StringComparison.Ordinal);

            // CMD valid path with spaces, apostrophe, &, ()
            Assert.True(ConPtyTerminalSession.TryBuildDirectoryNavigationCommand(
                specialDir, TerminalShellProfile.Cmd, false, false, out string? cmdCmd, out string? cmdErr), cmdErr);
            Assert.Equal($"cd /d \"{specialDir}\"", cmdCmd);

            // CMD rejects % expansion inside quotes; PowerShell single-quoted string handles % literally
            Assert.False(ConPtyTerminalSession.TryBuildDirectoryNavigationCommand(
                pctDir, TerminalShellProfile.Cmd, false, false, out string? badCmdPct, out string? pctErr));
            Assert.Null(badCmdPct);
            Assert.Contains("%", pctErr!, StringComparison.Ordinal);
            Assert.True(ConPtyTerminalSession.TryBuildDirectoryNavigationCommand(
                pctDir, TerminalShellProfile.PowerShell, false, false, out string? okPsPct, out _));
            Assert.NotNull(okPsPct);

            // Reject null/empty, relative, missing, CR/LF/NUL, double quotes
            Assert.False(ConPtyTerminalSession.TryBuildDirectoryNavigationCommand("", TerminalShellProfile.PowerShell, false, false, out _, out _));
            Assert.False(ConPtyTerminalSession.TryBuildDirectoryNavigationCommand("relative\\dir", TerminalShellProfile.PowerShell, false, false, out _, out _));
            Assert.False(ConPtyTerminalSession.TryBuildDirectoryNavigationCommand(Path.Combine(root, "does-not-exist"), TerminalShellProfile.PowerShell, false, false, out _, out _));
            Assert.False(ConPtyTerminalSession.TryBuildDirectoryNavigationCommand(specialDir + "\r\necho PWNED", TerminalShellProfile.PowerShell, false, false, out _, out _));
            Assert.False(ConPtyTerminalSession.TryBuildDirectoryNavigationCommand(specialDir + "\0", TerminalShellProfile.Cmd, false, false, out _, out _));
            Assert.False(ConPtyTerminalSession.TryBuildDirectoryNavigationCommand(specialDir + "\" & echo PWNED", TerminalShellProfile.Cmd, false, false, out _, out _));

            // Reject when interactive app (alt-screen) or foreground child process is active
            Assert.False(ConPtyTerminalSession.TryBuildDirectoryNavigationCommand(specialDir, TerminalShellProfile.PowerShell, isAlternateScreen: true, hasActiveChildProcess: false, out string? altCmd, out _));
            Assert.Null(altCmd);
            Assert.False(ConPtyTerminalSession.TryBuildDirectoryNavigationCommand(specialDir, TerminalShellProfile.PowerShell, isAlternateScreen: false, hasActiveChildProcess: true, out string? childCmd, out _));
            Assert.Null(childCmd);

            // Live PowerShell ConPTY navigation to specialDir verifies exact CWD without executing $var or &
            WorkctlPathsConfig cfg = WorkctlPathsConfig.FromEnvironment();
            var buf = new VtTerminalBuffer(120, 32);
            using var session = ConPtyTerminalSession.Start(TerminalShellProfile.PowerShell, cfg, root, 120, 32, onOutput: c => buf.Feed(c));
            CancellationToken ct = TestContext.Current.CancellationToken;
            await Task.Delay(500, ct);
            session.WriteInput(psCmd! + "\r");
            await Task.Delay(300, ct);
            session.WriteInput("Write-Output \"F02_CWD=$((Get-Location).Path)\"\r");
            Assert.True(await WaitForBufferContainsAsync(buf, "O'Brien $var & (test)", TimeSpan.FromSeconds(10)),
                $"PowerShell failed to navigate to special directory. Captured:\n{buf.GetAllTextWithScrollback()}");
            session.WriteInput("exit\r");
            Assert.True(session.WaitForExit(10000));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void F03_VtTerminalBuffer_PendingWrapInsertDeleteSingleColAndResize()
    {
        // 1. Pending wrap (_cursorX == _cols): ICH and DCH must not throw and must preserve line content
        var buf = new VtTerminalBuffer(10, 4);
        buf.Feed("0123456789");
        buf.Feed("\u001b[1@\u001b[1P");
        Assert.Equal("0123456789", buf.GetPlainText().Split(Environment.NewLine)[0]);

        // 2. Cursor at final valid column (col 9) with ICH / DCH
        buf.Feed("\u001b[1;10H\u001b[1@");
        Assert.Equal("012345678", buf.GetPlainText().Split(Environment.NewLine)[0]);
        buf.Feed("\u001b[1;10H\u001b[1P");
        Assert.Equal("012345678", buf.GetPlainText().Split(Environment.NewLine)[0]);

        // 3. Normal mid-line ICH and DCH + large count clamping
        var mid = new VtTerminalBuffer(10, 3);
        mid.Feed("ABCDEF");
        mid.Feed("\u001b[1;3H\u001b[2@"); // Insert 2 blanks at col 2 -> "AB  CDEF"
        Assert.Equal("AB  CDEF", mid.GetPlainText().Split(Environment.NewLine)[0]);
        mid.Feed("\u001b[1;3H\u001b[2P"); // Delete 2 chars at col 2 -> "ABCDEF"
        Assert.Equal("ABCDEF", mid.GetPlainText().Split(Environment.NewLine)[0]);
        mid.Feed("\u001b[1;2H\u001b[999P"); // Large delete count clears rest of line
        Assert.Equal("A", mid.GetPlainText().Split(Environment.NewLine)[0]);

        // 4. Single-column terminal + resize near right margin
        var single = new VtTerminalBuffer(1, 3);
        single.Feed("AB\u001b[1@\u001b[1P");
        Assert.Equal(1, single.Columns);
        single.Resize(5, 3);
        single.Feed("XY");
        Assert.Equal(5, single.Columns);
        Assert.Contains("XY", single.GetPlainText(), StringComparison.Ordinal);
    }

    [Fact]
    public void F04_VtTerminalBuffer_PrivateCsiQueriesAndFragmentedSequences()
    {
        var buf = new VtTerminalBuffer(40, 6);
        buf.Feed("MAIN_CONTENT");

        // Enter alt-screen + verify DECRQM queries do not alter alt-screen or cursor visibility
        buf.Feed("\u001b[?1049hALT_CONTENT");
        Assert.True(buf.IsAlternateScreen);
        Assert.True(buf.CursorVisible);

        buf.Feed("\u001b[?1049$p\u001b[?25$p\u001b[?2004$p\u001b[?9999p");
        Assert.True(buf.IsAlternateScreen);
        Assert.True(buf.CursorVisible);
        Assert.Contains("ALT_CONTENT", buf.GetPlainText(), StringComparison.Ordinal);

        // Fragmented DECRQM across chunks must still be ignored safely
        buf.Feed("\u001b[");
        buf.Feed("?1049");
        buf.Feed("$");
        buf.Feed("p");
        Assert.True(buf.IsAlternateScreen);
        Assert.Contains("ALT_CONTENT", buf.GetPlainText(), StringComparison.Ordinal);

        // Legitimate cursor hide/show and multiple private-mode parameters
        buf.Feed("\u001b[?25l");
        Assert.False(buf.CursorVisible);
        buf.Feed("\u001b[?25$p"); // Query while hidden must keep cursor hidden
        Assert.False(buf.CursorVisible);
        buf.Feed("\u001b[?25h");
        Assert.True(buf.CursorVisible);

        // Combined private-mode reset: exit alt-screen and hide cursor simultaneously
        buf.Feed("\u001b[?1049;25l");
        Assert.False(buf.IsAlternateScreen);
        Assert.False(buf.CursorVisible);
        Assert.Contains("MAIN_CONTENT", buf.GetPlainText(), StringComparison.Ordinal);
    }
}
