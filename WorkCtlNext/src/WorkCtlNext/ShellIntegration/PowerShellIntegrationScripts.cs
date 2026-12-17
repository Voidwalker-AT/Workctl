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
$script:WorkCtlWarmIpcDeadlineMs = {{boundedDeadline}}
$script:WorkCtlMaxCompletionOutputChars = {{MaxCompletionOutputChars}}

function script:Invoke-WorkCtlWarmComplete([string]$buffer, [int]$cursor, [string]$shellName, [string]$cwd) {
    # In PowerShell 7+ when WorkCtlNativePredictor is loaded, reuse its compiled async end-to-end IPC helper
    # (eliminates PowerShell script-layer marshaling overhead while enforcing one strict end-to-end deadline).
    if ($PSVersionTable.PSVersion.Major -ge 7 -and ('WorkCtlNativePredictor' -as [type])) {
        try {
            $json = [WorkCtlNativePredictor]::QueryWarmIpcRaw($buffer, $cursor, $shellName, $cwd, 12, $script:WorkCtlWarmIpcDeadlineMs)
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
        $cts = [System.Threading.CancellationTokenSource]::new($script:WorkCtlWarmIpcDeadlineMs)
        $pipe = [System.IO.Pipes.NamedPipeClientStream]::new('.', $pipeName, [System.IO.Pipes.PipeDirection]::InOut, [System.IO.Pipes.PipeOptions]::Asynchronous)

        $connTask = $pipe.ConnectAsync($cts.Token)
        $rem = $script:WorkCtlWarmIpcDeadlineMs - [int]$sw.ElapsedMilliseconds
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
        $rem = $script:WorkCtlWarmIpcDeadlineMs - [int]$sw.ElapsedMilliseconds
        if ($rem -le 0 -or -not $writeTask.Wait($rem)) { return $null }

        $respHdr = New-Object byte[] 4
        $hdrRead = 0
        while ($hdrRead -lt 4) {
            $rem = $script:WorkCtlWarmIpcDeadlineMs - [int]$sw.ElapsedMilliseconds
            if ($rem -le 0) { return $null }
            $rt = $pipe.ReadAsync($respHdr, $hdrRead, 4 - $hdrRead, $cts.Token)
            if (-not $rt.Wait($rem)) { return $null }
            $n = $rt.GetAwaiter().GetResult()
            if ($n -le 0) { return $null }
            $hdrRead += $n
        }
        $respLen = [System.BitConverter]::ToInt32($respHdr, 0)
        if ($respLen -le 0 -or $respLen -gt $script:WorkCtlMaxCompletionOutputChars) { return $null }

        $respBuf = New-Object byte[] $respLen
        $bodyRead = 0
        while ($bodyRead -lt $respLen) {
            $rem = $script:WorkCtlWarmIpcDeadlineMs - [int]$sw.ElapsedMilliseconds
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
        $envObj = Invoke-WorkCtlWarmComplete -buffer $buffer -cursor $relCursor -shellName $shellName -cwd $cwd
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
    private const int DefaultEndToEndDeadlineMs = {{DefaultWarmIpcTimeoutMs}};
    private const int MaxResponseBytes = 65536;
    private readonly bool _feedbackEnabled;
    private readonly object _corrLock = new object();
    private readonly Dictionary<string, (string PredictionSessionId, string SuggestionId, string ToolId, string Category)> _returnedSuggestions = new Dictionary<string, (string, string, string, string)>(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _returnedOrder = new Queue<string>();
    private readonly HashSet<string> _acceptedSuggestionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _acceptedOrder = new Queue<string>();
    private (string CommandLine, string PredictionSessionId, string SuggestionId, string ToolId, string Category)? _lastAccepted;

    public WorkCtlNativePredictor() : this(false) { }
    public WorkCtlNativePredictor(bool feedbackEnabled)
    {
        _feedbackEnabled = feedbackEnabled;
    }

    public Guid Id => PredictorId;
    public string Name => "{{PredictorName}}";
    public string Description => "WorkCtl R7.3A dynamic opt-in inline command predictor (warm local IPC; single knowledge authority)";

    public SuggestionPackage GetSuggestion(PredictionClient client, PredictionContext context, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return default;

        string input = context.InputAst?.Extent?.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(input) || input.Length < 2 || input.Length > 512)
            return default;

        if (input.IndexOf('\n') >= 0 || input.IndexOf('\r') >= 0)
            return default;

        // R7.3A: Single command knowledge authority via warm IPC ONLY.
        // Never use a duplicate static fallback list; valid empty result remains empty.
        List<PredictiveSuggestion> results = QueryWarmIpc(input, cancellationToken);
        return results.Count > 0 ? new SuggestionPackage(results) : default;
    }

    /// <summary>
    /// Shared compiled async Named Pipe client with ONE strict end-to-end deadline covering
    /// connect, serialize, write, server processing, response header read, and response body read.
    /// Reused by both WorkCtlNativePredictor and PowerShell 7 Register-ArgumentCompleter.
    /// </summary>
    public static string QueryWarmIpcRaw(
        string input,
        int cursor,
        string shellName,
        string cwd,
        int maxItems,
        int deadlineMs,
        CancellationToken ct = default)
    {
        string pipeName = Environment.GetEnvironmentVariable("WORKCTL_IPC_PIPE");
        string sessionId = Environment.GetEnvironmentVariable("WORKCTL_SESSION_ID");
        string token = Environment.GetEnvironmentVariable("WORKCTL_INTELLIGENCE_TOKEN");
        if (string.IsNullOrWhiteSpace(pipeName) || string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(token))
            return null;

        int boundedDeadline = Math.Clamp(deadlineMs, 10, 500);
        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadlineCts.CancelAfter(boundedDeadline);
        CancellationToken dTok = deadlineCts.Token;

        try
        {
            return QueryWarmIpcRawAsync(pipeName, sessionId, token, input, cursor, shellName, cwd, maxItems, dTok)
                .GetAwaiter()
                .GetResult();
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string> QueryWarmIpcRawAsync(
        string pipeName,
        string sessionId,
        string token,
        string input,
        int cursor,
        string shellName,
        string cwd,
        int maxItems,
        CancellationToken dTok)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(dTok).ConfigureAwait(false);
        if (dTok.IsCancellationRequested) return null;

        var reqArgs = new Dictionary<string, string>
        {
            ["sessionToken"] = token,
            ["buffer"] = input ?? string.Empty,
            ["cursor"] = cursor.ToString(),
            ["shell"] = string.IsNullOrWhiteSpace(shellName) ? "pwsh7" : shellName,
            ["maxItems"] = Math.Clamp(maxItems, 1, 24).ToString()
        };
        string effectiveCwd = !string.IsNullOrWhiteSpace(cwd) ? cwd : Environment.GetEnvironmentVariable("WORKCTL_SESSION_CWD");
        if (!string.IsNullOrWhiteSpace(effectiveCwd))
        {
            reqArgs["cwd"] = effectiveCwd;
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
        byte[] frame = new byte[4 + reqBytes.Length];
        Buffer.BlockCopy(BitConverter.GetBytes(reqBytes.Length), 0, frame, 0, 4);
        Buffer.BlockCopy(reqBytes, 0, frame, 4, reqBytes.Length);
        await pipe.WriteAsync(frame, 0, frame.Length, dTok).ConfigureAwait(false);

        byte[] respHdr = new byte[4];
        if (!await ReadExactAsync(pipe, respHdr, 4, dTok).ConfigureAwait(false)) return null;
        int respLen = BitConverter.ToInt32(respHdr, 0);
        if (respLen <= 0 || respLen > MaxResponseBytes) return null;

        byte[] respBuf = new byte[respLen];
        if (!await ReadExactAsync(pipe, respBuf, respLen, dTok).ConfigureAwait(false)) return null;
        return Encoding.UTF8.GetString(respBuf);
    }

    private List<PredictiveSuggestion> QueryWarmIpc(string input, CancellationToken ct)
    {
        var list = new List<PredictiveSuggestion>(4);
        string sessionCwd = Environment.GetEnvironmentVariable("WORKCTL_SESSION_CWD");
        string respJson = QueryWarmIpcRaw(input, input.Length, "pwsh7", sessionCwd, 6, DefaultEndToEndDeadlineMs, ct);
        if (string.IsNullOrWhiteSpace(respJson))
            return list;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(respJson);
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
                // Hoist predictionSessionId ONCE per GetSuggestion call so all candidates in this batch
                // share one predictionSessionId while keeping distinct per-candidate suggestionIds.
                string predSessId = "ps-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                int idx = 0;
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
                        string toolId = cand.TryGetProperty("toolId", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() : "";
                        string category = cand.TryGetProperty("category", out JsonElement catEl) && catEl.ValueKind == JsonValueKind.String ? catEl.GetString() : "Command";
                        string sugId = predSessId + "-" + idx.ToString();
                        idx++;

                        lock (_corrLock)
                        {
                            if (!_returnedSuggestions.ContainsKey(candidateLine))
                            {
                                _returnedOrder.Enqueue(candidateLine);
                            }
                            _returnedSuggestions[candidateLine] = (predSessId, sugId, toolId, category);
                            while (_returnedOrder.Count > 32)
                            {
                                string oldest = _returnedOrder.Dequeue();
                                if (!string.Equals(oldest, candidateLine, StringComparison.OrdinalIgnoreCase))
                                    _returnedSuggestions.Remove(oldest);
                            }
                        }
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

    private static async Task<bool> ReadExactAsync(System.IO.Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        int offset = 0;
        while (offset < count)
        {
            int n = await stream.ReadAsync(buffer, offset, count - offset, ct).ConfigureAwait(false);
            if (n <= 0) return false;
            offset += n;
        }
        return true;
    }

    private void SendStructuralFeedbackAsync(string eventKind, string catalogCommandId, string suggestionId, string category, string predictionSessionId)
    {
        if (!_feedbackEnabled || string.IsNullOrWhiteSpace(catalogCommandId)) return;

        string pipeName = Environment.GetEnvironmentVariable("WORKCTL_IPC_PIPE");
        string sessionId = Environment.GetEnvironmentVariable("WORKCTL_SESSION_ID");
        string token = Environment.GetEnvironmentVariable("WORKCTL_INTELLIGENCE_TOKEN");
        if (string.IsNullOrWhiteSpace(pipeName) || string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(token))
            return;

        _ = Task.Run(async () =>
        {
            using var cts = new CancellationTokenSource(35);
            try
            {
                using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(cts.Token).ConfigureAwait(false);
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
                        ["catalogCommandId"] = catalogCommandId,
                        ["suggestionId"] = suggestionId ?? string.Empty,
                        ["suggestionCategory"] = category ?? string.Empty,
                        ["predictionSessionId"] = predictionSessionId ?? string.Empty
                    }
                });
                byte[] reqBytes = Encoding.UTF8.GetBytes(reqJson);
                byte[] frame = new byte[4 + reqBytes.Length];
                Buffer.BlockCopy(BitConverter.GetBytes(reqBytes.Length), 0, frame, 0, 4);
                Buffer.BlockCopy(reqBytes, 0, frame, 4, reqBytes.Length);
                await pipe.WriteAsync(frame, 0, frame.Length, cts.Token).ConfigureAwait(false);
            }
            catch { }
        });
    }

    public bool CanAcceptFeedback(PredictionClient client, PredictorFeedbackKind feedback) => _feedbackEnabled;
    public void OnSuggestionDisplayed(PredictionClient client, uint session, int countOrIndex) { }
    public void OnSuggestionAccepted(PredictionClient client, uint session, string acceptedSuggestion)
    {
        if (!_feedbackEnabled || string.IsNullOrWhiteSpace(acceptedSuggestion)) return;
        (string PredictionSessionId, string SuggestionId, string ToolId, string Category) meta;
        lock (_corrLock)
        {
            if (!_returnedSuggestions.TryGetValue(acceptedSuggestion, out meta))
                return; // Only attribute suggestions actually returned by WorkCtlNativePredictor.
            if (!_acceptedSuggestionIds.Add(meta.SuggestionId))
                return; // Deduplicate duplicate acceptance callbacks for the same suggestionId.
            _acceptedOrder.Enqueue(meta.SuggestionId);
            while (_acceptedOrder.Count > 64)
            {
                string oldSug = _acceptedOrder.Dequeue();
                _acceptedSuggestionIds.Remove(oldSug);
            }
            _lastAccepted = (acceptedSuggestion, meta.PredictionSessionId, meta.SuggestionId, meta.ToolId, meta.Category);
        }
        SendStructuralFeedbackAsync("Accepted", meta.ToolId, meta.SuggestionId, meta.Category, meta.PredictionSessionId);
    }
    public void OnCommandLineAccepted(PredictionClient client, IReadOnlyList<string> history) { }
    public void OnCommandLineExecuted(PredictionClient client, string commandLine, bool success)
    {
        if (!_feedbackEnabled || string.IsNullOrWhiteSpace(commandLine)) return;
        (string CommandLine, string PredictionSessionId, string SuggestionId, string ToolId, string Category)? corr;
        lock (_corrLock)
        {
            corr = _lastAccepted;
            _lastAccepted = null;
        }
        if (!corr.HasValue) return;

        // Require exact match or whitespace-delimited argument extension; abstain on bare prefix overlap
        // (e.g. "workctl do" must NOT attribute execution of "workctl doctor").
        string execTrim = commandLine.Trim();
        string accTrim = corr.Value.CommandLine.Trim();
        if (string.IsNullOrEmpty(accTrim)) return;

        bool exactMatch = string.Equals(execTrim, accTrim, StringComparison.OrdinalIgnoreCase);
        bool spaceBoundaryExtension = !exactMatch &&
            execTrim.Length > accTrim.Length &&
            execTrim.StartsWith(accTrim, StringComparison.OrdinalIgnoreCase) &&
            char.IsWhiteSpace(execTrim[accTrim.Length]);

        if (!exactMatch && !spaceBoundaryExtension)
            return;

        if (spaceBoundaryExtension)
        {
            SendStructuralFeedbackAsync("EditedAfterAcceptance", corr.Value.ToolId, corr.Value.SuggestionId, corr.Value.Category, corr.Value.PredictionSessionId);
        }
        SendStructuralFeedbackAsync(success ? "Succeeded" : "Failed", corr.Value.ToolId, corr.Value.SuggestionId, corr.Value.Category, corr.Value.PredictionSessionId);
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
