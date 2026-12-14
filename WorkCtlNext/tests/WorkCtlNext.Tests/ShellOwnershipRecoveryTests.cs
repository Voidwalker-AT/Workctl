using WorkCtlNext.Core;
using WorkCtlNext.Providers;
using WorkCtlNext.TerminalEngine;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// R1 Terminal Recovery regression suite:
/// - Scoop shim resolution & launcher/shell process ownership
/// - Unified ShellSessionStateEvaluator across tab close, CD in Shell, and safe insertion
/// - ConPTY live idle shell & CD-in-Shell verification (spaces, apostrophes, Unicode, duplicate names)
/// - PID reuse protection and Read-Host / foreground child / partial input / tab-switch / CWD-drift guards
/// </summary>
public sealed class ShellOwnershipRecoveryTests
{
    private static ProcessEntrySnapshot Proc(int pid, int ppid, string name, long createdTicks, string? exePath = null)
        => new(
            Pid: pid,
            Name: name,
            WorkingSetBytes: 1024 * 1024,
            PrivateMemoryBytes: 1024 * 1024,
            TotalProcessorTime: TimeSpan.Zero,
            CpuPercentApprox: 0,
            ThreadCount: 1,
            ExecutablePath: exePath,
            WindowTitle: null,
            ParentPid: ppid,
            CreationTimeUtcTicks: createdTicks,
            Owner: null,
            HasVisibleWindow: false);

    [Fact]
    public void WorkctlConfig_FromEnvironment_ResolvesScoopPwshShimToCanonicalTarget()
    {
        WorkctlPathsConfig cfg = WorkctlPathsConfig.FromEnvironment();
        Assert.False(string.IsNullOrWhiteSpace(cfg.PwshExecutable));
        string? dir = Path.GetDirectoryName(cfg.PwshExecutable);
        string stem = Path.GetFileNameWithoutExtension(cfg.PwshExecutable);
        string shimSidecar = string.IsNullOrWhiteSpace(dir) ? string.Empty : Path.Combine(dir, stem + ".shim");
        Assert.False(
            File.Exists(shimSidecar),
            $"PwshExecutable '{cfg.PwshExecutable}' is still a Scoop shim launcher (sibling '{shimSidecar}' exists).");
    }

    [Fact]
    public void ResolveScoopShimExecutable_HandlesQuotedPathAndRespectsCustomArgs()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "workctl_shim_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            string realExe = Path.Combine(tempDir, "real_pwsh.exe");
            string shimExe = Path.Combine(tempDir, "pwsh.exe");
            string shimSidecar = Path.Combine(tempDir, "pwsh.shim");
            File.WriteAllText(realExe, "stub");
            File.WriteAllText(shimExe, "stub");
            File.WriteAllText(shimSidecar, $"path = \"{realExe}\"\r\n");

            string resolved = ShellSessionStateEvaluator.ResolveScoopShimExecutable(shimExe);
            Assert.Equal(Path.GetFullPath(realExe), resolved, StringComparer.OrdinalIgnoreCase);

            // With custom args, must NOT unwrap so shim arguments are preserved
            File.WriteAllText(shimSidecar, $"path = \"{realExe}\"\r\nargs = -NoProfile\r\n");
            string kept = ShellSessionStateEvaluator.ResolveScoopShimExecutable(shimExe);
            Assert.Equal(shimExe, kept, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void IdlePowerShellConPtySession_DoesNotReportShimChildAsActiveWorkload()
    {
        WorkctlPathsConfig cfg = WorkctlPathsConfig.FromEnvironment();
        var buffer = new VtTerminalBuffer(120, 32, 500);
        var telemetry = new WindowsTelemetryProvider(cfg);

        using ConPtyTerminalSession session = ConPtyTerminalSession.Start(
            TerminalShellProfile.PowerShell,
            cfg,
            workingDirectory: Path.GetTempPath(),
            cols: 120,
            rows: 32,
            onOutput: chunk => buffer.Feed(chunk),
            enableShellIntegration: true);

        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline &&
               buffer.PromptState is not (ShellPromptState.PromptReady or ShellPromptState.CommandEditing))
            Thread.Sleep(100);

        Assert.True(
            buffer.PromptState is ShellPromptState.PromptReady or ShellPromptState.CommandEditing,
            $"Expected idle prompt state, got {buffer.PromptState}");

        IReadOnlyList<ProcessEntrySnapshot> snapshot = telemetry.GetProcesses(resolveOwners: false).AllProcesses ?? Array.Empty<ProcessEntrySnapshot>();
        ShellSessionEvaluation eval = ShellSessionStateEvaluator.EvaluateSession(
            tabId: 1,
            launcherPid: session.ProcessId,
            launcherCreationTimeUtcTicks: session.ProcessCreationTimeUtcTicks,
            profile: TerminalShellProfile.PowerShell,
            launchedExecutablePath: session.ShellExecutable,
            workingDirectory: buffer.CurrentWorkingDirectory ?? session.InitialWorkingDirectory,
            promptState: buffer.PromptState,
            isAlternateScreen: buffer.IsAlternateScreen,
            sessionExited: session.HasExited,
            hasPartiallyTypedInput: buffer.HasPartiallyTypedInput,
            isMultilinePrompt: buffer.IsMultilinePrompt,
            processSnapshot: snapshot);

        Assert.Equal(ShellSessionStateKind.IdleReady, eval.State);
        Assert.False(eval.ShouldConfirmTabClose);
        Assert.Empty(eval.ProcessOwnership.ActiveChildProcesses);

        ShellActionDecision navDecision = ConPtyTerminalSession.EvaluateShellAction(
            ShellActionKind.DirectoryNavigation, Path.GetTempPath(), eval.ReadinessSnapshot,
            expectedTabId: 1, expectedSessionPid: session.ProcessId, expectedProfile: TerminalShellProfile.PowerShell);
        Assert.True(navDecision.Allowed, $"CD in Shell was falsely blocked: {navDecision.Reason}");

        ShellActionDecision insDecision = ConPtyTerminalSession.EvaluateShellAction(
            ShellActionKind.InsertNoEnter, "Get-ChildItem", eval.ReadinessSnapshot,
            expectedTabId: 1, expectedSessionPid: session.ProcessId, expectedProfile: TerminalShellProfile.PowerShell);
        Assert.True(insDecision.Allowed, $"Safe insertion was falsely blocked: {insDecision.Reason}");
        Assert.False(insDecision.AppendEnter);
    }

    [Fact]
    public void Evaluator_UnwrapsScoopShim_DistinguishesIdleVsRealChildWorkload()
    {
        var shim = Proc(1000, 500, "pwsh", 100, @"C:\Users\hp\scoop\shims\pwsh.exe");
        var realPwsh = Proc(2000, 1000, "pwsh", 120, @"C:\Users\hp\scoop\apps\pwsh\current\pwsh.exe");
        var conhost = Proc(2001, 2000, "conhost", 125, @"C:\Windows\System32\conhost.exe");

        // Idle shimmed shell + ConPTY conhost infrastructure child
        ShellSessionEvaluation idleEval = ShellSessionStateEvaluator.EvaluateSession(
            tabId: 1, launcherPid: 1000, launcherCreationTimeUtcTicks: 100,
            profile: TerminalShellProfile.PowerShell,
            launchedExecutablePath: @"C:\Users\hp\scoop\shims\pwsh.exe",
            workingDirectory: @"E:\Workspace",
            promptState: ShellPromptState.CommandEditing,
            isAlternateScreen: false, sessionExited: false,
            hasPartiallyTypedInput: false, isMultilinePrompt: false,
            processSnapshot: [shim, realPwsh, conhost]);

        Assert.True(idleEval.ProcessOwnership.UnwrappedFromLauncher);
        Assert.Equal(1000, idleEval.ProcessOwnership.LauncherPid);
        Assert.Equal(2000, idleEval.ProcessOwnership.InteractiveShellPid);
        Assert.Equal(1000, idleEval.ReadinessSnapshot.SessionPid);
        Assert.Equal(2000, idleEval.ReadinessSnapshot.InteractiveShellPid);
        Assert.Empty(idleEval.ProcessOwnership.ActiveChildProcesses);
        Assert.Single(idleEval.ProcessOwnership.IgnoredInfrastructureProcesses);
        Assert.Equal(ShellSessionStateKind.IdleReady, idleEval.State);
        Assert.False(idleEval.ShouldConfirmTabClose);

        // Session identity bound to launcherPid (ConPtyTerminalSession.ProcessId) must succeed for CD and Insert
        ShellActionDecision shimNav = ConPtyTerminalSession.EvaluateShellAction(
            ShellActionKind.DirectoryNavigation,
            Path.GetTempPath(),
            idleEval.ReadinessSnapshot,
            expectedTabId: 1,
            expectedSessionPid: 1000,
            expectedProfile: TerminalShellProfile.PowerShell,
            expectedWorkingDirectory: @"E:\Workspace");
        Assert.True(shimNav.Allowed, $"Custom-arg shim CD was falsely blocked: {shimNav.Reason}");

        ShellActionDecision shimIns = ConPtyTerminalSession.EvaluateShellAction(
            ShellActionKind.InsertNoEnter,
            "git status",
            idleEval.ReadinessSnapshot,
            expectedTabId: 1,
            expectedSessionPid: 1000,
            expectedProfile: TerminalShellProfile.PowerShell,
            expectedWorkingDirectory: @"E:\Workspace");
        Assert.True(shimIns.Allowed, $"Custom-arg shim Insert was falsely blocked: {shimIns.Reason}");
        Assert.False(shimIns.AppendEnter);

        // Unrelated session PID must still be rejected
        ShellActionDecision wrongSession = ConPtyTerminalSession.EvaluateShellAction(
            ShellActionKind.InsertNoEnter,
            "git status",
            idleEval.ReadinessSnapshot,
            expectedTabId: 1,
            expectedSessionPid: 9999);
        Assert.False(wrongSession.Allowed);
        Assert.Equal("COPY", wrongSession.FallbackAction);

        // Now add a genuine active child process (python.exe) under realPwsh
        var python = Proc(3000, 2000, "python", 200, @"C:\Python313\python.exe");
        ShellSessionEvaluation busyEval = ShellSessionStateEvaluator.EvaluateSession(
            tabId: 1, launcherPid: 1000, launcherCreationTimeUtcTicks: 100,
            profile: TerminalShellProfile.PowerShell,
            launchedExecutablePath: @"C:\Users\hp\scoop\shims\pwsh.exe",
            workingDirectory: @"E:\Workspace",
            promptState: ShellPromptState.CommandEditing,
            isAlternateScreen: false, sessionExited: false,
            hasPartiallyTypedInput: false, isMultilinePrompt: false,
            processSnapshot: [shim, realPwsh, conhost, python]);

        Assert.Equal(ShellSessionStateKind.BusyWithChildProcess, busyEval.State);
        Assert.True(busyEval.ShouldConfirmTabClose);
        Assert.Single(busyEval.ProcessOwnership.ActiveChildProcesses);
        Assert.Equal(3000, busyEval.ProcessOwnership.ActiveChildProcesses[0].Pid);
        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.DirectoryNavigation, Path.GetTempPath(), busyEval.ReadinessSnapshot).Allowed);
        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.InsertNoEnter, "dir", busyEval.ReadinessSnapshot).Allowed);
    }

    [Fact]
    public void Evaluator_ProtectsReadHost_AltScreen_PartialInput_PidReuse_AndCmdUnknown()
    {
        var pwsh = Proc(2000, 500, "pwsh", 100, @"C:\Users\hp\scoop\apps\pwsh\current\pwsh.exe");

        // 1. Read-Host / in-process running command (0 child processes, CommandRunning)
        ShellSessionEvaluation runningEval = ShellSessionStateEvaluator.EvaluateSession(
            1, 2000, 100, TerminalShellProfile.PowerShell, pwsh.ExecutablePath, @"E:\Workspace",
            ShellPromptState.CommandRunning, false, false, false, false, [pwsh]);
        Assert.Equal(ShellSessionStateKind.RunningCommand, runningEval.State);
        Assert.True(runningEval.ShouldConfirmTabClose);
        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.DirectoryNavigation, Path.GetTempPath(), runningEval.ReadinessSnapshot).Allowed);
        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.InsertNoEnter, "ls", runningEval.ReadinessSnapshot).Allowed);

        // 2. Alternate screen (vim / less / htop)
        ShellSessionEvaluation altEval = ShellSessionStateEvaluator.EvaluateSession(
            1, 2000, 100, TerminalShellProfile.PowerShell, pwsh.ExecutablePath, @"E:\Workspace",
            ShellPromptState.AlternateScreen, true, false, false, false, [pwsh]);
        Assert.Equal(ShellSessionStateKind.AlternateScreen, altEval.State);
        Assert.True(altEval.ShouldConfirmTabClose);
        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.DirectoryNavigation, Path.GetTempPath(), altEval.ReadinessSnapshot).Allowed);
        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.InsertNoEnter, "ls", altEval.ReadinessSnapshot).Allowed);

        // 3. Partially typed input & multiline prompt (should NOT block tab close, MUST block CD & Insert)
        ShellSessionEvaluation editEval = ShellSessionStateEvaluator.EvaluateSession(
            1, 2000, 100, TerminalShellProfile.PowerShell, pwsh.ExecutablePath, @"E:\Workspace",
            ShellPromptState.CommandEditing, false, false, hasPartiallyTypedInput: true, isMultilinePrompt: false, [pwsh]);
        Assert.Equal(ShellSessionStateKind.EditingInput, editEval.State);
        Assert.False(editEval.ShouldConfirmTabClose);
        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.DirectoryNavigation, Path.GetTempPath(), editEval.ReadinessSnapshot).Allowed);
        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.InsertNoEnter, "git status", editEval.ReadinessSnapshot).Allowed);

        ShellSessionEvaluation multiEval = ShellSessionStateEvaluator.EvaluateSession(
            1, 2000, 100, TerminalShellProfile.PowerShell, pwsh.ExecutablePath, @"E:\Workspace",
            ShellPromptState.CommandEditing, false, false, hasPartiallyTypedInput: false, isMultilinePrompt: true, [pwsh]);
        Assert.Equal(ShellSessionStateKind.EditingInput, multiEval.State);
        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.InsertNoEnter, "git status", multiEval.ReadinessSnapshot).Allowed);

        // 4. PID reuse protection: expected creation ticks 100, live PID 2000 has ticks 999
        var reused = Proc(2000, 1, "notepad", 999, @"C:\Windows\notepad.exe");
        ShellSessionEvaluation reusedEval = ShellSessionStateEvaluator.EvaluateSession(
            1, 2000, 100, TerminalShellProfile.PowerShell, pwsh.ExecutablePath, @"E:\Workspace",
            ShellPromptState.PromptReady, false, false, false, false, [reused]);
        Assert.Equal(ShellSessionStateKind.Exited, reusedEval.State);
        Assert.False(reusedEval.ProcessOwnership.ShellProcessAlive);
        Assert.False(reusedEval.ShouldConfirmTabClose);
        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.DirectoryNavigation, Path.GetTempPath(), reusedEval.ReadinessSnapshot).Allowed);
        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.InsertNoEnter, "ls", reusedEval.ReadinessSnapshot).Allowed);

        // 5. CMD idle (Unknown prompt state, 0 children): close without false confirm, fail-closed for CD/Insert
        var cmd = Proc(4000, 500, "cmd", 300, @"C:\Windows\System32\cmd.exe");
        ShellSessionEvaluation cmdIdle = ShellSessionStateEvaluator.EvaluateSession(
            2, 4000, 300, TerminalShellProfile.Cmd, cmd.ExecutablePath, @"E:\Workspace",
            ShellPromptState.Unknown, false, false, false, false, [cmd]);
        Assert.Equal(ShellSessionStateKind.Unknown, cmdIdle.State);
        Assert.False(cmdIdle.ShouldConfirmTabClose);
        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.DirectoryNavigation, Path.GetTempPath(), cmdIdle.ReadinessSnapshot).Allowed);
        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.InsertNoEnter, "dir", cmdIdle.ReadinessSnapshot).Allowed);

        // 6. Tab switch & CWD drift guards for Assistant insertion
        ShellSessionEvaluation idleEval = ShellSessionStateEvaluator.EvaluateSession(
            1, 2000, 100, TerminalShellProfile.PowerShell, pwsh.ExecutablePath, @"E:\Workspace\A",
            ShellPromptState.PromptReady, false, false, false, false, [pwsh]);
        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.InsertNoEnter, "git status", idleEval.ReadinessSnapshot, expectedTabId: 2).Allowed);
        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.InsertNoEnter, "git status", idleEval.ReadinessSnapshot, expectedWorkingDirectory: @"E:\Workspace\B").Allowed);
    }

    [Fact]
    public void DirectoryNavigation_LiveConPty_HandlesSpacesApostropheUnicodeDuplicateAndInvalidPaths()
    {
        string root = Path.Combine(Path.GetTempPath(), "workctl_cd_qual_" + Guid.NewGuid().ToString("N")[..8]);
        string dirSpaces = Path.Combine(root, "My Project Dir");
        string dirApos = Path.Combine(root, "Anmol's Notes");
        string dirUnicode = Path.Combine(root, "Café_日本語_Dir");
        string dupA = Path.Combine(root, "BranchA", "SharedName");
        string dupB = Path.Combine(root, "BranchB", "SharedName");
        string missingDir = Path.Combine(root, "DoesNotExist_999");

        Directory.CreateDirectory(dirSpaces);
        Directory.CreateDirectory(dirApos);
        Directory.CreateDirectory(dirUnicode);
        Directory.CreateDirectory(dupA);
        Directory.CreateDirectory(dupB);

        try
        {
            WorkctlPathsConfig cfg = WorkctlPathsConfig.FromEnvironment();
            var buffer = new VtTerminalBuffer(120, 32, 500);
            var telemetry = new WindowsTelemetryProvider(cfg);

            using ConPtyTerminalSession session = ConPtyTerminalSession.Start(
                TerminalShellProfile.PowerShell,
                cfg,
                workingDirectory: root,
                cols: 120,
                rows: 32,
                onOutput: chunk => buffer.Feed(chunk),
                enableShellIntegration: true);

            void WaitForIdleAndCwd(string? expectedCwd)
            {
                DateTime deadline = DateTime.UtcNow.AddSeconds(8);
                while (DateTime.UtcNow < deadline)
                {
                    bool idle = buffer.PromptState is ShellPromptState.PromptReady or ShellPromptState.CommandEditing;
                    bool cwdOk = expectedCwd is null || ConPtyTerminalSession.PathsEqual(buffer.CurrentWorkingDirectory, expectedCwd);
                    if (idle && cwdOk)
                        return;
                    Thread.Sleep(80);
                }
            }

            WaitForIdleAndCwd(root);

            foreach (string target in new[] { dirSpaces, dirApos, dirUnicode, dupA, dupB })
            {
                IReadOnlyList<ProcessEntrySnapshot> snap = telemetry.GetProcesses(resolveOwners: false).AllProcesses ?? Array.Empty<ProcessEntrySnapshot>();
                ShellSessionEvaluation eval = ShellSessionStateEvaluator.EvaluateSession(
                    1, session.ProcessId, session.ProcessCreationTimeUtcTicks,
                    TerminalShellProfile.PowerShell, session.ShellExecutable,
                    buffer.CurrentWorkingDirectory ?? session.InitialWorkingDirectory,
                    buffer.PromptState, buffer.IsAlternateScreen, session.HasExited,
                    buffer.HasPartiallyTypedInput, buffer.IsMultilinePrompt, snap);

                ShellActionDecision dec = ConPtyTerminalSession.EvaluateShellAction(
                    ShellActionKind.DirectoryNavigation, target, eval.ReadinessSnapshot);
                Assert.True(dec.Allowed, $"CD blocked for '{target}': {dec.Reason}");
                Assert.True(dec.AppendEnter);
                Assert.NotNull(dec.SanitizedCommand);

                session.WriteInput(dec.SanitizedCommand! + "\r");
                WaitForIdleAndCwd(target);
                Assert.True(
                    ConPtyTerminalSession.PathsEqual(buffer.CurrentWorkingDirectory, target),
                    $"Expected shell CWD '{target}', actual '{buffer.CurrentWorkingDirectory}'");
            }

            // Missing directory and invalid/injected path must be blocked
            var readySnap = new ShellReadinessSnapshot(1, session.ProcessId, TerminalShellProfile.PowerShell, dupB, ShellPromptState.PromptReady, false, false, false);
            Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.DirectoryNavigation, missingDir, readySnap).Allowed);
            Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.DirectoryNavigation, dupB + "\nwhoami", readySnap).Allowed);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void CustomArgumentScoopShimFixture_PreservesArgsAndAllowsSessionBoundActions()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "workctl_custom_shim_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            string realExe = Path.Combine(tempDir, "real_pwsh.exe");
            string shimExe = Path.Combine(tempDir, "pwsh.exe");
            string shimSidecar = Path.Combine(tempDir, "pwsh.shim");
            File.WriteAllText(realExe, "stub");
            File.WriteAllText(shimExe, "stub");
            File.WriteAllText(shimSidecar, $"path = \"{realExe}\"\r\nargs = -NoLogo -NoProfile\r\n");

            // 1. Custom args must keep shim launcher executable path
            string resolved = ShellSessionStateEvaluator.ResolveScoopShimExecutable(shimExe);
            Assert.Equal(shimExe, resolved, StringComparer.OrdinalIgnoreCase);
            Assert.True(ShellSessionStateEvaluator.IsShimLauncherPath(shimExe));

            // 2. Runtime ownership unwraps launcher -> interactive shell while keeping SessionPid == launcherPid
            var shimProc = Proc(5100, 100, "pwsh", 1000, shimExe);
            var childShell = Proc(5200, 5100, "pwsh", 1020, realExe);
            ShellSessionEvaluation eval = ShellSessionStateEvaluator.EvaluateSession(
                tabId: 3,
                launcherPid: 5100,
                launcherCreationTimeUtcTicks: 1000,
                profile: TerminalShellProfile.PowerShell,
                launchedExecutablePath: shimExe,
                workingDirectory: tempDir,
                promptState: ShellPromptState.PromptReady,
                isAlternateScreen: false,
                sessionExited: false,
                hasPartiallyTypedInput: false,
                isMultilinePrompt: false,
                processSnapshot: [shimProc, childShell]);

            Assert.True(eval.ProcessOwnership.UnwrappedFromLauncher);
            Assert.Equal(5100, eval.ReadinessSnapshot.SessionPid);
            Assert.Equal(5200, eval.ReadinessSnapshot.InteractiveShellPid);
            Assert.Equal(ShellSessionStateKind.IdleReady, eval.State);
            Assert.False(eval.ShouldConfirmTabClose);

            // Both CD in Shell and Assistant Insert (via AssistantContextValidator) bound to launcherPid (5100) must succeed
            Assert.True(ConPtyTerminalSession.EvaluateShellAction(
                ShellActionKind.DirectoryNavigation, tempDir, eval.ReadinessSnapshot,
                expectedTabId: 3, expectedSessionPid: 5100, expectedProfile: TerminalShellProfile.PowerShell, expectedWorkingDirectory: tempDir).Allowed);
            var reqCtx = new WorkCtlNext.Assistant.AssistantRequestContext(
                RequestId: "req-shim-01",
                TabId: 3,
                SessionPid: 5100,
                ShellProfile: TerminalShellProfile.PowerShell,
                WorkingDirectory: tempDir);
            WorkCtlNext.Assistant.ContextRevalidationResult reval = WorkCtlNext.Assistant.AssistantContextValidator.RevalidateForInsertion(
                reqCtx, eval.ReadinessSnapshot, "Get-Location");
            Assert.True(reval.IsValid, $"AssistantContextValidator falsely blocked custom-arg shim: {reval.Reason}");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void StaleProcessIdentity_And_UnrelatedSession_FailClosed()
    {
        // Stale process identity: launcher PID no longer present in process snapshot
        var unrelated = Proc(8888, 1, "pwsh", 500, @"C:\Users\hp\scoop\apps\pwsh\current\pwsh.exe");
        ShellSessionEvaluation staleEval = ShellSessionStateEvaluator.EvaluateSession(
            tabId: 1,
            launcherPid: 7777,
            launcherCreationTimeUtcTicks: 400,
            profile: TerminalShellProfile.PowerShell,
            launchedExecutablePath: @"C:\Users\hp\scoop\apps\pwsh\current\pwsh.exe",
            workingDirectory: @"E:\Workspace",
            promptState: ShellPromptState.PromptReady,
            isAlternateScreen: false,
            sessionExited: false,
            hasPartiallyTypedInput: false,
            isMultilinePrompt: false,
            processSnapshot: [unrelated]);

        Assert.Equal(ShellSessionStateKind.Exited, staleEval.State);
        Assert.False(staleEval.ProcessOwnership.ShellProcessAlive);
        Assert.False(staleEval.ShouldConfirmTabClose);
        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.DirectoryNavigation, Path.GetTempPath(), staleEval.ReadinessSnapshot).Allowed);
        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.InsertNoEnter, "dir", staleEval.ReadinessSnapshot).Allowed);

        // Live session must reject unrelated session PID, tab ID, shell profile, and CWD
        ShellSessionEvaluation liveEval = ShellSessionStateEvaluator.EvaluateSession(
            tabId: 4,
            launcherPid: 8888,
            launcherCreationTimeUtcTicks: 500,
            profile: TerminalShellProfile.PowerShell,
            launchedExecutablePath: unrelated.ExecutablePath,
            workingDirectory: @"E:\Workspace\Alpha",
            promptState: ShellPromptState.PromptReady,
            isAlternateScreen: false,
            sessionExited: false,
            hasPartiallyTypedInput: false,
            isMultilinePrompt: false,
            processSnapshot: [unrelated]);

        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.InsertNoEnter, "git status", liveEval.ReadinessSnapshot, expectedSessionPid: 7777).Allowed);
        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.InsertNoEnter, "git status", liveEval.ReadinessSnapshot, expectedTabId: 9).Allowed);
        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.InsertNoEnter, "git status", liveEval.ReadinessSnapshot, expectedProfile: TerminalShellProfile.Cmd).Allowed);
        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.InsertNoEnter, "git status", liveEval.ReadinessSnapshot, expectedWorkingDirectory: @"E:\Workspace\Beta").Allowed);
    }
}
