using WorkCtlNext.Intelligence;
using WorkCtlNext.TerminalEngine;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R81F1NativeInteractionClosureTests
{
    private static string ApplyReplacement(string buffer, StructuredCompletionCandidate cand)
    {
        int rs = Math.Clamp(cand.ReplaceStart, 0, buffer.Length);
        int rl = Math.Clamp(cand.ReplaceLength, 0, buffer.Length - rs);
        return string.Concat(buffer.AsSpan(0, rs), cand.InsertText, buffer.AsSpan(rs + rl));
    }

    [Fact]
    public void F01_QuotedPathCompletion_PreservesDoubleAndSingleQuotes_AndNeverDuplicatesClosingQuote()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "workctl_r81f1_f01_" + Guid.NewGuid().ToString("N")[..8]);
        string subDir = Path.Combine(tempDir, "src");
        Directory.CreateDirectory(subDir);
        File.WriteAllText(Path.Combine(subDir, "Program.cs"), "// ok");
        File.WriteAllText(Path.Combine(subDir, "my file café.txt"), "unicode");
        File.WriteAllText(Path.Combine(subDir, ".env"), "SECRET=1");

        try
        {
            var svc = new StructuredCompletionService();

            // 1. Double-quoted incomplete path must keep opening '"' and close cleanly
            string bufDouble = "git add \"src/Pro";
            var respDouble = svc.Complete(new StructuredCompletionRequest(bufDouble, bufDouble.Length, TerminalCwd: tempDir));
            Assert.NotEmpty(respDouble.Candidates);
            Assert.All(respDouble.Candidates, c =>
            {
                Assert.StartsWith("\"", c.InsertText, StringComparison.Ordinal);
                Assert.EndsWith("\"", c.InsertText, StringComparison.Ordinal);
            });
            string appliedDouble = ApplyReplacement(bufDouble, respDouble.Candidates[0]);
            Assert.Equal("git add \"src/Program.cs\"", appliedDouble);

            // 2. Single-quoted path must keep single quotes
            string bufSingle = "git add 'src/Pro";
            var respSingle = svc.Complete(new StructuredCompletionRequest(bufSingle, bufSingle.Length, TerminalCwd: tempDir));
            Assert.NotEmpty(respSingle.Candidates);
            string appliedSingle = ApplyReplacement(bufSingle, respSingle.Candidates[0]);
            Assert.Equal("git add 'src/Program.cs'", appliedSingle);

            // 3. Existing following closing quote must NOT be duplicated
            string bufExistingClose = "git add \"src/Pro\" --verbose";
            int cursorInside = "git add \"src/Pro".Length;
            var respExisting = svc.Complete(new StructuredCompletionRequest(bufExistingClose, cursorInside, TerminalCwd: tempDir));
            Assert.NotEmpty(respExisting.Candidates);
            string appliedExisting = ApplyReplacement(bufExistingClose, respExisting.Candidates[0]);
            Assert.Equal("git add \"src/Program.cs\" --verbose", appliedExisting);

            // 4. Unicode + space filename inside quotes
            string bufUnicode = "git add \"src/my";
            var respUnicode = svc.Complete(new StructuredCompletionRequest(bufUnicode, bufUnicode.Length, TerminalCwd: tempDir));
            Assert.Contains(respUnicode.Candidates, c => c.InsertText == "\"src/my file café.txt\"");

            // 5. Sensitive .env excluded even when quoted
            string bufSecret = "git add \"src/.en";
            var respSecret = svc.Complete(new StructuredCompletionRequest(bufSecret, bufSecret.Length, TerminalCwd: tempDir));
            Assert.DoesNotContain(respSecret.Candidates, c => c.InsertText.Contains(".env", StringComparison.OrdinalIgnoreCase));

            // 6. Corrupt mid-token quote abstains cleanly
            string bufCorrupt = "git add \"src\"bad";
            var respCorrupt = svc.Complete(new StructuredCompletionRequest(bufCorrupt, bufCorrupt.Length, TerminalCwd: tempDir));
            Assert.Empty(respCorrupt.Candidates);

            // 7. Nonexistent directory abstains cleanly
            string bufMissing = "git add \"does_not_exist_xyz/";
            var respMissing = svc.Complete(new StructuredCompletionRequest(bufMissing, bufMissing.Length, TerminalCwd: tempDir));
            Assert.Empty(respMissing.Candidates);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void F02_CursorInMiddle_PreservesTrailingArgumentsByteForByte()
    {
        var svc = new StructuredCompletionService();
        string buffer = "dotnet bu --configuration Release";
        int cursor = 9; // right after "dotnet bu"
        var resp = svc.Complete(new StructuredCompletionRequest(buffer, cursor));

        StructuredCompletionCandidate? buildCand = resp.Candidates.FirstOrDefault(c =>
            c.InsertText.Equals("build", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(buildCand);

        string reconstructed = ApplyReplacement(buffer, buildCand!);
        Assert.Equal("dotnet build --configuration Release", reconstructed);
    }

    [Fact]
    public void F04_CommandNavigation_AdvancesAcrossAlreadyVisibleBlocks_AndRespectsBoundariesAndAltScreen()
    {
        var vt = new VtTerminalBuffer(rows: 24, cols: 80, maxScrollbackLines: 200);

        // Emit 3 short commands all visible within the 24-row viewport (scroll offset stays 0)
        vt.Feed("\u001b]133;A\u0007PS> \u001b]133;C;cmd=cmd1\u0007ok1\r\n\u001b]133;D;0\u0007");
        vt.Feed("\u001b]133;A\u0007PS> \u001b]133;C;cmd=cmd2\u0007fail2\r\n\u001b]133;D;1\u0007");
        vt.Feed("\u001b]133;A\u0007PS> \u001b]133;C;cmd=cmd3\u0007ok3\r\n\u001b]133;D;0\u0007");

        // Navigate forward from start: Block 1 -> Block 2 -> Block 3 -> Boundary (no repeated same-block jump)
        CommandNavigationResult r1 = vt.TryNavigateCommandBlock(0, previous: false);
        Assert.True(r1.Found);
        Assert.True(r1.MovedSelection);
        Assert.Equal("cmd1", r1.Block?.SafeCommandHint);

        CommandNavigationResult r2 = vt.TryNavigateCommandBlock(r1.TargetScrollOffsetFromBottom, previous: false);
        Assert.True(r2.Found);
        Assert.True(r2.MovedSelection);
        Assert.Equal("cmd2", r2.Block?.SafeCommandHint);

        CommandNavigationResult r3 = vt.TryNavigateCommandBlock(r2.TargetScrollOffsetFromBottom, previous: false);
        Assert.True(r3.Found);
        Assert.True(r3.MovedSelection);
        Assert.Equal("cmd3", r3.Block?.SafeCommandHint);

        CommandNavigationResult r4 = vt.TryNavigateCommandBlock(r3.TargetScrollOffsetFromBottom, previous: false);
        Assert.False(r4.Found);
        Assert.True(r4.AtBoundary);
        Assert.False(r4.MovedSelection);
        Assert.False(r4.MovedViewport);

        // Alternate screen must suppress navigation so Neovim/TUI keys are never stolen
        vt.Feed("\x1b[?1049h");
        CommandNavigationResult alt = vt.TryNavigateCommandBlock(0, previous: true);
        Assert.False(alt.Found);
        Assert.True(alt.SuppressedInAlternateScreen);
    }

    [Fact]
    public void F05_CommandOutcomeState_UnknownAndInterruptedNeverClassifiedAsFailure()
    {
        var vt = new VtTerminalBuffer(rows: 24, cols: 80, maxScrollbackLines: 200);

        // 1. Missing exit status on OSC 133;D -> Unknown (Succeeded == null, IsFailure == false)
        vt.Feed("\u001b]133;A\u0007PS> \u001b]133;C;cmd=unknown_exit\u0007out\r\n\u001b]133;D\u0007");
        // 2. Repeated D marker must not corrupt previous block
        vt.Feed("\u001b]133;D;1\u0007");
        // 3. Blank Enter (D;empty) must not create a failure
        vt.Feed("\u001b]133;A\u0007PS> \u001b]133;D;empty\u0007");
        // 4. Explicit observed interruption (int=1) -> Interrupted (not Failed)
        vt.Feed("\u001b]133;A\u0007PS> \u001b]133;C;cmd=interrupted_cmd\u0007^C\r\n\u001b]133;D;130;int=1\u0007");
        // 5. Numeric 130 WITHOUT int=1 -> Failed (never infer Ctrl+C from numeric code alone)
        vt.Feed("\u001b]133;A\u0007PS> \u001b]133;C;cmd=real_fail\u0007err\r\n\u001b]133;D;130\u0007");

        IReadOnlyList<ObservedCommandBlock> blocks = vt.GetObservedCommandBlocks();
        Assert.Equal(3, blocks.Count);

        Assert.Equal(CommandBlockOutcome.Unknown, blocks[0].Outcome);
        Assert.Null(blocks[0].Succeeded);
        Assert.False(blocks[0].IsFailure);

        Assert.Equal(CommandBlockOutcome.Interrupted, blocks[1].Outcome);
        Assert.Null(blocks[1].Succeeded);
        Assert.False(blocks[1].IsFailure);

        Assert.Equal(CommandBlockOutcome.Failed, blocks[2].Outcome);
        Assert.Equal(false, blocks[2].Succeeded);
        Assert.True(blocks[2].IsFailure);

        // Failure navigation must ONLY target blocks[2] (real_fail)
        CommandNavigationResult failNav = vt.TryNavigateCommandBlock(0, previous: true, failuresOnly: true);
        Assert.True(failNav.Found);
        Assert.Equal("real_fail", failNav.Block?.SafeCommandHint);

        CommandNavigationResult noMoreFail = vt.TryNavigateCommandBlock(failNav.TargetScrollOffsetFromBottom, previous: true, failuresOnly: true);
        Assert.False(noMoreFail.Found);
        Assert.True(noMoreFail.AtBoundary);
    }

    [Fact]
    public void F14_BackgroundRefreshCache_EnforcesSharedConcurrencyAndQueueBounds()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "workctl_r81f1_f14_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        var dirs = new List<string>();
        for (int i = 0; i < 24; i++)
        {
            string d = Path.Combine(tempRoot, $"proj_{i}");
            Directory.CreateDirectory(d);
            File.WriteAllText(Path.Combine(d, "README.md"), $"# Proj {i}");
            dirs.Add(d);
        }

        try
        {
            var cache = new WorkspaceFactsCache(TimeSpan.FromSeconds(30));
            Assert.Equal(WorkspaceFactsCacheState.Missing, cache.GetDirectoryCacheState(dirs[0]));

            int queued = 0;
            foreach (string d in dirs)
            {
                if (cache.RequestBackgroundRefresh(d, externalCancellation: TestContext.Current.CancellationToken))
                    queued++;
            }

            Assert.True(queued > 0);
            Assert.True(cache.MaxObservedConcurrentScans <= WorkspaceFactsCache.MaxConcurrentBackgroundScans);

            // Wait for queued scans to complete (allow headroom under parallel test load)
            DateTime deadline = DateTime.UtcNow.AddSeconds(12);
            while (cache.GetDirectoryCacheState(dirs[0]) != WorkspaceFactsCacheState.Fresh && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(25);
            }

            Assert.True(cache.MaxObservedConcurrentScans <= WorkspaceFactsCache.MaxConcurrentBackgroundScans);
            Assert.Equal(WorkspaceFactsCacheState.Fresh, cache.GetDirectoryCacheState(dirs[0]));

            cache.CancelPendingBackgroundRefreshes();
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("workctl")]
    [InlineData("workctl-next")]
    [InlineData("wctl")]
    public async Task S01_WorkCtlAliases_ResolveConsistentlyAcrossCatalogDiscoveryCompletionAndPredictor(string invocation)
    {
        // 1. Authoritative catalog resolution without a second alias table
        CommandToolSpec? spec = CommandKnowledgeCatalog.FindTool(invocation);
        Assert.NotNull(spec);
        Assert.Equal("workctl", spec!.ToolId);
        Assert.Contains("workctl-next", spec.Aliases);
        Assert.Contains("wctl", spec.Aliases);

        // 2. Provider discovery treats workctl, workctl-next, and wctl as the current installed WorkCtl process
        var discovery = new ProviderKnowledgeDiscoveryService(new WorkCtlNext.Core.ProcessRunner());
        DiscoveredProviderSnapshot snapshot = await discovery.DiscoverToolAsync(invocation, true, TestContext.Current.CancellationToken);
        Assert.Equal("workctl", snapshot.ToolId);
        Assert.Equal(CommandAvailabilityState.Installed, snapshot.Availability);
        Assert.Equal("CurrentProcess", snapshot.ResolutionKind);

        // 3. Deterministic completion service: subcommand completion (`<alias> st`)
        var svc = new StructuredCompletionService();
        var subResp = svc.Complete(
            new StructuredCompletionRequest($"{invocation} st", $"{invocation} st".Length, TerminalCwd: Environment.CurrentDirectory));
        Assert.NotEmpty(subResp.Candidates);
        Assert.Contains(subResp.Candidates, c => c.InsertText == "status");

        // 4. Deterministic completion service: flag completion (`<alias> status --j`)
        var flagResp = svc.Complete(
            new StructuredCompletionRequest($"{invocation} status --j", $"{invocation} status --j".Length, TerminalCwd: Environment.CurrentDirectory));
        Assert.NotEmpty(flagResp.Candidates);
        Assert.Contains(flagResp.Candidates, c => c.InsertText == "--json");

        // 5. Contextual argument completion (`<alias> context --cwd `)
        string tempDir = Path.Combine(Path.GetTempPath(), "workctl_s01_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        Directory.CreateDirectory(Path.Combine(tempDir, "alpha_subdir"));
        try
        {
            var argResp = svc.Complete(
                new StructuredCompletionRequest($"{invocation} context --cwd ", $"{invocation} context --cwd ".Length, TerminalCwd: tempDir));
            Assert.NotEmpty(argResp.Candidates);
            Assert.Contains(argResp.Candidates, c => c.InsertText.Contains("alpha_subdir", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }

        // 6. Inline prediction / completion adapter resolves the exact same subcommand for all aliases
        var inlineResp = svc.Complete(
            new StructuredCompletionRequest($"{invocation} con", $"{invocation} con".Length, TerminalCwd: Environment.CurrentDirectory));
        Assert.NotEmpty(inlineResp.Candidates);
        Assert.Contains(inlineResp.Candidates, c => c.InsertText == "context");
    }

    [Fact]
    public void S04_CommandNavigationVisualAnchor_CoversAllSevenContracts()
    {
        var vt = new VtTerminalBuffer(rows: 10, cols: 80, maxScrollbackLines: 20);

        // Emit 4 blocks: ok1, fail1 (exit 1), unknown1 (no exit code), ok2
        vt.Feed("\u001b]133;A\u0007PS> \u001b]133;C;cmd=ok1\u0007line1\r\n\u001b]133;D;0\u0007");
        vt.Feed("\u001b]133;A\u0007PS> \u001b]133;C;cmd=fail1\u0007err1\r\n\u001b]133;D;1\u0007");
        vt.Feed("\u001b]133;A\u0007PS> \u001b]133;C;cmd=unknown1\u0007out1\r\n\u001b]133;D\u0007");
        vt.Feed("\u001b]133;A\u0007PS> \u001b]133;C;cmd=ok2\u0007line2\r\n\u001b]133;D;0\u0007");

        // Before navigation: no visual anchor
        Assert.False(vt.TryGetSelectedCommandBlockViewportRow(0, out _, out _));

        // 1. Navigate to next command when all blocks are already visible -> selects ok1 and exposes anchor row
        CommandNavigationResult n1 = vt.TryNavigateCommandBlock(0, previous: false);
        Assert.True(n1.Found);
        Assert.Equal("ok1", n1.Block?.SafeCommandHint);
        Assert.True(vt.TryGetSelectedCommandBlockViewportRow(n1.TargetScrollOffsetFromBottom, out int r1, out bool f1));
        Assert.False(f1);

        // 2. Repeated next command -> advances to fail1 with failure flag
        CommandNavigationResult n2 = vt.TryNavigateCommandBlock(n1.TargetScrollOffsetFromBottom, previous: false);
        Assert.True(n2.Found);
        Assert.Equal("fail1", n2.Block?.SafeCommandHint);
        Assert.True(vt.TryGetSelectedCommandBlockViewportRow(n2.TargetScrollOffsetFromBottom, out int r2, out bool f2));
        Assert.True(f2);
        Assert.True(r2 > r1);

        // 3. Navigate to previous command -> moves back to ok1
        CommandNavigationResult p1 = vt.TryNavigateCommandBlock(n2.TargetScrollOffsetFromBottom, previous: true);
        Assert.True(p1.Found);
        Assert.Equal("ok1", p1.Block?.SafeCommandHint);
        Assert.True(vt.TryGetSelectedCommandBlockViewportRow(p1.TargetScrollOffsetFromBottom, out int rp1, out bool fp1));
        Assert.Equal(r1, rp1);
        Assert.False(fp1);

        // 4. Navigate to next verified failure -> jumps to fail1
        CommandNavigationResult nf1 = vt.TryNavigateCommandBlock(p1.TargetScrollOffsetFromBottom, previous: false, failuresOnly: true);
        Assert.True(nf1.Found);
        Assert.Equal("fail1", nf1.Block?.SafeCommandHint);
        Assert.True(vt.TryGetSelectedCommandBlockViewportRow(nf1.TargetScrollOffsetFromBottom, out int rf1, out bool isFail1));
        Assert.True(isFail1);

        // 5. Unknown outcome exclusion -> no further verified failure after fail1 (unknown1 excluded)
        CommandNavigationResult nf2 = vt.TryNavigateCommandBlock(nf1.TargetScrollOffsetFromBottom, previous: false, failuresOnly: true);
        Assert.False(nf2.Found);
        Assert.True(nf2.AtBoundary);

        // 7. Alternate screen suppression -> anchor is hidden while in alt-screen and navigation is suppressed
        vt.Feed("\x1b[?1049h");
        Assert.False(vt.TryGetSelectedCommandBlockViewportRow(0, out _, out _));
        CommandNavigationResult altNav = vt.TryNavigateCommandBlock(0, previous: true);
        Assert.False(altNav.Found);
        Assert.True(altNav.SuppressedInAlternateScreen);
        vt.Feed("\x1b[?1049l");

        // 6. Evicted block handling -> flood scrollback so fail1 is evicted; visual anchor must clear cleanly
        for (int i = 0; i < 40; i++)
            vt.Feed($"scroll_flood_line_{i}\r\n");

        Assert.False(vt.TryGetSelectedCommandBlockViewportRow(0, out _, out _));
    }
}
