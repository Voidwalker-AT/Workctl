using System.Text;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Ipc;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R82A2Phase2EntryHardeningTests : IDisposable
{
    private readonly string _tempRoot;

    public R82A2Phase2EntryHardeningTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "workctl_p2_h_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    private static SubprocessResult OkResult(string stdout, string stderr = "")
        => new(ExitCode: 0, Stdout: stdout, Stderr: stderr, DurationMs: 2, TimedOut: false, Cancelled: false, StartFailed: false);

    private static SubprocessResult FailResult(int exitCode, string stderr = "error")
        => new(ExitCode: exitCode, Stdout: "", Stderr: stderr, DurationMs: 2, TimedOut: false, Cancelled: false, StartFailed: false);

    // -------------------------------------------------------------------------
    // H1: Cold first-call readiness + explicit SnapshotStatus
    // -------------------------------------------------------------------------
    [Fact]
    public async Task H1_ColdSessionFirstCompletion_UtavoDog_SucceedsImmediatelyWithoutEmptyFirstCall()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string fakeBin = Path.Combine(_tempRoot, "bin");
        Directory.CreateDirectory(fakeBin);
        string fakeUtavo = Path.Combine(fakeBin, "utavo.exe");
        await File.WriteAllBytesAsync(fakeUtavo, [0x4D, 0x5A, 0x90, 0x00], ct);

        var runner = new StubProcessRunner((_, _) => OkResult(""));
        var discovery = new ProviderKnowledgeDiscoveryService(runner);
        var registry = new SessionIntelligenceRegistry();
        var completion = new StructuredCompletionService(workspaceFactsCache: registry.FactsCache);
        var settings = new IntelligenceSettings();
        var handler = new IntelligenceIpcHandler("h1-test", registry, completion, discovery, getSettings: () => settings);

        (string token, _) = registry.RegisterSession(
            "win-1", "ws-1", "pane-1", "sess-h1",
            CompletionShellKind.PowerShell7, _tempRoot);
        registry.UpdateSessionEffectivePath("sess-h1", fakeBin);

        var req = new IpcRequestEnvelope(
            ProtocolVersion: IpcProtocol.ProtocolVersion,
            RequestId: "req-h1-1",
            Command: "intelligence.complete",
            TargetSessionId: "sess-h1",
            Arguments: new Dictionary<string, string>
            {
                ["sessionToken"] = token,
                ["buffer"] = "utavo dog",
                ["cursor"] = "9",
                ["cwd"] = _tempRoot,
                ["shell"] = "pwsh"
            });

        IpcResponseEnvelope resp = await handler.HandleAsync(req, ct);

        Assert.True(resp.Ok);
        var data = Assert.IsType<IntelligenceIpcCompleteData>(resp.Data);
        Assert.Equal("Ready", data.SnapshotStatus);
        Assert.Contains(data.Candidates, c => string.Equals(c.Label, "dogfood", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task H1_UnknownEffectivePath_AbstainsExplicitlyWithUnavailableStatus()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var runner = new StubProcessRunner((_, _) => OkResult(""));
        var discovery = new ProviderKnowledgeDiscoveryService(runner);
        var registry = new SessionIntelligenceRegistry();
        var completion = new StructuredCompletionService(workspaceFactsCache: registry.FactsCache);
        var handler = new IntelligenceIpcHandler("h1-unavail", registry, completion, discovery, getSettings: () => new IntelligenceSettings());

        (string token, _) = registry.RegisterSession(
            "win-1", "ws-1", "pane-1", "sess-h1-unavail",
            CompletionShellKind.PowerShell7, _tempRoot);

        var req = new IpcRequestEnvelope(
            ProtocolVersion: IpcProtocol.ProtocolVersion,
            RequestId: "req-h1-2",
            Command: "intelligence.complete",
            TargetSessionId: "sess-h1-unavail",
            Arguments: new Dictionary<string, string>
            {
                ["sessionToken"] = token,
                ["buffer"] = "utavo dog",
                ["cursor"] = "9",
                ["cwd"] = _tempRoot,
                ["shell"] = "pwsh"
            });

        IpcResponseEnvelope resp = await handler.HandleAsync(req, ct);

        Assert.True(resp.Ok);
        var data = Assert.IsType<IntelligenceIpcCompleteData>(resp.Data);
        Assert.Equal("Unavailable", data.SnapshotStatus);
        Assert.Empty(data.Candidates);
    }

    [Fact]
    public async Task H1_ZeroWaitBudget_ReturnsInitializingWithoutBlocking()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var runner = new StubProcessRunner((_, _) => OkResult(""));
        var discovery = new ProviderKnowledgeDiscoveryService(runner);
        var registry = new SessionIntelligenceRegistry();
        registry.RegisterSession("win-1", "ws-1", "pane-1", "sess-h1-init", CompletionShellKind.PowerShell7, _tempRoot);
        registry.UpdateSessionEffectivePath("sess-h1-init", _tempRoot);

        (PreparedCompletionSnapshot? snap, IntelligenceSnapshotStatus status) =
            await registry.TryAwaitOrRefreshPreparedSnapshotAsync("sess-h1-init", discovery, TimeSpan.Zero, ct);

        Assert.Null(snap);
        Assert.Equal(IntelligenceSnapshotStatus.Initializing, status);
    }

    // -------------------------------------------------------------------------
    // H3: DiscoveryCompleteness & AuthoritativeComplete pruning vs PartialDiscovery
    // -------------------------------------------------------------------------
    [Fact]
    public async Task H3_AuthoritativeCompleteMetadata_PrunesDeprecatedCatalogCommands_WhilePartialHelpPreservesBaseline()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string fakeBin = Path.Combine(_tempRoot, "h3bin");
        Directory.CreateDirectory(fakeBin);
        string fakeExe = Path.Combine(fakeBin, "utavo.exe");
        await File.WriteAllBytesAsync(fakeExe, [0x4D, 0x5A, 0x90, 0x00], ct);

        var completeContract = new ApprovedProviderDiscoveryContract(
            ToolId: "utavo",
            Mechanism: ProviderDiscoveryMechanism.MachineReadableMetadata,
            VersionArgs: ["--version"],
            CapabilityProbeArgs: ["--schema"],
            ExpectsJsonMetadata: true,
            ProducesAuthoritativeCompleteSchema: true);

        ApprovedProviderDiscoveryContract? originalContract = ApprovedProviderDiscoveryContracts.TryGet("utavo");
        try
        {
            ApprovedProviderDiscoveryContracts.RegisterContract(completeContract);
            var runnerComplete = new StubProcessRunner((_, args) =>
            {
                if (args.Contains("--version"))
                    return OkResult("utavo 2.0.0");
                return OkResult("""{"version":"2.0.0","commands":[{"name":"status","summary":"Check status"},{"name":"v2check","summary":"New v2 command"}]}""");
            });
            var svcComplete = new ProviderKnowledgeDiscoveryService(runnerComplete, explicitlyApprovedProbeRoots: [_tempRoot]);
            DiscoveredProviderCapabilities capsComplete = await svcComplete.DiscoverCapabilitiesAsync("utavo", fakeExe, forceRefresh: true, ct);

            Assert.Equal(DiscoveryCompleteness.AuthoritativeComplete, capsComplete.Completeness);
            IReadOnlyDictionary<string, CommandToolSpec> overlay = svcComplete.GetSharedDynamicProviderOverlay();
            CommandToolSpec utavoSpec = overlay["utavo"];
            Assert.Contains(utavoSpec.Subcommands, s => s.FullPath == "status");
            Assert.Contains(utavoSpec.Subcommands, s => s.FullPath == "v2check");
            Assert.DoesNotContain(utavoSpec.Subcommands, s => s.FullPath == "dogfood");

            // PartialDiscovery (bounded help) must NEVER prune baseline catalog commands
            var partialContract = new ApprovedProviderDiscoveryContract(
                ToolId: "utavo",
                Mechanism: ProviderDiscoveryMechanism.BoundedApprovedHelp,
                VersionArgs: ["--version"],
                CapabilityProbeArgs: ["--help"],
                ExpectsJsonMetadata: false,
                ProducesAuthoritativeCompleteSchema: false);
            ApprovedProviderDiscoveryContracts.RegisterContract(partialContract);

            var runnerPartial = new StubProcessRunner((_, args) =>
            {
                if (args.Contains("--version"))
                    return OkResult("utavo 1.4.1");
                return OkResult("Commands:\n  v2partial    Partial command\n");
            });
            var svcPartial = new ProviderKnowledgeDiscoveryService(runnerPartial, explicitlyApprovedProbeRoots: [_tempRoot]);
            DiscoveredProviderCapabilities capsPartial = await svcPartial.DiscoverCapabilitiesAsync("utavo", fakeExe, forceRefresh: true, ct);

            Assert.Equal(DiscoveryCompleteness.PartialDiscovery, capsPartial.Completeness);
            CommandToolSpec partialSpec = svcPartial.GetSharedDynamicProviderOverlay()["utavo"];
            Assert.Contains(partialSpec.Subcommands, s => s.FullPath == "v2partial");
            Assert.Contains(partialSpec.Subcommands, s => s.FullPath == "dogfood");

            // FailedDiscovery (nonzero exit, empty commands) must not poison cache
            var runnerFail = new StubProcessRunner((_, _) => FailResult(1, "boom"));
            var svcFail = new ProviderKnowledgeDiscoveryService(runnerFail, explicitlyApprovedProbeRoots: [_tempRoot]);
            DiscoveredProviderCapabilities capsFail = await svcFail.DiscoverCapabilitiesAsync("utavo", fakeExe, forceRefresh: true, ct);
            Assert.Equal(DiscoveryCompleteness.FailedDiscovery, capsFail.Completeness);
            Assert.Equal(0, svcFail.CapabilityCacheCount);
        }
        finally
        {
            if (originalContract is not null)
                ApprovedProviderDiscoveryContracts.RegisterContract(originalContract);
        }
    }

    // -------------------------------------------------------------------------
    // H4: Same-path executable replacement identity check
    // -------------------------------------------------------------------------
    [Fact]
    public async Task H4_SamePathExecutableReplacement_InvalidatesStaleEntryAndTriggersReverify()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string binDir = Path.Combine(_tempRoot, "h4bin");
        Directory.CreateDirectory(binDir);
        string exePath = Path.Combine(binDir, "utavo.exe");
        await File.WriteAllBytesAsync(exePath, [0x4D, 0x5A, 0x01, 0x02], ct);

        int probeCount = 0;
        var runner = new StubProcessRunner((_, args) =>
        {
            int n = Interlocked.Increment(ref probeCount);
            if (args.Contains("--version"))
                return OkResult(n <= 2 ? "utavo 1.0.0" : "utavo 2.0.0");
            return OkResult("Commands:\n  status    Check status\n");
        });

        var svc = new ProviderKnowledgeDiscoveryService(runner, explicitlyApprovedProbeRoots: [_tempRoot]);
        DiscoveredProviderCapabilities v1 = await svc.DiscoverCapabilitiesAsync("utavo", exePath, forceRefresh: true, ct);
        Assert.NotNull(svc.TryGetCachedCapabilities("utavo", exePath));
        Assert.Equal("utavo 1.0.0", v1.VerifiedVersion);

        // Replace file in-place at the exact same path with different size & timestamp
        await File.WriteAllBytesAsync(exePath, [0x4D, 0x5A, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06], ct);
        File.SetLastWriteTimeUtc(exePath, DateTime.UtcNow.AddSeconds(5));

        // Hot-path lookup immediately rejects stale identity stamp without synchronous hashing
        DiscoveredProviderCapabilities? staleCheck = svc.TryGetCachedCapabilities("utavo", exePath);
        Assert.Null(staleCheck);

        // Allow bounded background re-verification to complete
        await Task.Delay(300, ct);
        DiscoveredProviderCapabilities? refreshed = svc.TryGetCachedCapabilities("utavo", exePath);
        Assert.NotNull(refreshed);
        Assert.True(probeCount > 2);
    }

    // -------------------------------------------------------------------------
    // H5: Non-catalog dynamic provider follows exact session PATH precedence
    // -------------------------------------------------------------------------
    [Fact]
    public async Task H5_NonCatalogProvider_FollowsExactSessionPathPrecedence_BothOrders()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string dirV2 = Path.Combine(_tempRoot, "path_v2");
        string dirV1 = Path.Combine(_tempRoot, "path_v1");
        Directory.CreateDirectory(dirV2);
        Directory.CreateDirectory(dirV1);

        string exeV2 = Path.Combine(dirV2, "customh5.exe");
        string exeV1 = Path.Combine(dirV1, "customh5.exe");
        await File.WriteAllBytesAsync(exeV2, [0x4D, 0x5A, 0x02, 0x02], ct);
        await File.WriteAllBytesAsync(exeV1, [0x4D, 0x5A, 0x01, 0x01, 0x01], ct);

        ApprovedProviderDiscoveryContracts.RegisterContract(new ApprovedProviderDiscoveryContract(
            ToolId: "customh5",
            Mechanism: ProviderDiscoveryMechanism.BoundedApprovedHelp,
            VersionArgs: ["--version"],
            CapabilityProbeArgs: ["--help"]));

        var runner = new StubProcessRunner((exe, args) =>
        {
            bool isV2 = exe.Contains("path_v2", StringComparison.OrdinalIgnoreCase);
            if (args.Contains("--version"))
                return OkResult(isV2 ? "customh5 2.0.0" : "customh5 1.0.0");
            return OkResult(isV2 ? "Commands:\n  v2only    V2 command\n" : "Commands:\n  v1only    V1 command\n");
        });

        var svc = new ProviderKnowledgeDiscoveryService(runner, explicitlyApprovedProbeRoots: [_tempRoot]);
        await svc.DiscoverCapabilitiesAsync("customh5", exeV1, forceRefresh: true, ct);
        await svc.DiscoverCapabilitiesAsync("customh5", exeV2, forceRefresh: true, ct);

        // Order 1: v2 first, v1 second -> v2 MUST win
        IReadOnlyDictionary<string, CommandToolSpec> overlayV2First = svc.BuildSessionScopedCatalogOverlay($"{dirV2};{dirV1}");
        Assert.True(overlayV2First.TryGetValue("customh5", out CommandToolSpec? specA));
        Assert.Contains(specA!.Subcommands, s => s.FullPath == "v2only");
        Assert.DoesNotContain(specA.Subcommands, s => s.FullPath == "v1only");

        // Order 2: reversed (v1 first, v2 second) -> v1 MUST win
        IReadOnlyDictionary<string, CommandToolSpec> overlayV1First = svc.BuildSessionScopedCatalogOverlay($"{dirV1};{dirV2}");
        Assert.True(overlayV1First.TryGetValue("customh5", out CommandToolSpec? specB));
        Assert.Contains(specB!.Subcommands, s => s.FullPath == "v1only");
        Assert.DoesNotContain(specB.Subcommands, s => s.FullPath == "v2only");
    }

    // -------------------------------------------------------------------------
    // H6: Discovery execution trust & repo-local shadow blocking
    // -------------------------------------------------------------------------
    [Fact]
    public async Task H6_BlocksRepoLocalShadowExecutables_UntrustedShims_AndUnapprovedProviders()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string repoRoot = Path.Combine(_tempRoot, "untrusted_repo");
        string trustedBin = Path.Combine(_tempRoot, "trusted_bin");
        Directory.CreateDirectory(repoRoot);
        Directory.CreateDirectory(trustedBin);

        string shadowGit = Path.Combine(repoRoot, "git.exe");
        string trustedExe = Path.Combine(trustedBin, "git.exe");
        string untrustedCmd = Path.Combine(trustedBin, "git.cmd");
        await File.WriteAllBytesAsync(shadowGit, [0x4D, 0x5A], ct);
        await File.WriteAllBytesAsync(trustedExe, [0x4D, 0x5A], ct);
        await File.WriteAllTextAsync(untrustedCmd, "@echo hi", ct);

        bool shadowAllowed = ProviderKnowledgeDiscoveryService.AuthorizeProviderProbeExecution(
            "git", shadowGit, allowNonExeShim: false, [repoRoot], out string? shadowReason);
        Assert.False(shadowAllowed);
        Assert.Equal("repo_local_shadow_executable", shadowReason);

        bool unverifiedTempAllowed = ProviderKnowledgeDiscoveryService.AuthorizeProviderProbeExecution(
            "git", trustedExe, allowNonExeShim: false, [repoRoot], out string? unverifiedReason);
        Assert.False(unverifiedTempAllowed);
        Assert.Equal("unverified_install_provenance", unverifiedReason);

        bool trustedAllowed = ProviderKnowledgeDiscoveryService.AuthorizeProviderProbeExecution(
            "git", trustedExe, allowNonExeShim: false, [repoRoot], [trustedBin], out string? trustedReason);
        Assert.True(trustedAllowed);
        Assert.Null(trustedReason);

        bool shimAllowed = ProviderKnowledgeDiscoveryService.AuthorizeProviderProbeExecution(
            "git", untrustedCmd, allowNonExeShim: false, [repoRoot], out string? shimReason);
        Assert.False(shimAllowed);
        Assert.Equal("untrusted_extension_or_shim", shimReason);

        bool unapprovedAllowed = ProviderKnowledgeDiscoveryService.AuthorizeProviderProbeExecution(
            "totally_unknown_cli_xyz", trustedExe, allowNonExeShim: false, [repoRoot], out string? unapprovedReason);
        Assert.False(unapprovedAllowed);
        Assert.Equal("unapproved_provider_contract", unapprovedReason);

        bool uncAllowed = ProviderKnowledgeDiscoveryService.IsSafeVerifiedAbsoluteExecutablePath(
            @"\\evil-host\share\git.exe", allowNonExeShim: false, [repoRoot], out string? uncReason);
        Assert.False(uncAllowed);
        Assert.Equal("control_or_unc_path", uncReason);
    }

    // -------------------------------------------------------------------------
    // H7 (R-01): Watcher-driven manifest invalidation, atomic save, delete/recreate, stale rejection
    // -------------------------------------------------------------------------
    [Fact]
    [Trait("Tier", "T3_HostIntegration")]
    public async Task H7_WatcherManifestInvalidation_RefreshesInPlaceAtomicDeleteRecreate_AndRejectsStale()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string projDir = Path.Combine(_tempRoot, "app_h7");
        Directory.CreateDirectory(projDir);
        string pkgPath = Path.Combine(projDir, "package.json");
        await File.WriteAllTextAsync(pkgPath, """{"name":"app","scripts":{"dev":"vite"}}""", ct);

        var runner = new StubProcessRunner((_, _) => OkResult(""));
        var discovery = new ProviderKnowledgeDiscoveryService(runner);
        var registry = new SessionIntelligenceRegistry();
        registry.RegisterSession("win-1", "ws-1", "pane-1", "sess-h7", CompletionShellKind.PowerShell7, projDir);
        registry.UpdateSessionEffectivePath("sess-h7", _tempRoot);

        PreparedCompletionSnapshot? snap1 = await registry.RefreshPreparedSnapshotAsync("sess-h7", discovery, cancellationToken: ct);
        Assert.NotNull(snap1);
        Assert.Contains(snap1!.ProjectManifest.Capabilities, c => c.ActionName == "dev");
        Assert.DoesNotContain(snap1.ProjectManifest.Capabilities, c => c.ActionName == "lint");

        // 1. In-place edit -> watcher invalidates without CWD change, manual scan, restart, or TTL
        await File.WriteAllTextAsync(pkgPath, """{"name":"app","scripts":{"dev":"vite","lint":"eslint ."}}""", ct);
        int count1 = registry.InvalidateManifestForPathChange(pkgPath, discovery);
        Assert.Equal(1, count1);

        Assert.True(registry.TryGetSnapshot("sess-h7", out SessionIntelligenceContextSnapshot? liveAfterEdit));
        Assert.Contains("lint", liveAfterEdit!.WorkspaceFacts.DeclaredActions);

        // 2. Atomic-save replacement (temp file -> Move overwrite)
        string tmpPkg = Path.Combine(projDir, "package.json.tmp");
        await File.WriteAllTextAsync(tmpPkg, """{"name":"app","scripts":{"deploy":"echo ok"}}""", ct);
        File.Move(tmpPkg, pkgPath, overwrite: true);
        int count2 = registry.InvalidateManifestForPathChange(pkgPath, discovery);
        Assert.Equal(1, count2);
        Assert.True(registry.TryGetSnapshot("sess-h7", out SessionIntelligenceContextSnapshot? liveAtomic));
        Assert.Contains("deploy", liveAtomic!.WorkspaceFacts.DeclaredActions);
        Assert.DoesNotContain("lint", liveAtomic.WorkspaceFacts.DeclaredActions);

        // 3. Deletion + Recreation
        File.Delete(pkgPath);
        registry.InvalidateManifestForPathChange(pkgPath, discovery);
        Assert.True(registry.TryGetSnapshot("sess-h7", out SessionIntelligenceContextSnapshot? liveDeleted));
        Assert.Empty(liveDeleted!.WorkspaceFacts.DeclaredActions);

        await File.WriteAllTextAsync(pkgPath, """{"name":"app","scripts":{"reborn":"vite"}}""", ct);
        registry.InvalidateManifestForPathChange(pkgPath, discovery);
        Assert.True(registry.TryGetSnapshot("sess-h7", out SessionIntelligenceContextSnapshot? liveReborn));
        Assert.Contains("reborn", liveReborn!.WorkspaceFacts.DeclaredActions);

        // 4. Stale in-flight refresh rejected if another invalidation/switch happens before commit
        PreparedCompletionSnapshot? staleResult = await registry.RefreshPreparedSnapshotAsync(
            "sess-h7",
            discovery,
            beforeCommitHookForTests: _ =>
            {
                registry.InvalidateManifestForPathChange(pkgPath, discovery: null);
                return Task.CompletedTask;
            },
            cancellationToken: ct);
        Assert.Null(staleResult);
    }

    // -------------------------------------------------------------------------
    // H8: Manifest action safety — safe quoting + hostile name rejection
    // -------------------------------------------------------------------------
    [Fact]
    public async Task H8_ManifestActionSafety_QuotesSpacesAndRejectsHostileMetacharacters()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string projDir = Path.Combine(_tempRoot, "hostile_h8");
        Directory.CreateDirectory(projDir);
        string pkgPath = Path.Combine(projDir, "package.json");
        await File.WriteAllTextAsync(pkgPath, """
        {
          "name": "hostile-test",
          "scripts": {
            "dev": "vite",
            "build prod": "vite build",
            "evil; calc": "echo pwn",
            "pipe|cmd": "echo pwn",
            "sub$(whoami)": "echo pwn",
            "quote\"break": "echo pwn",
            "single'break": "echo pwn",
            "--flag-inject": "echo pwn",
            "ctrl\nline": "echo pwn"
          }
        }
        """, ct);

        ProjectManifestSnapshot manifest = ProjectManifestDiscovery.ScanDirectory(projDir, CompletionShellKind.PowerShell7);
        Assert.True(manifest.RejectedManifestEntries >= 7);
        Assert.Contains(manifest.Capabilities, c => c.ActionName == "dev" && c.FullCommandTemplate == "npm run dev");
        Assert.Contains(manifest.Capabilities, c => c.ActionName == "build prod" && c.FullCommandTemplate == "npm run 'build prod'");
        Assert.DoesNotContain(manifest.Capabilities, c => c.ActionName.Contains(';') || c.ActionName.Contains('|') || c.ActionName.Contains('$') || c.ActionName.StartsWith('-'));

        SessionWorkspaceFacts facts = WorkspaceFactsCache.ScanDirectoryBounded(projDir, ct);
        Assert.Contains("dev", facts.DeclaredActions);
        Assert.Contains("build prod", facts.DeclaredActions);
        Assert.DoesNotContain(facts.DeclaredActions, a => a.Contains(';') || a.Contains('|') || a.Contains('$') || a.StartsWith('-'));
    }

    // -------------------------------------------------------------------------
    // R-05: Literal UTF-8 byte bound on multibyte output
    // -------------------------------------------------------------------------
    [Fact]
    public async Task R05_ProcessRunner_EnforcesLiteralUtf8ByteBoundOnMultibyteOutput()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var runner = new ProcessRunner();
        string pwshExe = @"C:\Users\hp\scoop\shims\pwsh.exe";
        if (!File.Exists(pwshExe))
            return;

        const int maxBytes = 64;
        SubprocessResult res = await runner.RunBoundedAsync(
            pwshExe,
            ["-NoProfile", "-Command", "[Console]::OutputEncoding=[Text.Encoding]::UTF8; [Console]::Write(('あ' * 200))"],
            _tempRoot,
            TimeSpan.FromSeconds(5),
            environmentOverrides: null,
            maxOutputBytes: maxBytes,
            cancellationToken: ct);

        Assert.Equal(0, res.ExitCode);
        Assert.True(res.OutputTruncated);
        int actualUtf8Bytes = Encoding.UTF8.GetByteCount(res.Stdout);
        Assert.True(actualUtf8Bytes <= maxBytes, $"Expected UTF-8 bytes <= {maxBytes}, got {actualUtf8Bytes}");
        Assert.True(actualUtf8Bytes >= maxBytes - 3, $"Expected near-full UTF-8 capture, got {actualUtf8Bytes}");
    }

    // -------------------------------------------------------------------------
    // H6 (Remediation): DiscoverCapabilitiesAsync enforces AuthorizeProviderProbeExecution
    // -------------------------------------------------------------------------
    [Fact]
    public async Task H6_DiscoverCapabilitiesAsync_BlocksRepoLocalShadowExecutableViaUntrustedRoots()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string repoRoot = Path.Combine(_tempRoot, "untrusted_repo_live_h6");
        string shadowDir = Path.Combine(repoRoot, "bin");
        Directory.CreateDirectory(shadowDir);
        string shadowExe = Path.Combine(shadowDir, "utavo.exe");
        await File.WriteAllTextAsync(shadowExe, "stub", ct);

        int runnerInvocations = 0;
        var stubRunner = new StubProcessRunner((exe, args) =>
        {
            Interlocked.Increment(ref runnerInvocations);
            return new SubprocessResult(0, "{\"commands\":[]}", string.Empty, 1, false, false, false);
        });
        var discovery = new ProviderKnowledgeDiscoveryService(stubRunner, explicitlyApprovedProbeRoots: [_tempRoot]);

        DiscoveredProviderCapabilities blocked = await discovery.DiscoverCapabilitiesAsync(
            "utavo",
            explicitAbsoluteExePath: shadowExe,
            forceRefresh: true,
            cancellationToken: ct,
            untrustedRoots: [repoRoot]);

        Assert.Equal(0, runnerInvocations);
        Assert.Null(blocked.ResolvedExecutablePath);
        Assert.Equal(KnowledgeFreshnessState.Unavailable, blocked.Freshness);
        Assert.Empty(blocked.Commands);
    }

    // -------------------------------------------------------------------------
    // H3 (Remediation): Nonzero capability probe exit with partial stdout is FailedDiscovery
    // -------------------------------------------------------------------------
    [Fact]
    public async Task H3_NonZeroExitWithPartialOutput_IsClassifiedFailedDiscoveryAndNeverCached()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string fakeExe = Path.Combine(_tempRoot, "utavo_nonzero_partial.exe");
        await File.WriteAllTextAsync(fakeExe, "stub", ct);

        int calls = 0;
        var stubRunner = new StubProcessRunner((exe, args) =>
        {
            Interlocked.Increment(ref calls);
            if (args.Contains("--version"))
                return new SubprocessResult(0, "UTAVO version 1.4.1", string.Empty, 1, false, false, false);
            // Nonzero exit code even though stdout emitted parseable partial JSON commands!
            return new SubprocessResult(
                2,
                """{"version":"1.4.1","commands":[{"name":"doctor","summary":"partial before crash"}]}""",
                "fatal: internal error",
                5,
                false,
                false,
                false);
        });
        var discovery = new ProviderKnowledgeDiscoveryService(stubRunner, explicitlyApprovedProbeRoots: [_tempRoot]);

        DiscoveredProviderCapabilities first = await discovery.DiscoverCapabilitiesAsync("utavo", fakeExe, forceRefresh: true, ct);
        Assert.Equal(DiscoveryCompleteness.FailedDiscovery, first.Completeness);
        Assert.Equal(KnowledgeFreshnessState.Unavailable, first.Freshness);
        Assert.Equal(0, discovery.CapabilityCacheCount);

        // Must not be served from cache on a second call.
        DiscoveredProviderCapabilities second = await discovery.DiscoverCapabilitiesAsync("utavo", fakeExe, forceRefresh: false, ct);
        Assert.Equal(DiscoveryCompleteness.FailedDiscovery, second.Completeness);
        Assert.False(second.FromCache);
        Assert.True(calls >= 4);
    }

    // -------------------------------------------------------------------------
    // Control A: Initial discovery and background revalidation both block untrusted repo-local exe
    // -------------------------------------------------------------------------
    [Fact]
    public async Task H6_ControlA_InitialAndBackgroundRevalidation_BlockUntrustedRepoLocalExecutable()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string repoRoot = Path.Combine(_tempRoot, "ctrl_a_repo");
        string shadowDir = Path.Combine(repoRoot, "bin");
        Directory.CreateDirectory(shadowDir);
        string shadowExe = Path.Combine(shadowDir, "utavo.exe");
        await File.WriteAllTextAsync(shadowExe, "stub", ct);

        int runnerInvocations = 0;
        var stubRunner = new StubProcessRunner((exe, args) =>
        {
            Interlocked.Increment(ref runnerInvocations);
            return new SubprocessResult(0, "{\"commands\":[]}", string.Empty, 1, false, false, false);
        });
        var discovery = new ProviderKnowledgeDiscoveryService(stubRunner, explicitlyApprovedProbeRoots: [_tempRoot]);

        DiscoveredProviderCapabilities initial = await discovery.DiscoverCapabilitiesAsync(
            "utavo",
            explicitAbsoluteExePath: shadowExe,
            forceRefresh: true,
            cancellationToken: ct,
            untrustedRoots: [repoRoot]);

        Assert.Null(initial.ResolvedExecutablePath);
        Assert.Equal(KnowledgeFreshnessState.Unavailable, initial.Freshness);
        Assert.Equal(0, runnerInvocations);

        Task<DiscoveredProviderCapabilities>? reverifyTask = discovery.ScheduleBackgroundCapabilityReverify(
            "utavo",
            shadowExe,
            untrustedRoots: [repoRoot],
            cancellationToken: ct);

        Assert.Null(reverifyTask);
        Assert.Equal(0, runnerInvocations);
        Assert.Equal(0, discovery.InFlightReverifyCount);
    }

    // -------------------------------------------------------------------------
    // Control B: Context change making executable untrusted blocks pending refresh before execution
    // -------------------------------------------------------------------------
    [Fact]
    public async Task H6_ControlB_ContextChangeMakingExecutableUntrusted_BlocksPendingRefreshBeforeExecution()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string workspaceRoot = Path.Combine(_tempRoot, "ctrl_b_workspace");
        string binDir = Path.Combine(workspaceRoot, "bin");
        string otherDir = Path.Combine(_tempRoot, "ctrl_b_other");
        Directory.CreateDirectory(binDir);
        Directory.CreateDirectory(otherDir);

        string utavoExe = Path.Combine(binDir, "utavo.exe");
        string gitExe = Path.Combine(otherDir, "git.exe");
        string dotnetExe = Path.Combine(otherDir, "dotnet.exe");
        string ulvoExe = Path.Combine(otherDir, "ulvo.exe");
        await File.WriteAllTextAsync(utavoExe, "stub", ct);
        await File.WriteAllTextAsync(gitExe, "stub", ct);
        await File.WriteAllTextAsync(dotnetExe, "stub", ct);
        await File.WriteAllTextAsync(ulvoExe, "stub", ct);

        var allThreeSlotsOccupied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlots = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int occupiedCount = 0;
        int utavoInvocations = 0;

        var asyncRunner = new AsyncStubProcessRunner(async (exe, args, token) =>
        {
            if (exe.EndsWith("utavo.exe", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref utavoInvocations);
                return new SubprocessResult(0, "Commands:\n  doctor    Check health\n", string.Empty, 1, false, false, false);
            }
            if (Interlocked.Increment(ref occupiedCount) == ProviderKnowledgeDiscoveryService.MaxConcurrentCapabilityProbes)
                allThreeSlotsOccupied.TrySetResult();
            await releaseSlots.Task.WaitAsync(token);
            return new SubprocessResult(0, "1.0.0", string.Empty, 1, false, false, false);
        });

        var discovery = new ProviderKnowledgeDiscoveryService(asyncRunner, explicitlyApprovedProbeRoots: [_tempRoot]);

        // Saturate all 3 capability probe slots so the upcoming utavo refresh queues behind _capabilityProbeGate.
        Task<DiscoveredProviderCapabilities> blocker1 = discovery.DiscoverCapabilitiesAsync("git", gitExe, forceRefresh: true, ct);
        Task<DiscoveredProviderCapabilities> blocker2 = discovery.DiscoverCapabilitiesAsync("dotnet", dotnetExe, forceRefresh: true, ct);
        Task<DiscoveredProviderCapabilities> blocker3 = discovery.DiscoverCapabilitiesAsync("ulvo", ulvoExe, forceRefresh: true, ct);
        await allThreeSlotsOccupied.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Initially no untrusted roots — utavo passes entry auth and queues on _capabilityProbeGate.
        IReadOnlyList<string> liveUntrustedRoots = [];
        Task<DiscoveredProviderCapabilities> pendingUtavo = discovery.DiscoverCapabilitiesAsync(
            "utavo",
            explicitAbsoluteExePath: utavoExe,
            forceRefresh: true,
            cancellationToken: ct,
            untrustedRootsProvider: () => liveUntrustedRoots);
        await Task.Delay(30, ct);

        // Project/context changes while utavo refresh is pending: workspaceRoot is now untrusted!
        Volatile.Write(ref liveUntrustedRoots, [workspaceRoot]);
        releaseSlots.TrySetResult();

        await Task.WhenAll(blocker1, blocker2, blocker3);
        DiscoveredProviderCapabilities result = await pendingUtavo;

        Assert.Equal(0, utavoInvocations);
        Assert.Null(result.ResolvedExecutablePath);
        Assert.Equal(KnowledgeFreshnessState.Unavailable, result.Freshness);
        Assert.Equal(DiscoveryCompleteness.FailedDiscovery, result.Completeness);
        Assert.Null(discovery.TryGetCachedCapabilities("utavo", utavoExe));
    }

    // -------------------------------------------------------------------------
    // Control C: Equivalent normalized provider identities coalesce into one revalidation operation
    // -------------------------------------------------------------------------
    [Fact]
    public async Task H4_ControlC_EquivalentNormalizedProviderIdentities_CoalesceIntoSingleRevalidation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string dir = Path.Combine(_tempRoot, "ctrl_c_bin");
        Directory.CreateDirectory(dir);
        string canonicalExe = Path.Combine(dir, "utavo.exe");
        await File.WriteAllTextAsync(canonicalExe, "stub", ct);

        string unnormalizedUpperExe = Path.Combine(_tempRoot, "CTRL_C_BIN", "..", "CTRL_C_BIN", "UTAVO.EXE");
        string lowerExe = canonicalExe.ToLowerInvariant();

        var enteredProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int capCalls = 0;

        var asyncRunner = new AsyncStubProcessRunner(async (exe, args, token) =>
        {
            if (args.Contains("--version"))
                return new SubprocessResult(0, "UTAVO version 1.4.1", string.Empty, 1, false, false, false);
            Interlocked.Increment(ref capCalls);
            enteredProbe.TrySetResult();
            await releaseProbe.Task.WaitAsync(token);
            return new SubprocessResult(
                0,
                """{"version":"1.4.1","commands":[{"name":"doctor","summary":"ok"}]}""",
                string.Empty,
                2,
                false,
                false,
                false);
        });

        var discovery = new ProviderKnowledgeDiscoveryService(asyncRunner, explicitlyApprovedProbeRoots: [_tempRoot]);

        Task<DiscoveredProviderCapabilities>? t1 = discovery.ScheduleBackgroundCapabilityReverify("UTAVO", unnormalizedUpperExe, cancellationToken: ct);
        Task<DiscoveredProviderCapabilities>? t2 = discovery.ScheduleBackgroundCapabilityReverify("utavo", lowerExe, cancellationToken: ct);

        Assert.NotNull(t1);
        Assert.NotNull(t2);
        Assert.Same(t1, t2);
        Assert.Equal(1, discovery.InFlightReverifyCount);

        await enteredProbe.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        releaseProbe.TrySetResult();

        DiscoveredProviderCapabilities r1 = await t1!;
        DiscoveredProviderCapabilities r2 = await t2!;
        Assert.Equal(1, capCalls);
        Assert.Equal(DiscoveryCompleteness.PartialDiscovery, r1.Completeness);
        Assert.Equal(DiscoveryCompleteness.PartialDiscovery, r2.Completeness);
        Assert.Equal(KnowledgeFreshnessState.Verified, r1.Freshness);
        Assert.Equal(0, discovery.InFlightReverifyCount);
    }

    // -------------------------------------------------------------------------
    // Control D: Different executable identities remain independent
    // -------------------------------------------------------------------------
    [Fact]
    public async Task H4_ControlD_DifferentExecutableIdentities_RemainIndependent()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string dirA = Path.Combine(_tempRoot, "ctrl_d_a");
        string dirB = Path.Combine(_tempRoot, "ctrl_d_b");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        string exeA = Path.Combine(dirA, "utavo.exe");
        string exeB = Path.Combine(dirB, "utavo.exe");
        await File.WriteAllTextAsync(exeA, "stub-a", ct);
        await File.WriteAllTextAsync(exeB, "stub-b-different-size", ct);

        var invokedPaths = new System.Collections.Concurrent.ConcurrentBag<string>();
        int capCalls = 0;

        var asyncRunner = new AsyncStubProcessRunner(async (exe, args, token) =>
        {
            await Task.Yield();
            if (args.Contains("--version"))
                return new SubprocessResult(0, "UTAVO version 1.4.1", string.Empty, 1, false, false, false);
            Interlocked.Increment(ref capCalls);
            invokedPaths.Add(exe);
            return new SubprocessResult(
                0,
                """{"version":"1.4.1","commands":[{"name":"doctor","summary":"ok"}]}""",
                string.Empty,
                2,
                false,
                false,
                false);
        });

        var discovery = new ProviderKnowledgeDiscoveryService(asyncRunner, explicitlyApprovedProbeRoots: [_tempRoot]);

        Task<DiscoveredProviderCapabilities>? tA = discovery.ScheduleBackgroundCapabilityReverify("utavo", exeA, cancellationToken: ct);
        Task<DiscoveredProviderCapabilities>? tB = discovery.ScheduleBackgroundCapabilityReverify("utavo", exeB, cancellationToken: ct);

        Assert.NotNull(tA);
        Assert.NotNull(tB);
        Assert.NotSame(tA, tB);

        await Task.WhenAll(tA!, tB!);
        Assert.Equal(2, capCalls);
        Assert.Contains(invokedPaths, p => string.Equals(p, Path.GetFullPath(exeA), StringComparison.OrdinalIgnoreCase));
        Assert.Contains(invokedPaths, p => string.Equals(p, Path.GetFullPath(exeB), StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, discovery.InFlightReverifyCount);
    }

    // -------------------------------------------------------------------------
    // Control E: Failed or cancelled revalidation does not permanently poison coalescing state
    // -------------------------------------------------------------------------
    [Fact]
    public async Task H4_ControlE_FailedOrCancelledRevalidation_DoesNotPoisonCoalescingState()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string dir = Path.Combine(_tempRoot, "ctrl_e_bin");
        Directory.CreateDirectory(dir);
        string exe = Path.Combine(dir, "utavo.exe");
        await File.WriteAllTextAsync(exe, "stub", ct);

        int mode = 0; // 0 = throw OperationCanceledException, 1 = nonzero failure, 2 = success
        int capCalls = 0;

        var asyncRunner = new AsyncStubProcessRunner((targetExe, args, token) =>
        {
            int m = Volatile.Read(ref mode);
            if (m == 0)
                return Task.FromCanceled<SubprocessResult>(new CancellationToken(canceled: true));
            if (args.Contains("--version"))
                return Task.FromResult(new SubprocessResult(0, "UTAVO version 1.4.1", string.Empty, 1, false, false, false));
            Interlocked.Increment(ref capCalls);
            if (m == 1)
                return Task.FromResult(new SubprocessResult(2, string.Empty, "boom", 2, false, false, false));
            return Task.FromResult(new SubprocessResult(
                0,
                """{"version":"1.4.1","commands":[{"name":"doctor","summary":"recovered"}]}""",
                string.Empty,
                2,
                false,
                false,
                false));
        });

        var discovery = new ProviderKnowledgeDiscoveryService(asyncRunner, explicitlyApprovedProbeRoots: [_tempRoot]);

        // 1) Cancelled revalidation must clean up _inFlightReverifies
        Task<DiscoveredProviderCapabilities>? cancelledTask = discovery.ScheduleBackgroundCapabilityReverify("utavo", exe, cancellationToken: ct);
        Assert.NotNull(cancelledTask);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cancelledTask!);
        Assert.Equal(0, discovery.InFlightReverifyCount);

        // 2) Failed revalidation must clean up _inFlightReverifies and never poison cache
        Volatile.Write(ref mode, 1);
        Task<DiscoveredProviderCapabilities>? failedTask = discovery.ScheduleBackgroundCapabilityReverify("utavo", exe, cancellationToken: ct);
        Assert.NotNull(failedTask);
        DiscoveredProviderCapabilities failedRes = await failedTask!;
        Assert.Equal(DiscoveryCompleteness.FailedDiscovery, failedRes.Completeness);
        Assert.Equal(0, discovery.InFlightReverifyCount);
        Assert.Equal(0, discovery.CapabilityCacheCount);

        // 3) Subsequent valid revalidation must run cleanly and succeed
        Volatile.Write(ref mode, 2);
        Task<DiscoveredProviderCapabilities>? okTask = discovery.ScheduleBackgroundCapabilityReverify("utavo", exe, cancellationToken: ct);
        Assert.NotNull(okTask);
        DiscoveredProviderCapabilities okRes = await okTask!;
        Assert.Equal(DiscoveryCompleteness.PartialDiscovery, okRes.Completeness);
        Assert.Equal(KnowledgeFreshnessState.Verified, okRes.Freshness);
        Assert.Equal(2, capCalls);
        Assert.Equal(0, discovery.InFlightReverifyCount);
        Assert.Equal(1, discovery.CapabilityCacheCount);
    }

    private sealed class AsyncStubProcessRunner : IProcessRunner
    {
        private readonly Func<string, IReadOnlyList<string>, CancellationToken, Task<SubprocessResult>> _handler;

        public AsyncStubProcessRunner(Func<string, IReadOnlyList<string>, CancellationToken, Task<SubprocessResult>> handler)
            => _handler = handler;

        public Task<SubprocessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            string? workingDirectory,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => _handler(fileName, arguments, cancellationToken);

        public Task<SubprocessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            string? workingDirectory,
            TimeSpan timeout,
            IReadOnlyDictionary<string, string?>? environmentOverrides,
            CancellationToken cancellationToken = default)
            => _handler(fileName, arguments, cancellationToken);

        public Task<SubprocessResult> RunBoundedAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            string? workingDirectory,
            TimeSpan timeout,
            IReadOnlyDictionary<string, string?>? environmentOverrides = null,
            int maxOutputBytes = 65536,
            CancellationToken cancellationToken = default)
            => _handler(fileName, arguments, cancellationToken);
    }

    private sealed class StubProcessRunner : IProcessRunner
    {
        private readonly Func<string, IReadOnlyList<string>, SubprocessResult> _handler;

        public StubProcessRunner(Func<string, IReadOnlyList<string>, SubprocessResult> handler)
            => _handler = handler;

        public Task<SubprocessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            string? workingDirectory,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_handler(fileName, arguments));

        public Task<SubprocessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            string? workingDirectory,
            TimeSpan timeout,
            IReadOnlyDictionary<string, string?>? environmentOverrides,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_handler(fileName, arguments));

        public Task<SubprocessResult> RunBoundedAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            string? workingDirectory,
            TimeSpan timeout,
            IReadOnlyDictionary<string, string?>? environmentOverrides = null,
            int maxOutputBytes = 65536,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_handler(fileName, arguments));
    }
}
