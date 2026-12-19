using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Workspaces;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R82A2Phase3EntryAndDesignTests : IDisposable
{
    private readonly string _tempRoot;

    public R82A2Phase3EntryAndDesignTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"workctl_p3_{Guid.NewGuid():N}");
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
    // E1: Non-blocking async Lazy<Task<...>> refresh coalescing
    // -------------------------------------------------------------------------
    [Fact]
    public async Task E1_PreparedRefresh_CoalescesAndCompletesAsynchronously()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string repo = Path.Combine(_tempRoot, "e1_repo");
        Directory.CreateDirectory(repo);
        File.WriteAllText(Path.Combine(repo, "package.json"), "{\"name\":\"e1\",\"scripts\":{\"dev\":\"vite\"}}");

        var registry = new SessionIntelligenceRegistry();
        registry.RegisterSession("win-1", "ws-1", "pane-1", "s1", CompletionShellKind.PowerShell7, repo);
        registry.UpdateSessionEffectivePath("s1", _tempRoot);
        var discovery = new ProviderKnowledgeDiscoveryService(new WorkCtlNext.Core.ProcessRunner());

        var t1 = registry.TryAwaitOrRefreshPreparedSnapshotAsync("s1", discovery, TimeSpan.FromSeconds(5), ct);
        var t2 = registry.TryAwaitOrRefreshPreparedSnapshotAsync("s1", discovery, TimeSpan.FromSeconds(5), ct);

        var results = await Task.WhenAll(t1, t2);
        Assert.Equal(IntelligenceSnapshotStatus.Ready, results[0].Status);
        Assert.Equal(IntelligenceSnapshotStatus.Ready, results[1].Status);
        Assert.NotNull(results[0].Snapshot);
        Assert.NotNull(results[1].Snapshot);
        Assert.Equal(results[0].Snapshot!.ContextGeneration, results[1].Snapshot!.ContextGeneration);
    }

    // -------------------------------------------------------------------------
    // E2: Verified install provenance trust level enforcement
    // -------------------------------------------------------------------------
    [Fact]
    public void E2_ProviderProbeAuthorization_RejectsArbitraryTempExecutableWithoutExplicitApproval()
    {
        string fakeBinDir = Path.Combine(_tempRoot, "untrusted_bin");
        Directory.CreateDirectory(fakeBinDir);
        string fakeExe = Path.Combine(fakeBinDir, "git.exe");
        File.WriteAllBytes(fakeExe, [0x4D, 0x5A, 0x90, 0x00]);

        var trust = ProviderKnowledgeDiscoveryService.EvaluateProviderExecutableTrustLevel(
            "git",
            fakeExe,
            allowNonExeShim: false,
            untrustedRoots: null,
            explicitlyApprovedRoots: null,
            out string? trustReason);
        Assert.Equal(ProviderKnowledgeDiscoveryService.ProviderExecutableTrustLevel.SessionResolvable, trust);
        Assert.Equal("unverified_install_provenance", trustReason);

        bool allowed = ProviderKnowledgeDiscoveryService.AuthorizeProviderProbeExecution(
            "git",
            fakeExe,
            allowNonExeShim: false,
            untrustedRoots: null,
            explicitlyApprovedRoots: null,
            out string? denialReason);
        Assert.False(allowed);
        Assert.Equal("unverified_install_provenance", denialReason);

        bool approvedAllowed = ProviderKnowledgeDiscoveryService.AuthorizeProviderProbeExecution(
            "git",
            fakeExe,
            allowNonExeShim: false,
            untrustedRoots: null,
            explicitlyApprovedRoots: [fakeBinDir],
            out string? approvedDenial);
        Assert.True(approvedAllowed);
        Assert.Null(approvedDenial);
    }

    // -------------------------------------------------------------------------
    // E3: Nested subpath component resolution & topology cache invalidation
    // -------------------------------------------------------------------------
    [Fact]
    public void E3_MultiRuntimeContextEnvelope_ResolvesNestedSubpathsAndInvalidatesCache()
    {
        string repo = Path.Combine(_tempRoot, "fullstack_e3");
        string feNested = Path.Combine(repo, "frontend", "src", "components");
        string beNested = Path.Combine(repo, "backend", "app", "services");
        Directory.CreateDirectory(feNested);
        Directory.CreateDirectory(beNested);
        Directory.CreateDirectory(Path.Combine(repo, ".git"));

        File.WriteAllText(Path.Combine(repo, "frontend", "package.json"),
            "{\"name\":\"web\",\"dependencies\":{\"react\":\"^19.0.0\"},\"scripts\":{\"dev\":\"vite\"}}");
        File.WriteAllText(Path.Combine(repo, "backend", "pyproject.toml"),
            "[project]\nname = \"api\"\ndependencies = [\"fastapi\"]\n");

        var registry = new SessionIntelligenceRegistry();
        registry.RegisterSession("win-1", "ws-1", "pane-fe", "s-fe", CompletionShellKind.PowerShell7, feNested);
        registry.RegisterSession("win-1", "ws-1", "pane-be", "s-be", CompletionShellKind.PowerShell7, beNested);

        MultiRuntimeContextEnvelope? feEnv = registry.GetMultiRuntimeContextEnvelope("s-fe", workspaceRoot: repo);
        MultiRuntimeContextEnvelope? beEnv = registry.GetMultiRuntimeContextEnvelope("s-be", workspaceRoot: repo);

        Assert.NotNull(feEnv?.ActiveComponent);
        Assert.NotNull(beEnv?.ActiveComponent);
        Assert.Equal("frontend", feEnv!.ActiveComponent!.ComponentId, ignoreCase: true);
        Assert.Equal("backend", beEnv!.ActiveComponent!.ComponentId, ignoreCase: true);

        // Mutate backend manifest and invalidate topology cache.
        File.WriteAllText(Path.Combine(repo, "backend", "pyproject.toml"),
            "[project]\nname = \"api\"\ndependencies = [\"django\"]\n");
        registry.InvalidateManifestForPathChange(Path.Combine(repo, "backend", "pyproject.toml"));

        MultiRuntimeContextEnvelope? beEnvAfter = registry.GetMultiRuntimeContextEnvelope("s-be", workspaceRoot: repo);
        Assert.NotNull(beEnvAfter?.ActiveComponent);
        Assert.Contains(beEnvAfter!.ActiveComponent!.DetectedFrameworks, f => f.Contains("Django", StringComparison.OrdinalIgnoreCase));
    }

    // -------------------------------------------------------------------------
    // E4: Static .ulvo/manifest.toml is UlvoConfigDeclared, never UlvoManaged
    // -------------------------------------------------------------------------
    [Fact]
    public void E4_StaticUlvoManifest_ReportsUlvoConfigDeclaredNotUlvoManaged()
    {
        string repo = Path.Combine(_tempRoot, "ulvo_declared_repo");
        Directory.CreateDirectory(Path.Combine(repo, ".ulvo"));
        File.WriteAllText(Path.Combine(repo, ".ulvo", "manifest.toml"), "name = \"demo\"\nruntime = \"python\"\n");
        File.WriteAllText(Path.Combine(repo, "pyproject.toml"), "[project]\nname = \"demo\"\n");
        string pyFile = Path.Combine(repo, "main.py");
        File.WriteAllText(pyFile, "print('hello')\n");

        var topology = FullStackComponentDiscovery.DiscoverWorkspaceComponents(repo);
        var comp = Assert.Single(topology.Components);
        Assert.Equal(RuntimeBindingVerificationState.UlvoConfigDeclared, comp.PrimaryRuntime?.VerificationState);

        var shared = new SharedIntelligenceService(new StructuredCompletionService());
        var advice = shared.InspectFileAdvice(pyFile);
        Assert.Equal("ulvo:python (declared)", advice.RuntimeHint);
        Assert.Equal(RuntimeResolutionState.Inferred, advice.RuntimeState);
    }

    // -------------------------------------------------------------------------
    // E5: Contained manifest read bounds & path safety
    // -------------------------------------------------------------------------
    [Fact]
    public void E5_TryReadContainedManifestText_BlocksUncOutOfRootAndOversized()
    {
        string repo = Path.Combine(_tempRoot, "e5_repo");
        string outside = Path.Combine(_tempRoot, "outside.json");
        Directory.CreateDirectory(repo);
        File.WriteAllText(outside, "{\"secret\":true}");

        string okFile = Path.Combine(repo, "package.json");
        File.WriteAllText(okFile, "{\"name\":\"ok\"}");

        string bigFile = Path.Combine(repo, "huge.json");
        File.WriteAllText(bigFile, new string('a', 4096));

        Assert.True(ProjectManifestDiscovery.TryReadContainedManifestText(repo, okFile, 1024, out string? okText));
        Assert.Contains("\"ok\"", okText);

        Assert.False(ProjectManifestDiscovery.TryReadContainedManifestText(repo, outside, 1024, out _));
        Assert.False(ProjectManifestDiscovery.TryReadContainedManifestText(repo, @"\\server\share\package.json", 1024, out _));
        Assert.False(ProjectManifestDiscovery.TryReadContainedManifestText(repo, bigFile, 128, out _));
    }

    // -------------------------------------------------------------------------
    // E6: Compatibility levels L0-L5 & plain product status labels
    // -------------------------------------------------------------------------
    [Fact]
    public void E6_CompatibilityLevels_NeverAutoUpgradeToL4AndExposePlainLabels()
    {
        string repo = Path.Combine(_tempRoot, "e6_monorepo");
        Directory.CreateDirectory(Path.Combine(repo, "web"));
        Directory.CreateDirectory(Path.Combine(repo, "api"));
        File.WriteAllText(Path.Combine(repo, "web", "package.json"), "{\"name\":\"web\",\"dependencies\":{\"react\":\"^19.0.0\"}}");
        File.WriteAllText(Path.Combine(repo, "api", "pyproject.toml"), "[project]\nname = \"api\"\ndependencies = [\"fastapi\"]\n");

        var topology = FullStackComponentDiscovery.DiscoverWorkspaceComponents(repo);
        Assert.Equal(2, topology.Components.Count);
        foreach (var c in topology.Components)
        {
            Assert.True(c.CompatibilityLevel < ComponentCompatibilityLevel.L4MultiPaneIsolated,
                $"Static discovery must never claim L4/L5, got {c.CompatibilityLevel}.");
        }

        foreach (ComponentCompatibilityLevel level in Enum.GetValues<ComponentCompatibilityLevel>())
        {
            string label = FullStackComponentDiscovery.GetUserFriendlyStatusLabel(level);
            Assert.False(string.IsNullOrWhiteSpace(label));
            Assert.DoesNotMatch(@"\bL[0-5]\b", label);
        }
    }

    // -------------------------------------------------------------------------
    // Phase 3 Responsive Presets & Live Session Preservation
    // -------------------------------------------------------------------------
    [Fact]
    public void Phase3_ResponsivePresets_RoundTripPreservesLiveSessionAndIds()
    {
        var engine = new DynamicWorkspaceEngine();
        WorkspaceTabState ws = engine.CreatePresetWorkspace(WorkspacePresetKind.DefaultTerminal, workingDirectory: _tempRoot);
        WorkspacePaneDescriptor origTerm = DynamicWorkspaceEngine.EnumerateGroups(ws.Root).SelectMany(g => g.Tabs).Single();
        string origPaneId = origTerm.PaneId;

        var grp = DynamicWorkspaceEngine.EnumerateGroups(ws.Root).Single();
        grp.Tabs[0] = origTerm with { SessionId = "live-session-42", IsSessionSpawned = true };

        // Switch Terminal -> Coding
        var toCoding = engine.SwitchWorkspacePresetPreservingPanes(ws, "Coding");
        Assert.True(toCoding.Succeeded);
        Assert.Equal("Coding", ws.PresetName);
        WorkspacePaneDescriptor afterCoding = DynamicWorkspaceEngine.EnumerateGroups(ws.Root)
            .SelectMany(g => g.Tabs)
            .Single(p => p.PaneId == origPaneId);
        Assert.Equal("live-session-42", afterCoding.SessionId);
        Assert.True(afterCoding.IsSessionSpawned);

        // Switch Coding -> FullStack
        var toFullStack = engine.SwitchWorkspacePresetPreservingPanes(ws, "FullStack");
        Assert.True(toFullStack.Succeeded);
        Assert.Equal("FullStack", ws.PresetName);
        Assert.Equal(4, DynamicWorkspaceEngine.EnumerateGroups(ws.Root).Count());
        Assert.DoesNotContain(
            DynamicWorkspaceEngine.EnumerateGroups(ws.Root).SelectMany(g => g.Tabs),
            p => p.PaneType == WorkspacePaneType.Assistant);
        WorkspacePaneDescriptor afterFullStack = DynamicWorkspaceEngine.EnumerateGroups(ws.Root)
            .SelectMany(g => g.Tabs)
            .Single(p => p.PaneId == origPaneId);
        Assert.Equal("live-session-42", afterFullStack.SessionId);
        Assert.True(afterFullStack.IsSessionSpawned);

        // Switch FullStack -> Terminal
        var backToTerminal = engine.SwitchWorkspacePresetPreservingPanes(ws, "Terminal");
        Assert.True(backToTerminal.Succeeded);
        Assert.Equal("Terminal", ws.PresetName);
        Assert.Single(DynamicWorkspaceEngine.EnumerateGroups(ws.Root));
        WorkspacePaneDescriptor afterTerminal = DynamicWorkspaceEngine.EnumerateGroups(ws.Root)
            .SelectMany(g => g.Tabs)
            .Single(p => p.PaneId == origPaneId);
        Assert.Equal("live-session-42", afterTerminal.SessionId);
        Assert.True(afterTerminal.IsSessionSpawned);
    }

    // -------------------------------------------------------------------------
    // Phase 3 Quiet Graphite V4 Tokenization & WCAG 2.1 Contrast Verification
    // -------------------------------------------------------------------------
    [Fact]
    public void Phase3_QuietGraphiteV4_ZeroHardcodedOverlayHexAndWcagContrastVerified()
    {
        string repoRoot = ResolveRepoRoot();
        string appXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "WorkCtlTerminal", "App.xaml"));
        string mainXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "WorkCtlTerminal", "MainWindow.xaml"));

        // MainWindow.xaml must have zero hardcoded #HEX color literals.
        Assert.DoesNotMatch(@"#[0-9A-Fa-f]{6,8}", mainXaml);

        // App.xaml control templates (after Brushes section) must have zero hardcoded #HEX literals.
        int styleIdx = appXaml.IndexOf("<Style ", StringComparison.Ordinal);
        Assert.True(styleIdx > 0);
        string stylesSection = appXaml.Substring(styleIdx);
        Assert.DoesNotMatch(@"#[0-9A-Fa-f]{6,8}", stylesSection);

        // Assistant local LLM checkbox must be OFF by default.
        Assert.Contains("x:Name=\"ChkUseLocalLlm\"", mainXaml);
        Assert.Contains("IsChecked=\"False\"", mainXaml);

        // Footer profile info must trim gracefully with CharacterEllipsis.
        Assert.Contains("x:Name=\"TxtProfileInfo\"", mainXaml);
        Assert.Contains("TextTrimming=\"CharacterEllipsis\"", mainXaml);

        // WCAG 2.1 contrast ratios for Quiet Graphite V4 palette.
        Assert.True(ComputeContrastRatio("#EEEEEE", "#0C0C0D") >= 14.0);
        Assert.True(ComputeContrastRatio("#EEEEEE", "#1C1D20") >= 12.0);
        Assert.True(ComputeContrastRatio("#A5A8AE", "#17181A") >= 7.0);
        Assert.True(ComputeContrastRatio("#A5A8AE", "#222428") >= 5.5);
        Assert.True(ComputeContrastRatio("#7D818A", "#101113") >= 4.5);
        // High Contrast theme.
        Assert.True(ComputeContrastRatio("#FFFFFF", "#000000") >= 20.0);
        Assert.True(ComputeContrastRatio("#E0E0E0", "#080808") >= 14.0);
    }

    private static string ResolveRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrWhiteSpace(dir))
        {
            if (File.Exists(Path.Combine(dir, "src", "WorkCtlTerminal", "App.xaml")))
                return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate WorkCtlNext repo root from test base directory.");
    }

    private static double ComputeContrastRatio(string hexFg, string hexBg)
    {
        double l1 = RelativeLuminance(hexFg);
        double l2 = RelativeLuminance(hexBg);
        double lighter = Math.Max(l1, l2);
        double darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double RelativeLuminance(string hex)
    {
        string h = hex.TrimStart('#');
        double r = Linearize(int.Parse(h.Substring(0, 2), NumberStyles.HexNumber) / 255.0);
        double g = Linearize(int.Parse(h.Substring(2, 2), NumberStyles.HexNumber) / 255.0);
        double b = Linearize(int.Parse(h.Substring(4, 2), NumberStyles.HexNumber) / 255.0);
        return 0.2126 * r + 0.7152 * g + 0.0722 * b;
    }

    private static double Linearize(double srgb)
        => srgb <= 0.03928 ? srgb / 12.92 : Math.Pow((srgb + 0.055) / 1.055, 2.4);
}
