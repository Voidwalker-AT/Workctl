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
    public const int DefaultWarmIpcTimeoutMs = 45;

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
        int timeoutMs = 1500)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.EnableCommandKnowledge && !settings.EnableWorkspaceContextIntelligence)
            return null;

        bool wantCompleter = settings.EnableNativePowerShellCompletion;
        bool wantPredictor = isPowerShell7 && settings.EnableNativePowerShellPredictor;
        if (!wantCompleter && !wantPredictor)
            return null;

        var parts = new List<string>(2);
        if (wantCompleter)
        {
            string exe = !string.IsNullOrWhiteSpace(workCtlExePath) ? workCtlExePath : "workctl-next.exe";
            parts.Add(BuildSessionArgumentCompleterScript(exe, timeoutMs));
        }

        if (wantPredictor)
        {
            parts.Add(BuildSessionCommandPredictorPrototypeScript(enableFeedback: settings.EnableSuggestionFeedbackCapture));
        }

        return string.Join(Environment.NewLine + Environment.NewLine, parts);
    }

    /// <summary>
    /// Generates a self-contained, session-scoped PowerShell 7 / WinPS 5.1 script that registers native argument completers.
    /// Primary transport: WorkCtl warm local Named Pipe IPC ('intelligence.complete') via NamedPipeClientStream.
    /// Fallback transport: bounded streaming reader (fixed 4KB buffer loop capped at MaxCompletionOutputChars, no ReadToEndAsync,
    /// no .NET Core-only ProcessStartInfo.ArgumentList so WinPS 5.1 stays compatible).
    /// Never touches $PROFILE or global PATH.
    /// </summary>
    public static string BuildSessionArgumentCompleterScript(string workCtlExePath, int timeoutMs = 1500)
    {
        if (string.IsNullOrWhiteSpace(workCtlExePath))
            throw new ArgumentException("WorkCtl executable path is required.", nameof(workCtlExePath));

        string escapedExe = workCtlExePath.Replace("'", "''", StringComparison.Ordinal);
        int boundedTimeout = Math.Clamp(timeoutMs, 200, 4000);

        return $$"""
# WorkCtl R7.2 Session-Scoped Native Argument Completer (Opt-In; Warm IPC + Bounded Fallback; never modifies $PROFILE)
$script:WorkCtlExePath = '{{escapedExe}}'
$script:WorkCtlCompletionTimeoutMs = {{boundedTimeout}}
$script:WorkCtlWarmIpcTimeoutMs = {{DefaultWarmIpcTimeoutMs}}
$script:WorkCtlMaxCompletionOutputChars = {{MaxCompletionOutputChars}}

function script:Format-WorkCtlCmdArg([string]$value) {
    if ($null -eq $value -or $value.Length -eq 0) { return '""' }
    if ($value -notmatch '[\s"]') { return $value }
    $escaped = $value -replace '(\\*)"', '$1$1\"'
    $escaped = $escaped -replace '(\\+)$', '$1$1'
    return '"' + $escaped + '"'
}

function script:Invoke-WorkCtlWarmComplete([string]$buffer, [int]$cursor, [string]$shellName, [string]$cwd) {
    $pipeName = [System.Environment]::GetEnvironmentVariable('WORKCTL_IPC_PIPE')
    $sessionId = [System.Environment]::GetEnvironmentVariable('WORKCTL_SESSION_ID')
    $token = [System.Environment]::GetEnvironmentVariable('WORKCTL_INTELLIGENCE_TOKEN')
    if ([string]::IsNullOrWhiteSpace($pipeName) -or [string]::IsNullOrWhiteSpace($sessionId) -or [string]::IsNullOrWhiteSpace($token)) {
        return $null
    }

    $pipe = $null
    try {
        $pipe = [System.IO.Pipes.NamedPipeClientStream]::new('.', $pipeName, [System.IO.Pipes.PipeDirection]::InOut, [System.IO.Pipes.PipeOptions]::None)
        $pipe.Connect($script:WorkCtlWarmIpcTimeoutMs)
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
        $hdr = [System.BitConverter]::GetBytes([int]$reqBytes.Length)
        $pipe.Write($hdr, 0, 4)
        $pipe.Write($reqBytes, 0, $reqBytes.Length)
        $pipe.Flush()

        $respHdr = New-Object byte[] 4
        $hdrRead = 0
        while ($hdrRead -lt 4) {
            $n = $pipe.Read($respHdr, $hdrRead, 4 - $hdrRead)
            if ($n -le 0) { return $null }
            $hdrRead += $n
        }
        $respLen = [System.BitConverter]::ToInt32($respHdr, 0)
        if ($respLen -le 0 -or $respLen -gt $script:WorkCtlMaxCompletionOutputChars) { return $null }

        $respBuf = New-Object byte[] $respLen
        $bodyRead = 0
        while ($bodyRead -lt $respLen) {
            $n = $pipe.Read($respBuf, $bodyRead, $respLen - $bodyRead)
            if ($n -le 0) { return $null }
            $bodyRead += $n
        }
        $respJson = [System.Text.Encoding]::UTF8.GetString($respBuf)
        return ($respJson | ConvertFrom-Json -ErrorAction Stop)
    } catch {
        return $null
    } finally {
        if ($null -ne $pipe) { try { $pipe.Dispose() } catch {} }
    }
}

function script:Invoke-WorkCtlBoundedFallback([string]$buffer, [int]$cursor, [string]$shellName, [string]$cwd) {
    if (-not (Test-Path -LiteralPath $script:WorkCtlExePath)) { return $null }
    $proc = $null
    try {
        $argParts = @(
            'complete',
            '--query', (Format-WorkCtlCmdArg $buffer),
            '--cursor', [string]$cursor,
            '--shell', $shellName,
            '--cwd', (Format-WorkCtlCmdArg $cwd),
            '--json'
        )
        $psi = [System.Diagnostics.ProcessStartInfo]::new()
        $psi.FileName = $script:WorkCtlExePath
        $psi.Arguments = ($argParts -join ' ')
        $psi.UseShellExecute = $false
        $psi.CreateNoWindow = $true
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        $psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
        $psi.StandardErrorEncoding = [System.Text.Encoding]::UTF8

        $proc = [System.Diagnostics.Process]::Start($psi)
        if ($null -eq $proc) { return $null }

        # Bounded concurrent stdout + stderr streaming reader (F-07 / MINOR-01):
        # Fixed 4KB char chunks on both streams drained concurrently via Task.WaitAny so >pipe-buffer stderr
        # can never deadlock the child process, with strict stdout/stderr character caps and shared deadline.
        $sb = [System.Text.StringBuilder]::new(4096)
        $outChunk = New-Object char[] 4096
        $errChunk = New-Object char[] 4096
        $outTask = $proc.StandardOutput.ReadAsync($outChunk, 0, $outChunk.Length)
        $errTask = $proc.StandardError.ReadAsync($errChunk, 0, $errChunk.Length)
        $errCharsDrained = 0
        $maxErrChars = 65536
        $deadline = [System.Diagnostics.Stopwatch]::StartNew()

        while ($null -ne $outTask -or $null -ne $errTask) {
            $remaining = $script:WorkCtlCompletionTimeoutMs - [int]$deadline.ElapsedMilliseconds
            if ($remaining -le 0) {
                try { $proc.Kill() } catch {}
                return $null
            }
            $waitList = New-Object 'System.Collections.Generic.List[System.Threading.Tasks.Task]'
            if ($null -ne $outTask) { [void]$waitList.Add($outTask) }
            if ($null -ne $errTask) { [void]$waitList.Add($errTask) }
            $completedIdx = [System.Threading.Tasks.Task]::WaitAny($waitList.ToArray(), $remaining)
            if ($completedIdx -lt 0) {
                try { $proc.Kill() } catch {}
                return $null
            }
            if ($null -ne $outTask -and $outTask.IsCompleted) {
                $readCount = $outTask.GetAwaiter().GetResult()
                if ($readCount -le 0) {
                    $outTask = $null
                } else {
                    if (($sb.Length + $readCount) -gt $script:WorkCtlMaxCompletionOutputChars) {
                        try { $proc.Kill() } catch {}
                        return $null
                    }
                    [void]$sb.Append($outChunk, 0, $readCount)
                    $outTask = $proc.StandardOutput.ReadAsync($outChunk, 0, $outChunk.Length)
                }
            }
            if ($null -ne $errTask -and $errTask.IsCompleted) {
                $errCount = $errTask.GetAwaiter().GetResult()
                if ($errCount -le 0) {
                    $errTask = $null
                } else {
                    $errCharsDrained += $errCount
                    if ($errCharsDrained -gt $maxErrChars) {
                        try { $proc.Kill() } catch {}
                        return $null
                    }
                    $errTask = $proc.StandardError.ReadAsync($errChunk, 0, $errChunk.Length)
                }
            }
        }

        if (-not $proc.WaitForExit([Math]::Max(50, $script:WorkCtlCompletionTimeoutMs - [int]$deadline.ElapsedMilliseconds))) {
            try { $proc.Kill() } catch {}
            return $null
        }
        if ($proc.ExitCode -ne 0) { return $null }
        $raw = $sb.ToString()
        if ([string]::IsNullOrWhiteSpace($raw)) { return $null }
        return ($raw | ConvertFrom-Json -ErrorAction Stop)
    } catch {
        return $null
    } finally {
        if ($null -ne $proc) {
            try { if (-not $proc.HasExited) { $proc.Kill() } } catch {}
            try { $proc.Dispose() } catch {}
        }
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

        $envObj = Invoke-WorkCtlWarmComplete -buffer $buffer -cursor $relCursor -shellName $shellName -cwd $cwd
        if ($null -eq $envObj) {
            $envObj = Invoke-WorkCtlBoundedFallback -buffer $buffer -cursor $relCursor -shellName $shellName -cwd $cwd
        }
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
""";
    }

    /// <summary>
    /// Generates an opt-in, session-scoped PowerShell 7 dynamic ICommandPredictor registered via SubsystemManager.
    /// Queries WorkCtl's warm Named Pipe IPC bridge ('intelligence.complete') with strict 35ms timeout,
    /// returns ONLY safe prefix extensions of the user's current input (never destructive on broad prefixes,
    /// never auto-executes), and leaves PSReadLine 100% authoritative over the editable buffer.
    /// On Windows PowerShell 5.1, exits cleanly without error and sets $global:WorkCtlPredictorStatus.
    /// </summary>
    public static string BuildSessionCommandPredictorPrototypeScript(bool enableFeedback = false)
    {
        string feedbackBool = enableFeedback ? "true" : "false";

        return $$"""
# WorkCtl R7.2 Session-Scoped Dynamic ICommandPredictor (PowerShell 7+ only; Opt-In; Warm IPC; zero $PROFILE writes)
if ($PSVersionTable.PSVersion.Major -lt 7) {
    $global:WorkCtlPredictorStatus = 'DisabledUnsupportedShell'
    return
}

if (-not ('WorkCtlNativePredictor' -as [type])) {
$predictorCode = @'
using System;
using System.Collections.Generic;
using System.IO.Pipes;
using System.Management.Automation.Subsystem;
using System.Management.Automation.Subsystem.Prediction;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

public sealed class WorkCtlNativePredictor : ICommandPredictor
{
    private static readonly Guid PredictorId = new Guid("{{PredictorGuid}}");
    private const int WarmConnectTimeoutMs = 35;
    private const int MaxResponseBytes = 65536;
    private readonly bool _feedbackEnabled;

    private static readonly (string Suggestion, string Tooltip)[] FallbackEntries = new[]
    {
        ("workctl context --json", "WorkCtl workstation & project context"),
        ("workctl capabilities --compact --json", "WorkCtl registered capabilities"),
        ("workctl project list --json", "List registered WSCTL projects"),
        ("workctl knowledge --json", "Inspect WorkCtl command knowledge"),
        ("ulvo inspect . --json", "Inspect project ULVO manifest & runtimes"),
        ("ulvo ls --json", "List managed ULVO environments"),
        ("ulvo project status --json", "Check ULVO project runtime binding"),
        ("utavo info --json", "Show UTAVO version and DB identity"),
        ("utavo doctor --json", "Run UTAVO diagnostic health checks"),
        ("utavo project list --json", "List registered UTAVO projects"),
        ("utavo verify plan ", "Compute UTAVO verification plan (read-only)"),
        ("dotnet build -c Release", "Build .NET solution in Release"),
        ("dotnet test -c Release", "Run .NET unit tests in Release"),
        ("git status -sb", "Compact Git branch and working tree status")
    };

    public WorkCtlNativePredictor() : this(false) { }
    public WorkCtlNativePredictor(bool feedbackEnabled)
    {
        _feedbackEnabled = feedbackEnabled;
    }

    public Guid Id => PredictorId;
    public string Name => "{{PredictorName}}";
    public string Description => "WorkCtl R7.2 dynamic opt-in inline command predictor (warm local IPC)";

    public SuggestionPackage GetSuggestion(PredictionClient client, PredictionContext context, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return default;

        string input = context.InputAst?.Extent?.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(input) || input.Length < 2 || input.Length > 512)
            return default;

        if (input.IndexOf('\n') >= 0 || input.IndexOf('\r') >= 0)
            return default;

        List<PredictiveSuggestion> results = QueryWarmIpc(input, cancellationToken);
        if (results.Count == 0 && !cancellationToken.IsCancellationRequested)
        {
            foreach (var entry in FallbackEntries)
            {
                if (cancellationToken.IsCancellationRequested) break;
                if (entry.Suggestion.StartsWith(input, StringComparison.OrdinalIgnoreCase) &&
                    entry.Suggestion.Length > input.Length)
                {
                    results.Add(new PredictiveSuggestion(entry.Suggestion, entry.Tooltip));
                    if (results.Count >= 4) break;
                }
            }
        }

        return results.Count > 0 ? new SuggestionPackage(results) : default;
    }

    private static List<PredictiveSuggestion> QueryWarmIpc(string input, CancellationToken ct)
    {
        var list = new List<PredictiveSuggestion>(4);
        string pipeName = Environment.GetEnvironmentVariable("WORKCTL_IPC_PIPE");
        string sessionId = Environment.GetEnvironmentVariable("WORKCTL_SESSION_ID");
        string token = Environment.GetEnvironmentVariable("WORKCTL_INTELLIGENCE_TOKEN");
        if (string.IsNullOrWhiteSpace(pipeName) || string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(token))
            return list;

        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.None);
            pipe.Connect(WarmConnectTimeoutMs);
            if (ct.IsCancellationRequested) return list;

            var reqArgs = new Dictionary<string, string>
            {
                ["sessionToken"] = token,
                ["buffer"] = input,
                ["cursor"] = input.Length.ToString(),
                ["shell"] = "pwsh7",
                ["maxItems"] = "6"
            };
            string sessionCwd = Environment.GetEnvironmentVariable("WORKCTL_SESSION_CWD");
            if (!string.IsNullOrWhiteSpace(sessionCwd))
            {
                reqArgs["cwd"] = sessionCwd;
            }

            string reqJson = JsonSerializer.Serialize(new
            {
                protocolVersion = 1,
                requestId = "pred-" + Guid.NewGuid().ToString("N").Substring(0, 10),
                command = "intelligence.complete",
                targetSessionId = sessionId,
                arguments = reqArgs
            });

            byte[] reqBytes = Encoding.UTF8.GetBytes(reqJson);
            byte[] hdr = BitConverter.GetBytes(reqBytes.Length);
            pipe.Write(hdr, 0, 4);
            pipe.Write(reqBytes, 0, reqBytes.Length);
            pipe.Flush();

            byte[] respHdr = new byte[4];
            if (!ReadExact(pipe, respHdr, 4)) return list;
            int respLen = BitConverter.ToInt32(respHdr, 0);
            if (respLen <= 0 || respLen > MaxResponseBytes) return list;

            byte[] respBuf = new byte[respLen];
            if (!ReadExact(pipe, respBuf, respLen)) return list;

            using JsonDocument doc = JsonDocument.Parse(respBuf);
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("ok", out JsonElement okEl) || !okEl.GetBoolean())
                return list;
            if (!root.TryGetProperty("data", out JsonElement dataEl) || dataEl.ValueKind != JsonValueKind.Object)
                return list;

            int replaceStart = dataEl.TryGetProperty("replaceStart", out JsonElement rsEl) ? rsEl.GetInt32() : input.Length;
            int replaceLen = dataEl.TryGetProperty("replaceLength", out JsonElement rlEl) ? rlEl.GetInt32() : 0;
            if (replaceStart < 0 || replaceStart > input.Length)
                return list;

            if (dataEl.TryGetProperty("candidates", out JsonElement cands) && cands.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement cand in cands.EnumerateArray())
                {
                    if (ct.IsCancellationRequested || list.Count >= 4) break;
                    if (cand.TryGetProperty("isDestructive", out JsonElement destEl) && destEl.GetBoolean())
                        continue;

                    string insertText = cand.TryGetProperty("insertText", out JsonElement itEl) ? itEl.GetString() : null;
                    if (string.IsNullOrEmpty(insertText)) continue;

                    int end = Math.Min(input.Length, replaceStart + Math.Max(0, replaceLen));
                    string candidateLine = input.Substring(0, replaceStart) + insertText + input.Substring(end);

                    if (candidateLine.StartsWith(input, StringComparison.OrdinalIgnoreCase) &&
                        candidateLine.Length > input.Length &&
                        candidateLine.IndexOf('\n') < 0 &&
                        candidateLine.IndexOf('\r') < 0)
                    {
                        string tip = cand.TryGetProperty("description", out JsonElement descEl) && descEl.ValueKind == JsonValueKind.String
                            ? descEl.GetString()
                            : (cand.TryGetProperty("reason", out JsonElement rEl) && rEl.ValueKind == JsonValueKind.String ? rEl.GetString() : "WorkCtl");
                        list.Add(new PredictiveSuggestion(candidateLine, tip));
                    }
                }
            }
        }
        catch
        {
            // Never throw from ICommandPredictor; fail silent so PSReadLine stays responsive.
        }
        return list;
    }

    private static bool ReadExact(System.IO.Stream stream, byte[] buffer, int count)
    {
        int offset = 0;
        while (offset < count)
        {
            int n = stream.Read(buffer, offset, count - offset);
            if (n <= 0) return false;
            offset += n;
        }
        return true;
    }

    private static string ExtractStem(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        string[] parts = text.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return string.Empty;
        string first = parts[0].Trim('"', '\'');
        if (parts.Length >= 2 && !parts[1].StartsWith("-") && parts[1].IndexOfAny(new[] { '\\', '/', '=', ':', '@' }) < 0 && parts[1].Length <= 24)
            return (first + " " + parts[1]).ToLowerInvariant();
        return first.ToLowerInvariant();
    }

    private void SendFeedbackAsync(string eventKind, string commandText)
    {
        if (!_feedbackEnabled) return;
        string stem = ExtractStem(commandText);
        if (string.IsNullOrEmpty(stem)) return;

        string pipeName = Environment.GetEnvironmentVariable("WORKCTL_IPC_PIPE");
        string sessionId = Environment.GetEnvironmentVariable("WORKCTL_SESSION_ID");
        string token = Environment.GetEnvironmentVariable("WORKCTL_INTELLIGENCE_TOKEN");
        if (string.IsNullOrWhiteSpace(pipeName) || string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(token))
            return;

        _ = Task.Run(() =>
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.None);
                pipe.Connect(30);
                string reqJson = JsonSerializer.Serialize(new
                {
                    protocolVersion = 1,
                    requestId = "fb-" + Guid.NewGuid().ToString("N").Substring(0, 10),
                    command = "intelligence.feedback",
                    targetSessionId = sessionId,
                    arguments = new Dictionary<string, string>
                    {
                        ["sessionToken"] = token,
                        ["eventKind"] = eventKind,
                        ["commandStem"] = stem
                    }
                });
                byte[] reqBytes = Encoding.UTF8.GetBytes(reqJson);
                byte[] hdr = BitConverter.GetBytes(reqBytes.Length);
                pipe.Write(hdr, 0, 4);
                pipe.Write(reqBytes, 0, reqBytes.Length);
                pipe.Flush();
            }
            catch { }
        });
    }

    public bool CanAcceptFeedback(PredictionClient client, PredictorFeedbackKind feedback) => _feedbackEnabled;
    public void OnSuggestionDisplayed(PredictionClient client, uint session, int countOrIndex) { }
    public void OnSuggestionAccepted(PredictionClient client, uint session, string acceptedSuggestion)
    {
        if (_feedbackEnabled) SendFeedbackAsync("Accepted", acceptedSuggestion);
    }
    public void OnCommandLineAccepted(PredictionClient client, IReadOnlyList<string> history) { }
    public void OnCommandLineExecuted(PredictionClient client, string commandLine, bool success)
    {
        if (_feedbackEnabled && success) SendFeedbackAsync("Executed", commandLine);
    }
}
'@
Add-Type -TypeDefinition $predictorCode -Language CSharp
}

$predictorInstance = [WorkCtlNativePredictor]::new(${{feedbackBool}})
try {
    [System.Management.Automation.Subsystem.SubsystemManager]::UnregisterSubsystem(
        [System.Management.Automation.Subsystem.SubsystemKind]::CommandPredictor,
        $predictorInstance.Id)
} catch {}

[System.Management.Automation.Subsystem.SubsystemManager]::RegisterSubsystem(
    [System.Management.Automation.Subsystem.SubsystemKind]::CommandPredictor,
    $predictorInstance)

try {
    if (Get-Module -Name PSReadLine -ErrorAction SilentlyContinue) {
        Set-PSReadLineOption -PredictionSource HistoryAndPlugin -ErrorAction SilentlyContinue
    }
} catch {}
$global:WorkCtlPredictorStatus = 'Registered'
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
