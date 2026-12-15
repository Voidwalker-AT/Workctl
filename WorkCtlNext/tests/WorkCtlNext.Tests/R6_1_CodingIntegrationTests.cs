using System.Buffers.Binary;
using System.IO;
using System.Text;
using WorkCtlNext.Core;
using WorkCtlNext.Ipc;
using WorkCtlNext.Providers;
using WorkCtlNext.TerminalEngine;
using WorkCtlNext.Workspaces;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// R6.1 Coding Workspace Functional Integration regression suite covering:
/// F-01 Visual Preview single-read bytes + lifecycle states,
/// F-02 EditorLaunchStatus + launch truth,
/// F-03 Trusted packaged Neovim init.lua resolution (never arbitrary CWD/ancestors),
/// F-04 Independent ConfirmCloseActiveEditor setting,
/// F-06 IPC target hierarchy + obsolete --confirm cleanup,
/// Section 13 Deterministic hidden-terminal output barrier (ConPTY -> VtTerminalBuffer).
/// </summary>
public sealed class R6_1_CodingIntegrationTests
{
    private static string MakeTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"WorkCtlNext_R61_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static byte[] BuildMinimalValidPng(int w, int h)
    {
        var bytes = new byte[33];
        byte[] sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        Buffer.BlockCopy(sig, 0, bytes, 0, 8);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(8, 4), 13);
        bytes[12] = (byte)'I'; bytes[13] = (byte)'H'; bytes[14] = (byte)'D'; bytes[15] = (byte)'R';
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16, 4), w);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20, 4), h);
        return bytes;
    }

    [Fact]
    public void F01_VisualPreview_SingleReadBytes_AndMalformedImageRejected()
    {
        string dir = MakeTempDir("f01");
        try
        {
            var svc = new VisualPreviewService();
            string png = Path.Combine(dir, "valid.png");
            byte[] pngBytes = BuildMinimalValidPng(64, 48);
            File.WriteAllBytes(png, pngBytes);

            CancellationToken ct = TestContext.Current.CancellationToken;
            VisualPreviewResult ok = svc.LoadPreview(png, requestSeq: 1, ct);
            Assert.True(ok.Succeeded);
            Assert.Equal(PreviewKind.RasterImage, ok.Kind);
            Assert.Equal(64, ok.ImageWidthPx);
            Assert.Equal(48, ok.ImageHeightPx);
            Assert.NotNull(ok.ImageBytes);
            Assert.Equal(pngBytes, ok.ImageBytes);

            // Malformed PNG header -> fails closed
            string badPng = Path.Combine(dir, "corrupt.png");
            File.WriteAllBytes(badPng, Encoding.UTF8.GetBytes("not a png at all"));
            VisualPreviewResult bad = svc.LoadPreview(badPng, requestSeq: 2, ct);
            Assert.False(bad.Succeeded);
            Assert.Equal(PreviewKind.RasterImage, bad.Kind);

            // Active HTML/SVG blocked
            string html = Path.Combine(dir, "page.html");
            File.WriteAllText(html, "<script>alert(1)</script>");
            VisualPreviewResult blocked = svc.LoadPreview(html, requestSeq: 3, ct);
            Assert.False(blocked.Succeeded);
            Assert.Equal(PreviewKind.BlockedActiveContent, blocked.Kind);

            // Lifecycle enum covers all 6 states
            Assert.Equal(6, Enum.GetValues<PreviewLifecycleState>().Length);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void F02_F03_NeovimInitLua_ResolvesStrictlyFromAppBaseDirectory_NeverCwdOrProjectAncestors()
    {
        string dir = MakeTempDir("f03");
        string originalCwd = Environment.CurrentDirectory;
        try
        {
            // Plant a spoofed editor/neovim/init.lua inside a temp project directory and set CWD there
            string spoofDir = Path.Combine(dir, "editor", "neovim");
            Directory.CreateDirectory(spoofDir);
            string spoofInit = Path.Combine(spoofDir, "init.lua");
            File.WriteAllText(spoofInit, "-- spoofed untrusted init.lua");

            Environment.CurrentDirectory = dir;
            string? resolved = NeovimEditorService.ResolveWorkCtlInitLuaPath();
            string expectedPackaged = Path.Combine(AppContext.BaseDirectory, "editor", "neovim", "init.lua");

            Assert.NotNull(resolved);
            Assert.Equal(Path.GetFullPath(expectedPackaged), Path.GetFullPath(resolved!));
            Assert.NotEqual(Path.GetFullPath(spoofInit), Path.GetFullPath(resolved!));

            // EditorLaunchStatus covers required honest states
            Assert.True(Enum.IsDefined(EditorLaunchStatus.PaneCreated));
            Assert.True(Enum.IsDefined(EditorLaunchStatus.EditorLaunching));
            Assert.True(Enum.IsDefined(EditorLaunchStatus.EditorProcessStarted));
            Assert.True(Enum.IsDefined(EditorLaunchStatus.EditorReady));
            Assert.True(Enum.IsDefined(EditorLaunchStatus.EditorUnavailable));
            Assert.True(Enum.IsDefined(EditorLaunchStatus.EditorLaunchFailed));
        }
        finally
        {
            Environment.CurrentDirectory = originalCwd;
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void F04_ConfirmCloseActiveEditor_IsEnabledByDefault_AndIndependentOfConfirmCloseRunningTab()
    {
        var defaults = WorkCtlSettings.CreateDefaults();
        Assert.True(defaults.Startup.ConfirmCloseActiveEditor);
        Assert.True(defaults.Startup.ConfirmCloseRunningTab);

        // Disabling ConfirmCloseRunningTab must NOT disable ConfirmCloseActiveEditor
        defaults.Startup.ConfirmCloseRunningTab = false;
        Assert.True(defaults.Startup.ConfirmCloseActiveEditor);

        // Round-trip persistence preserves independence
        string dir = MakeTempDir("f04");
        try
        {
            string settingsPath = Path.Combine(dir, "settings.json");
            var store = new WorkCtlSettingsStore(settingsPath);
            SettingsSaveResult saved = store.Save(defaults, expectedRevision: 0);
            Assert.True(saved.Succeeded);

            SettingsLoadResult reloaded = store.Load();
            Assert.False(reloaded.Settings.Startup.ConfirmCloseRunningTab);
            Assert.True(reloaded.Settings.Startup.ConfirmCloseActiveEditor);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task F06_AgentCli_Help_DoesNotAdvertiseObsoleteConfirmFlagOnWorkspaceRestore()
    {
        using var outW = new StringWriter();
        using var errW = new StringWriter();
        var cfg = WorkctlPathsConfig.FromEnvironment();
        var cli = new WorkCtlNext.Cli.AgentCli(new CapabilityDispatcher(cfg, new ProcessRunner()), outW, errW);
        int code = await cli.ExecuteAsync(["--help"], TestContext.Current.CancellationToken);
        Assert.Equal(0, code);
        string help = outW.ToString();
        Assert.Contains("workctl workspace restore <name> --expected-revision <n> [--json]", help, StringComparison.Ordinal);
        Assert.DoesNotContain("workspace restore <name> --expected-revision <n> --confirm", help, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Section13_HiddenTerminalOutputBarrier_DeterministicCompletionWhileDetached()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string dir = MakeTempDir("sec13");
        string markerFile = Path.Combine(dir, "barrier_done.txt");
        string token = $"R61_BARRIER_{Guid.NewGuid():N}";
        CancellationToken ct = TestContext.Current.CancellationToken;

        var buffer = new VtTerminalBuffer(100, 30);
        using ConPtyTerminalSession session = ConPtyTerminalSession.Start(
            TerminalShellProfile.Cmd,
            WorkctlPathsConfig.FromEnvironment(),
            dir,
            100,
            30,
            null,
            text => buffer.Feed(text));

        try
        {
            // Simulate hidden/detached background pane: buffer receives output without any WPF visual attached
            session.WriteInput($"echo {token} && echo DONE > \"{markerFile}\"\r\n");

            var deadline = DateTime.UtcNow.AddSeconds(12);
            while (DateTime.UtcNow < deadline)
            {
                if (File.Exists(markerFile) && buffer.GetAllTextWithScrollback().Contains(token, StringComparison.Ordinal))
                    break;
                await Task.Delay(50, ct);
            }

            Assert.True(File.Exists(markerFile), "Expected deterministic barrier marker file to be written by hidden ConPTY session.");
            Assert.Contains(token, buffer.GetAllTextWithScrollback(), StringComparison.Ordinal);
        }
        finally
        {
            try { session.WriteInput("exit\r\n"); } catch { }
            try { session.Dispose(); } catch { }
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void B01_UtavoVerificationContract_ExactCliArgs_PathMatch_PlanAndReceiptParsing()
    {
        // Exact UTAVO v1.3.0 CLI argument vectors (never invalid 'utavo verify <path>')
        Assert.Equal(["project", "list", "--json"], UtavoVerificationContract.BuildProjectListArgs());
        Assert.Equal(["verify", "plan", "proj-123", "--json"], UtavoVerificationContract.BuildVerifyPlanArgs("proj-123"));
        Assert.Equal(
            ["verify", "run", "proj-123", "--approve", "--plan-id", "plan-456", "--json"],
            UtavoVerificationContract.BuildVerifyRunArgs("proj-123", "plan-456"));
        Assert.Equal(["verify", "list", "--project-id", "proj-123", "--json"], UtavoVerificationContract.BuildVerifyListArgs("proj-123"));
        Assert.Equal(["verify", "show", "run-789", "--json"], UtavoVerificationContract.BuildVerifyShowArgs("run-789"));

        // Canonical path matching against project list JSON
        string dir = MakeTempDir("b01");
        try
        {
            string json = $$"""[{"id":"11111111-2222-3333-4444-555555555555","path":{{System.Text.Json.JsonSerializer.Serialize(dir + Path.DirectorySeparatorChar)}},"name":"demo"}]""";
            Assert.True(UtavoVerificationContract.TryMatchRegisteredProject(json, dir, out UtavoRegisteredProject? matched));
            Assert.NotNull(matched);
            Assert.Equal("11111111-2222-3333-4444-555555555555", matched!.ProjectId);
            Assert.False(UtavoVerificationContract.TryMatchRegisteredProject(json, Path.Combine(dir, "other"), out _));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }

        // Unclassified project returns honest ConfigurationRequired (never fabricated plan)
        UtavoVerifyPlanSummary unclass = UtavoVerificationContract.ParseVerifyPlanOutput(
            "proj-1", 1, "", "Error: No product classification registered for project: proj-1");
        Assert.False(unclass.Succeeded);
        Assert.True(unclass.ConfigurationRequired);
        Assert.Null(unclass.ConsolidatedPlanId);

        // Valid plan returns consolidated_plan_id
        UtavoVerifyPlanSummary planOk = UtavoVerificationContract.ParseVerifyPlanOutput(
            "proj-1", 0, """{"consolidated_plan_id":"cplan-999"}""", "");
        Assert.True(planOk.Succeeded);
        Assert.False(planOk.ConfigurationRequired);
        Assert.Equal("cplan-999", planOk.ConsolidatedPlanId);

        // Receipt parsing distinguishes PASS vs FAIL, including exact UTAVO v1.3.0 "accepted"/"not_accepted" schema
        UtavoVerifyReceiptSummary passR = UtavoVerificationContract.ParseVerifyRunOutput(
            0, """{"run_id":"r-1","overall_verdict":"PASS","evidence_dir":"E:\\tmp\\ev"}""", "");
        Assert.True(passR.Passed);
        Assert.Equal("r-1", passR.RunId);

        UtavoVerifyReceiptSummary failR = UtavoVerificationContract.ParseVerifyRunOutput(
            1, """{"run_id":"r-2","overall_verdict":"FAIL"}""", "");
        Assert.False(failR.Passed);

        // Real UTAVO v1.3.0 receipt JSON ("accepted" + nested evidence_refs.qualification_evidence_dir)
        UtavoVerifyReceiptSummary realAccepted = UtavoVerificationContract.ParseVerifyRunOutput(
            0,
            """{"id":"ced7784a-1f85-45e7-9d94-fed9de1e2ff0","overall_verdict":"accepted","qualification_verdict":"qualified","evidence_refs":{"qualification_run_id":"9f5e56b4-137d-422a-92a6-2a1283bd923b","qualification_evidence_dir":"E:\\tmp\\utavo\\evidence\\9f5e56b4"}}""",
            "");
        Assert.True(realAccepted.Passed);
        Assert.Equal("ced7784a-1f85-45e7-9d94-fed9de1e2ff0", realAccepted.RunId);
        Assert.Equal("accepted", realAccepted.Verdict);
        Assert.Equal(@"E:\tmp\utavo\evidence\9f5e56b4", realAccepted.EvidencePath);
        Assert.Equal("VERIFICATION PASSED (exit 0)", UtavoVerificationContract.FormatOutcomeLabel(VerificationOperationKind.ProjectVerification, 0, false, receiptPassed: realAccepted.Passed));

        UtavoVerifyReceiptSummary realNotAccepted = UtavoVerificationContract.ParseVerifyRunOutput(
            1,
            """{"id":"2b54589e-1357-43a8-9aba-a322bb93b2c8","overall_verdict":"not_accepted","qualification_verdict":"not_qualified","evidence_refs":{"qualification_run_id":"798dd148-71d7-49dc-a035-17bd13abd9e0","qualification_evidence_dir":"E:\\tmp\\utavo\\evidence\\798dd148"}}""",
            "");
        Assert.False(realNotAccepted.Passed);
        Assert.Equal("not_accepted", realNotAccepted.Verdict);
        Assert.Equal(@"E:\tmp\utavo\evidence\798dd148", realNotAccepted.EvidencePath);
        Assert.Equal("VERIFICATION FAILED (exit 1)", UtavoVerificationContract.FormatOutcomeLabel(VerificationOperationKind.ProjectVerification, 1, false, receiptPassed: realNotAccepted.Passed));

        // Outcome labels never call diagnostics/inspection/planning "VERIFICATION PASSED"
        Assert.DoesNotContain("VERIFICATION PASSED", UtavoVerificationContract.FormatOutcomeLabel(VerificationOperationKind.ProviderDiagnostics, 0, false), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("VERIFICATION PASSED", UtavoVerificationContract.FormatOutcomeLabel(VerificationOperationKind.ProjectInspection, 0, false), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("VERIFICATION PASSED", UtavoVerificationContract.FormatOutcomeLabel(VerificationOperationKind.VerificationPlanning, 0, false), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("CONFIGURATION REQUIRED", UtavoVerificationContract.FormatOutcomeLabel(VerificationOperationKind.VerificationPlanning, 1, false, configurationRequired: true));
        Assert.Equal("VERIFICATION PASSED (exit 0)", UtavoVerificationContract.FormatOutcomeLabel(VerificationOperationKind.ProjectVerification, 0, false, receiptPassed: true));
        Assert.Equal("VERIFICATION FAILED (exit 1)", UtavoVerificationContract.FormatOutcomeLabel(VerificationOperationKind.ProjectVerification, 1, false, receiptPassed: false));
    }

    [Fact]
    public async Task B03A_ShortcutRegistry_ConcurrentMutation_NeverPoisonsSubsequentSequentialLookup()
    {
        // Reproduces the exact failure sequence between DailyDriverR5_2ATests concurrent mutation
        // and KeyboardProductivityR5_1Tests sequential invalidation.
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["open.palette"] = "Ctrl+Shift+P"
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        Task mutator = Task.Factory.StartNew(() =>
        {
            int i = 0;
            while (!cts.IsCancellationRequested)
            {
                dict["open.palette"] = (i++ % 2 == 0) ? "Ctrl+Shift+P" : "Ctrl+Shift+K";
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        Task reader = Task.Factory.StartNew(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                _ = ShortcutRegistry.ResolveActionForChord(dict, "Ctrl+Shift+P", ShortcutScope.Terminal);
                _ = ShortcutRegistry.ResolveActionForChord(dict, "Ctrl+Shift+K", ShortcutScope.Terminal);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        await Task.WhenAll(mutator, reader);

        // Now perform exact sequential mutations and assert zero cache poisoning
        for (int round = 0; round < 50; round++)
        {
            dict["open.palette"] = "Ctrl+Shift+K";
            Assert.Equal("open.palette", ShortcutRegistry.ResolveActionForChord(dict, "Ctrl+Shift+K", ShortcutScope.Terminal));
            Assert.Null(ShortcutRegistry.ResolveActionForChord(dict, "Ctrl+Shift+P", ShortcutScope.Terminal));

            dict["open.palette"] = "Ctrl+Shift+P";
            Assert.Equal("open.palette", ShortcutRegistry.ResolveActionForChord(dict, "Ctrl+Shift+P", ShortcutScope.Terminal));
            Assert.Null(ShortcutRegistry.ResolveActionForChord(dict, "Ctrl+Shift+K", ShortcutScope.Terminal));
        }
    }

    [Fact]
    public void B04_NeovimEditorService_NegativeLaunchPaths_FailClosed()
    {
        string dir = MakeTempDir("b04");
        try
        {
            // 1. Missing explicit Neovim binary -> Ready=false
            NeovimLaunchPlan missingExe = NeovimEditorService.BuildLaunchPlan(
                dir,
                explicitNeovimExecutable: Path.Combine(dir, "missing_nvim.exe"));
            Assert.False(missingExe.Ready);
            Assert.Contains("not found", missingExe.ErrorMessage ?? "", StringComparison.OrdinalIgnoreCase);

            // 2. Missing explicit init.lua -> Ready=false
            NeovimLaunchPlan missingInit = NeovimEditorService.BuildLaunchPlan(
                dir,
                useWorkCtlConfig: true,
                explicitInitLuaPath: Path.Combine(dir, "missing_init.lua"));
            Assert.False(missingInit.Ready);
            Assert.Contains("init.lua", missingInit.ErrorMessage ?? "", StringComparison.OrdinalIgnoreCase);

            // 3. Invalid / nonexistent CWD -> Ready=false
            NeovimLaunchPlan badCwd = NeovimEditorService.BuildLaunchPlan(
                Path.Combine(dir, "does_not_exist_dir"));
            Assert.False(badCwd.Ready);
            Assert.False(string.IsNullOrWhiteSpace(badCwd.ErrorMessage));

            // 4. UNC / device path -> Ready=false
            NeovimLaunchPlan uncCwd = NeovimEditorService.BuildLaunchPlan(@"\\server\share\proj");
            Assert.False(uncCwd.Ready);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task N03_LiveIpcCliRouter_RejectsObsoleteConfirmFlag_WithMigrationError()
    {
        using var outW = new StringWriter();
        using var errW = new StringWriter();
        int code = await WorkCtlNext.Cli.LiveIpcCliRouter.ExecuteLiveAsync(
            "workspace.restore",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["name"] = "demo" },
            ["--expected-revision", "1", "--confirm", "--json"],
            outW,
            errW,
            TestContext.Current.CancellationToken);

        Assert.Equal(2, code);
        string output = outW.ToString();
        Assert.Contains("INVALID_ARGUMENTS", output, StringComparison.Ordinal);
        Assert.Contains("--confirm", output, StringComparison.Ordinal);
        Assert.Contains("--expected-revision", output, StringComparison.Ordinal);
    }
}
