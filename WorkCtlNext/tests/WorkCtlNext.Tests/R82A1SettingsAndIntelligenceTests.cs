using System.Text;
using System.Text.Json;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Ipc;
using WorkCtlNext.ShellIntegration;
using WorkCtlNext.TerminalEngine;
using Xunit;

namespace WorkCtlNext.Tests;

[Collection("HostIntegrationLiveProcess")]
public sealed class R82A1SettingsAndIntelligenceTests
{
    private static string CreateTempSettingsPath(string name)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"workctl_r82a1_settings_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, name);
    }

    [Fact]
    public void SettingsStore_LoadsCanonicalCamelCase_AndSerializesCanonicalCamelCase()
    {
        string path = CreateTempSettingsPath("settings.json");
        try
        {
            File.WriteAllText(path, """
            {
              "schemaVersion": 1,
              "revision": 3,
              "intelligence": {
                "enableCommandKnowledge": true,
                "enableWorkspaceContextIntelligence": true,
                "enableNativePowerShellCompletion": true,
                "enableNativePowerShellPredictor": true,
                "enableSuggestionFeedbackCapture": false
              },
              "liveControl": {
                "enabled": true,
                "allowMutations": false
              }
            }
            """);

            var store = new WorkCtlSettingsStore(path);
            SettingsLoadResult load = store.Load();
            Assert.True(load.LoadedFromDisk);
            Assert.False(load.RecoveredFromCorruption);
            Assert.True(load.Settings.Intelligence.EnableNativePowerShellCompletion);
            Assert.True(load.Settings.Intelligence.EnableNativePowerShellPredictor);
            Assert.False(load.Settings.Intelligence.EnableSuggestionFeedbackCapture);
            Assert.False(load.Settings.LiveControl.AllowMutations);

            SettingsSaveResult save = store.Save(load.Settings, expectedRevision: load.Settings.Revision);
            Assert.True(save.Succeeded);
            string savedJson = File.ReadAllText(path);
            Assert.Contains("\"enableNativePowerShellCompletion\": true", savedJson, StringComparison.Ordinal);
            Assert.Contains("\"enableNativePowerShellPredictor\": true", savedJson, StringComparison.Ordinal);
            Assert.DoesNotContain("\"EnableNativePowerShellCompletion\"", savedJson, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SettingsStore_LoadsHistoricalPascalCaseAndMixedCase_ActivatingNativeIntelligence()
    {
        string path = CreateTempSettingsPath("settings.json");
        try
        {
            // Exact Incident B fixture shape (PascalCase + mixed-case)
            File.WriteAllText(path, """
            {
              "Revision": 2,
              "Intelligence": {
                "EnableCommandKnowledge": true,
                "EnableWorkspaceContextIntelligence": true,
                "EnableNativePowerShellCompletion": true,
                "enableNativePowerShellPredictor": true,
                "EnableSuggestionFeedbackCapture": false
              },
              "Assistant": {
                "Mode": "DeterministicOnly",
                "EnableLocalAi": false
              }
            }
            """);

            var store = new WorkCtlSettingsStore(path);
            SettingsLoadResult load = store.Load();
            Assert.True(load.LoadedFromDisk);
            Assert.False(load.RecoveredFromCorruption);
            Assert.True(load.Settings.Intelligence.EnableCommandKnowledge);
            Assert.True(load.Settings.Intelligence.EnableWorkspaceContextIntelligence);
            Assert.True(load.Settings.Intelligence.EnableNativePowerShellCompletion);
            Assert.True(load.Settings.Intelligence.EnableNativePowerShellPredictor);
            Assert.False(load.Settings.Intelligence.EnableSuggestionFeedbackCapture);
            Assert.Equal("DeterministicOnly", load.Settings.Assistant.Mode);
            // Unknown field EnableLocalAi is preserved for forward compatibility
            Assert.NotNull(load.Settings.Assistant.UnknownFields);
            Assert.True(load.Settings.Assistant.UnknownFields!.ContainsKey("EnableLocalAi"));
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SettingsStore_PreservesUnknownFieldsAcrossRoundTrip()
    {
        string path = CreateTempSettingsPath("settings.json");
        try
        {
            File.WriteAllText(path, """
            {
              "schemaVersion": 1,
              "revision": 1,
              "futureTopLevelFlag": "keep-me",
              "intelligence": {
                "enableNativePowerShellCompletion": true,
                "futureIntelOption": 42
              }
            }
            """);

            var store = new WorkCtlSettingsStore(path);
            SettingsLoadResult load = store.Load();
            Assert.True(load.LoadedFromDisk);
            Assert.True(load.Settings.UnknownFields!.ContainsKey("futureTopLevelFlag"));
            Assert.True(load.Settings.Intelligence.UnknownFields!.ContainsKey("futureIntelOption"));

            SettingsSaveResult save = store.Save(load.Settings, expectedRevision: load.Settings.Revision);
            Assert.True(save.Succeeded);

            SettingsLoadResult reloaded = store.Load();
            Assert.Equal("keep-me", reloaded.Settings.UnknownFields!["futureTopLevelFlag"].GetString());
            Assert.Equal(42, reloaded.Settings.Intelligence.UnknownFields!["futureIntelOption"].GetInt32());
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SettingsStore_DuplicateCaseVariantKeys_DeterministicAndSecuritySafe()
    {
        string path = CreateTempSettingsPath("settings.json");
        try
        {
            File.WriteAllText(path, """
            {
              "schemaVersion": 1,
              "revision": 1,
              "liveControl": {
                "enabled": true,
                "AllowMutations": true,
                "allowMutations": false
              },
              "startup": {
                "ConfirmCloseActiveEditor": false,
                "confirmCloseActiveEditor": true
              },
              "intelligence": {
                "EnableNativePowerShellCompletion": false,
                "enableNativePowerShellCompletion": true
              }
            }
            """);

            var store = new WorkCtlSettingsStore(path);
            SettingsLoadResult load = store.Load();
            Assert.True(load.LoadedFromDisk);
            Assert.False(load.Settings.LiveControl.AllowMutations);
            Assert.True(load.Settings.Startup.ConfirmCloseActiveEditor);
            Assert.True(load.Settings.Intelligence.EnableNativePowerShellCompletion);
            Assert.Contains(load.Warnings, w => w.Contains("allowMutations", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(load.Warnings, w => w.Contains("confirmCloseActiveEditor", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SettingsStore_SecurityConflict_ReverseOrderStillFailsSafe()
    {
        string path = CreateTempSettingsPath("settings.json");
        try
        {
            File.WriteAllText(path, """
            {
              "liveControl": {
                "allowMutations": false,
                "AllowMutations": true
              },
              "intelligence": {
                "enableSuggestionFeedbackCapture": false,
                "EnableSuggestionFeedbackCapture": true
              }
            }
            """);

            var store = new WorkCtlSettingsStore(path);
            SettingsLoadResult load = store.Load();
            Assert.True(load.LoadedFromDisk);
            Assert.False(load.Settings.LiveControl.AllowMutations);
            Assert.False(load.Settings.Intelligence.EnableSuggestionFeedbackCapture);
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SettingsStore_MalformedJson_QuarantinesAndFallsBackToDefaults()
    {
        string path = CreateTempSettingsPath("settings.json");
        try
        {
            File.WriteAllText(path, "{ broken json ::: ");
            var store = new WorkCtlSettingsStore(path);
            SettingsLoadResult load = store.Load();
            Assert.False(load.LoadedFromDisk);
            Assert.True(load.RecoveredFromCorruption);
            Assert.NotNull(load.QuarantinedCorruptPath);
            Assert.True(File.Exists(load.QuarantinedCorruptPath));
            Assert.False(load.Settings.LiveControl.AllowMutations);
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ActivationDiagnostics_ClassifiesAllFiveStatesDeterministically()
    {
        var disabledAll = new IntelligenceSettings { EnableCommandKnowledge = false, EnableWorkspaceContextIntelligence = false };
        Assert.Equal("unavailable", PowerShellIntegrationScripts.EvaluateActivationStatus(disabledAll, true, true, true).Label);

        var historyOnly = new IntelligenceSettings { EnableNativePowerShellCompletion = false, EnableNativePowerShellPredictor = false };
        Assert.Equal("history-only", PowerShellIntegrationScripts.EvaluateActivationStatus(historyOnly, true, true, true).Label);

        var enabled = new IntelligenceSettings { EnableNativePowerShellCompletion = true, EnableNativePowerShellPredictor = true };
        Assert.Equal("unavailable", PowerShellIntegrationScripts.EvaluateActivationStatus(enabled, true, ipcPipeReady: false, predictorAssemblyPresent: true).Label);
        Assert.Equal("unavailable", PowerShellIntegrationScripts.EvaluateActivationStatus(enabled, true, ipcPipeReady: true, predictorAssemblyPresent: false).Label);
        Assert.Equal("configured", PowerShellIntegrationScripts.EvaluateActivationStatus(enabled, true, true, true, scriptInjected: false, liveQueryVerified: false).Label);
        Assert.Equal("registered", PowerShellIntegrationScripts.EvaluateActivationStatus(enabled, true, true, true, scriptInjected: true, liveQueryVerified: false).Label);
        Assert.Equal("operational", PowerShellIntegrationScripts.EvaluateActivationStatus(enabled, true, true, true, scriptInjected: true, liveQueryVerified: true).Label);
    }

    [Fact]
    [Trait("Tier", "T3_HostIntegration")]
    public async Task LiveConPtyPowerShell7_ActivatesPredictorAndNativeCompleterOverWarmIpc()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var config = WorkctlPathsConfig.FromEnvironment();
        ConPtyTerminalSession.ShellProfileResolutionResult ps7 = ConPtyTerminalSession.TryResolveShellProfile(TerminalShellProfile.PowerShell, config, allowSilentFallback: false);
        if (!ps7.Resolved)
            return;

        string predictorDll = PowerShellIntegrationScripts.ResolvePredictorAssemblyPath();
        Assert.True(File.Exists(predictorDll), $"Expected WorkCtl.Predictor.dll at '{predictorDll}'.");

        var settings = new IntelligenceSettings
        {
            EnableCommandKnowledge = true,
            EnableWorkspaceContextIntelligence = true,
            EnableNativePowerShellCompletion = true,
            EnableNativePowerShellPredictor = true,
            EnableSuggestionFeedbackCapture = false
        };

        var registry = new SessionIntelligenceRegistry();
        var completion = new StructuredCompletionService();
        string sessionId = $"sess-{Guid.NewGuid():N}"[..13];
        string tempWorkDir = Path.Combine(Path.GetTempPath(), $"workctl_r82a1_live_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempWorkDir);
        (string authToken, _) = registry.RegisterSession("win-1", "ws-1", "pane-1", sessionId, CompletionShellKind.PowerShell7, tempWorkDir);

        var handler = new IntelligenceIpcHandler("wc-r82a1-test", registry, completion, getSettings: () => settings);
        var ipcReg = new WorkCtlInstanceRegistry(Path.Combine(tempWorkDir, "ipc"));
        using var server = new WorkCtlIpcServer(handler, ipcReg);
        server.Start();
        string pipeName = server.PipeName;

        string? script = PowerShellIntegrationScripts.BuildCombinedSessionIntelligenceScript(settings, "workctl-next.exe", isPowerShell7: true, timeoutMs: 200);
        Assert.False(string.IsNullOrWhiteSpace(script));

        var extraEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [IntelligenceIpcConstants.PipeNameEnvVar] = pipeName,
            [WorkCtlInstanceRegistry.SessionIdEnvVar] = sessionId,
            [IntelligenceIpcConstants.SessionAuthTokenEnvVar] = authToken
        };

        var output = new StringBuilder();
        var outputLock = new object();
        ConPtyTerminalSession? session = null;
        try
        {
            session = ConPtyTerminalSession.Start(
                TerminalShellProfile.PowerShell,
                config,
                tempWorkDir,
                cols: 140,
                rows: 40,
                onOutput: chunk => { lock (outputLock) output.Append(chunk); },
                enableShellIntegration: true,
                extraEnvironmentVariables: extraEnv,
                nativeIntelligenceScript: script);

            Assert.True(session.NativeIntelligenceInjected);

            // Wait specifically for OSC 133;B prompt-ready marker (not generic "PS " banner text) so startup script finishes.
            DateTime deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                string snap;
                lock (outputLock) snap = output.ToString();
                if (snap.Contains("]133;B", StringComparison.Ordinal))
                    break;
                await Task.Delay(150, TestContext.Current.CancellationToken);
            }

            // Probe actual registered state and TabExpansion2 + Predictor warm IPC inside the live ConPTY session
            string probeFile = Path.Combine(tempWorkDir, "probe_result.json");
            string probeTmp = probeFile + ".tmp";
            string probeScriptPath = Path.Combine(tempWorkDir, "probe.ps1");
            string probeScriptBody =
                "$sub = Get-PSSubsystem -Kind CommandPredictor\r\n" +
                "$tab = @(); $wctlTab = @(); $raw = $null\r\n" +
                "for ($i = 0; $i -lt 4; $i++) {\r\n" +
                "    if ($tab.Count -eq 0) { $tab = @((TabExpansion2 -inputScript 'workctl st' -cursorColumn 10).CompletionMatches | ForEach-Object { $_.CompletionText }) }\r\n" +
                "    if ($wctlTab.Count -eq 0) { $wctlTab = @((TabExpansion2 -inputScript 'wctl st' -cursorColumn 7).CompletionMatches | ForEach-Object { $_.CompletionText }) }\r\n" +
                "    if ([string]::IsNullOrWhiteSpace($raw)) { $raw = [WorkCtlNativePredictor]::QueryWarmIpcRaw('workctl st', 10, 'pwsh7', (Get-Location).ProviderPath, 8, 500) }\r\n" +
                "    if ($tab.Count -gt 0 -and $wctlTab.Count -gt 0 -and (-not [string]::IsNullOrWhiteSpace($raw))) { break }\r\n" +
                "    Start-Sleep -Milliseconds 150\r\n" +
                "}\r\n" +
                "@{ completer=$global:WorkCtlCompleterStatus; predictor=$global:WorkCtlPredictorStatus; isRegistered=$sub.IsRegistered; implCount=@($sub.Implementations).Count; tab=@($tab); wctlTab=@($wctlTab); hasRaw=(-not [string]::IsNullOrWhiteSpace($raw)) } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath '" + probeTmp.Replace("'", "''") + "' -Encoding UTF8\r\n" +
                "Move-Item -LiteralPath '" + probeTmp.Replace("'", "''") + "' -Destination '" + probeFile.Replace("'", "''") + "' -Force\r\n";
            File.WriteAllText(probeScriptPath, probeScriptBody, Encoding.UTF8);

            await Task.Delay(300, TestContext.Current.CancellationToken);
            // tempWorkDir is already the ConPTY working directory; invoke .\probe.ps1 (12 chars vs 105-char full path)
            // so per-keystroke PSReadLine predictor callbacks don't stall on a 105-char GUID path under parallel load.
            session.WriteInput(".\\probe.ps1\r");

            DateTime probeDeadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < probeDeadline && !File.Exists(probeFile))
            {
                await Task.Delay(150, TestContext.Current.CancellationToken);
            }

            if (!File.Exists(probeFile))
            {
                string outputTail;
                lock (outputLock) outputTail = output.ToString();
                Assert.Fail($"Live ConPTY probe did not write '{probeFile}'. Output tail: {outputTail}");
            }
            string probeJson = File.ReadAllText(probeFile);
            using JsonDocument doc = JsonDocument.Parse(probeJson);
            JsonElement root = doc.RootElement;

            Assert.Equal("Registered", root.GetProperty("completer").GetString());
            Assert.Equal("Registered", root.GetProperty("predictor").GetString());
            Assert.True(root.GetProperty("isRegistered").GetBoolean());
            Assert.True(root.GetProperty("implCount").GetInt32() >= 1);
            Assert.True(root.GetProperty("hasRaw").GetBoolean());

            List<string> tabItems = root.GetProperty("tab").EnumerateArray().Select(e => e.GetString() ?? "").ToList();
            List<string> wctlItems = root.GetProperty("wctlTab").EnumerateArray().Select(e => e.GetString() ?? "").ToList();
            Assert.Contains(tabItems, x => x.Equals("status", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(wctlItems, x => x.Equals("status", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            session?.Dispose();
            try { Directory.Delete(tempWorkDir, recursive: true); } catch { }
        }
    }
}
