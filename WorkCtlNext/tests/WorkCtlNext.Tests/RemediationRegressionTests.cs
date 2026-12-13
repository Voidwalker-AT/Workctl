using System.Diagnostics;
using System.Reflection;
using WorkCtlNext.Core;
using WorkCtlNext.Terminal;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class RemediationRegressionTests
{
    private static void CreateJunction(string linkPath, string targetPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/d /c mklink /J \"{linkPath}\" \"{targetPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start cmd.exe for mklink.");
        proc.WaitForExit(5000);
        Assert.Equal(0, proc.ExitCode);
    }

    [Fact]
    public void F01_ProtectedPathPolicy_BlocksWriteAndMkdirThroughJunctionToWindows()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"workctl-f01-win-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        string junctionPath = Path.Combine(tempRoot, "win_link");

        try
        {
            string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            CreateJunction(junctionPath, windowsDir);

            var cfg = WorkctlPathsConfig.FromEnvironment();
            var policy = new ProtectedPathPolicy(cfg);
            var fs = new FileSystemService(cfg, policy);

            ProtectionAssessment mkdirAssess = policy.Assess(Path.Combine(junctionPath, "workctl_probe_dir"), FsOperationKind.CreateDirectory);
            Assert.Equal(FsProtectionTier.Blocked, mkdirAssess.Tier);

            ProtectionAssessment copyDstAssess = policy.Assess(Path.Combine(junctionPath, "workctl_probe.txt"), FsOperationKind.CopyDestination);
            Assert.Equal(FsProtectionTier.Blocked, copyDstAssess.Tier);

            FsMutationResult mkdirRes = fs.CreateDirectory(junctionPath, "workctl_probe_dir");
            Assert.False(mkdirRes.Success);
            Assert.Equal("POLICY_BLOCKED", mkdirRes.ErrorCode);
        }
        finally
        {
            try { if (Directory.Exists(junctionPath)) Directory.Delete(junctionPath, recursive: false); } catch { }
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void F01_ProtectedPathPolicy_BlocksCopySourceThroughJunctionToUlvoVault()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"workctl-f01-ulvo-{Guid.NewGuid():N}");
        string fakeVault = Path.Combine(tempRoot, ".ulvo");
        string junctionPath = Path.Combine(tempRoot, "vault_link");
        Directory.CreateDirectory(fakeVault);

        try
        {
            CreateJunction(junctionPath, fakeVault);

            var cfg = WorkctlPathsConfig.FromEnvironment();
            var policy = new ProtectedPathPolicy(cfg);

            ProtectionAssessment copySrc = policy.Assess(Path.Combine(junctionPath, "secret.dat"), FsOperationKind.CopySource);
            Assert.Equal(FsProtectionTier.Blocked, copySrc.Tier);
            Assert.True(copySrc.IsUlvoVault);

            ProtectionAssessment copyDst = policy.Assess(Path.Combine(junctionPath, "inject.dat"), FsOperationKind.CopyDestination);
            Assert.Equal(FsProtectionTier.Blocked, copyDst.Tier);
            Assert.True(copyDst.IsUlvoVault);
        }
        finally
        {
            try { if (Directory.Exists(junctionPath)) Directory.Delete(junctionPath, recursive: false); } catch { }
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void F01_ProtectedPathPolicy_AllowsDeletingNonProtectedJunctionLeaf()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"workctl-f01-del-{Guid.NewGuid():N}");
        string safeTarget = Path.Combine(tempRoot, "safe_target");
        string junctionPath = Path.Combine(tempRoot, "safe_link");
        Directory.CreateDirectory(safeTarget);

        try
        {
            CreateJunction(junctionPath, safeTarget);

            var cfg = WorkctlPathsConfig.FromEnvironment();
            var policy = new ProtectedPathPolicy(cfg);

            ProtectionAssessment delAssess = policy.Assess(junctionPath, FsOperationKind.Delete);
            Assert.Equal(FsProtectionTier.None, delAssess.Tier);
        }
        finally
        {
            try { if (Directory.Exists(junctionPath)) Directory.Delete(junctionPath, recursive: false); } catch { }
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void F02_Win32ProcessInterop_TerminateVerifiedPid_FailsClosedWhenCreationTimeZero()
    {
        var unverifiedIdentity = new ProcessIdentityToken(
            Pid: Environment.ProcessId,
            CreationTimeUtcTicks: 0,
            Name: "self-test",
            ExecutablePath: null);

        Type? interopType = typeof(ProcessTerminationService).Assembly.GetType("WorkCtlNext.Core.Win32ProcessInterop");
        Assert.NotNull(interopType);
        MethodInfo? termMethod = interopType!.GetMethod("TerminateVerifiedPid", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(termMethod);

        var result = (ProcessTerminationResult)termMethod!.Invoke(null, [unverifiedIdentity])!;
        Assert.False(result.Success);
        Assert.Equal("IDENTITY_UNVERIFIED", result.ErrorCode);
    }

    [Fact]
    public void F03_WorkctlConfig_FromEnvironment_ResolvesAvailablePowerShellExecutable()
    {
        WorkctlPathsConfig cfg = WorkctlPathsConfig.FromEnvironment();
        Assert.False(string.IsNullOrWhiteSpace(cfg.PwshExecutable));
        Assert.True(File.Exists(cfg.PwshExecutable), $"Resolved PowerShell executable '{cfg.PwshExecutable}' must exist on disk.");
    }

    [Fact]
    public async Task F04_ShellCommandRouter_StripsLeadingCmdSwitches_AndExecutesCleanly()
    {
        WorkctlPathsConfig cfg = WorkctlPathsConfig.FromEnvironment();

        ShellCommandClassification c1 = ShellCommandRouter.Classify("cmd /c echo HELLO_F04", cfg);
        Assert.Equal(ShellExecutionKind.CmdCaptured, c1.Kind);
        Assert.Equal("echo HELLO_F04", c1.EffectiveCommand);

        ShellCommandClassification c2 = ShellCommandRouter.Classify("cmd /d /c echo HELLO_F04", cfg);
        Assert.Equal(ShellExecutionKind.CmdCaptured, c2.Kind);
        Assert.Equal("echo HELLO_F04", c2.EffectiveCommand);

        ShellCommandClassification c3 = ShellCommandRouter.Classify("cmd /k echo stay", cfg);
        Assert.Equal(ShellExecutionKind.InteractiveForeground, c3.Kind);

        var runner = new ProcessRunner();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        ShellExecutionOutcome outcome = await ShellExecutionService.ExecuteCapturedAsync(c1, cfg, runner, Path.GetTempPath(), cts.Token);
        Assert.True(outcome.Success, outcome.ErrorMessage);
        Assert.Equal(0, outcome.ExitCode);
        Assert.Contains(outcome.OutputLines, line => line.Contains("HELLO_F04", StringComparison.Ordinal));
    }

    [Fact]
    public void F05_TerminalSession_IgnoresCtrlCExit_WhileSuspendedForForegroundChild()
    {
        var backend = new FakeTerminalBackend();
        using var session = new TerminalSession(backend);
        session.Enter();

        session.SuspendForForegroundChild();
        Assert.True(session.IsSuspendedForForegroundChild);

        // Invoke OnCancelKeyPress via reflection with a constructed ConsoleCancelEventArgs to verify suspended behavior.
        MethodInfo? onCancel = typeof(TerminalSession).GetMethod("OnCancelKeyPress", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(onCancel);
        ConstructorInfo? ctor = typeof(ConsoleCancelEventArgs).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            types: [typeof(ConsoleSpecialKey)],
            modifiers: null);
        Assert.NotNull(ctor);

        var cancelArgs = (ConsoleCancelEventArgs)ctor!.Invoke([ConsoleSpecialKey.ControlC]);
        onCancel!.Invoke(session, [null, cancelArgs]);
        Assert.True(cancelArgs.Cancel);
        Assert.False(session.CancelRequested);

        session.ResumeAfterForegroundChild();
        Assert.False(session.IsSuspendedForForegroundChild);

        var cancelArgsAfter = (ConsoleCancelEventArgs)ctor.Invoke([ConsoleSpecialKey.ControlC]);
        onCancel.Invoke(session, [null, cancelArgsAfter]);
        Assert.True(cancelArgsAfter.Cancel);
        Assert.True(session.CancelRequested);
    }

    [Fact]
    public async Task F06_ProcessRunner_DrainsNormalStdoutReliably()
    {
        var runner = new ProcessRunner();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        SubprocessResult res = await runner.RunAsync(
            "cmd.exe",
            ["/d", "/c", "for /L %i in (1,1,50) do @echo LINE_%i"],
            Path.GetTempPath(),
            TimeSpan.FromSeconds(10),
            cts.Token);

        Assert.False(res.StartFailed);
        Assert.False(res.TimedOut);
        Assert.Equal(0, res.ExitCode);
        Assert.Contains("LINE_1", res.Stdout, StringComparison.Ordinal);
        Assert.Contains("LINE_50", res.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public void F07_FileSystemService_RejectsReservedDosSegmentInNestedMkdir_AndDetectsNestedReparseSubdir()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"workctl-f07-{Guid.NewGuid():N}");
        string nestedDir = Path.Combine(tempRoot, "parent");
        string safeTarget = Path.Combine(tempRoot, "target");
        string junctionPath = Path.Combine(nestedDir, "child_link");
        Directory.CreateDirectory(nestedDir);
        Directory.CreateDirectory(safeTarget);

        try
        {
            var cfg = WorkctlPathsConfig.FromEnvironment();
            var fs = new FileSystemService(cfg);

            FsMutationResult badMkdir = fs.CreateDirectory(tempRoot, @"CON\sub");
            Assert.False(badMkdir.Success);
            Assert.Equal("INVALID_NAME", badMkdir.ErrorCode);

            Assert.False(FileSystemService.ContainsReparseSubdirectory(nestedDir));
            CreateJunction(junctionPath, safeTarget);
            Assert.True(FileSystemService.ContainsReparseSubdirectory(nestedDir));
        }
        finally
        {
            try { if (Directory.Exists(junctionPath)) Directory.Delete(junctionPath, recursive: false); } catch { }
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void F01_ProtectedPathPolicy_BlocksDanglingJunctionToProtectedTarget_AndHopLimitExhaustion()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"workctl-f01-edge-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var createdLinks = new List<string>();

        try
        {
            var cfg = WorkctlPathsConfig.FromEnvironment();
            var policy = new ProtectedPathPolicy(cfg);

            // 1. Dangling junction pointing into a non-existent child inside C:\Windows
            string windowsNonExistent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "workctl_nonexistent_child_probe");
            string danglingLink = Path.Combine(tempRoot, "dangling_win");
            CreateJunction(danglingLink, windowsNonExistent);
            createdLinks.Add(danglingLink);

            ProtectionAssessment danglingAssess = policy.Assess(Path.Combine(danglingLink, "payload.txt"), FsOperationKind.CopyDestination);
            Assert.Equal(FsProtectionTier.Blocked, danglingAssess.Tier);

            // 2. 9-hop junction chain exceeding maxHops=8 -> must fail closed (Blocked)
            string baseDir = Path.Combine(tempRoot, "hop0");
            Directory.CreateDirectory(baseDir);
            string prev = baseDir;
            for (int i = 1; i <= 9; i++)
            {
                string next = Path.Combine(tempRoot, $"hop{i}");
                CreateJunction(next, prev);
                createdLinks.Add(next);
                prev = next;
            }

            ProtectionAssessment hopAssess = policy.Assess(Path.Combine(prev, "file.txt"), FsOperationKind.CopyDestination);
            Assert.Equal(FsProtectionTier.Blocked, hopAssess.Tier);
            Assert.Contains("hop limit", hopAssess.Reason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            for (int i = createdLinks.Count - 1; i >= 0; i--)
            {
                try { Directory.Delete(createdLinks[i], recursive: false); } catch { }
            }
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
