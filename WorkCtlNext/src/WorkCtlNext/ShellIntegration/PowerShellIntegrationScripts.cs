using WorkCtlNext.Core;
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
/// Session-scoped native PowerShell 7 integration for WorkCtl R7.2.
/// Uses WorkCtl's warm local Named Pipe IPC bridge ('intelligence.complete' / opt-in 'intelligence.feedback')
/// with bounded streaming subprocess fallback, keeps PSReadLine 100% authoritative over the editable buffer
/// (never viewport scraping), never modifies user PowerShell profiles ($PROFILE) or global PATH,
/// and is strictly OPT-IN (disabled by default).
/// </summary>
public static class PowerShellIntegrationScripts
{
    public const string PredictorGuid = "7d6e2c41-9b0f-4f5b-9e6c-3a7f5d9c7101";
    public const string PredictorName = "WorkCtlPredictor";
    public const int DefaultWarmIpcTimeoutMs = 150;

    public static IReadOnlyList<ShellCapabilityRow> ShellCompatibilityMatrix { get; } =
    [
        new(
            ShellName: "PowerShell 7 (pwsh 7.6.x + PSReadLine 2.4.x)",
            NativeCompletionSupport: "Session-scoped Register-ArgumentCompleter (workctl, wctl, workctl-next, ulvo, utavo, wsctl) over warm Named Pipe IPC with bounded CLI fallback",
            InlinePredictionSupport: "Opt-in dynamic ICommandPredictor via SubsystemManager + PSReadLine PredictionSource HistoryAndPlugin over warm Named Pipe IPC",
            InputAuthority: "PSReadLine (authoritative; zero viewport scraping)",
            SafeForWorkCtlPrototype: true,
            Notes: "Primary verified target; requires explicit opt-in and never edits $PROFILE."),
        new(
            ShellName: "Windows PowerShell 5.1 (powershell.exe + PSReadLine)",
            NativeCompletionSupport: "Session-scoped Register-ArgumentCompleter (5.1-compatible warm IPC + bounded fallback without ArgumentList)",
            InlinePredictionSupport: "Disabled (ICommandPredictor subsystem unavailable in WinPS 5.1; PSReadLine History preserved)",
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
        IntelligenceSettings settings,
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
            ? BuildSessionCommandPredictorPrototypeScript(enableFeedback: settings.EnableSuggestionFeedbackCapture)
            : null;
        return (completer, predictor);
    }

    /// <summary>
    /// Builds the combined session-scoped PowerShell initialization snippet for ConPtyTerminalSession.
    /// Returns null when native integration is disabled (default) or unsupported for the target shell.
    /// For Windows PowerShell 5.1 (isPowerShell7 == false), ICommandPredictor is strictly omitted.
    /// </summary>
    public static string? BuildCombinedSessionIntelligenceScript(
        IntelligenceSettings settings,
        string? workCtlExePath,
        bool isPowerShell7,
        int timeoutMs = 1500,
        bool highContrast = false,
        string? commandPaletteShortcut = null,
        bool lightTheme = false)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.EnableCommandKnowledge && !settings.EnableWorkspaceContextIntelligence)
            return null;

        bool wantCompleter = settings.EnableNativePowerShellCompletion;
        bool wantPredictor = isPowerShell7 && settings.EnableNativePowerShellPredictor;
        if (!wantCompleter && !wantPredictor)
            return null;

        var parts = new List<string>(3);
        if (wantCompleter)
        {
            string exe = !string.IsNullOrWhiteSpace(workCtlExePath) ? workCtlExePath : "workctl-next.exe";
            parts.Add(BuildSessionArgumentCompleterScript(exe, timeoutMs));
        }

        if (wantPredictor)
        {
            parts.Add(BuildSessionCommandPredictorPrototypeScript(
                enableFeedback: settings.EnableSuggestionFeedbackCapture,
                highContrast: highContrast,
                lightTheme: lightTheme));
        }
        else
        {
            parts.Add(BuildSessionGhostTextStylingScript(highContrast: highContrast, lightTheme: lightTheme));
        }

        if (settings.EnableOutcomeAssistance)
        {
            parts.Add(BuildSessionFixLastHelperScript(commandPaletteShortcut));
        }

        return string.Join(Environment.NewLine + Environment.NewLine, parts);
    }

    /// <summary>
    /// Generates a self-contained, session-scoped PowerShell 7 / WinPS 5.1 script that registers native argument completers.
    /// Transport: WorkCtl warm local Named Pipe IPC ('intelligence.complete') ONLY with a single end-to-end deadline.
    /// R7.3A privacy guarantee: interactive Tab completion NEVER spawns a child process or passes unsubmitted command buffers
    /// in process arguments; when warm IPC is unavailable, timed out, or returns empty, stock PowerShell completion is preserved.
    /// Never touches $PROFILE or global PATH.
    /// </summary>
    public static string BuildSessionArgumentCompleterScript(string workCtlExePath, int timeoutMs = 1500)
    {
        if (string.IsNullOrWhiteSpace(workCtlExePath))
            throw new ArgumentException("WorkCtl executable path is required.", nameof(workCtlExePath));

        int boundedDeadline = Math.Clamp(timeoutMs <= 200 ? timeoutMs : DefaultWarmIpcTimeoutMs, 15, 200);

        return $$"""
# WorkCtl R7.3A Session-Scoped Native Argument Completer (Opt-In; Warm IPC Only; Single End-to-End Deadline; zero subprocess fallback; never modifies $PROFILE)
$global:WorkCtlWarmIpcDeadlineMs = {{boundedDeadline}}
$global:WorkCtlMaxCompletionOutputChars = {{MaxCompletionOutputChars}}

function global:Invoke-WorkCtlWarmComplete([string]$buffer, [int]$cursor, [string]$shellName, [string]$cwd) {
    # In PowerShell 7+ when WorkCtlNativePredictor is loaded, reuse its compiled async end-to-end IPC helper
    # (eliminates PowerShell script-layer marshaling overhead while enforcing one strict end-to-end deadline).
    if ($PSVersionTable.PSVersion.Major -ge 7 -and ('WorkCtlNativePredictor' -as [type])) {
        try {
            $json = [WorkCtlNativePredictor]::QueryWarmIpcRaw($buffer, $cursor, $shellName, $cwd, 12, $global:WorkCtlWarmIpcDeadlineMs)
            if ([string]::IsNullOrWhiteSpace($json)) { return $null }
            return ($json | ConvertFrom-Json -ErrorAction Stop)
        } catch {
            return $null
        }
    }

    $pipeName = [System.Environment]::GetEnvironmentVariable('WORKCTL_IPC_PIPE')
    $sessionId = [System.Environment]::GetEnvironmentVariable('WORKCTL_SESSION_ID')
    $token = [System.Environment]::GetEnvironmentVariable('WORKCTL_INTELLIGENCE_TOKEN')
    if ([string]::IsNullOrWhiteSpace($pipeName) -or [string]::IsNullOrWhiteSpace($sessionId) -or [string]::IsNullOrWhiteSpace($token)) {
        return $null
    }

    $pipe = $null
    $cts = $null
    try {
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $cts = [System.Threading.CancellationTokenSource]::new($global:WorkCtlWarmIpcDeadlineMs)
        $pipe = [System.IO.Pipes.NamedPipeClientStream]::new('.', $pipeName, [System.IO.Pipes.PipeDirection]::InOut, [System.IO.Pipes.PipeOptions]::Asynchronous)

        $connTask = $pipe.ConnectAsync($cts.Token)
        $rem = $global:WorkCtlWarmIpcDeadlineMs - [int]$sw.ElapsedMilliseconds
        if ($rem -le 0 -or -not $connTask.Wait($rem)) { return $null }

        $reqObj = @{
            protocolVersion = 1
            requestId = ('ps-' + [Guid]::NewGuid().ToString('N').Substring(0, 12))
            command = 'intelligence.complete'
            targetSessionId = $sessionId
            arguments = @{
                sessionToken = $token
                buffer = $buffer
                cursor = [string]$cursor
                shell = $shellName
                cwd = $cwd
                maxItems = '12'
            }
        }
        $reqJson = $reqObj | ConvertTo-Json -Compress -Depth 4
        $reqBytes = [System.Text.Encoding]::UTF8.GetBytes($reqJson)
        $frame = New-Object byte[] ($reqBytes.Length + 4)
        [System.Buffer]::BlockCopy([System.BitConverter]::GetBytes([int]$reqBytes.Length), 0, $frame, 0, 4)
        [System.Buffer]::BlockCopy($reqBytes, 0, $frame, 4, $reqBytes.Length)

        $writeTask = $pipe.WriteAsync($frame, 0, $frame.Length, $cts.Token)
        $rem = $global:WorkCtlWarmIpcDeadlineMs - [int]$sw.ElapsedMilliseconds
        if ($rem -le 0 -or -not $writeTask.Wait($rem)) { return $null }

        $respHdr = New-Object byte[] 4
        $hdrRead = 0
        while ($hdrRead -lt 4) {
            $rem = $global:WorkCtlWarmIpcDeadlineMs - [int]$sw.ElapsedMilliseconds
            if ($rem -le 0) { return $null }
            $rt = $pipe.ReadAsync($respHdr, $hdrRead, 4 - $hdrRead, $cts.Token)
            if (-not $rt.Wait($rem)) { return $null }
            $n = $rt.GetAwaiter().GetResult()
            if ($n -le 0) { return $null }
            $hdrRead += $n
        }
        $respLen = [System.BitConverter]::ToInt32($respHdr, 0)
        if ($respLen -le 0 -or $respLen -gt $global:WorkCtlMaxCompletionOutputChars) { return $null }

        $respBuf = New-Object byte[] $respLen
        $bodyRead = 0
        while ($bodyRead -lt $respLen) {
            $rem = $global:WorkCtlWarmIpcDeadlineMs - [int]$sw.ElapsedMilliseconds
            if ($rem -le 0) { return $null }
            $rt = $pipe.ReadAsync($respBuf, $bodyRead, $respLen - $bodyRead, $cts.Token)
            if (-not $rt.Wait($rem)) { return $null }
            $n = $rt.GetAwaiter().GetResult()
            if ($n -le 0) { return $null }
            $bodyRead += $n
        }
        $respJson = [System.Text.Encoding]::UTF8.GetString($respBuf)
        return ($respJson | ConvertFrom-Json -ErrorAction Stop)
    } catch {
        return $null
    } finally {
        if ($null -ne $cts) { try { $cts.Cancel() } catch {}; try { $cts.Dispose() } catch {} }
        if ($null -ne $pipe) { try { $pipe.Dispose() } catch {} }
    }
}

$script:WorkCtlCompleterBlock = {
    param($wordToComplete, $commandAst, $cursorPosition)
    try {
        $shellName = if ($PSVersionTable.PSVersion.Major -ge 7) { 'pwsh7' } else { 'winps' }
        $astText = $commandAst.ToString()
        $astStart = if ($null -ne $commandAst.Extent) { [int]$commandAst.Extent.StartOffset } else { 0 }
        $relCursor = [Math]::Max(0, [int]$cursorPosition - $astStart)
        $buffer = $astText
        if ([string]::IsNullOrEmpty($wordToComplete) -and $relCursor -gt $buffer.Length) {
            $buffer = $buffer + ' '
            $relCursor = $buffer.Length
        } elseif ($relCursor -gt $buffer.Length) {
            $relCursor = $buffer.Length
        }
        $cwd = (Get-Location).ProviderPath

        # R7.3A: Warm IPC ONLY. Never spawn workctl-next.exe with unsubmitted command buffer in process args.
        $envObj = global:Invoke-WorkCtlWarmComplete -buffer $buffer -cursor $relCursor -shellName $shellName -cwd $cwd
        if ($null -eq $envObj -or -not $envObj.ok -or $null -eq $envObj.data -or $null -eq $envObj.data.candidates) { return }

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
    }
}

# Intentional Native Completer Ownership Boundary (MINOR-02):
# Only WorkCtl-owned and companion workstation CLI commands are registered via Register-ArgumentCompleter -Native.
# Third-party tools ('git', 'npm', 'dotnet') are intentionally excluded from -Native registration so user-installed
# or vendor native completers (e.g., posh-git, dotnet suggest, npm completions) are never overridden.
# WorkCtlNativePredictor (PS7+) and contextual advice assist those commands non-invasively without replacing Tab ownership.
foreach ($cmdName in @('workctl', 'wctl', 'workctl-next', 'ulvo', 'utavo', 'wsctl')) {
    Register-ArgumentCompleter -Native -CommandName $cmdName -ScriptBlock $script:WorkCtlCompleterBlock
}
$global:WorkCtlCompleterStatus = 'Registered'
""";
    }

    public enum NativeIntelligenceActivationState
    {
        Unavailable,
        HistoryOnly,
        Configured,
        Registered,
        Operational
    }

    public sealed record NativeIntelligenceActivationReport(
        NativeIntelligenceActivationState State,
        string Label,
        string Detail);

    /// <summary>
    /// Classifies native PowerShell intelligence activation without adding any permanent UI panel.
    /// States: configured, registered, operational, unavailable, history-only.
    /// </summary>
    public static NativeIntelligenceActivationReport EvaluateActivationStatus(
        IntelligenceSettings settings,
        bool isPowerShell7,
        bool ipcPipeReady,
        bool predictorAssemblyPresent,
        bool scriptInjected = false,
        bool liveQueryVerified = false)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (!settings.EnableCommandKnowledge && !settings.EnableWorkspaceContextIntelligence)
            return new(NativeIntelligenceActivationState.Unavailable, "unavailable", "Command knowledge and workspace context intelligence are disabled.");

        bool wantCompleter = settings.EnableNativePowerShellCompletion;
        bool wantPredictor = settings.EnableNativePowerShellPredictor;
        if (!wantCompleter && !wantPredictor)
            return new(NativeIntelligenceActivationState.HistoryOnly, "history-only", "Native PowerShell completion and predictor are disabled; PSReadLine history-only mode.");

        if (!ipcPipeReady)
            return new(NativeIntelligenceActivationState.Unavailable, "unavailable", "Warm local IPC pipe is not running.");

        if (wantPredictor && isPowerShell7 && !predictorAssemblyPresent)
            return new(NativeIntelligenceActivationState.Unavailable, "unavailable", "WorkCtl.Predictor.dll is missing alongside the active executable.");

        if (!isPowerShell7 && wantPredictor && !wantCompleter)
            return new(NativeIntelligenceActivationState.HistoryOnly, "history-only", "ICommandPredictor requires PowerShell 7+; session remains in history-only mode.");

        if (liveQueryVerified && scriptInjected)
            return new(NativeIntelligenceActivationState.Operational, "operational", "Session completer/predictor registered and warm IPC verified.");

        if (scriptInjected)
            return new(NativeIntelligenceActivationState.Registered, "registered", "Session-scoped workctl-intelligence.ps1 injected for this PowerShell session.");

        return new(NativeIntelligenceActivationState.Configured, "configured", "Enabled in settings; activates on new PowerShell tabs.");
    }

    /// <summary>
    /// Maps an activation report to the concise R8.2A.1 diagnostic label:
    /// DISABLED, INITIALIZING, ACTIVE, DEGRADED, or UNAVAILABLE.
    /// Never reports ACTIVE unless live IPC/registration is verified.
    /// </summary>
    public static string ToDiagnosticsLabel(NativeIntelligenceActivationReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return report.State switch
        {
            NativeIntelligenceActivationState.HistoryOnly => "DISABLED",
            NativeIntelligenceActivationState.Configured => "INITIALIZING",
            NativeIntelligenceActivationState.Registered => "DEGRADED",
            NativeIntelligenceActivationState.Operational => "ACTIVE",
            NativeIntelligenceActivationState.Unavailable => "UNAVAILABLE",
            _ => "UNAVAILABLE"
        };
    }

    /// <summary>
    /// Resolves the precompiled WorkCtl.Predictor.dll path alongside the active WorkCtl executable.
    /// </summary>
    public static string ResolvePredictorAssemblyPath(string? overridePath = null)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
            return Path.GetFullPath(overridePath);

        string candidate = Path.Combine(AppContext.BaseDirectory, "WorkCtl.Predictor.dll");
        return Path.GetFullPath(candidate);
    }

    /// <summary>
    /// Generates an opt-in, session-scoped PowerShell 7 dynamic ICommandPredictor registered via SubsystemManager.
    /// Loads the precompiled WorkCtl.Predictor.dll via Add-Type -Path (zero per-pane Roslyn Add-Type compilation,
    /// zero bundled System.Management.Automation copy, zero silent fallback to inline C# compilation).
    /// Queries WorkCtl's warm Named Pipe IPC bridge ('intelligence.complete') with strict 45ms timeout,
    /// returns ONLY safe prefix extensions of the user's current input, and leaves PSReadLine 100% authoritative.
    /// On Windows PowerShell 5.1, exits cleanly without error and sets $global:WorkCtlPredictorStatus.
    /// </summary>
    // SC.7D Visual Inline Prediction Distinction: SGR 2 (Faint/Dim) + muted RGB + SGR 3 (Italic)
    public const string QuietGraphiteInlinePredictionVt = "\x1b[2;38;2;130;138;150;3m";
    public const string HighContrastInlinePredictionVt = "\x1b[2;38;2;176;184;196;3m";
    public const string LightThemeInlinePredictionVt = "\x1b[2;38;2;110;118;129;3m";
    public const string StockPsReadLineDefaultInlinePredictionVt = "\x1b[97;2;3m";
    public const string StockPsReadLine23DefaultInlinePredictionVt = "\x1b[38;5;238m";
    public const string StockPsReadLineDarkGrayInlinePredictionVt = "\x1b[90m";

    public static string ResolveInlinePredictionVt(bool highContrast = false, bool lightTheme = false) =>
        highContrast ? HighContrastInlinePredictionVt : (lightTheme ? LightThemeInlinePredictionVt : QuietGraphiteInlinePredictionVt);

    public static string ResolveInlinePredictionThemeLabel(bool highContrast = false, bool lightTheme = false) =>
        highContrast ? "HighContrast" : (lightTheme ? "LightTheme" : "QuietGraphite");

    public static string BuildSessionGhostTextStylingScript(bool highContrast = false, bool lightTheme = false)
    {
        string ghostColorExpr = highContrast
            ? "$([char]27)[2;38;2;176;184;196;3m"
            : (lightTheme ? "$([char]27)[2;38;2;110;118;129;3m" : "$([char]27)[2;38;2;130;138;150;3m");
        string themeLabel = ResolveInlinePredictionThemeLabel(highContrast, lightTheme);
        return $$"""
# WorkCtl R8.3 SC.7D Session-Scoped Ghost-Text Distinction (SGR 2 Faint + muted RGB + SGR 3 Italic; preserves user customization; zero $PROFILE writes)
if (Get-Module -Name PSReadLine -ErrorAction SilentlyContinue) {
    try {
        $psrlOpt = Get-PSReadLineOption -ErrorAction SilentlyContinue
        $curGhost = if ($null -ne $psrlOpt -and $null -ne $psrlOpt.Colors) { [string]$psrlOpt.Colors.InlinePrediction } else { '' }
        $stockDefault = "$([char]27)[97;2;3m"
            $stockDefaults = @($stockDefault, "$([char]27)[38;5;238m", "$([char]27)[90m")
        if ([string]::IsNullOrEmpty($curGhost) -or ($stockDefaults -contains $curGhost)) {
            Set-PSReadLineOption -Colors @{ InlinePrediction = "{{ghostColorExpr}}" } -ErrorAction SilentlyContinue
            $global:WorkCtlGhostStyleApplied = '{{themeLabel}}'
        } else {
            $global:WorkCtlGhostStyleApplied = 'PreservedUserCustomization'
        }
    } catch {}
}
""";
    }

    public static string BuildSessionCommandPredictorPrototypeScript(
        bool enableFeedback = false,
        string? predictorAssemblyPath = null,
        bool highContrast = false,
        bool lightTheme = false)
    {
        string feedbackBool = enableFeedback ? "true" : "false";
        string resolvedPath = ResolvePredictorAssemblyPath(predictorAssemblyPath).Replace("'", "''");
        string ghostColorExpr = highContrast
            ? "$([char]27)[2;38;2;176;184;196;3m"
            : (lightTheme ? "$([char]27)[2;38;2;110;118;129;3m" : "$([char]27)[2;38;2;130;138;150;3m");
        string themeLabel = ResolveInlinePredictionThemeLabel(highContrast, lightTheme);

        return $$"""
# WorkCtl R8.3 Precompiled Session-Scoped Dynamic ICommandPredictor (SubsystemManager; PowerShell 7+ only; Opt-In; Warm IPC; zero $PROFILE writes)
if ($PSVersionTable.PSVersion.Major -lt 7) {
    $global:WorkCtlPredictorStatus = 'DisabledUnsupportedShell'
    return
}

$workctlPredictorDll = '{{resolvedPath}}'
if (-not ('WorkCtlNativePredictor' -as [type])) {
    if (-not (Test-Path -LiteralPath $workctlPredictorDll -PathType Leaf)) {
        $global:WorkCtlPredictorStatus = 'UnavailableMissingAssembly'
        return
    }
    try {
        Add-Type -Path $workctlPredictorDll -ErrorAction Stop
    } catch {
        $global:WorkCtlPredictorStatus = 'UnavailableLoadFailed'
        return
    }
}

try {
    $null = [WorkCtlNativePredictor]::RegisterOrReplace(${{feedbackBool}})
    if (Get-Module -Name PSReadLine -ErrorAction SilentlyContinue) {
        Set-PSReadLineOption -PredictionSource HistoryAndPlugin -ErrorAction SilentlyContinue
        # Apply session-scoped distinct ghost-text styling only when PSReadLine is still at its stock default
        # (\x1b[97;2;3m) or unset, strictly preserving any explicit user InlinePrediction customization.
        try {
            $psrlOpt = Get-PSReadLineOption -ErrorAction SilentlyContinue
            $curGhost = if ($null -ne $psrlOpt -and $null -ne $psrlOpt.Colors) { [string]$psrlOpt.Colors.InlinePrediction } else { '' }
            $stockDefault = "$([char]27)[97;2;3m"
            $stockDefaults = @($stockDefault, "$([char]27)[38;5;238m", "$([char]27)[90m")
            if ([string]::IsNullOrEmpty($curGhost) -or ($stockDefaults -contains $curGhost)) {
                Set-PSReadLineOption -Colors @{ InlinePrediction = "{{ghostColorExpr}}" } -ErrorAction SilentlyContinue
                $global:WorkCtlGhostStyleApplied = '{{themeLabel}}'
            } else {
                $global:WorkCtlGhostStyleApplied = 'PreservedUserCustomization'
            }
        } catch {}
    }
    $global:WorkCtlPredictorStatus = 'Registered'
} catch {
    $global:WorkCtlPredictorStatus = 'UnavailableRegistrationFailed'
}
""";
    }

    /// <summary>
    /// Optional, non-colliding, session-scoped helper ('fix-last') that surfaces WorkCtl's verified
    /// command correction guidance without ever overwriting existing user commands/aliases,
    /// without touching $PROFILE, and without ever auto-executing any command.
    /// </summary>
    public static string BuildSessionFixLastHelperScript(string? commandPaletteShortcut = null)
    {
        string shortcutLabel = string.IsNullOrWhiteSpace(commandPaletteShortcut)
            ? "Ctrl+Shift+P"
            : commandPaletteShortcut.Trim().Replace("'", "''");
        return $$"""
# WorkCtl R8.3 NI.1 Session-Scoped Safe Command Correction Helper (never overwrites existing commands/aliases; never touches $PROFILE; never auto-executes)
if (-not (Get-Command -Name 'fix-last' -ErrorAction SilentlyContinue)) {
    function global:fix-last {
        Write-Host '[WorkCtl] Open Command Palette ({{shortcutLabel}}) -> "Fix Last Command" to inspect, copy, or insert a verified correction. WorkCtl never auto-executes corrections.' -ForegroundColor DarkGray
    }
    $global:WorkCtlFixLastHelperStatus = 'RegisteredSessionOnly'
} else {
    $global:WorkCtlFixLastHelperStatus = 'SkippedCollisionPreservedExisting'
}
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
