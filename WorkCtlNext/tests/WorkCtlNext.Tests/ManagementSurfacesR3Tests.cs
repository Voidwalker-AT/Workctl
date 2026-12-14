using WorkCtlNext.Core;
using WorkCtlNext.Providers;
using WorkCtlNext.Workspace;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class ManagementSurfacesR3Tests : IDisposable
{
    private readonly string _tempRoot;

    public ManagementSurfacesR3Tests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"workctl_r3_{Guid.NewGuid():N}");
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

    private sealed class StubProcessRunner : IProcessRunner
    {
        public Task<SubprocessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            string? workingDirectory,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            string exe = Path.GetFileName(fileName);
            string joined = string.Join(" ", arguments);
            if (exe.Contains("pwsh", StringComparison.OrdinalIgnoreCase) && joined.Contains("projects", StringComparison.OrdinalIgnoreCase))
            {
                string json = "[{\"id\":\"proj_alpha\",\"name\":\"ProjAlpha\",\"path\":\"proj_alpha\",\"category\":\"Active\",\"status\":\"Active\"}]";
                return Task.FromResult(new SubprocessResult(0, json, string.Empty, 5, false, false, false, null));
            }
            if (exe.Contains("ulvo", StringComparison.OrdinalIgnoreCase) && joined.Contains("status", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new SubprocessResult(0, "{\"version\":\"1.6.3\",\"vault_exists\":true,\"registered_projects\":1}", string.Empty, 4, false, false, false, null));
            }
            if (exe.Contains("utavo", StringComparison.OrdinalIgnoreCase) && joined.Contains("--version", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new SubprocessResult(0, "UTAVO version 1.3.0", string.Empty, 4, false, false, false, null));
            }
            if (exe.Contains("utavo", StringComparison.OrdinalIgnoreCase) && joined.Contains("info", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new SubprocessResult(0, "UTAVO 1.3.0 Ready", string.Empty, 4, false, false, false, null));
            }
            return Task.FromResult(new SubprocessResult(1, string.Empty, "not_stubbed", 2, false, false, false, null));
        }
    }

    [Fact]
    public void ShortcutRegistry_WithR3FilesBindings_HasZeroConflictsAndPreservesTerminalScope()
    {
        Dictionary<string, string> defaults = ShortcutRegistry.CreateDefaultBindings();
        IReadOnlyList<ShortcutConflict> conflicts = ShortcutRegistry.ValidateBindings(defaults);
        Assert.Empty(conflicts);

        Assert.Equal("files.back", ShortcutRegistry.ResolveActionForChord(defaults, "Alt+Left", ShortcutScope.Files, isTextInputFocused: false));
        Assert.Equal("files.forward", ShortcutRegistry.ResolveActionForChord(defaults, "Alt+Right", ShortcutScope.Files, isTextInputFocused: false));
        Assert.Equal("files.address", ShortcutRegistry.ResolveActionForChord(defaults, "Alt+D", ShortcutScope.Files, isTextInputFocused: false));
        Assert.Equal("files.new_folder", ShortcutRegistry.ResolveActionForChord(defaults, "Ctrl+N", ShortcutScope.Files, isTextInputFocused: false));
        Assert.Equal("files.rename", ShortcutRegistry.ResolveActionForChord(defaults, "F2", ShortcutScope.Files, isTextInputFocused: false));
        Assert.Equal("files.toggle_hidden", ShortcutRegistry.ResolveActionForChord(defaults, "Ctrl+H", ShortcutScope.Files, isTextInputFocused: false));

        // Terminal scope must NEVER intercept Files-scoped chords
        Assert.Null(ShortcutRegistry.ResolveActionForChord(defaults, "Alt+Left", ShortcutScope.Terminal, isTextInputFocused: false));
        Assert.Null(ShortcutRegistry.ResolveActionForChord(defaults, "Ctrl+N", ShortcutScope.Terminal, isTextInputFocused: false));
        Assert.Null(ShortcutRegistry.ResolveActionForChord(defaults, "F2", ShortcutScope.Terminal, isTextInputFocused: false));
    }

    [Fact]
    public void SurfaceSelectionState_ClipboardDedupesAndClearsCleanly()
    {
        var state = new SurfaceSelectionState();
        state.SetClipboard([@"E:\a.txt", @"E:\A.TXT", @"E:\b.txt"], SurfaceClipboardMode.Cut);

        Assert.Equal(SurfaceClipboardMode.Cut, state.ClipboardMode);
        Assert.Equal(2, state.ClipboardPaths.Count);

        state.ClearClipboard();
        Assert.Equal(SurfaceClipboardMode.None, state.ClipboardMode);
        Assert.Empty(state.ClipboardPaths);
    }

    [Fact]
    public async Task SharedWorkspaceContextService_ReusesIndexResolvesNestedPathsAndTracksActiveProject()
    {
        string alphaRoot = Path.Combine(_tempRoot, "proj_alpha");
        string nestedFile = Path.Combine(alphaRoot, "src", "app.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(nestedFile)!);
        File.WriteAllText(nestedFile, "// test");

        string fakePwsh = Path.Combine(_tempRoot, "pwsh.exe");
        string fakeWsctl = Path.Combine(_tempRoot, "wsctl.ps1");
        string fakeUlvo = Path.Combine(_tempRoot, "ulvo.exe");
        File.WriteAllText(fakePwsh, "stub");
        File.WriteAllText(fakeWsctl, "stub");
        File.WriteAllText(fakeUlvo, "stub");

        var cfg = new WorkctlPathsConfig(
            WorkspaceRoot: _tempRoot,
            WsctlScriptPath: fakeWsctl,
            PwshExecutable: fakePwsh,
            UlvoExecutable: fakeUlvo,
            WsctlTimeout: TimeSpan.FromSeconds(2),
            UlvoFastTimeout: TimeSpan.FromSeconds(2),
            UlvoEnvTimeout: TimeSpan.FromSeconds(2));

        var indexPath = Path.Combine(_tempRoot, "workspace_index.json");
        var knowledge = new WorkspaceKnowledgeService(new WorkspaceKnowledgeIndexStore(indexPath));
        var runner = new StubProcessRunner();
        using var ctxService = new SharedWorkspaceContextService(
            knowledge,
            new WsctlProvider(runner, cfg),
            new UlvoProvider(runner, cfg),
            new UtavoProvider(runner),
            new GitProvider(cfg, runner));

        var settings = new WorkspaceIntelligenceSettings { ManagedRoots = [_tempRoot] };
        SharedProjectContext ctx = await ctxService.RefreshAsync(settings, _tempRoot, forceRefresh: true, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(ProviderStatus.Available, ctx.Providers.WsctlStatus);
        Assert.Equal(ProviderStatus.Available, ctx.Providers.UlvoStatus);
        Assert.Contains(ctx.Projects, p => p.DisplayName == "ProjAlpha");

        ProjectCardModel? resolved = ctxService.ResolveProjectForPath(nestedFile);
        Assert.NotNull(resolved);
        Assert.Equal("ProjAlpha", resolved!.DisplayName);

        ctxService.SelectProject("ProjAlpha");
        Assert.Equal("ProjAlpha", ctxService.CurrentContext.ActiveProject?.DisplayName);
    }

    [Fact]
    public void FileSystemService_SafeOpsCreateRenameCopyMoveAndRespectProtectedRoot()
    {
        var cfg = new WorkctlPathsConfig(
            WorkspaceRoot: _tempRoot,
            WsctlScriptPath: Path.Combine(_tempRoot, "wsctl.ps1"),
            PwshExecutable: "pwsh.exe",
            UlvoExecutable: "ulvo.exe",
            WsctlTimeout: TimeSpan.FromSeconds(2),
            UlvoFastTimeout: TimeSpan.FromSeconds(2),
            UlvoEnvTimeout: TimeSpan.FromSeconds(2));
        var fs = new FileSystemService(cfg);

        string sandbox = Path.Combine(_tempRoot, "sandbox");
        Directory.CreateDirectory(sandbox);

        FsMutationResult mk = fs.CreateDirectory(sandbox, "docs");
        Assert.True(mk.Success);

        string docsDir = Path.Combine(sandbox, "docs");
        string fileA = Path.Combine(docsDir, "notes.txt");
        File.WriteAllText(fileA, "hello");

        FsMutationResult ren = fs.RenameItem(fileA, "notes_v2.txt");
        Assert.True(ren.Success);

        string fileV2 = Path.Combine(docsDir, "notes_v2.txt");
        Assert.True(File.Exists(fileV2));

        string copyDir = Path.Combine(sandbox, "copy_target");
        Directory.CreateDirectory(copyDir);
        FsMutationResult cp = fs.CopyItems([fileV2], copyDir);
        Assert.True(cp.Success);
        Assert.True(File.Exists(Path.Combine(copyDir, "notes_v2.txt")));

        // Protected Windows root must be blocked from deletion
        FsMutationResult blocked = fs.DeleteItems([Environment.GetFolderPath(Environment.SpecialFolder.Windows)], permanent: false);
        Assert.False(blocked.Success);

        // MoveItems into destination and collision rejection
        string moveDir = Path.Combine(sandbox, "move_target");
        Directory.CreateDirectory(moveDir);
        FsMutationResult mv = fs.MoveItems([fileV2], moveDir);
        Assert.True(mv.Success);
        Assert.False(File.Exists(fileV2));
        Assert.True(File.Exists(Path.Combine(moveDir, "notes_v2.txt")));

        // Collision check: copying same filename into moveDir must fail cleanly
        FsMutationResult collision = fs.CopyItems([Path.Combine(copyDir, "notes_v2.txt")], moveDir);
        Assert.False(collision.Success);
    }

    private sealed class ConfigurableStubRunner : IProcessRunner
    {
        public Func<string, string, SubprocessResult>? Handler { get; set; }
        public Func<string, string, Exception?>? ThrowFor { get; set; }

        public Task<SubprocessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            string? workingDirectory,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            string exe = Path.GetFileName(fileName);
            string joined = string.Join(" ", arguments);
            Exception? ex = ThrowFor?.Invoke(exe, joined);
            if (ex is not null) throw ex;
            if (Handler is not null)
                return Task.FromResult(Handler(exe, joined));
            return Task.FromResult(new SubprocessResult(1, string.Empty, "unconfigured", 2, false, false, false, null));
        }
    }

    private (WorkctlPathsConfig Cfg, SharedWorkspaceContextService Service, ConfigurableStubRunner Runner, WorkspaceKnowledgeService Knowledge) CreateConfigurableContextService()
    {
        string fakePwsh = Path.Combine(_tempRoot, "pwsh.exe");
        string fakeWsctl = Path.Combine(_tempRoot, "wsctl.ps1");
        string fakeUlvo = Path.Combine(_tempRoot, "ulvo.exe");
        File.WriteAllText(fakePwsh, "stub");
        File.WriteAllText(fakeWsctl, "stub");
        File.WriteAllText(fakeUlvo, "stub");

        var cfg = new WorkctlPathsConfig(
            WorkspaceRoot: _tempRoot,
            WsctlScriptPath: fakeWsctl,
            PwshExecutable: fakePwsh,
            UlvoExecutable: fakeUlvo,
            WsctlTimeout: TimeSpan.FromSeconds(2),
            UlvoFastTimeout: TimeSpan.FromSeconds(2),
            UlvoEnvTimeout: TimeSpan.FromSeconds(2));

        var indexPath = Path.Combine(_tempRoot, $"idx_{Guid.NewGuid():N}.json");
        var knowledge = new WorkspaceKnowledgeService(new WorkspaceKnowledgeIndexStore(indexPath));
        var runner = new ConfigurableStubRunner();
        var service = new SharedWorkspaceContextService(
            knowledge,
            new WsctlProvider(runner, cfg),
            new UlvoProvider(runner, cfg),
            new UtavoProvider(runner),
            new GitProvider(cfg, runner));
        return (cfg, service, runner, knowledge);
    }

    [Fact]
    public async Task AuthorityState_DistinguishesEmptyReadyFromFailedAndStale()
    {
        (_, SharedWorkspaceContextService service, ConfigurableStubRunner runner, _) = CreateConfigurableContextService();
        using (service)
        {
            Assert.Equal(ProjectAuthorityState.NotLoaded, service.CurrentContext.AuthorityState);
            Assert.False(service.CurrentContext.IsAuthoritative);

            // 1. WSCTL failure -> Failed (not Ready)
            runner.Handler = (exe, _) => new SubprocessResult(1, string.Empty, "wsctl failed", 2, false, false, false, null);
            SharedProjectContext failedCtx = await service.RefreshAsync(new WorkspaceIntelligenceSettings { ManagedRoots = [_tempRoot] }, _tempRoot, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(ProjectAuthorityState.Failed, failedCtx.AuthorityState);
            Assert.False(failedCtx.IsAuthoritative);

            // 2. Empty authoritative WSCTL registry -> Ready (with 0 projects)
            runner.Handler = (exe, joined) =>
                exe.Contains("pwsh", StringComparison.OrdinalIgnoreCase) && joined.Contains("projects", StringComparison.OrdinalIgnoreCase)
                    ? new SubprocessResult(0, "[]", string.Empty, 3, false, false, false, null)
                    : new SubprocessResult(1, string.Empty, "unavailable", 2, false, false, false, null);
            SharedProjectContext emptyReadyCtx = await service.EnsureAuthorityReadyAsync(new WorkspaceIntelligenceSettings { ManagedRoots = [_tempRoot] }, _tempRoot, TestContext.Current.CancellationToken);
            Assert.Equal(ProjectAuthorityState.Ready, emptyReadyCtx.AuthorityState);
            Assert.True(emptyReadyCtx.IsAuthoritative);
            Assert.Empty(emptyReadyCtx.Projects);

            // 3. Subsequent WSCTL failure after Ready -> Stale (not silently Ready)
            runner.Handler = (_, _) => new SubprocessResult(1, string.Empty, "wsctl crashed", 2, false, false, false, null);
            SharedProjectContext staleCtx = await service.RefreshAsync(new WorkspaceIntelligenceSettings { ManagedRoots = [_tempRoot] }, _tempRoot, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(ProjectAuthorityState.Stale, staleCtx.AuthorityState);
            Assert.False(staleCtx.IsAuthoritative);
        }
    }

    [Fact]
    public async Task InspectProjectLiveDetailed_IsolatesSingleProviderFailureAndPreservesStaleCache()
    {
        string projDir = Path.Combine(_tempRoot, "isolated_proj");
        Directory.CreateDirectory(projDir);
        (_, SharedWorkspaceContextService service, ConfigurableStubRunner runner, _) = CreateConfigurableContextService();
        using (service)
        {
            // First probe: ULVO healthy, Git throws exception -> ULVO still succeeds independently
            runner.ThrowFor = (exe, _) => exe.Contains("git", StringComparison.OrdinalIgnoreCase)
                ? new InvalidOperationException("simulated git crash")
                : null;
            runner.Handler = (exe, joined) =>
            {
                if (exe.Contains("ulvo", StringComparison.OrdinalIgnoreCase))
                    return new SubprocessResult(0, "{\"connector\":{\"compliance_verdict\":\"PASS\"},\"ulvo_manifest\":{\"name\":\"demo\",\"runtimes\":{\"python\":\"3.12\"}}}", string.Empty, 4, false, false, false, null);
                if (exe.Contains("utavo", StringComparison.OrdinalIgnoreCase))
                    return new SubprocessResult(0, "UTAVO version 1.3.0", string.Empty, 4, false, false, false, null);
                return new SubprocessResult(1, string.Empty, "not_stubbed", 2, false, false, false, null);
            };

            ProjectLiveInspectionResult res1 = await service.InspectProjectLiveDetailedAsync(projDir, false, TestContext.Current.CancellationToken);
            Assert.Equal(ProviderProbeStatus.Healthy, res1.PathAvailability.Status);
            Assert.Equal(ProviderProbeStatus.Failed, res1.Git.Status);
            Assert.Equal(ProviderProbeStatus.Healthy, res1.Ulvo.Status);
            Assert.True(res1.Ulvo.Value?.HasConnector);

            // Second probe: ULVO throws -> preserves last-known stale ULVO value
            runner.ThrowFor = (exe, _) => exe.Contains("ulvo", StringComparison.OrdinalIgnoreCase)
                ? new InvalidOperationException("simulated ulvo failure")
                : null;

            ProjectLiveInspectionResult res2 = await service.InspectProjectLiveDetailedAsync(projDir, false, TestContext.Current.CancellationToken);
            Assert.Equal(ProviderProbeStatus.Failed, res2.Ulvo.Status);
            Assert.True(res2.Ulvo.IsStaleFallback);
            Assert.True(res2.Ulvo.LastKnownValue?.HasConnector);
        }
    }

    [Fact]
    public async Task WatcherSnapshotUpdate_PreservesWsctlRegistrationAndDoesNotPromoteAuthority()
    {
        string projDir = Path.Combine(_tempRoot, "wsctl_proj");
        Directory.CreateDirectory(projDir);
        (_, SharedWorkspaceContextService service, ConfigurableStubRunner runner, WorkspaceKnowledgeService knowledge) = CreateConfigurableContextService();
        using (service)
        {
            runner.Handler = (exe, joined) =>
                exe.Contains("pwsh", StringComparison.OrdinalIgnoreCase) && joined.Contains("projects", StringComparison.OrdinalIgnoreCase)
                    ? new SubprocessResult(0, "[{\"id\":\"ws_p1\",\"name\":\"WsctlProj\",\"path\":\"wsctl_proj\",\"category\":\"Active\",\"status\":\"Active\"}]", string.Empty, 3, false, false, false, null)
                    : new SubprocessResult(1, string.Empty, "unavailable", 2, false, false, false, null);

            SharedProjectContext initial = await service.RefreshAsync(new WorkspaceIntelligenceSettings { ManagedRoots = [_tempRoot] }, _tempRoot, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(ProjectAuthorityState.Ready, initial.AuthorityState);
            Assert.Contains(initial.Projects, p => p.DisplayName == "WsctlProj" && p.RegistrationStatus == "Registered");

            // Simulate watcher emitting a fresh index snapshot that does NOT include WSCTL metadata
            var method = typeof(SharedWorkspaceContextService).GetMethod("OnWatcherSnapshotUpdated", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(method);
            var emptySnap = new WorkspaceIndexSnapshot(
                1,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                WorkspaceIndexState.InitialDiscovery,
                [_tempRoot],
                [],
                "watcher",
                null,
                1,
                null);
            method!.Invoke(service, [emptySnap]);

            SharedProjectContext afterWatcher = service.CurrentContext;
            Assert.Equal(ProjectAuthorityState.Ready, afterWatcher.AuthorityState);
            Assert.Contains(afterWatcher.Projects, p => p.DisplayName == "WsctlProj" && p.RegistrationStatus == "Registered");
        }
    }
}
