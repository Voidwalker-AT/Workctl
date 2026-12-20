using System.Text.Json;
using WorkCtlNext.Assistant;
using WorkCtlNext.Core;
using WorkCtlNext.Providers;
using WorkCtlNext.TerminalEngine;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class CorrectnessHardeningTests
{
    private sealed class StubLlmClient(string? response) : ILocalLlmClient
    {
        public Task<string?> GenerateJsonCompletionAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken)
            => Task.FromResult(response);
    }

    // --- F-01: Unified Shell Action Boundary & Partial/Multiline Detection ---

    [Fact]
    public void VtTerminalBuffer_DetectsPartiallyTypedInput_AndMultilineContinuation()
    {
        var buf = new VtTerminalBuffer(80, 24);
        buf.Feed("\u001b]133;A\aPS C:\\> \u001b]133;B\a");
        Assert.Equal(ShellPromptState.CommandEditing, buf.PromptState);
        Assert.False(buf.HasPartiallyTypedInput);
        Assert.False(buf.IsMultilinePrompt);

        // User starts typing a command
        buf.Feed("git status");
        Assert.True(buf.HasPartiallyTypedInput);
        Assert.False(buf.IsMultilinePrompt);

        // User enters multiline continuation
        buf.Feed("\r\n>> ");
        Assert.True(buf.HasPartiallyTypedInput);
        Assert.True(buf.IsMultilinePrompt);

        // Command starts running -> input cleared
        buf.Feed("\u001b]133;C\a");
        Assert.Equal(ShellPromptState.CommandRunning, buf.PromptState);
        Assert.False(buf.HasPartiallyTypedInput);
    }

    [Theory]
    [InlineData(TerminalShellProfile.PowerShell)]
    [InlineData(TerminalShellProfile.WindowsPowerShell)]
    public void UnifiedShellAction_AllowsIdleVerifiedPowerShell_BlocksUnsafeStates(TerminalShellProfile profile)
    {
        string tempDir = Path.GetTempPath().TrimEnd('\\');
        var idle = new ShellReadinessSnapshot(
            TabId: 1,
            SessionPid: 4242,
            Profile: profile,
            WorkingDirectory: tempDir,
            PromptState: ShellPromptState.CommandEditing,
            IsAlternateScreen: false,
            HasActiveChildProcess: false,
            SessionExited: false,
            HasPartiallyTypedInput: false,
            IsMultilinePrompt: false);

        // 1. Idle verified prompt: InsertNoEnter allowed (AppendEnter == false)
        ShellActionDecision ins = ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.InsertNoEnter, "git status -sb", idle, expectedTabId: 1, expectedSessionPid: 4242, expectedProfile: profile);
        Assert.True(ins.Allowed);
        Assert.False(ins.AppendEnter);
        Assert.Equal("git status -sb", ins.SanitizedCommand);

        // 2. Idle verified prompt: DirectoryNavigation allowed (AppendEnter == true)
        ShellActionDecision nav = ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.DirectoryNavigation, tempDir, idle, expectedTabId: 1, expectedSessionPid: 4242, expectedProfile: profile);
        Assert.True(nav.Allowed);
        Assert.True(nav.AppendEnter);
        Assert.StartsWith("Set-Location -LiteralPath '", nav.SanitizedCommand);

        // 3. Partially typed command -> blocked with COPY fallback for BOTH Insert and Navigation
        var partial = idle with { HasPartiallyTypedInput = true };
        ShellActionDecision insPartial = ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.InsertNoEnter, "git status", partial);
        ShellActionDecision navPartial = ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.DirectoryNavigation, tempDir, partial);
        Assert.False(insPartial.Allowed);
        Assert.False(navPartial.Allowed);
        Assert.Equal("COPY", navPartial.FallbackAction);
        Assert.NotNull(navPartial.CopyFallbackCommand);

        // 4. Multiline prompt -> blocked
        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.DirectoryNavigation, tempDir, idle with { IsMultilinePrompt = true }).Allowed);

        // 5. Running command / Read-Host -> blocked
        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.DirectoryNavigation, tempDir, idle with { PromptState = ShellPromptState.CommandRunning }).Allowed);

        // 6. Active foreground child -> blocked
        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.InsertNoEnter, "git status", idle with { HasActiveChildProcess = true }).Allowed);

        // 7. Alternate screen -> blocked
        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.DirectoryNavigation, tempDir, idle with { IsAlternateScreen = true }).Allowed);

        // 8. Exited session -> blocked
        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.InsertNoEnter, "git status", idle with { SessionExited = true }).Allowed);

        // 9. Wrong tab / wrong PID / wrong shell profile -> blocked
        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.InsertNoEnter, "git status", idle, expectedTabId: 2).Allowed);
        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.InsertNoEnter, "git status", idle, expectedSessionPid: 9999).Allowed);
        Assert.False(ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.InsertNoEnter, "git status", idle, expectedProfile: TerminalShellProfile.Cmd).Allowed);
    }

    [Fact]
    public void UnifiedShellAction_CmdUnverified_FailsClosedWithCopyFallback()
    {
        string tempDir = Path.GetTempPath().TrimEnd('\\');
        var cmdUnknown = new ShellReadinessSnapshot(
            TabId: 3,
            SessionPid: 5555,
            Profile: TerminalShellProfile.Cmd,
            WorkingDirectory: tempDir,
            PromptState: ShellPromptState.Unknown,
            IsAlternateScreen: false,
            HasActiveChildProcess: false,
            SessionExited: false);

        ShellActionDecision nav = ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.DirectoryNavigation, tempDir, cmdUnknown);
        Assert.False(nav.Allowed);
        Assert.Equal("COPY", nav.FallbackAction);
        Assert.StartsWith("cd /d \"", nav.CopyFallbackCommand);

        ShellActionDecision ins = ConPtyTerminalSession.EvaluateShellAction(ShellActionKind.InsertNoEnter, "dir", cmdUnknown);
        Assert.False(ins.Allowed);
        Assert.Equal("COPY", ins.FallbackAction);
        Assert.Equal("dir", ins.CopyFallbackCommand);
    }

    // --- F-02: File Execution Advice Correctness ---

    [Fact]
    public void FileRunAdvisor_PreservesFullPath_ChecksExistence_ClassifiesExecutionRisk_AndQuotesSpecialChars()
    {
        string root = Path.Combine(Path.GetTempPath(), "workctl_f02_" + Guid.NewGuid().ToString("N")[..8]);
        string subDir = Path.Combine(root, "sub folder (v2)");
        string otherCwd = Path.Combine(root, "other_cwd");
        Directory.CreateDirectory(subDir);
        Directory.CreateDirectory(otherCwd);

        try
        {
            string pyFile = Path.Combine(subDir, "don't $run & test café.py");
            File.WriteAllText(pyFile, "print('ok')");

            WorkstationContextSnapshot ctx = WorkstationContextBuilder.Build(
                TerminalShellProfile.PowerShell,
                otherCwd,
                selectedFilePath: pyFile,
                overrideTools: ["python", "dotnet", "node", "pwsh"]);

            // 1. File outside CWD preserves FULL path (never discarded to bare filename) and quotes special/Unicode chars
            AssistantResponse pyAdvice = FileRunAdvisor.AdviseHowToRun(pyFile, ctx);
            Assert.False(pyAdvice.Refused);
            Assert.NotNull(pyAdvice.SuggestedCommand);
            Assert.Contains("sub folder (v2)", pyAdvice.SuggestedCommand, StringComparison.Ordinal);
            Assert.Contains("don''t $run & test café.py", pyAdvice.SuggestedCommand, StringComparison.Ordinal);
            Assert.Equal("Execution", pyAdvice.Risk); // NEVER ReadOnly for code execution!
            Assert.Contains("fs:exists", pyAdvice.Evidence);

            // 2. Nonexistent explicit full path refuses to fabricate a run command
            string missingPath = Path.Combine(subDir, "does_not_exist.py");
            AssistantResponse missingAdvice = FileRunAdvisor.AdviseHowToRun(missingPath, ctx);
            Assert.Null(missingAdvice.SuggestedCommand);
            Assert.Contains("fs:file-not-found", missingAdvice.Evidence);

            // 3. Documentation file remains ReadOnly
            string mdFile = Path.Combine(subDir, "README.md");
            File.WriteAllText(mdFile, "# Hello");
            AssistantResponse mdAdvice = FileRunAdvisor.AdviseHowToRun(mdFile, ctx);
            Assert.Equal("ReadOnly", mdAdvice.Risk);
            Assert.Contains("sub folder (v2)", mdAdvice.SuggestedCommand ?? string.Empty, StringComparison.Ordinal);

            // 4. CMD % expansion guard on file path
            string pctFile = Path.Combine(subDir, "100%safe.py");
            File.WriteAllText(pctFile, "print(1)");
            WorkstationContextSnapshot cmdCtx = WorkstationContextBuilder.Build(TerminalShellProfile.Cmd, otherCwd, pctFile, overrideTools: ["python"]);
            AssistantResponse cmdPct = FileRunAdvisor.AdviseHowToRun(pctFile, cmdCtx);
            Assert.True(cmdPct.Refused);
            Assert.Null(cmdPct.SuggestedCommand);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void FileRunAdvisor_ResolvesOwningWsctlProjectByRootPath_AndRespectsUlvoBinding()
    {
        string root = Path.Combine(Path.GetTempPath(), "workctl_ulvo_" + Guid.NewGuid().ToString("N")[..8]);
        string projA = Path.Combine(root, "Alpha");
        string projANested = Path.Combine(projA, "Nested");
        string unrelatedSimilar = Path.Combine(root, "AlphaBackup");
        Directory.CreateDirectory(projANested);
        Directory.CreateDirectory(unrelatedSimilar);

        try
        {
            var projects = new List<ProjectSummary>
            {
                new("alpha", "Alpha", "Alpha", projA, "active", "active", true, "ulvo", "none", true, []),
                new("alpha-nested", "AlphaNested", "Alpha/Nested", projANested, "active", "active", true, "ulvo", "none", true, [])
            };

            // Longest-prefix match picks nested project; similar name outside root matches NULL
            string nestedFile = Path.Combine(projANested, "train.py");
            File.WriteAllText(nestedFile, "print('train')");
            ProjectSummary? matched = WorkstationContextBuilder.ResolveOwningProject(nestedFile, projects);
            Assert.NotNull(matched);
            Assert.Equal("alpha-nested", matched!.Id);

            string unrelatedFile = Path.Combine(unrelatedSimilar, "train.py");
            File.WriteAllText(unrelatedFile, "print('other')");
            Assert.Null(WorkstationContextBuilder.ResolveOwningProject(unrelatedFile, projects));

            // ULVO-managed project: must NOT silently fall back to global PATH python or invent 'ulvo run'
            var ulvoInspection = new UlvoProjectInspection(
                Status: ProviderStatus.Available,
                ProjectPath: projANested,
                HasConnector: true,
                ComplianceVerdict: "compliant",
                ManifestName: "alpha-nested",
                PythonVersion: "3.11",
                PythonManager: "uv",
                EnvironmentMode: "managed",
                GpuRequired: false,
                GpuFramework: null,
                GpuCudaVersion: null,
                NativeManifests: ["pyproject.toml"],
                Diagnostics: [],
                EnvStatusChecked: false,
                EnvStatus: null,
                DurationMs: 12);

            WorkstationContextSnapshot ulvoCtx = WorkstationContextBuilder.Build(
                TerminalShellProfile.PowerShell,
                projANested,
                selectedFilePath: nestedFile,
                detectedProject: matched,
                overrideTools: ["python", "ulvo"],
                ulvoRuntime: ulvoInspection);

            AssistantResponse advice = FileRunAdvisor.AdviseHowToRun(nestedFile, ulvoCtx);
            Assert.False(advice.Refused);
            Assert.NotNull(advice.SuggestedCommand);
            Assert.StartsWith("ulvo inspect ", advice.SuggestedCommand, StringComparison.Ordinal);
            Assert.DoesNotContain("ulvo run", advice.SuggestedCommand, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("python train.py", advice.SuggestedCommand, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ulvo:managed-project", advice.Evidence);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    // --- F-03: Context-Bound Assistant Revalidation ---

    [Fact]
    public void AssistantContextValidator_DetectsAllContextDriftModes()
    {
        string dirA = Path.GetTempPath().TrimEnd('\\');
        string dirB = Environment.CurrentDirectory;

        var original = new AssistantRequestContext(
            RequestId: "req-1",
            TabId: 1,
            SessionPid: 1001,
            ShellProfile: TerminalShellProfile.PowerShell,
            WorkingDirectory: dirA,
            SelectedFilePath: Path.Combine(dirA, "a.py"),
            ProjectId: "proj-a",
            RuntimeBinding: "ulvo:3.11");

        var matchingShell = new ShellReadinessSnapshot(
            TabId: 1,
            SessionPid: 1001,
            Profile: TerminalShellProfile.PowerShell,
            WorkingDirectory: dirA,
            PromptState: ShellPromptState.CommandEditing,
            IsAlternateScreen: false,
            HasActiveChildProcess: false,
            SessionExited: false);

        // 1. Exact match -> valid
        Assert.True(AssistantContextValidator.RevalidateForInsertion(original, matchingShell, "git status", original.SelectedFilePath, "proj-a", "ulvo:3.11", true).IsValid);

        // 2. Tab switched -> invalid
        Assert.False(AssistantContextValidator.RevalidateForInsertion(original, matchingShell with { TabId = 2 }, "git status", original.SelectedFilePath, "proj-a", "ulvo:3.11", true).IsValid);

        // 3. Target tab closed -> invalid
        Assert.False(AssistantContextValidator.RevalidateForInsertion(original, matchingShell, "git status", original.SelectedFilePath, "proj-a", "ulvo:3.11", false).IsValid);

        // 4. Shell profile mismatch (PS -> CMD) -> invalid
        Assert.False(AssistantContextValidator.RevalidateForInsertion(original, matchingShell with { Profile = TerminalShellProfile.Cmd }, "git status", original.SelectedFilePath, "proj-a", "ulvo:3.11", true).IsValid);

        // 5. Working directory drifted -> invalid
        if (!ConPtyTerminalSession.PathsEqual(dirA, dirB))
            Assert.False(AssistantContextValidator.RevalidateForInsertion(original, matchingShell with { WorkingDirectory = dirB }, "git status", original.SelectedFilePath, "proj-a", "ulvo:3.11", true).IsValid);

        // 6. Selected file changed -> invalid
        Assert.False(AssistantContextValidator.RevalidateForInsertion(original, matchingShell, "git status", Path.Combine(dirA, "b.py"), "proj-a", "ulvo:3.11", true).IsValid);

        // 7. Project changed -> invalid
        Assert.False(AssistantContextValidator.RevalidateForInsertion(original, matchingShell, "git status", original.SelectedFilePath, "proj-b", "ulvo:3.11", true).IsValid);

        // 8. Runtime binding changed -> invalid
        Assert.False(AssistantContextValidator.RevalidateForInsertion(original, matchingShell, "git status", original.SelectedFilePath, "proj-a", "ulvo:3.12", true).IsValid);

        // 9. Prompt became busy/partially typed -> invalid
        Assert.False(AssistantContextValidator.RevalidateForInsertion(original, matchingShell with { HasPartiallyTypedInput = true }, "git status", original.SelectedFilePath, "proj-a", "ulvo:3.11", true).IsValid);
    }

    // --- F-04: Hybrid Architecture Never Degrades Verified Deterministic Commands ---

    [Fact]
    public async Task WorkCtlAssistantService_HybridPolicy_PreservesVerifiedDeterministicCommand()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        WorkstationContextSnapshot ctx = WorkstationContextBuilder.Build(
            TerminalShellProfile.PowerShell,
            Environment.CurrentDirectory,
            overrideTools: ["pwsh", "git", "ulvo"]);

        var llmSettings = new AssistantSettings { Mode = "DeterministicWithLocalAiExplanation" };
        // Local 1.5B LLM hallucinates an inferior/wrong command for 'ulvo ls' -> verified command preserved and conflicting enrichment rejected
        var inferiorLlm = new StubLlmClient("""{"answer":"Lists runtimes.","suggested_command":"ulvo --list-all-bogus","risk":"ReadOnly","explanation":"Shows managed ULVO runtimes."}""");
        var svc = new WorkCtlAssistantService(inferiorLlm, llmSettings);

        AssistantResponse res = await svc.AskAsync("list managed ulvo runtimes", ctx, useLocalLlm: true, cancellationToken: ct);
        Assert.Equal("ulvo ls", res.SuggestedCommand); // Verified deterministic command preserved!
        Assert.Equal("VerifiedCommand", res.AnswerSource);
        Assert.Equal("Rejected:ConflictingCommand", res.EnrichmentValidationOutcome);

        // Non-conflicting LLM enrichment on 'ulvo ls' -> verified command preserved and explanation enriched
        var validEnrichmentLlm = new StubLlmClient("""{"answer":"Lists runtimes.","suggested_command":"ulvo ls","risk":"ReadOnly","explanation":"Shows managed ULVO runtimes."}""");
        var svcValid = new WorkCtlAssistantService(validEnrichmentLlm, llmSettings);
        AssistantResponse resValid = await svcValid.AskAsync("list managed ulvo runtimes", ctx, useLocalLlm: true, cancellationToken: ct);
        Assert.Equal("ulvo ls", resValid.SuggestedCommand);
        Assert.Equal("AiAssistedExplanation", resValid.AnswerSource);
        Assert.Equal("hybrid-verified", resValid.BackendUsed);
        Assert.Equal("Shows managed ULVO runtimes.", resValid.Explanation);

        // Unmatched query -> safe read-only LLM suggestion explicitly labeled UnverifiedAiSuggestion
        var novelLlm = new StubLlmClient("""{"answer":"Check WSL status first.","suggested_command":"wsl --status","risk":"ReadOnly","explanation":"Inspects active WSL2 status without disrupting running distributions."}""");
        var svc2 = new WorkCtlAssistantService(novelLlm, llmSettings);
        AssistantResponse res2 = await svc2.AskAsync("wsl2 vhdx hyperv", ctx, useLocalLlm: true, cancellationToken: ct);
        Assert.Equal("UnverifiedAiSuggestion", res2.AnswerSource);
        Assert.False(string.IsNullOrWhiteSpace(res2.Uncertainty));
    }

    // --- F-07: AsyncRequestGate Controlled Race Fixture (No Arbitrary Sleeps) ---

    [Fact]
    public async Task AsyncRequestGate_RejectsStaleCompletions_AndCancelsOnCloseOrDispose()
    {
        using var gate = new AsyncRequestGate();
        var tcs1 = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tcs2 = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        using AsyncRequestTicket ticket1 = gate.Begin();
        Assert.True(gate.IsCurrent(ticket1.Generation));
        Assert.False(ticket1.Token.IsCancellationRequested);

        // Request 2 supersedes Request 1
        using AsyncRequestTicket ticket2 = gate.Begin();
        Assert.True(ticket1.Token.IsCancellationRequested);
        Assert.False(gate.IsCurrent(ticket1.Generation));
        Assert.True(gate.IsCurrent(ticket2.Generation));

        // Request 2 completes first, then stale Request 1 completes later -> Request 1 must NOT overwrite
        string applied = string.Empty;
        tcs2.SetResult("fresh-result");
        string res2 = await tcs2.Task;
        if (gate.IsCurrent(ticket2.Generation))
            applied = res2;

        tcs1.SetResult("stale-result");
        string res1 = await tcs1.Task;
        if (gate.IsCurrent(ticket1.Generation))
            applied = res1;

        Assert.Equal("fresh-result", applied);

        // Drawer close cancels current generation
        gate.CancelCurrent();
        Assert.False(gate.IsCurrent(ticket2.Generation));
        Assert.True(ticket2.Token.IsCancellationRequested);

        // Window dispose invalidates future Begin calls cleanly
        gate.Dispose();
        Assert.True(gate.IsDisposed);
        using AsyncRequestTicket afterDispose = gate.Begin();
        Assert.True(afterDispose.Token.IsCancellationRequested);
        Assert.False(gate.IsCurrent(afterDispose.Generation));
    }

    [Fact]
    public async Task AsyncRequestGate_ConcurrentSupersessionAndDisposal_NeverThrowsObjectDisposedException()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var gate = new AsyncRequestGate();
        var workerStarted = new ManualResetEventSlim(false);
        var allowWorkerToInspect = new ManualResetEventSlim(false);
        var callbackRan = new ManualResetEventSlim(false);
        Exception? workerException = null;

        AsyncRequestTicket ticket1 = gate.Begin(TimeSpan.FromSeconds(30));

        // Register a cancellation callback that re-enters gate.IsCurrent() to verify cancellation runs outside _lock (no deadlock).
        using CancellationTokenRegistration reg = ticket1.Token.Register(() =>
        {
            _ = gate.IsCurrent(ticket1.Generation);
            callbackRan.Set();
        });

        Task worker1 = Task.Factory.StartNew(() =>
        {
            try
            {
                using (ticket1)
                {
                    workerStarted.Set();
                    allowWorkerToInspect.Wait(ct);

                    // Worker reads Token AFTER Request 2 superseded Request 1 AND AFTER gate.CancelCurrent() / gate.Dispose().
                    // Previously this threw ObjectDisposedException because gate.Begin() disposed ticket1's CTS.
                    CancellationToken tokenAfterSupersession = ticket1.Token;
                    Assert.True(tokenAfterSupersession.IsCancellationRequested);
                    using CancellationTokenRegistration lateReg = tokenAfterSupersession.Register(() => { });
                }
            }
            catch (Exception ex)
            {
                workerException = ex;
            }
        }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        Assert.True(workerStarted.Wait(TimeSpan.FromSeconds(5), ct));

        // Supersede ticket1 with ticket2, then cancel and dispose gate while worker1 still owns ticket1.
        using AsyncRequestTicket ticket2 = gate.Begin(TimeSpan.FromSeconds(30));
        Assert.True(callbackRan.Wait(TimeSpan.FromSeconds(5), ct), "Cancellation callback should run outside gate lock without deadlock.");
        gate.CancelCurrent();
        gate.Dispose();

        // Now let worker1 inspect ticket1.Token and dispose ticket1.
        allowWorkerToInspect.Set();
        await worker1;

        Assert.Null(workerException);

        // Double-dispose of both ticket and gate must be idempotent and never throw.
        ticket1.Dispose();
        ticket2.Dispose();
        gate.Dispose();
    }

    [Fact]
    public void PowerShellUnicodeQuoting_EscapesAllSingleQuoteDelimiters_AndRejectsControlCharacters()
    {
        // U+0027, U+2018, U+2019, U+201A, U+201B must all be doubled inside single-quoted PowerShell literals
        string tricky = "a'b\u2018c\u2019d\u201Ae\u201Bf $(whoami) & calc";
        string quoted = ConPtyTerminalSession.QuotePowerShellLiteral(tricky);
        Assert.StartsWith("'", quoted, StringComparison.Ordinal);
        Assert.EndsWith("'", quoted, StringComparison.Ordinal);
        Assert.Contains("''", quoted, StringComparison.Ordinal);
        Assert.Contains("\u2018\u2018", quoted, StringComparison.Ordinal);
        Assert.Contains("\u2019\u2019", quoted, StringComparison.Ordinal);
        Assert.Contains("\u201A\u201A", quoted, StringComparison.Ordinal);
        Assert.Contains("\u201B\u201B", quoted, StringComparison.Ordinal);

        // Control / newline characters must be rejected cleanly
        Assert.False(ConPtyTerminalSession.TryBuildDirectoryNavigationSyntax("C:\\temp\nevil", TerminalShellProfile.PowerShell, out _, out string? err));
        Assert.NotNull(err);
        Assert.False(ConPtyTerminalSession.TryBuildDirectoryNavigationSyntax("C:\\temp\revil", TerminalShellProfile.PowerShell, out _, out _));

        WorkstationContextSnapshot ctx = WorkstationContextBuilder.Build(TerminalShellProfile.PowerShell, Environment.CurrentDirectory, overrideTools: ["python"]);
        AssistantResponse nlResp = FileRunAdvisor.AdviseHowToRun("C:\\temp\\a\nb.py", ctx);
        Assert.True(nlResp.Refused);
        Assert.Null(nlResp.SuggestedCommand);
    }

    [Fact]
    public async Task PowerShellUnicodeQuoting_LiveVerification_PowerShell7AndWindowsPowerShell51()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Path.Combine(Path.GetTempPath(), "workctl_psquote_" + Guid.NewGuid().ToString("N")[..8]);
        string canary = Path.Combine(root, "INJECTED_CANARY.txt");
        // Directory and file name containing ASCII apostrophe + all four PowerShell Unicode single-quote delimiters + injection payload
        string unicodeDir = Path.Combine(root, "dir's \u2018left\u2019 \u201Alow\u201B & $x");
        string unicodeFile = Path.Combine(unicodeDir, "test\u2019;Set-Content -Path canary -Value pwned;.py");
        Directory.CreateDirectory(unicodeDir);
        File.WriteAllText(unicodeFile, "print('safe')");

        try
        {
            string quotedDir = ConPtyTerminalSession.QuotePowerShellLiteral(unicodeDir);
            string quotedFile = ConPtyTerminalSession.QuotePowerShellLiteral(unicodeFile);

            // Resolve trusted shell executables via WorkCtl's own discovery rather than relying on accidental runner PATH (R7.3A).
            WorkctlPathsConfig pathsConfig = WorkctlPathsConfig.FromEnvironment();
            var pwshRes = ConPtyTerminalSession.TryResolveShellProfile(
                TerminalShellProfile.PowerShell, pathsConfig, allowSilentFallback: false);
            var winPsRes = ConPtyTerminalSession.TryResolveShellProfile(
                TerminalShellProfile.WindowsPowerShell, pathsConfig, allowSilentFallback: false);
            Assert.True(pwshRes.Resolved && !string.IsNullOrWhiteSpace(pwshRes.ResolvedExecutable),
                $"Trusted PowerShell 7 executable not found: {pwshRes.FallbackReason}");
            Assert.True(winPsRes.Resolved && !string.IsNullOrWhiteSpace(winPsRes.ResolvedExecutable),
                $"Trusted Windows PowerShell 5.1 executable not found: {winPsRes.FallbackReason}");

            string[] shells = [pwshRes.ResolvedExecutable!, winPsRes.ResolvedExecutable!];
            int verifiedShells = 0;

            foreach (string shell in shells)
            {
                // Verify both Test-Path -LiteralPath and Set-Location -LiteralPath resolve the exact path without executing any payload
                string script = $"if (-not (Test-Path -LiteralPath {quotedFile})) {{ exit 11 }}; Set-Location -LiteralPath {quotedDir}; Write-Output 'OK_SAFE'";
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = shell,
                    WorkingDirectory = root,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("-NoProfile");
                psi.ArgumentList.Add("-NonInteractive");
                psi.ArgumentList.Add("-Command");
                psi.ArgumentList.Add(script);

                using var proc = System.Diagnostics.Process.Start(psi)!;
                string stdOut = await proc.StandardOutput.ReadToEndAsync(ct);
                await proc.WaitForExitAsync(ct);

                Assert.Equal(0, proc.ExitCode);
                Assert.Contains("OK_SAFE", stdOut, StringComparison.Ordinal);
                Assert.False(File.Exists(canary), $"Canary file must not be created by {shell}");
                verifiedShells++;
            }

            Assert.Equal(2, verifiedShells);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    // --- F-05, F-06, F-08: Task Manager Full-Snapshot Search, Sampled CPU, Compact Agent CLI ---

    [Fact]
    public async Task CapabilityDispatcher_TasksList_CompactByDefault_DetailedOnRequest()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var dispatcher = new CapabilityDispatcher(WorkctlPathsConfig.FromEnvironment(), new ProcessRunner());

        DispatchOutcome compactOut = await dispatcher.DispatchAsync(
            new CapabilityInvocationRequest("windows.processes", Limit: 10, Detailed: false), ct);
        DispatchOutcome detailedOut = await dispatcher.DispatchAsync(
            new CapabilityInvocationRequest("windows.processes", Limit: 10, Detailed: true), ct);

        Assert.True(compactOut.Envelope.Ok);
        Assert.True(detailedOut.Envelope.Ok);

        string compactJson = JsonSerializer.Serialize(compactOut.Envelope, JsonDefaults.Compact);
        string detailedJson = JsonSerializer.Serialize(detailedOut.Envelope, JsonDefaults.Compact);

        Assert.Contains("\"mode\":\"compact\"", compactJson, StringComparison.Ordinal);
        Assert.Contains("\"workingSetMb\":", compactJson, StringComparison.Ordinal);
        Assert.True(compactJson.Length < detailedJson.Length, $"Expected compact JSON ({compactJson.Length}B) < detailed JSON ({detailedJson.Length}B).");
    }

    [Fact]
    public void WindowsTelemetryProvider_FullSnapshotSearch_FindsCurrentProcessByPidAndName()
    {
        var provider = new WindowsTelemetryProvider(WorkctlPathsConfig.FromEnvironment());
        int myPid = Environment.ProcessId;
        ProcessListSnapshot snap = provider.GetProcesses(limit: 5, sort: ProcessSortField.Memory, filter: myPid.ToString(), resolveOwners: false);
        Assert.Contains(snap.TopProcesses, p => p.Pid == myPid);
        Assert.NotNull(snap.AllProcesses);
    }

    [Fact]
    public void LocalAiRuntimeDiscovery_RejectsNonLoopback_AndSupportsExplicitOverrides()
    {
        Assert.Equal("http://127.0.0.1:19999/v1/chat/completions", LocalAiRuntimeDiscovery.ResolveEndpointUrl("http://127.0.0.1:19999/v1/chat/completions"));
        Assert.Equal("custom-local-model", LocalAiRuntimeDiscovery.ResolveModelName("custom-local-model"));
        Assert.Throws<ArgumentException>(() => new LocalOpenAiCompatibleLlmClient("https://api.openai.com/v1/chat/completions"));
    }

    [Fact]
    public void LocalLearningStore_OptInDisabledByDefault_InspectAndClearWork()
    {
        string tempStore = Path.Combine(Path.GetTempPath(), $"workctl_learn_{Guid.NewGuid():N}.json");
        try
        {
            var store = new LocalLearningStore(tempStore, enabled: false);
            Assert.False(store.Enabled);
            store.RecordSelection("git status -sb", "guide", Environment.CurrentDirectory, accepted: true);
            Assert.Empty(store.InspectEvents());

            store.Enabled = true;
            store.RecordSelection("git status -sb --secret-token=abc123", "guide", Environment.CurrentDirectory, accepted: true);
            IReadOnlyList<LocalUsageEvent> events = store.InspectEvents();
            Assert.Single(events);
            Assert.Equal("git status", events[0].CommandStem); // Never stores secret flags/arguments
            Assert.True(store.GetHeuristicFrequencyBoost("git status", "guide") > 0);

            store.Clear();
            Assert.Empty(store.InspectEvents());
            Assert.False(File.Exists(tempStore));
        }
        finally
        {
            try { if (File.Exists(tempStore)) File.Delete(tempStore); } catch { }
        }
    }
}
