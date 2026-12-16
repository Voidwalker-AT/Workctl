using WorkCtlNext.Intelligence;

namespace WorkCtlNext.ShellIntegration;

public sealed record ShellCapabilityRow(
    string ShellName,
    string NativeCompletionSupport,
    string InlinePredictionSupport,
    string InputAuthority,
    bool SafeForWorkCtlPrototype,
    string Notes);

/// <summary>
/// Session-scoped native PowerShell 7 integration prototype for WorkCtl R7.1.
/// Keeps PSReadLine authoritative over the editable buffer (never viewport scraping),
/// never modifies user PowerShell profiles ($PROFILE) or global PATH, and is strictly OPT-IN (disabled by default).
/// </summary>
public static class PowerShellIntegrationScripts
{
    public const string PredictorGuid = "7d6e2c41-9b0f-4f5b-9e6c-3a7f5d9c7101";
    public const string PredictorName = "WorkCtlPredictor";

    public static IReadOnlyList<ShellCapabilityRow> ShellCompatibilityMatrix { get; } =
    [
        new(
            ShellName: "PowerShell 7 (pwsh 7.6.x + PSReadLine 2.4.x)",
            NativeCompletionSupport: "Session-scoped Register-ArgumentCompleter (workctl, ulvo, utavo, wsctl)",
            InlinePredictionSupport: "Opt-in ICommandPredictor via SubsystemManager + PSReadLine PredictionSource HistoryAndPlugin",
            InputAuthority: "PSReadLine (authoritative; zero viewport scraping)",
            SafeForWorkCtlPrototype: true,
            Notes: "Primary verified target; requires explicit opt-in and never edits $PROFILE."),
        new(
            ShellName: "Windows PowerShell 5.1 (powershell.exe + PSReadLine)",
            NativeCompletionSupport: "Session-scoped Register-ArgumentCompleter",
            InlinePredictionSupport: "PSReadLine History only (ICommandPredictor subsystem unavailable in 5.1)",
            InputAuthority: "PSReadLine (authoritative)",
            SafeForWorkCtlPrototype: true,
            Notes: "Gracefully degrades to argument completer without loading ICommandPredictor."),
        new(
            ShellName: "Windows Command Prompt (cmd.exe)",
            NativeCompletionSupport: "Built-in CMD path completion only",
            InlinePredictionSupport: "Not supported natively (no PSReadLine/ICommandPredictor hook)",
            InputAuthority: "cmd.exe console host (authoritative)",
            SafeForWorkCtlPrototype: false,
            Notes: "Never inject synthetic keystrokes or scrape viewport; WorkCtl Command Palette / Assistant remain available."),
        new(
            ShellName: "Neovim / Fullscreen Alternate-Screen TUIs",
            NativeCompletionSupport: "Owned exclusively by the TUI application",
            InlinePredictionSupport: "Strictly disabled while alternate screen / TUI foreground owns input",
            InputAuthority: "Foreground TUI application",
            SafeForWorkCtlPrototype: false,
            Notes: "WorkCtl automatically suppresses shell prediction when TUI/alternate-screen ownership is active.")
    ];

    public const int MaxCompletionOutputChars = 262144;

    /// <summary>
    /// Returns session-scoped PowerShell scripts strictly gated by <see cref="IntelligenceSettings"/>.
    /// Disabled settings produce null scripts so zero native hooks are injected unless explicitly opted in.
    /// </summary>
    public static (string? ArgumentCompleterScript, string? PredictorScript) BuildSessionScriptsForSettings(
        WorkCtlNext.Core.IntelligenceSettings settings,
        string workCtlExePath,
        int timeoutMs = 1500)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.EnableCommandKnowledge && !settings.EnableWorkspaceContextIntelligence)
            return (null, null);

        string? completer = settings.EnableNativePowerShellCompletion
            ? BuildSessionArgumentCompleterScript(workCtlExePath, timeoutMs)
            : null;
        string? predictor = settings.EnableNativePowerShellPredictor
            ? BuildSessionCommandPredictorPrototypeScript()
            : null;
        return (completer, predictor);
    }

    /// <summary>
    /// Generates a self-contained, session-scoped PowerShell 7 script that registers native argument completers
    /// backed by `workctl-next.exe complete --shell pwsh7 --json`. Never touches $PROFILE or global PATH.
    /// Drains stdout and stderr asynchronously before WaitForExit to prevent OS pipe-buffer deadlocks.
    /// </summary>
    public static string BuildSessionArgumentCompleterScript(string workCtlExePath, int timeoutMs = 1500)
    {
        if (string.IsNullOrWhiteSpace(workCtlExePath))
            throw new ArgumentException("WorkCtl executable path is required.", nameof(workCtlExePath));

        string escapedExe = workCtlExePath.Replace("'", "''", StringComparison.Ordinal);
        int boundedTimeout = Math.Clamp(timeoutMs, 200, 4000);

        return $$"""
# WorkCtl R7.1 Session-Scoped Native Argument Completer (Opt-In; never modifies $PROFILE)
$script:WorkCtlExePath = '{{escapedExe}}'
$script:WorkCtlCompletionTimeoutMs = {{boundedTimeout}}
$script:WorkCtlMaxCompletionOutputChars = {{MaxCompletionOutputChars}}

$script:WorkCtlCompleterBlock = {
    param($wordToComplete, $commandAst, $cursorPosition)
    if (-not (Test-Path -LiteralPath $script:WorkCtlExePath)) { return }
    $proc = $null
    try {
        $buffer = $commandAst.ToString()
        if ([string]::IsNullOrEmpty($wordToComplete) -and $cursorPosition -gt $buffer.Length) {
            $buffer = $buffer + ' '
        }
        $cwd = (Get-Location).ProviderPath
        $psi = [System.Diagnostics.ProcessStartInfo]::new()
        $psi.FileName = $script:WorkCtlExePath
        $psi.UseShellExecute = $false
        $psi.CreateNoWindow = $true
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        $psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
        $psi.StandardErrorEncoding = [System.Text.Encoding]::UTF8
        [void]$psi.ArgumentList.Add('complete')
        [void]$psi.ArgumentList.Add('--query')
        [void]$psi.ArgumentList.Add($buffer)
        [void]$psi.ArgumentList.Add('--cursor')
        [void]$psi.ArgumentList.Add([string]$cursorPosition)
        [void]$psi.ArgumentList.Add('--shell')
        [void]$psi.ArgumentList.Add('pwsh7')
        [void]$psi.ArgumentList.Add('--cwd')
        [void]$psi.ArgumentList.Add($cwd)
        [void]$psi.ArgumentList.Add('--json')

        $proc = [System.Diagnostics.Process]::Start($psi)
        if ($null -eq $proc) { return }
        # Drain redirected stdout and stderr concurrently BEFORE WaitForExit to avoid pipe-buffer deadlock.
        $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
        $stderrTask = $proc.StandardError.ReadToEndAsync()
        if (-not $proc.WaitForExit($script:WorkCtlCompletionTimeoutMs)) {
            try { $proc.Kill($true) } catch {}
            return
        }
        if (-not $stdoutTask.Wait(250)) {
            try { $proc.Kill($true) } catch {}
            return
        }
        [void]$stderrTask.Wait(100)
        if ($proc.ExitCode -ne 0) { return }
        $raw = $stdoutTask.Result
        if ([string]::IsNullOrWhiteSpace($raw) -or $raw.Length -gt $script:WorkCtlMaxCompletionOutputChars) { return }
        $envObj = $raw | ConvertFrom-Json -ErrorAction Stop
        if (-not $envObj.ok -or $null -eq $envObj.data -or $null -eq $envObj.data.candidates) { return }
        foreach ($cand in $envObj.data.candidates) {
            if ($cand.isDestructive -eq $true -and [string]::IsNullOrWhiteSpace($wordToComplete)) { continue }
            $tip = if ($cand.description) { [string]$cand.description } else { [string]$cand.reason }
            [System.Management.Automation.CompletionResult]::new(
                [string]$cand.insertText,
                [string]$cand.label,
                [System.Management.Automation.CompletionResultType]::ParameterValue,
                $tip)
        }
    } catch {
        # Fail silent and non-blocking so PSReadLine remains responsive
    } finally {
        if ($null -ne $proc) {
            try {
                if (-not $proc.HasExited) { $proc.Kill($true) }
            } catch {}
            try { $proc.Dispose() } catch {}
        }
    }
}

foreach ($cmdName in @('workctl', 'workctl-next', 'ulvo', 'utavo', 'wsctl')) {
    Register-ArgumentCompleter -Native -CommandName $cmdName -ScriptBlock $script:WorkCtlCompleterBlock
}
""";
    }

    /// <summary>
    /// Generates an opt-in, session-scoped PowerShell 7 ICommandPredictor prototype registered via SubsystemManager.
    /// Operates strictly in-memory for the current pwsh 7 session; provides deterministic, non-destructive inline predictions
    /// while leaving PSReadLine 100% authoritative over the editable buffer.
    /// </summary>
    public static string BuildSessionCommandPredictorPrototypeScript()
    {
        return $$"""
# WorkCtl R7.1 Session-Scoped ICommandPredictor Prototype (PowerShell 7+ only; Opt-In; zero $PROFILE writes)
if ($PSVersionTable.PSVersion.Major -lt 7) {
    throw 'WorkCtl ICommandPredictor requires PowerShell 7+.'
}

if (-not ('WorkCtlNativePredictor' -as [type])) {
$predictorCode = @'
using System;
using System.Collections.Generic;
using System.Management.Automation.Subsystem;
using System.Management.Automation.Subsystem.Prediction;
using System.Threading;

public sealed class WorkCtlNativePredictor : ICommandPredictor
{
    private static readonly Guid PredictorId = new Guid("{{PredictorGuid}}");
    private static readonly (string Prefix, string Suggestion, string Tooltip)[] DeterministicEntries = new[]
    {
        ("workctl c", "workctl context --json", "WorkCtl workstation & project context"),
        ("workctl cap", "workctl capabilities --compact --json", "WorkCtl registered capabilities"),
        ("workctl p", "workctl project list --json", "List registered WSCTL projects"),
        ("workctl k", "workctl knowledge --json", "Inspect WorkCtl command knowledge"),
        ("ulvo i", "ulvo inspect . --json", "Inspect project ULVO manifest & runtimes"),
        ("ulvo l", "ulvo ls --json", "List managed ULVO environments"),
        ("ulvo p", "ulvo project status --json", "Check ULVO project runtime binding"),
        ("utavo i", "utavo info --json", "Show UTAVO version and DB identity"),
        ("utavo d", "utavo doctor --json", "Run UTAVO diagnostic health checks"),
        ("utavo p", "utavo project list --json", "List registered UTAVO projects"),
        ("utavo v", "utavo verify plan ", "Compute UTAVO verification plan (read-only)"),
        ("dotnet b", "dotnet build -c Release", "Build .NET solution in Release"),
        ("dotnet t", "dotnet test -c Release", "Run .NET unit tests in Release"),
        ("git s", "git status -sb", "Compact Git branch and working tree status")
    };

    public Guid Id => PredictorId;
    public string Name => "{{PredictorName}}";
    public string Description => "WorkCtl R7.1 deterministic opt-in inline command predictor";

    public SuggestionPackage GetSuggestion(PredictionClient client, PredictionContext context, CancellationToken cancellationToken)
    {
        string input = context.InputAst?.Extent?.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(input) || input.Length < 3)
            return default;

        var results = new List<PredictiveSuggestion>();
        foreach (var entry in DeterministicEntries)
        {
            if (cancellationToken.IsCancellationRequested) break;
            if (entry.Suggestion.StartsWith(input, StringComparison.OrdinalIgnoreCase) &&
                entry.Suggestion.Length > input.Length)
            {
                results.Add(new PredictiveSuggestion(entry.Suggestion, entry.Tooltip));
                if (results.Count >= 4) break;
            }
        }
        return results.Count > 0 ? new SuggestionPackage(results) : default;
    }

    public bool CanAcceptFeedback(PredictionClient client, PredictorFeedbackKind feedback) => false;
    public void OnSuggestionDisplayed(PredictionClient client, uint session, int countOrIndex) {}
    public void OnSuggestionAccepted(PredictionClient client, uint session, string acceptedSuggestion) {}
    public void OnCommandLineAccepted(PredictionClient client, IReadOnlyList<string> history) {}
    public void OnCommandLineExecuted(PredictionClient client, string commandLine, bool success) {}
}
'@
Add-Type -TypeDefinition $predictorCode -Language CSharp
}

$predictorInstance = [WorkCtlNativePredictor]::new()
try {
    [System.Management.Automation.Subsystem.SubsystemManager]::UnregisterSubsystem(
        [System.Management.Automation.Subsystem.SubsystemKind]::CommandPredictor,
        $predictorInstance.Id)
} catch {}

[System.Management.Automation.Subsystem.SubsystemManager]::RegisterSubsystem(
    [System.Management.Automation.Subsystem.SubsystemKind]::CommandPredictor,
    $predictorInstance)
""";
    }

    public static string BuildUnregisterPredictorScript() => $$"""
try {
    [System.Management.Automation.Subsystem.SubsystemManager]::UnregisterSubsystem(
        [System.Management.Automation.Subsystem.SubsystemKind]::CommandPredictor,
        [Guid]'{{PredictorGuid}}')
} catch {}
""";
}
