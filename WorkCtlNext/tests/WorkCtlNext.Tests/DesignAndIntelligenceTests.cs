using System.Diagnostics;
using WorkCtlNext.Assistant;
using WorkCtlNext.Core;
using WorkCtlNext.Providers;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class DesignAndIntelligenceTests
{
    private static WorkstationContextSnapshot MakeContext(string? selectedFile = null) => new(
        ShellProfile: "PowerShell",
        WorkingDirectory: @"E:\Workspace\Active\WorkCtlNext",
        SelectedFilePath: selectedFile,
        SelectedFileExtension: selectedFile is null ? null : Path.GetExtension(selectedFile),
        SelectedFileSizeBytes: selectedFile is null ? null : 128,
        SelectedFileExcludedForPrivacy: false,
        DetectedProjectName: "WorkCtlNext",
        DetectedProjectCategory: "Active",
        AvailableTools: ["pwsh", "dotnet", "python", "git", "ulvo", "utavo"],
        NearbyProjectMarkers: ["WorkCtlNext.slnx"],
        DetectedProjectId: "workctl-next",
        DetectedProjectRoot: @"E:\Workspace\Active\WorkCtlNext");

    [Theory]
    [InlineData("hi")]
    [InlineData("Hi!")]
    [InlineData("hello")]
    [InlineData("hey")]
    [InlineData("thanks")]
    [InlineData("thank you")]
    public void GreetingsAndConversation_NeverSuggestShellCommands(string query)
    {
        AssistantResponse resp = DeterministicWorkCtlAdvisor.Answer(query, MakeContext());

        Assert.False(resp.Refused);
        Assert.Null(resp.SuggestedCommand);
        Assert.Equal("ConversationalResponse", resp.AnswerSource);
        Assert.DoesNotContain("Get-ChildItem", resp.Answer, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GuideCatalog_ShortGreetingToken_DoesNotMatchHiddenFilesSubstring()
    {
        IReadOnlyList<RankedGuideHit> hits = GuideCatalog.SearchRankedWithScores("hi", limit: 4, minScore: 1);
        Assert.Empty(hits);
    }

    [Theory]
    [InlineData("What is ULVO?", "Unified Local Vault")]
    [InlineData("How does UTAVO work?", "Universal Test and Verification Orchestrator")]
    public void ArchitectureQuestions_ReturnGroundedArchitectureWithoutForcingCommand(string query, string expectedPhrase)
    {
        AssistantResponse resp = DeterministicWorkCtlAdvisor.Answer(query, MakeContext());

        Assert.False(resp.Refused);
        Assert.Null(resp.SuggestedCommand);
        Assert.Equal("GroundedArchitecture", resp.AnswerSource);
        Assert.Contains(expectedPhrase, resp.Answer, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CommandDiscoveryAndMachineInspection_ReturnVerifiedCommands()
    {
        AssistantResponse ulvoResp = DeterministicWorkCtlAdvisor.Answer("How do I list ULVO environments?", MakeContext());
        Assert.False(ulvoResp.Refused);
        Assert.NotNull(ulvoResp.SuggestedCommand);
        Assert.Contains("ulvo ls", ulvoResp.SuggestedCommand, StringComparison.OrdinalIgnoreCase);

        AssistantResponse ramResp = DeterministicWorkCtlAdvisor.Answer("What is consuming RAM?", MakeContext());
        Assert.False(ramResp.Refused);
        Assert.NotNull(ramResp.SuggestedCommand);
        Assert.Contains("WorkingSet64", ramResp.SuggestedCommand, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AmbiguousOrUnknownQuery_RequestsClarificationInsteadOfForcingCommand()
    {
        AssistantResponse resp = DeterministicWorkCtlAdvisor.Answer("xyzzy frobnicator", MakeContext());

        Assert.False(resp.Refused);
        Assert.Null(resp.SuggestedCommand);
        Assert.Equal("ClarificationRequested", resp.AnswerSource);
    }

    [Fact]
    public void AssistantToolDispatcher_AllowsReadOnlyTools_RejectsUnknownAndEnforcesBudget()
    {
        WorkstationContextSnapshot ctx = MakeContext(@"E:\Temp\demo.py");

        AssistantToolCallResult proj = AssistantToolDispatcher.ExecuteReadOnly(new("resolve_project"), ctx);
        Assert.True(proj.Allowed && proj.Succeeded);
        Assert.Contains("WorkCtlNext", proj.Summary);

        AssistantToolCallResult docs = AssistantToolDispatcher.ExecuteReadOnly(
            new("search_docs", new Dictionary<string, string> { ["query"] = "utavo doctor" }), ctx);
        Assert.True(docs.Allowed && docs.Succeeded);
        Assert.Contains("utavo doctor", docs.Summary, StringComparison.OrdinalIgnoreCase);

        AssistantToolCallResult unknown = AssistantToolDispatcher.ExecuteReadOnly(new("exec_shell"), ctx);
        Assert.False(unknown.Allowed);
        Assert.False(unknown.Succeeded);

        AssistantToolCallResult overBudget = AssistantToolDispatcher.ExecuteReadOnly(
            new("inspect_ulvo"), ctx, priorCallsInTurn: AssistantToolDispatcher.MaxToolCallsPerTurn);
        Assert.False(overBudget.Allowed);
        Assert.Contains("budget", overBudget.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WorkCtlSettingsStore_HonorsEnvironmentVariableOverride_InFullIsolation()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "workctl_env_iso_" + Guid.NewGuid().ToString("N"));
        string isolatedFile = Path.Combine(tempDir, "settings.json");
        string? prev = Environment.GetEnvironmentVariable(WorkCtlSettingsStore.SettingsPathEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(WorkCtlSettingsStore.SettingsPathEnvVar, isolatedFile);
            var store = new WorkCtlSettingsStore();
            Assert.Equal(Path.GetFullPath(isolatedFile), store.SettingsFilePath);

            SettingsLoadResult loaded = store.Load();
            loaded.Settings.Appearance.FontSize = 15;
            SettingsSaveResult saved = store.Save(loaded.Settings, loaded.Settings.Revision);
            Assert.True(saved.Succeeded);
            Assert.True(File.Exists(isolatedFile));
        }
        finally
        {
            Environment.SetEnvironmentVariable(WorkCtlSettingsStore.SettingsPathEnvVar, prev);
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    // --- Phase 5 (F-04): Settings Path Parsing, Validation, Isolation & Child-Shell Non-Leakage ---
    [Fact]
    public void SettingsPathArgParser_SupportsBothForms_AndRejectsMissingValues()
    {
        Assert.True(WorkCtlSettingsStore.TryParseSettingsPathArg(["--settings-path", @"C:\Temp\a.json"], out string? p1, out string? err1));
        Assert.Equal(@"C:\Temp\a.json", p1);
        Assert.Null(err1);

        Assert.True(WorkCtlSettingsStore.TryParseSettingsPathArg(["--settings-path=C:\\Temp\\b.json"], out string? p2, out string? err2));
        Assert.Equal(@"C:\Temp\b.json", p2);
        Assert.Null(err2);

        Assert.False(WorkCtlSettingsStore.TryParseSettingsPathArg(["--settings-path"], out _, out string? err3));
        Assert.NotNull(err3);

        Assert.False(WorkCtlSettingsStore.TryParseSettingsPathArg(["--settings-path="], out _, out string? err4));
        Assert.NotNull(err4);
    }

    [Theory]
    [InlineData(@"\\evil-server\share\settings.json")]
    [InlineData(@"//evil-server/share/settings.json")]
    [InlineData(@"\\?\C:\Temp\settings.json")]
    [InlineData(@"\\.\pipe\workctl")]
    [InlineData(@"C:\Temp\settings.txt")]
    [InlineData(@"   ")]
    public void SettingsPathValidator_RejectsUncDeviceNonJsonAndBlankPaths(string badPath)
    {
        Assert.False(WorkCtlSettingsStore.TryValidateSettingsFilePath(badPath, out _, out string? error));
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Throws<ArgumentException>(() => new WorkCtlSettingsStore(badPath));
    }

    [Fact]
    public void SettingsPathValidator_RejectsExistingDirectory_AndIsolatesRevisionConflicts()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "workctl_iso_dir_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            Assert.False(WorkCtlSettingsStore.TryValidateSettingsFilePath(tempDir, out _, out string? dirErr));
            Assert.Contains("directory", dirErr, StringComparison.OrdinalIgnoreCase);

            string isoPath = Path.Combine(tempDir, "isolated.json");
            var storeA = new WorkCtlSettingsStore(isoPath);
            var storeB = new WorkCtlSettingsStore(isoPath);

            SettingsLoadResult loadA = storeA.Load();
            SettingsLoadResult loadB = storeB.Load();

            loadA.Settings.Appearance.FontSize = 14;
            Assert.True(storeA.Save(loadA.Settings, loadA.Settings.Revision).Succeeded);

            // Second instance saving with stale revision must trigger conflict in isolation
            loadB.Settings.Appearance.FontSize = 16;
            SettingsSaveResult conflict = storeB.Save(loadB.Settings, loadB.Settings.Revision);
            Assert.False(conflict.Succeeded);
            Assert.True(conflict.ConflictDetected);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ExplicitSettingsPath_DoesNotLeakIntoSpawnedCmdOrPowerShellChildProcesses()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "workctl_noleak_" + Guid.NewGuid().ToString("N"));
        string isoPath = Path.Combine(tempDir, "isolated.json");
        string? prev = Environment.GetEnvironmentVariable(WorkCtlSettingsStore.SettingsPathEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(WorkCtlSettingsStore.SettingsPathEnvVar, null);
            Assert.True(WorkCtlSettingsStore.TryParseSettingsPathArg(["--settings-path", isoPath], out string? parsed, out _));
            var store = new WorkCtlSettingsStore(parsed);
            Assert.Equal(Path.GetFullPath(isoPath), store.SettingsFilePath);

            // Process environment must NOT be mutated
            Assert.Null(Environment.GetEnvironmentVariable(WorkCtlSettingsStore.SettingsPathEnvVar));

            // Newly spawned CMD child must NOT see WORKCTL_SETTINGS_PATH
            using var cmdProc = Process.Start(new ProcessStartInfo("cmd.exe", "/c echo [%WORKCTL_SETTINGS_PATH%]")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            })!;
            string cmdOut = cmdProc.StandardOutput.ReadToEnd().Trim();
            Assert.True(cmdProc.WaitForExit(5000));
            Assert.DoesNotContain(isoPath, cmdOut, StringComparison.OrdinalIgnoreCase);

            // Newly spawned PowerShell child must NOT see WORKCTL_SETTINGS_PATH
            using var psProc = Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -Command \"Write-Output ('[' + $env:WORKCTL_SETTINGS_PATH + ']')\"")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            })!;
            string psOut = psProc.StandardOutput.ReadToEnd().Trim();
            Assert.True(psProc.WaitForExit(8000));
            Assert.Equal("[]", psOut);
        }
        finally
        {
            Environment.SetEnvironmentVariable(WorkCtlSettingsStore.SettingsPathEnvVar, prev);
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    // --- Phase 6 & 7 (F-05): Architecture Topic Resolution & ULVO/UTAVO Knowledge Regression ---
    [Theory]
    [InlineData("What is Docker?")]
    [InlineData("What is my IP?")]
    [InlineData("What is this?")]
    [InlineData("Unknown product architecture")]
    [InlineData("Docker architecture overview")]
    [InlineData("Explain Kubernetes architecture")]
    [InlineData("system management runtime tool")]
    public void UnrelatedArchitectureOrGenericQueries_NeverReturnUlvoOrUtavo(string query)
    {
        AssistantResponse resp = DeterministicWorkCtlAdvisor.Answer(query, MakeContext());

        Assert.False(resp.Refused);
        Assert.Null(resp.SuggestedCommand);
        Assert.Equal("ClarificationRequested", resp.AnswerSource);
        Assert.DoesNotContain("ulvo.architecture", string.Join(",", resp.Evidence), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("utavo.architecture", string.Join(",", resp.Evidence), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UlvoAndUtavoInteractionQuestion_ReturnsCombinedGroundedArchitecture()
    {
        AssistantResponse resp = DeterministicWorkCtlAdvisor.Answer("How do ULVO and UTAVO interact?", MakeContext());

        Assert.False(resp.Refused);
        Assert.Null(resp.SuggestedCommand);
        Assert.Equal("GroundedArchitecture", resp.AnswerSource);
        Assert.Contains("v1.6.x", resp.Answer, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("v1.0.x", resp.Answer, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("guide:ulvo.architecture", resp.Evidence);
        Assert.Contains("guide:utavo.architecture", resp.Evidence);
    }

    [Theory]
    [InlineData("hi, check ulvo status", "ulvo")]
    [InlineData("thanks, what is consuming RAM?", "WorkingSet64")]
    public void MixedGreetingAndCommandQuery_IsNotSwallowedAsGreeting(string query, string expectedCommandFragment)
    {
        AssistantResponse resp = DeterministicWorkCtlAdvisor.Answer(query, MakeContext());

        Assert.False(resp.Refused);
        Assert.NotEqual("ConversationalResponse", resp.AnswerSource);
        Assert.NotNull(resp.SuggestedCommand);
        Assert.Contains(expectedCommandFragment, resp.SuggestedCommand, StringComparison.OrdinalIgnoreCase);
    }
}
