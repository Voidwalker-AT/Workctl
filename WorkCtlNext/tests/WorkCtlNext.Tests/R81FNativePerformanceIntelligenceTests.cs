using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Ipc;
using WorkCtlNext.Providers;
using WorkCtlNext.ShellIntegration;
using WorkCtlNext.TerminalEngine;
using WorkCtlNext.Workspaces;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R81FNativePerformanceIntelligenceTests
{
    // --- F1: Precompiled Predictor & Negative Controls N01-N03 ---

    [Fact]
    public void N01_PrecompiledPredictorScript_UsesAddTypePath_NoInlineCSharpFallback()
    {
        string script = PowerShellIntegrationScripts.BuildSessionCommandPredictorPrototypeScript(enableFeedback: false);

        Assert.Contains("Add-Type -Path $workctlPredictorDll", script, StringComparison.Ordinal);
        Assert.DoesNotContain("Add-Type -TypeDefinition", script, StringComparison.Ordinal);
        Assert.Contains("UnavailableMissingAssembly", script, StringComparison.Ordinal);
        Assert.Contains("DisabledUnsupportedShell", script, StringComparison.Ordinal);
        Assert.Contains("RegisterOrReplace($false)", script, StringComparison.Ordinal);
    }

    [Fact]
    public void N02_PrecompiledPredictorAssembly_NoBundledSystemManagementAutomation()
    {
        string baseDir = AppContext.BaseDirectory;
        string smaPath = Path.Combine(baseDir, "System.Management.Automation.dll");
        Assert.False(File.Exists(smaPath), "System.Management.Automation.dll must never be bundled in output.");
    }

    [Fact]
    public void N03_PredictorScript_RespectsCustomAssemblyPathAndFeedbackFlag()
    {
        string script = PowerShellIntegrationScripts.BuildSessionCommandPredictorPrototypeScript(
            enableFeedback: true,
            predictorAssemblyPath: @"C:\Temp\Custom\WorkCtl.Predictor.dll");

        Assert.Contains(@"C:\Temp\Custom\WorkCtl.Predictor.dll", script, StringComparison.Ordinal);
        Assert.Contains("RegisterOrReplace($true)", script, StringComparison.Ordinal);
    }

    // --- F2 & F3: Warm IPC, Background Facts Refresh, Completion Edge Cases (N04-N08) ---

    [Fact]
    public async Task N04_WorkspaceFactsCache_BackgroundRefresh_CoalescesAndPopulatesCache()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"wctl_n04_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        File.WriteAllText(Path.Combine(tempDir, "package.json"), "{\"name\":\"n04\",\"scripts\":{\"test\":\"echo ok\"}}");
        try
        {
            var cache = new WorkspaceFactsCache(TimeSpan.FromSeconds(30));

            Assert.Null(cache.TryGetCached(tempDir));
            Assert.False(cache.RequestBackgroundRefresh(@"\\server\share\repo", externalCancellation: TestContext.Current.CancellationToken)); // UNC rejected

            bool queued = cache.RequestBackgroundRefresh(tempDir, externalCancellation: TestContext.Current.CancellationToken);
            Assert.True(queued);

            // Wait up to 2s for background scan to finish
            DateTime deadline = DateTime.UtcNow.AddSeconds(2);
            SessionWorkspaceFacts? warmed = null;
            while (DateTime.UtcNow < deadline)
            {
                warmed = cache.TryGetCached(tempDir);
                if (warmed is not null) break;
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }

            Assert.NotNull(warmed);
            Assert.True(cache.BackgroundScansCompleted >= 1);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task N05_IntelligenceIpc_CwdMismatch_DoesNotBlockHotPathAndTriggersBackgroundRefresh()
    {
        var reg = new SessionIntelligenceRegistry();
        var svc = new StructuredCompletionService();
        string baseDir = Path.GetTempPath();
        string otherDir = Directory.GetCurrentDirectory();

        var (token, _) = reg.RegisterSession(
            "win-1", "ws-1", "pane-1", "sess-f3",
            CompletionShellKind.PowerShell7, baseDir);

        reg.FactsCache.Invalidate(otherDir);
        var handler = new IntelligenceIpcHandler("inst-f3", reg, svc);

        var req = new IpcRequestEnvelope(
            ProtocolVersion: 1,
            RequestId: "req-f3-1",
            Command: "intelligence.complete",
            TargetSessionId: "sess-f3",
            Arguments: new Dictionary<string, string>
            {
                ["sessionToken"] = token,
                ["buffer"] = "git st",
                ["cursor"] = "6",
                ["shell"] = "pwsh7",
                ["cwd"] = otherDir,
                ["maxItems"] = "6"
            });

        var client = new IpcClientIdentity(Environment.ProcessId, 1, "S-1-5-21-test", 0x2000);
        IpcResponseEnvelope resp = await handler.ExecuteAsync(req, client, TestContext.Current.CancellationToken);

        Assert.True(resp.Ok);
        // Background refresh should populate cache asynchronously without blocking the IPC call
        DateTime deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline && reg.FactsCache.TryGetCached(otherDir) is null)
            await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.NotNull(reg.FactsCache.TryGetCached(otherDir));
    }

    [Fact]
    public async Task N06_IntelligenceIpc_RejectsInvalidTokenAndStaleGeneration()
    {
        var reg = new SessionIntelligenceRegistry();
        var svc = new StructuredCompletionService();
        var (token, snap) = reg.RegisterSession(
            "win-1", "ws-1", "pane-1", "sess-auth",
            CompletionShellKind.PowerShell7, Directory.GetCurrentDirectory());
        var handler = new IntelligenceIpcHandler("inst-auth", reg, svc);
        var client = new IpcClientIdentity(Environment.ProcessId, 1, "S-1-5-21-test", 0x2000);

        var badTokenReq = new IpcRequestEnvelope(
            ProtocolVersion: 1, RequestId: "r-bad", Command: "intelligence.complete", TargetSessionId: "sess-auth",
            Arguments: new Dictionary<string, string> { ["sessionToken"] = "wrong-token", ["buffer"] = "git ", ["cursor"] = "4" });
        IpcResponseEnvelope badResp = await handler.ExecuteAsync(badTokenReq, client, TestContext.Current.CancellationToken);
        Assert.False(badResp.Ok);

        var staleGenReq = new IpcRequestEnvelope(
            ProtocolVersion: 1, RequestId: "r-stale", Command: "intelligence.complete", TargetSessionId: "sess-auth",
            Arguments: new Dictionary<string, string>
            {
                ["sessionToken"] = token,
                ["buffer"] = "git ",
                ["cursor"] = "4",
                ["expectedContextGeneration"] = (snap.ContextGeneration + 99).ToString()
            });
        IpcResponseEnvelope staleResp = await handler.ExecuteAsync(staleGenReq, client, TestContext.Current.CancellationToken);
        Assert.False(staleResp.Ok);
    }

    [Fact]
    public void N07_StructuredCompletion_CursorInMiddle_PreservesTrailingTokens()
    {
        var svc = new StructuredCompletionService();
        var req = new StructuredCompletionRequest(
            CommandBuffer: "git ch --quiet",
            CursorPosition: 6,
            Shell: CompletionShellKind.PowerShell7,
            TerminalCwd: Directory.GetCurrentDirectory());

        StructuredCompletionResult res = svc.Complete(req);

        Assert.Equal(4, res.ReplaceStart);
        Assert.Equal(2, res.ReplaceLength);
        Assert.Contains(res.Candidates, c => c.InsertText.Equals("checkout", StringComparison.OrdinalIgnoreCase));
        StructuredCompletionCandidate checkout = res.Candidates.First(c => c.InsertText.Equals("checkout", StringComparison.OrdinalIgnoreCase));
        string applied = StructuredCompletionService.ApplyCandidate(res, checkout);
        Assert.Equal("git checkout --quiet", applied);
    }

    [Fact]
    public void N08_StructuredCompletion_ShellQuoting_EscapesSpacesAndUnicodeCurlyQuotes()
    {
        string quoted = StructuredCompletionService.QuoteArgumentForShell("my file\u2019s\r\nname", CompletionShellKind.PowerShell7);
        Assert.DoesNotContain('\r', quoted);
        Assert.DoesNotContain('\n', quoted);
        Assert.StartsWith("'", quoted);
        Assert.EndsWith("'", quoted);
        Assert.Contains("\u2019\u2019", quoted);
    }

    // --- F4: O(1) Circular Scrollback Ring Buffer (N09-N11) ---

    [Fact]
    public void N09_VtTerminalBuffer_CircularScrollback_PreservesExactOrderAndSeqIdsUnderHeavyEviction()
    {
        var buf = new VtTerminalBuffer(cols: 80, rows: 10, maxScrollbackLines: 200);
        for (int i = 0; i < 1500; i++)
            buf.Feed($"LINE-{i:D4}\r\n");

        Assert.Equal(200, buf.ScrollbackCount);
        Assert.True(buf.OldestRetainedLineSeqId > 0);
        Assert.Equal(buf.OldestRetainedLineSeqId + 200 + 10 - 1, buf.NewestLineSeqId);

        string all = buf.GetAllTextWithScrollback();
        Assert.Contains("LINE-1499", all, StringComparison.Ordinal);
        Assert.DoesNotContain("LINE-0000", all, StringComparison.Ordinal);

        // Snapshot at max scroll offset should return the oldest retained line cleanly
        var (grid, _, _, _, sbCount) = buf.Snapshot(buf.ScrollbackCount);
        Assert.Equal(200, sbCount);
        string topRow = new string(Enumerable.Range(0, 80).Select(c => grid[0, c].Char).ToArray()).TrimEnd();
        Assert.StartsWith("LINE-", topRow, StringComparison.Ordinal);
    }

    [Fact]
    public void N10_VtTerminalBuffer_Csi3J_ClearsCircularRingAndAdvancesGeneration()
    {
        var buf = new VtTerminalBuffer(cols: 80, rows: 10, maxScrollbackLines: 200);
        for (int i = 0; i < 50; i++)
            buf.Feed($"Row-{i}\r\n");

        Assert.True(buf.ScrollbackCount > 0);
        long genBefore = buf.BufferGeneration;

        buf.Feed("\u001b[3J");

        Assert.Equal(0, buf.ScrollbackCount);
        Assert.True(buf.BufferGeneration > genBefore);
    }

    [Fact]
    public void N11_VtTerminalBuffer_SelectionText_ValidAcrossCircularWrap()
    {
        var buf = new VtTerminalBuffer(cols: 60, rows: 5, maxScrollbackLines: 200);
        for (int i = 0; i < 450; i++)
            buf.Feed($"WRAP-{i:D4}\r\n");

        TerminalSelectionRange? selAll = buf.CreateSelectAllSelection();
        Assert.NotNull(selAll);
        (bool valid, string text) = buf.TryGetSelectionText(selAll);
        Assert.True(valid);
        Assert.Contains("WRAP-0449", text, StringComparison.Ordinal);
    }

    // --- F5: Observed OSC 133 Command Navigation & Shortcuts (N12-N15) ---

    [Fact]
    public void N12_ObservedCommandBlocks_TracksPassAndFailureAndNavigatesAccurately()
    {
        var buf = new VtTerminalBuffer(cols: 80, rows: 10, maxScrollbackLines: 200);

        // Command 1: success
        buf.Feed("\u001b]133;A\u0007PS> \u001b]133;B\u0007git status\u001b]133;C;cmd=git status\u0007\r\n");
        for (int i = 0; i < 15; i++) buf.Feed($"ok-line-{i}\r\n");
        buf.Feed("\u001b]133;D;0;ok=1\u0007");

        // Command 2: failure
        buf.Feed("\u001b]133;A\u0007PS> \u001b]133;B\u0007dotnet build\u001b]133;C;cmd=dotnet build\u0007\r\n");
        for (int i = 0; i < 15; i++) buf.Feed($"err-line-{i}\r\n");
        buf.Feed("\u001b]133;D;1;ok=0\u0007");

        // Command 3: success
        buf.Feed("\u001b]133;A\u0007PS> \u001b]133;B\u0007echo done\u001b]133;C;cmd=echo done\u0007\r\n");
        for (int i = 0; i < 15; i++) buf.Feed($"done-line-{i}\r\n");
        buf.Feed("\u001b]133;D;0;ok=1\u0007");

        IReadOnlyList<ObservedCommandBlock> blocks = buf.GetObservedCommandBlocks();
        Assert.Equal(3, blocks.Count);
        Assert.False(blocks[0].IsFailure);
        Assert.True(blocks[1].IsFailure);
        Assert.Equal(1, blocks[1].ExitCode);
        Assert.False(blocks[2].IsFailure);

        // Navigate to previous failure from bottom (scrollOffset = 0)
        CommandNavigationResult failNav = buf.TryNavigateCommandBlock(0, previous: true, failuresOnly: true);
        Assert.True(failNav.Found);
        Assert.NotNull(failNav.Block);
        Assert.Equal("dotnet build", failNav.Block!.SafeCommandHint);
        Assert.True(failNav.TargetScrollOffsetFromBottom > 0);

        // Navigate forward to next command from failed command position
        CommandNavigationResult nextNav = buf.TryNavigateCommandBlock(failNav.TargetScrollOffsetFromBottom, previous: false, failuresOnly: false);
        Assert.True(nextNav.Found);
        Assert.Equal("echo done", nextNav.Block!.SafeCommandHint);
    }

    [Fact]
    public void N13_ObservedCommandBlocks_ReportsEvictedHonestlyWhenScrolledOut()
    {
        var buf = new VtTerminalBuffer(cols: 80, rows: 10, maxScrollbackLines: 200);
        buf.Feed("\u001b]133;A\u0007PS> \u001b]133;B\u0007old-fail\u001b]133;C;cmd=old-fail\u0007\r\n");
        buf.Feed("boom\r\n\u001b]133;D;1;ok=0\u0007");

        // Evict it completely from the 200-line scrollback ring
        for (int i = 0; i < 300; i++)
            buf.Feed($"fill-{i}\r\n");

        IReadOnlyList<ObservedCommandBlock> blocks = buf.GetObservedCommandBlocks();
        Assert.Single(blocks);
        Assert.True(blocks[0].IsEvicted);

        CommandNavigationResult nav = buf.TryNavigateCommandBlock(0, previous: true, failuresOnly: true);
        Assert.False(nav.Found);
        Assert.True(nav.TargetEvicted);
        Assert.Contains("evicted", nav.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void N14_ObservedCommandBlocks_SuppressedInAlternateScreen()
    {
        var buf = new VtTerminalBuffer(cols: 80, rows: 10, maxScrollbackLines: 200);
        buf.Feed("\u001b]133;A\u0007PS> \u001b]133;C;cmd=git status\u0007\r\n\u001b]133;D;0;ok=1\u0007");
        buf.Feed("\u001b[?1049h"); // Enter alternate screen (e.g. Neovim / less)

        Assert.Empty(buf.GetObservedCommandBlocks());
        CommandNavigationResult nav = buf.TryNavigateCommandBlock(0, previous: true, failuresOnly: false);
        Assert.False(nav.Found);
        Assert.True(nav.SuppressedInAlternateScreen);
    }

    [Fact]
    public void N15_ShortcutRegistry_CommandNavigationShortcuts_ZeroConflicts()
    {
        var defaults = ShortcutRegistry.Actions.ToDictionary(a => a.ActionId, a => a.DefaultChord, StringComparer.OrdinalIgnoreCase);
        Assert.True(defaults.ContainsKey("terminal.prev_command"));
        Assert.True(defaults.ContainsKey("terminal.next_command"));
        Assert.True(defaults.ContainsKey("terminal.prev_failure"));
        Assert.True(defaults.ContainsKey("terminal.next_failure"));

        IReadOnlyList<ShortcutConflict> conflicts = ShortcutRegistry.ValidateBindings(defaults);
        Assert.Empty(conflicts);
    }

    // --- F6: Searchable Contextual Guide (N16-N18) ---

    [Fact]
    public void N16_GuideCatalog_SearchContextual_ExactErrorCodeAndExactCommandRankFirst()
    {
        IReadOnlyList<GuideCatalog.ContextualGuideHit> errHits = GuideCatalog.SearchContextual("CS0103");
        Assert.NotEmpty(errHits);
        Assert.True(errHits[0].IsExactMatch);
        Assert.Equal("CS0103", errHits[0].Entry.Command);
        Assert.Contains("does not exist", errHits[0].Entry.Summary, StringComparison.OrdinalIgnoreCase);

        IReadOnlyList<GuideCatalog.ContextualGuideHit> cmdHits = GuideCatalog.SearchContextual("git status");
        Assert.NotEmpty(cmdHits);
        Assert.Contains("git status", cmdHits[0].Entry.Command, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void N17_GuideCatalog_SearchContextual_MixedRuntimeFamilyFilterPreservesBoth()
    {
        IReadOnlyList<GuideCatalog.ContextualGuideHit> mixedHits = GuideCatalog.SearchContextual(
            query: null,
            runtimeFamilies: ["Git", "ULVO"],
            limit: 50);

        Assert.NotEmpty(mixedHits);
        Assert.Contains(mixedHits, h => h.Entry.Provider.Equals("Git", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(mixedHits, h => h.Entry.Provider.Equals("ULVO", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(mixedHits, h => h.Entry.Provider.Equals("Scoop", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void N18_GuideCatalog_SearchContextual_SurfacesExplicitToolAvailabilityStatus()
    {
        var statuses = new Dictionary<string, GuideCatalog.GuideToolStatus>(StringComparer.OrdinalIgnoreCase)
        {
            ["Git"] = GuideCatalog.GuideToolStatus.InstalledVerified,
            ["UTAVO"] = GuideCatalog.GuideToolStatus.Unavailable
        };

        IReadOnlyList<GuideCatalog.ContextualGuideHit> gitHits = GuideCatalog.SearchContextual("git", toolStatuses: statuses);
        Assert.NotEmpty(gitHits);
        Assert.Equal(GuideCatalog.GuideToolStatus.InstalledVerified, gitHits[0].ToolStatus);

        IReadOnlyList<GuideCatalog.ContextualGuideHit> utavoHits = GuideCatalog.SearchContextual("utavo", toolStatuses: statuses);
        Assert.NotEmpty(utavoHits);
        Assert.Equal(GuideCatalog.GuideToolStatus.Unavailable, utavoHits[0].ToolStatus);
    }

    // --- F7 & F8: Diagnostic Column Preservation, Multi-L4 Disambiguation, Fail-Closed Editor State (N19-N20) ---

    [Fact]
    public void N19_VerifiedDiagnostic_PreservesOptionalColumn_NeverFabricatesColumnOne()
    {
        var withCol = new VerifiedDiagnosticRecord(
            DiagnosticId: "d1", SourceKind: DiagnosticSourceKind.CSharpCompiler, Provenance: DiagnosticProvenance.Observed,
            WindowId: "w1", WorkspaceId: "ws1", PaneId: "p1", SessionId: "s1", ContextGeneration: 1,
            ProjectId: "proj1", CanonicalProjectRoot: @"E:\Proj", EffectiveRuntimeId: "dotnet",
            CommandOrSuiteId: "dotnet build", ConsolidatedRunId: "c1", L4RunId: "l4-a",
            DiagnosticCode: "CS0103", Severity: "error", FilePath: @"E:\Proj\Program.cs",
            Line: 42, Column: 17, ExpectedValue: null, ActualValue: null, EvidenceReference: "ev1",
            TimestampUtc: DateTimeOffset.UtcNow, Summary: "CS0103");

        var withoutCol = withCol with { DiagnosticId = "d2", Column = null };

        Assert.True(withCol.HasExactLocation);
        Assert.True(withCol.HasExactColumn);
        Assert.Equal(17, withCol.Column);

        Assert.True(withoutCol.HasExactLocation);
        Assert.False(withoutCol.HasExactColumn);
        Assert.Null(withoutCol.Column);
    }

    [Fact]
    public void N20_MultiL4Disambiguator_RequiresExplicitSelectionAndEditorUnknownRemainsFailClosed()
    {
        var recA = new VerifiedDiagnosticRecord(
            "d1", DiagnosticSourceKind.UtavoTestFailure, DiagnosticProvenance.Observed,
            "w1", "ws1", "p1", "s1", 1, "proj1", @"E:\Proj", "dotnet", "utavo",
            "cons-1", "l4-run-alpha", "UT001", "error", @"E:\Proj\A.cs", 10, null,
            null, null, "ev-a", DateTimeOffset.UtcNow, "Failure A");
        var recB = recA with { DiagnosticId = "d2", L4RunId = "l4-run-beta", FilePath = @"E:\Proj\B.cs" };

        MultiL4EvidenceDisambiguationResult ambiguous = MultiL4EvidenceDisambiguator.Resolve([recA, recB]);
        Assert.True(ambiguous.RequiresDisambiguation);
        Assert.Equal(2, ambiguous.AvailableL4RunIds.Count);
        Assert.Empty(ambiguous.ScopedRecords);

        MultiL4EvidenceDisambiguationResult resolved = MultiL4EvidenceDisambiguator.Resolve([recA, recB], selectedL4RunId: "l4-run-beta");
        Assert.False(resolved.RequiresDisambiguation);
        Assert.Equal("l4-run-beta", resolved.SelectedL4RunId);
        Assert.Single(resolved.ScopedRecords);
        Assert.Equal("d2", resolved.ScopedRecords[0].DiagnosticId);

        // EditorBufferState.Unknown remains fail-closed
        var pane = new ExistingEditorPaneState("pane-ed", @"E:\Proj\A.cs", @"E:\Proj", HasUnsavedChanges: false, BufferState: null);
        Assert.Equal(EditorBufferState.Unknown, pane.EffectiveBufferState);
    }
}
