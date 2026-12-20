using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R82A2Phase31CorrectionTests : IDisposable
{
    private readonly string _tempRoot;

    public R82A2Phase31CorrectionTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"workctl_p31_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    // -------------------------------------------------------------------------
    // Sec 10: Session Runtime Cache Isolation
    // -------------------------------------------------------------------------
    [Fact]
    public void Sec10_SessionRuntimeCacheIsolation_DifferentSessionsDoNotLeakRuntimeOrUlvoBinding()
    {
        string repoRoot = Path.Combine(_tempRoot, "sec10_repo");
        string backendDir = Path.Combine(repoRoot, "backend");
        Directory.CreateDirectory(backendDir);
        File.WriteAllText(Path.Combine(backendDir, "pyproject.toml"), "[project]\nname = \"api\"\n");
        Directory.CreateDirectory(Path.Combine(backendDir, ".ulvo"));
        File.WriteAllText(Path.Combine(backendDir, ".ulvo", "manifest.toml"), "name = \"api\"\nruntime = \"python\"\n");

        var registry = new SessionIntelligenceRegistry();
        string sessionA = "sec10-pane-a";
        string sessionB = "sec10-pane-b";

        registry.RegisterSession(
            "win-1", "ws-1", "pane-a", sessionA, CompletionShellKind.PowerShell7,
            backendDir,
            runtimeBinding: new SessionRuntimeBinding("python", "3.12.0", "ulvo", RuntimeResolutionState.Resolved, true, "ulvo exec --"));

        registry.RegisterSession(
            "win-1", "ws-1", "pane-b", sessionB, CompletionShellKind.PowerShell7,
            backendDir,
            runtimeBinding: new SessionRuntimeBinding(null, null, null, RuntimeResolutionState.Unknown, false, null));

        MultiRuntimeContextEnvelope? envA = registry.GetMultiRuntimeContextEnvelope(sessionA, workspaceRoot: repoRoot, allowSynchronousScan: true);
        MultiRuntimeContextEnvelope? envB = registry.GetMultiRuntimeContextEnvelope(sessionB, workspaceRoot: repoRoot, allowSynchronousScan: true);

        Assert.NotNull(envA?.ActiveComponent);
        Assert.NotNull(envB?.ActiveComponent);

        Assert.Equal(RuntimeBindingVerificationState.UlvoManaged, envA!.ActiveComponent!.PrimaryRuntime?.VerificationState);
        Assert.Equal(RuntimeBindingVerificationState.UlvoConfigDeclared, envB!.ActiveComponent!.PrimaryRuntime?.VerificationState);
    }

    // -------------------------------------------------------------------------
    // Sec 11: Remove UI-Thread Discovery (allowSynchronousScan: false)
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Sec11_UiThreadDiscoveryRemoval_ColdSessionReturnsNonBlockingStatusThenPopulatesAfterBackgroundRefresh()
    {
        string repoRoot = Path.Combine(_tempRoot, "sec11_repo");
        string apiDir = Path.Combine(repoRoot, "api");
        string nestedDir = Path.Combine(apiDir, "src", "handlers");
        Directory.CreateDirectory(Path.Combine(repoRoot, ".git"));
        Directory.CreateDirectory(nestedDir);
        File.WriteAllText(Path.Combine(apiDir, "pyproject.toml"), "[project]\nname = \"api\"\n");

        var registry = new SessionIntelligenceRegistry();
        var discovery = new ProviderKnowledgeDiscoveryService(new ProcessRunner());
        string sessionId = "sec11-ui-session";
        registry.RegisterSession("win-1", "ws-1", "pane-1", sessionId, CompletionShellKind.PowerShell7, nestedDir);
        registry.UpdateSessionEffectivePath(sessionId, _tempRoot);

        // Cold UI-thread call must NOT scan disk synchronously; returns explicit non-blocking status.
        MultiRuntimeContextEnvelope? coldEnv = registry.GetMultiRuntimeContextEnvelope(
            sessionId,
            workspaceRoot: repoRoot,
            allowSynchronousScan: false,
            discoveryForBackgroundRefresh: discovery);

        Assert.NotNull(coldEnv);
        Assert.Null(coldEnv!.ActiveComponent);
        Assert.Equal("Detecting...", coldEnv.ComponentDiscoveryStatus);

        // Background refresh populates ActiveComponent off the UI thread and fires PreparedSnapshotUpdated.
        string? notifiedSession = null;
        registry.PreparedSnapshotUpdated += sid => notifiedSession = sid;

        await registry.RefreshPreparedSnapshotAsync(sessionId, discovery, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(sessionId, notifiedSession);

        MultiRuntimeContextEnvelope? warmEnv = registry.GetMultiRuntimeContextEnvelope(
            sessionId,
            workspaceRoot: repoRoot,
            allowSynchronousScan: false);

        Assert.NotNull(warmEnv?.ActiveComponent);
        Assert.Null(warmEnv!.ComponentDiscoveryStatus);
        Assert.Equal("api", warmEnv.ActiveComponent!.ComponentId, ignoreCase: true);
    }

    // -------------------------------------------------------------------------
    // Sec 12: Bounded Repository Enumeration (Filter-Before-Cap)
    // -------------------------------------------------------------------------
    [Fact]
    public void Sec12_BoundedRepositoryEnumeration_FiltersIgnoredAndHiddenDirsBeforeCap()
    {
        string repoRoot = Path.Combine(_tempRoot, "sec12_repo");
        Directory.CreateDirectory(repoRoot);

        // Create 60 hidden/ignored directories that sort alphabetically BEFORE "z_frontend" and "z_backend".
        for (int i = 0; i < 60; i++)
        {
            string hiddenDir = Path.Combine(repoRoot, $".00_hidden_{i:D3}");
            Directory.CreateDirectory(hiddenDir);
            File.WriteAllText(Path.Combine(hiddenDir, "package.json"), """{"name":"ignored"}""");
        }

        string nodeModules = Path.Combine(repoRoot, "node_modules");
        Directory.CreateDirectory(nodeModules);
        File.WriteAllText(Path.Combine(nodeModules, "package.json"), """{"name":"ignored-nm"}""");

        string frontendDir = Path.Combine(repoRoot, "z_frontend");
        Directory.CreateDirectory(frontendDir);
        File.WriteAllText(Path.Combine(frontendDir, "package.json"), """{"name":"z-web","scripts":{"dev":"vite"}}""");

        string backendDir = Path.Combine(repoRoot, "z_backend");
        Directory.CreateDirectory(backendDir);
        File.WriteAllText(Path.Combine(backendDir, "pyproject.toml"), "[project]\nname = \"z-api\"\n");

        FullStackWorkspaceTopology topology = FullStackComponentDiscovery.DiscoverWorkspaceComponents(
            repoRoot,
            maxDepth: 2,
            maxComponents: 16,
            shell: CompletionShellKind.PowerShell7,
            sessionToolAvailability: null,
            verifiedRuntimeBinding: null,
            maxDirectoriesVisited: 16,
            maxEntriesExaminedPerDir: 256,
            maxSelectedSubdirsPerDir: 8,
            maxElapsedMs: 2000,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(topology.Components, c => c.ComponentId.Equals("z_frontend", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(topology.Components, c => c.ComponentId.Equals("z_backend", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(topology.Components, c => c.ComponentId.StartsWith(".00_hidden_", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(topology.Components, c => c.ComponentId.Equals("node_modules", StringComparison.OrdinalIgnoreCase));
    }

    // -------------------------------------------------------------------------
    // Sec 13: Unified Refresh Coordination & Coalescing
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Sec13_UnifiedSingleFlightRefresh_CoalescesConcurrentCallersAndRecovers()
    {
        string repoRoot = Path.Combine(_tempRoot, "sec13_repo");
        Directory.CreateDirectory(repoRoot);
        File.WriteAllText(Path.Combine(repoRoot, "package.json"), """{"name":"app","scripts":{"dev":"vite"}}""");

        var registry = new SessionIntelligenceRegistry();
        var discovery = new ProviderKnowledgeDiscoveryService(new ProcessRunner());
        string sessionId = "sec13-coalesce";
        registry.RegisterSession("win-1", "ws-1", "pane-1", sessionId, CompletionShellKind.PowerShell7, repoRoot);
        registry.UpdateSessionEffectivePath(sessionId, _tempRoot);

        // Trigger background refresh and multiple concurrent IPC awaiters simultaneously.
        registry.RequestBackgroundPreparedSnapshotRefresh(sessionId, discovery);
        var t1 = registry.TryAwaitOrRefreshPreparedSnapshotAsync(sessionId, discovery, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var t2 = registry.TryAwaitOrRefreshPreparedSnapshotAsync(sessionId, discovery, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var results = await Task.WhenAll(t1, t2);
        Assert.All(results, r => Assert.NotNull(r.Snapshot));

        long invocationsAfterBurst = registry.PreparedRefreshInvocationCount;
        Assert.InRange(invocationsAfterBurst, 1, 2);

        // Subsequent invalidation + refresh must succeed cleanly (verifies exact-entry finally cleanup).
        registry.InvalidateManifestForPathChange(Path.Combine(repoRoot, "package.json"));
        var refreshed = await registry.TryAwaitOrRefreshPreparedSnapshotAsync(sessionId, discovery, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.NotNull(refreshed.Snapshot);
        Assert.True(registry.PreparedRefreshInvocationCount >= invocationsAfterBurst + 1);
    }

    // -------------------------------------------------------------------------
    // Sec 14: Provider Executable Trust (Canonical Path Provenance)
    // -------------------------------------------------------------------------
    [Fact]
    public void Sec14_ProviderExecutableTrust_RejectsUntrustedRootAndUnverifiedPaths()
    {
        string untrustedDir = Path.Combine(_tempRoot, "untrusted_repo");
        Directory.CreateDirectory(untrustedDir);
        string fakeExe = Path.Combine(untrustedDir, "utavo.exe");
        File.WriteAllBytes(fakeExe, [0x4D, 0x5A, 0x90, 0x00]);

        var underUntrusted = ProviderKnowledgeDiscoveryService.EvaluateProviderExecutableTrustLevel(
            "utavo",
            fakeExe,
            allowNonExeShim: false,
            untrustedRoots: [untrustedDir],
            explicitlyApprovedRoots: null,
            out string? denial1);

        Assert.Equal(ProviderKnowledgeDiscoveryService.ProviderExecutableTrustLevel.Untrusted, underUntrusted);
        Assert.False(string.IsNullOrWhiteSpace(denial1));

        // Even without passing untrustedRoots, temp path is NOT a verified install provenance path -> probe denied.
        bool allowed = ProviderKnowledgeDiscoveryService.AuthorizeProviderProbeExecution(
            "utavo",
            fakeExe,
            allowNonExeShim: false,
            untrustedRoots: null,
            explicitlyApprovedRoots: null,
            out string? denial2);

        Assert.False(allowed);
        Assert.Equal("unverified_install_provenance", denial2);
    }

    // -------------------------------------------------------------------------
    // Sec 15: Manifest Containment (Handle-Verified Canonical Path + Byte Cap)
    // -------------------------------------------------------------------------
    [Fact]
    public void Sec15_ManifestContainment_ValidatesContainedFile_EnforcesByteCap_AndRejectsEscapingJunction()
    {
        string workspaceRoot = Path.Combine(_tempRoot, "sec15_ws");
        string outsideRoot = Path.Combine(_tempRoot, "sec15_outside");
        Directory.CreateDirectory(workspaceRoot);
        Directory.CreateDirectory(outsideRoot);

        // (a) Valid contained manifest
        string validFile = Path.Combine(workspaceRoot, "package.json");
        File.WriteAllText(validFile, """{"name":"ok"}""");
        bool ok = ProjectManifestDiscovery.TryReadContainedManifestBytes(workspaceRoot, validFile, maxBytes: 1024, out byte[]? bytes);
        Assert.True(ok);
        Assert.NotNull(bytes);
        Assert.NotEmpty(bytes!);

        // (b) Strict byte cap enforcement
        string oversizedFile = Path.Combine(workspaceRoot, "huge.json");
        File.WriteAllText(oversizedFile, new string('x', 2048));
        bool overOk = ProjectManifestDiscovery.TryReadContainedManifestBytes(workspaceRoot, oversizedFile, maxBytes: 512, out byte[]? overBytes);
        Assert.False(overOk);
        Assert.Null(overBytes);

        // (c) Escaping directory junction pointing outside workspaceRoot
        File.WriteAllText(Path.Combine(outsideRoot, "secret.json"), """{"secret":"outside"}""");
        string junctionPath = Path.Combine(workspaceRoot, "linked_outside");
        try
        {
            Directory.CreateSymbolicLink(junctionPath, outsideRoot);
        }
        catch
        {
            // Fall back to NTFS junction via cmd mklink /J (works without elevation on Windows).
            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{outsideRoot}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            proc?.WaitForExit(3000);
        }

        if (Directory.Exists(junctionPath))
        {
            string escapingFile = Path.Combine(junctionPath, "secret.json");
            bool escapedOk = ProjectManifestDiscovery.TryReadContainedManifestBytes(workspaceRoot, escapingFile, maxBytes: 1024, out byte[]? escapedBytes);
            Assert.False(escapedOk);
            Assert.Null(escapedBytes);
        }
    }

    // -------------------------------------------------------------------------
    // Sec 16: Exact Case-Sensitive npm Script Identity
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Sec16_CaseSensitiveNpmScriptIdentity_PreservesDevDevDEV_WithCaseInsensitivePrefixSearch()
    {
        string repoRoot = Path.Combine(_tempRoot, "sec16_npm");
        Directory.CreateDirectory(repoRoot);
        File.WriteAllText(
            Path.Combine(repoRoot, "package.json"),
            """
            {
              "name": "case-test",
              "scripts": {
                "dev": "vite",
                "Dev": "vite --mode staging",
                "DEV": "vite --mode prod"
              }
            }
            """);

        var factsCache = new WorkspaceFactsCache();
        SessionWorkspaceFacts facts = factsCache.GetOrScan(repoRoot, TestContext.Current.CancellationToken);

        Assert.Contains("dev", facts.DeclaredActions, StringComparer.Ordinal);
        Assert.Contains("Dev", facts.DeclaredActions, StringComparer.Ordinal);
        Assert.Contains("DEV", facts.DeclaredActions, StringComparer.Ordinal);

        var registry = new SessionIntelligenceRegistry();
        var discovery = new ProviderKnowledgeDiscoveryService(new ProcessRunner());
        string sessionId = "sec16-session";
        registry.RegisterSession("win-1", "ws-1", "pane-1", sessionId, CompletionShellKind.PowerShell7, repoRoot);
        registry.UpdateSessionEffectivePath(sessionId, _tempRoot);
        PreparedCompletionSnapshot? prepared = await registry.RefreshPreparedSnapshotAsync(sessionId, discovery, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(prepared);
        Assert.True(registry.TryGetSnapshot(sessionId, out SessionIntelligenceContextSnapshot? ctxSnapshot));

        var capNames = prepared.ProjectManifest.Capabilities.Select(c => c.ActionName).ToList();
        Assert.Contains("dev", capNames, StringComparer.Ordinal);
        Assert.Contains("Dev", capNames, StringComparer.Ordinal);
        Assert.Contains("DEV", capNames, StringComparer.Ordinal);

        var completionService = new StructuredCompletionService();
        var response = completionService.Complete(
            new StructuredCompletionRequest(
                "npm run d",
                9,
                CompletionShellKind.PowerShell7,
                SessionId: sessionId,
                TerminalCwd: repoRoot,
                WorkspaceFacts: facts));

        var scriptTexts = response.Candidates
            .Select(c => c.InsertText)
            .ToList();

        Assert.Contains("dev", scriptTexts, StringComparer.Ordinal);
        Assert.Contains("Dev", scriptTexts, StringComparer.Ordinal);
        Assert.Contains("DEV", scriptTexts, StringComparer.Ordinal);
    }

    // -------------------------------------------------------------------------
    // Sec 17: Truthful Per-Pane Diagnostics (No ActiveSessionCount Proxy)
    // -------------------------------------------------------------------------
    [Fact]
    public void Sec17_TruthfulPerPaneDiagnostics_IsolatesPerSessionIntegrationAndLiveQueryState()
    {
        var registry = new SessionIntelligenceRegistry();
        string sessionA = "sec17-pane-a";
        string sessionB = "sec17-pane-b";

        registry.RegisterSession("win-1", "ws-1", "pane-a", sessionA, CompletionShellKind.PowerShell7, _tempRoot);
        registry.RegisterSession("win-1", "ws-1", "pane-b", sessionB, CompletionShellKind.PowerShell7, _tempRoot);

        registry.MarkSessionIntegrationInjected(sessionA);
        registry.MarkSessionPredictorRegistered(sessionA);
        registry.RecordLiveQueryVerified(sessionA);

        Assert.Equal(2, registry.ActiveSessionCount);

        SessionDiagnosticsState stateA = registry.GetSessionDiagnosticsState(sessionA);
        SessionDiagnosticsState stateB = registry.GetSessionDiagnosticsState(sessionB);

        Assert.True(stateA.IntegrationScriptInjected);
        Assert.True(stateA.PredictorRegistered);
        Assert.True(stateA.LiveQueryVerified);

        Assert.False(stateB.IntegrationScriptInjected);
        Assert.False(stateB.PredictorRegistered);
        Assert.False(stateB.LiveQueryVerified);
    }

    // -------------------------------------------------------------------------
    // Sec 33: WCAG 2.1 AA Contrast Verification for Quiet Graphite V4 TextMuted (#9DA3AE)
    // -------------------------------------------------------------------------
    [Fact]
    public void Sec33_QuietGraphiteV4_TextMuted9DA3AE_MeetsWcag21AAOnAllSurfaces()
    {
        string[] graphiteSurfaces =
        [
            "#0C0C0D", // SurfaceTerminal
            "#101113", // SurfaceWindow / SurfaceEditor
            "#17181A", // SurfaceNav
            "#1C1D20", // SurfacePanel
            "#222428", // SurfaceControl / SurfaceBadge
            "#26282C", // SurfaceHover
            "#30343A", // SurfaceSelected
        ];

        foreach (string surface in graphiteSurfaces)
        {
            double ratio = ComputeWcagContrastRatio("#9DA3AE", surface);
            Assert.True(ratio >= 4.5, $"Expected WCAG 2.1 AA (>=4.5:1) for #9DA3AE on {surface}, got {ratio:F2}:1");
        }

        // High Contrast TextMuted (#BDBDBD) on #000000 and #1E1E1E
        Assert.True(ComputeWcagContrastRatio("#BDBDBD", "#000000") >= 7.0);
        Assert.True(ComputeWcagContrastRatio("#BDBDBD", "#1E1E1E") >= 7.0);
    }

    // -------------------------------------------------------------------------
    // Phase 3.1 Sec 11 Adjacent Controls (Controls 1-12)
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Sec11_AdjacentControls_RegisteredUnregisteredNonGitWorktreeAndOrdinaryDirectory()
    {
        var ct = TestContext.Current.CancellationToken;
        var discovery = new ProviderKnowledgeDiscoveryService(new ProcessRunner());
        var registry = new SessionIntelligenceRegistry();

        // Control 1: Registered project with nested component CWD remains authoritative
        string regRepo = Path.Combine(_tempRoot, "ctrl1_reg");
        string regNested = Path.Combine(regRepo, "api", "src", "handlers");
        Directory.CreateDirectory(regNested);
        File.WriteAllText(Path.Combine(regRepo, "api", "pyproject.toml"), "[project]\nname = \"api\"\n");
        var regProject = new ProjectSummary("reg-proj", "Registered", "code", regRepo, "active", "active", true, "venv", "none", false, []);
        registry.RegisterSession("w", "ws", "p1", "ctrl1", CompletionShellKind.PowerShell7, regNested, knownProjects: [regProject]);
        registry.UpdateSessionEffectivePath("ctrl1", _tempRoot);
        await registry.RefreshPreparedSnapshotAsync("ctrl1", discovery, cancellationToken: ct);
        var env1 = registry.GetMultiRuntimeContextEnvelope("ctrl1", allowSynchronousScan: false);
        Assert.Equal("api", env1?.ActiveComponent?.ComponentId, ignoreCase: true);
        Assert.Equal("reg-proj", env1?.AssignedProjectId);

        // Control 3: Unregistered non-Git project with supported manifest
        string nonGitRoot = Path.Combine(_tempRoot, "ctrl3_nongit");
        string nonGitNested = Path.Combine(nonGitRoot, "src", "routes");
        Directory.CreateDirectory(nonGitNested);
        File.WriteAllText(Path.Combine(nonGitRoot, "package.json"), "{\"name\":\"web-app\",\"scripts\":{\"dev\":\"vite\"}}");
        registry.RegisterSession("w", "ws", "p3", "ctrl3", CompletionShellKind.PowerShell7, nonGitNested);
        registry.UpdateSessionEffectivePath("ctrl3", _tempRoot);
        await registry.RefreshPreparedSnapshotAsync("ctrl3", discovery, cancellationToken: ct);
        var env3 = registry.GetMultiRuntimeContextEnvelope("ctrl3", allowSynchronousScan: false);
        Assert.NotNull(env3?.ActiveComponent);
        Assert.Null(env3!.AssignedProjectId);
        Assert.Equal("node", env3.ActiveComponent!.PrimaryEcosystem, ignoreCase: true);

        // Control 4: Ordinary directory without project markers stays conservative (L0Generic, no owning project)
        string plainDir = Path.Combine(_tempRoot, "ctrl4_ordinary", "sub");
        Directory.CreateDirectory(plainDir);
        registry.RegisterSession("w", "ws", "p4", "ctrl4", CompletionShellKind.PowerShell7, plainDir);
        registry.UpdateSessionEffectivePath("ctrl4", _tempRoot);
        await registry.RefreshPreparedSnapshotAsync("ctrl4", discovery, cancellationToken: ct);
        var env4 = registry.GetMultiRuntimeContextEnvelope("ctrl4", allowSynchronousScan: false);
        Assert.Null(env4?.AssignedProjectId);
        Assert.Equal(ComponentCompatibilityLevel.L0Generic, env4?.ActiveComponent?.CompatibilityLevel);

        // Control 5: Nested repository / submodule stays contained in inner repo
        string outerRepo = Path.Combine(_tempRoot, "ctrl5_outer");
        string innerRepo = Path.Combine(outerRepo, "libs", "submod");
        string innerNested = Path.Combine(innerRepo, "svc", "handlers");
        Directory.CreateDirectory(Path.Combine(outerRepo, ".git"));
        Directory.CreateDirectory(Path.Combine(innerRepo, ".git"));
        Directory.CreateDirectory(innerNested);
        File.WriteAllText(Path.Combine(outerRepo, "package.json"), "{\"name\":\"outer\"}");
        File.WriteAllText(Path.Combine(innerRepo, "svc", "pyproject.toml"), "[project]\nname = \"svc\"\n");
        registry.RegisterSession("w", "ws", "p5", "ctrl5", CompletionShellKind.PowerShell7, innerNested);
        registry.UpdateSessionEffectivePath("ctrl5", _tempRoot);
        await registry.RefreshPreparedSnapshotAsync("ctrl5", discovery, cancellationToken: ct);
        var env5 = registry.GetMultiRuntimeContextEnvelope("ctrl5", allowSynchronousScan: false);
        Assert.Equal("svc", env5?.ActiveComponent?.ComponentId, ignoreCase: true);
        Assert.Null(env5?.AssignedProjectId);

        // Control 6: Git worktree using a .git file pointing to a real local gitdir
        string mainGitDir = Path.Combine(_tempRoot, "ctrl6_main_git", "worktrees", "wt1");
        Directory.CreateDirectory(mainGitDir);
        string wtRoot = Path.Combine(_tempRoot, "ctrl6_worktree");
        string wtNested = Path.Combine(wtRoot, "backend", "app");
        Directory.CreateDirectory(wtNested);
        File.WriteAllText(Path.Combine(wtRoot, ".git"), $"gitdir: {mainGitDir}\n");
        File.WriteAllText(Path.Combine(wtRoot, "backend", "pyproject.toml"), "[project]\nname = \"backend\"\n");
        registry.RegisterSession("w", "ws", "p6", "ctrl6", CompletionShellKind.PowerShell7, wtNested);
        registry.UpdateSessionEffectivePath("ctrl6", _tempRoot);
        await registry.RefreshPreparedSnapshotAsync("ctrl6", discovery, cancellationToken: ct);
        var env6 = registry.GetMultiRuntimeContextEnvelope("ctrl6", allowSynchronousScan: false);
        Assert.Equal("backend", env6?.ActiveComponent?.ComponentId, ignoreCase: true);
        Assert.Null(env6?.AssignedProjectId);

        // Control 11: Malformed .git file and malformed manifest degrade safely without crashing
        string badRepo = Path.Combine(_tempRoot, "ctrl11_malformed");
        string badNested = Path.Combine(badRepo, "api");
        Directory.CreateDirectory(badNested);
        File.WriteAllText(Path.Combine(badRepo, ".git"), "gitdir: \\\\unc-host\\share\\escape\n");
        File.WriteAllText(Path.Combine(badNested, "package.json"), "{ not valid json !!!");
        registry.RegisterSession("w", "ws", "p11", "ctrl11", CompletionShellKind.PowerShell7, badNested);
        registry.UpdateSessionEffectivePath("ctrl11", _tempRoot);
        await registry.RefreshPreparedSnapshotAsync("ctrl11", discovery, cancellationToken: ct);
        var env11 = registry.GetMultiRuntimeContextEnvelope("ctrl11", allowSynchronousScan: false);
        Assert.NotNull(env11);
        Assert.Null(env11!.AssignedProjectId);
    }

    [Fact]
    public async Task Sec11_AdjacentControls_CwdChangeSessionCloseJunctionEscapeAndPendingCoalescing()
    {
        var ct = TestContext.Current.CancellationToken;
        var discovery = new ProviderKnowledgeDiscoveryService(new ProcessRunner());
        var registry = new SessionIntelligenceRegistry();

        string repo = Path.Combine(_tempRoot, "ctrl_async_repo");
        string apiNested = Path.Combine(repo, "api", "src");
        string webDir = Path.Combine(repo, "web");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        Directory.CreateDirectory(apiNested);
        Directory.CreateDirectory(webDir);
        File.WriteAllText(Path.Combine(repo, "api", "pyproject.toml"), "[project]\nname = \"api\"\n");
        File.WriteAllText(Path.Combine(webDir, "package.json"), "{\"name\":\"web\"}");

        // Control 8: CWD change while background discovery runs rejects obsolete refresh result
        registry.RegisterSession("w", "ws", "p8", "ctrl8", CompletionShellKind.PowerShell7, apiNested);
        registry.UpdateSessionEffectivePath("ctrl8", _tempRoot);
        var gate8 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<PreparedCompletionSnapshot?> refresh8 = registry.RefreshPreparedSnapshotAsync(
            "ctrl8", discovery,
            beforeCommitHookForTests: async _ => { await gate8.Task; },
            cancellationToken: ct);
        registry.UpdateSessionContext("ctrl8", newCwd: webDir);
        gate8.SetResult();
        PreparedCompletionSnapshot? res8 = await refresh8;
        Assert.Null(res8);

        // Control 9: Session closure before refresh publication rejects obsolete refresh result
        registry.RegisterSession("w", "ws", "p9", "ctrl9", CompletionShellKind.PowerShell7, apiNested);
        registry.UpdateSessionEffectivePath("ctrl9", _tempRoot);
        var gate9 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<PreparedCompletionSnapshot?> refresh9 = registry.RefreshPreparedSnapshotAsync(
            "ctrl9", discovery,
            beforeCommitHookForTests: async _ => { await gate9.Task; },
            cancellationToken: ct);
        registry.UnregisterSession("ctrl9");
        gate9.SetResult();
        PreparedCompletionSnapshot? res9 = await refresh9;
        Assert.Null(res9);

        // Control 10: Junction / reparse-point boundary escape is rejected
        string outsideTarget = Path.Combine(_tempRoot, "ctrl10_outside");
        Directory.CreateDirectory(outsideTarget);
        File.WriteAllText(Path.Combine(outsideTarget, "pyproject.toml"), "[project]\nname = \"outside\"\n");
        string junctionPath = Path.Combine(repo, "escape_junction");
        bool junctionCreated = false;
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{outsideTarget}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false
            };
            using var p = System.Diagnostics.Process.Start(psi);
            p?.WaitForExit(5000);
            junctionCreated = Directory.Exists(junctionPath);
        }
        catch { }

        if (junctionCreated)
        {
            Assert.Null(FullStackComponentDiscovery.TryResolveVerifiedUnregisteredDiscoveryRoot(junctionPath, ct));
            FullStackWorkspaceTopology topo = FullStackComponentDiscovery.DiscoverWorkspaceComponents(repo);
            Assert.Null(FullStackComponentDiscovery.ResolveComponentForPath(topo, junctionPath));
        }

        // Control 12: Repeated requests while discovery is pending return non-blocking status and coalesce
        registry.RegisterSession("w", "ws", "p12", "ctrl12", CompletionShellKind.PowerShell7, apiNested);
        registry.UpdateSessionEffectivePath("ctrl12", _tempRoot);
        var e12a = registry.GetMultiRuntimeContextEnvelope("ctrl12", allowSynchronousScan: false, discoveryForBackgroundRefresh: discovery);
        var e12b = registry.GetMultiRuntimeContextEnvelope("ctrl12", allowSynchronousScan: false, discoveryForBackgroundRefresh: discovery);
        Assert.Equal("Detecting...", e12a?.ComponentDiscoveryStatus);
        Assert.Equal("Detecting...", e12b?.ComponentDiscoveryStatus);
    }

    private static double ComputeWcagContrastRatio(string hexFg, string hexBg)
    {
        double l1 = RelativeLuminance(hexFg);
        double l2 = RelativeLuminance(hexBg);
        double lighter = Math.Max(l1, l2);
        double darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double RelativeLuminance(string hex)
    {
        string clean = hex.TrimStart('#');
        double r = Linearize(int.Parse(clean.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0);
        double g = Linearize(int.Parse(clean.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0);
        double b = Linearize(int.Parse(clean.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0);
        return 0.2126 * r + 0.7152 * g + 0.0722 * b;
    }

    private static double Linearize(double c)
    {
        return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }
}
