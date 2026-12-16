using System.Runtime.Versioning;
using WorkCtlNext.Assistant;
using WorkCtlNext.Core;
using WorkCtlNext.Ipc;

namespace WorkCtlNext.Intelligence;

public static class IntelligenceIpcConstants
{
    public const string PipeNameEnvVar = "WORKCTL_IPC_PIPE";
    public const string SessionAuthTokenEnvVar = "WORKCTL_INTELLIGENCE_TOKEN";
    public const string NativeModeEnvVar = "WORKCTL_NATIVE_INTELLIGENCE";
    public const int MaxBufferChars = 2048;
    public const int MaxCandidatesCap = 24;
    public const int DefaultMaxCandidates = 12;
    public const int CompletionDeadlineMs = 45;
}

public sealed record IntelligenceIpcCandidateDto(
    string Label,
    string InsertText,
    int ReplaceStart,
    int ReplaceLength,
    string Category,
    string ToolId,
    double Score,
    string Risk,
    string Provenance,
    string Reason,
    string? Description,
    string? GhostSuffix,
    bool IsDestructive);

public sealed record IntelligenceIpcCompleteData(
    string SessionId,
    long ContextGeneration,
    int ReplaceStart,
    int ReplaceLength,
    string ActivePrefix,
    string? InlineGhostSuffix,
    long ElapsedMicroseconds,
    bool ContextIsolated,
    IReadOnlyList<IntelligenceIpcCandidateDto> Candidates);

/// <summary>
/// Thread-safe, zero-UI-dispatcher-hop warm IPC handler for read-only native completion
/// ('intelligence.complete') and opt-in normalized structural feedback ('intelligence.feedback').
/// Strictly enforces per-session cryptographic token authorization, live session lifecycle,
/// bounded payloads/deadlines, and zero raw command buffer logging.
/// Can be invoked directly by TerminalIpcActionHost or hosted standalone by WorkCtlIpcServer in tests.
/// </summary>
public sealed class IntelligenceIpcHandler : IWorkCtlLiveCommandHost
{
    private readonly SessionIntelligenceRegistry _registry;
    private readonly StructuredCompletionService _completion;
    private readonly ProviderKnowledgeDiscoveryService? _discovery;
    private readonly LocalLearningStore? _learningStore;
    private readonly Func<IntelligenceSettings> _getSettings;
    private readonly SemaphoreSlim _concurrencyGate = new(4, 4);

    public string InstanceId { get; }
    public long CurrentStateRevision => 1;
    public bool MutationsEnabled => false;

    public IntelligenceIpcHandler(
        string instanceId,
        SessionIntelligenceRegistry registry,
        StructuredCompletionService completion,
        ProviderKnowledgeDiscoveryService? discovery = null,
        LocalLearningStore? learningStore = null,
        Func<IntelligenceSettings>? getSettings = null)
    {
        InstanceId = string.IsNullOrWhiteSpace(instanceId) ? "wc-intel" : instanceId;
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _completion = completion ?? throw new ArgumentNullException(nameof(completion));
        _discovery = discovery;
        _learningStore = learningStore;
        _getSettings = getSettings ?? (() => new IntelligenceSettings());
    }

    public static bool IsIntelligenceCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return false;
        string c = command.Trim();
        return c.Equals("intelligence.complete", StringComparison.OrdinalIgnoreCase) ||
               c.Equals("intelligence.feedback", StringComparison.OrdinalIgnoreCase);
    }

    public Task<IpcResponseEnvelope> ExecuteAsync(
        IpcRequestEnvelope request,
        IpcClientIdentity client,
        CancellationToken cancellationToken)
        => HandleAsync(request, cancellationToken);

    public async Task<IpcResponseEnvelope> HandleAsync(
        IpcRequestEnvelope request,
        CancellationToken cancellationToken)
    {
        string cmd = request.Command.Trim().ToLowerInvariant();
        if (cmd is not ("intelligence.complete" or "intelligence.feedback"))
        {
            return Error(request, IpcErrorCodes.UnknownCommand, $"Unsupported intelligence command '{request.Command}'.");
        }

        string? sessionId = request.TargetSessionId;
        string? token = null;
        request.Arguments?.TryGetValue("sessionToken", out token);

        if (!_registry.TryAuthorizeSession(sessionId, token, out SessionIntelligenceContextSnapshot? snapshot) || snapshot is null)
        {
            return Error(request, IpcErrorCodes.UnauthorizedSession,
                "Session is not authorized, does not exist, or has been closed.");
        }

        if (cmd == "intelligence.feedback")
        {
            return HandleFeedback(request, snapshot);
        }

        return await HandleCompleteAsync(request, snapshot, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IpcResponseEnvelope> HandleCompleteAsync(
        IpcRequestEnvelope request,
        SessionIntelligenceContextSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        // Strict bounded concurrency so rapid typing never piles up threads.
        bool entered = await _concurrencyGate.WaitAsync(15, cancellationToken).ConfigureAwait(false);
        if (!entered)
        {
            return Error(request, IpcErrorCodes.ServerBusy, "Intelligence completion handler is busy.");
        }

        try
        {
            Dictionary<string, string> args = request.Arguments ?? [];

            string buffer = args.TryGetValue("buffer", out string? rawBuf) ? rawBuf ?? string.Empty : string.Empty;
            if (buffer.Length > IntelligenceIpcConstants.MaxBufferChars)
            {
                return Error(request, IpcErrorCodes.PayloadTooLarge,
                    $"Command buffer exceeds maximum allowed length ({IntelligenceIpcConstants.MaxBufferChars} chars).");
            }

            int cursor = buffer.Length;
            if (args.TryGetValue("cursor", out string? rawCursor) && int.TryParse(rawCursor, out int parsedCursor))
                cursor = Math.Clamp(parsedCursor, 0, buffer.Length);

            int maxItems = IntelligenceIpcConstants.DefaultMaxCandidates;
            if (args.TryGetValue("maxItems", out string? rawMax) && int.TryParse(rawMax, out int parsedMax))
                maxItems = Math.Clamp(parsedMax, 1, IntelligenceIpcConstants.MaxCandidatesCap);

            if (args.TryGetValue("expectedContextGeneration", out string? rawGen) &&
                long.TryParse(rawGen, out long expectedGen) &&
                expectedGen > 0 &&
                expectedGen != snapshot.ContextGeneration)
            {
                return Error(request, IpcErrorCodes.StaleContext,
                    $"Stale context generation {expectedGen}; live generation is {snapshot.ContextGeneration}.");
            }

            // Optional caller-provided CWD hint (e.g. from PSReadLine before OSC 9;9 arrives),
            // validated for safety and never allowed to touch UNC paths, relative paths, control chars,
            // cross-session state, or broad workspace scans. Project ownership is ALWAYS re-resolved
            // against the registry's authoritative KnownProjects (never trusted from the client).
            string? effectiveCwd = snapshot.TerminalCwd;
            SessionWorkspaceFacts? effectiveFacts = snapshot.WorkspaceFacts;
            string? effectiveProjectId = snapshot.OwningProjectId;
            string? effectiveProjectRoot = snapshot.OwningProjectRoot;
            string? effectiveVerificationProjectId = !string.IsNullOrWhiteSpace(effectiveProjectId) &&
                snapshot.KnownUtavoProjectIds.Contains(effectiveProjectId, StringComparer.OrdinalIgnoreCase)
                ? effectiveProjectId
                : (!string.IsNullOrWhiteSpace(effectiveProjectId) ? snapshot.KnownUtavoProjectIds.FirstOrDefault() : null);

            if (args.TryGetValue("cwd", out string? callerCwd) &&
                !string.IsNullOrWhiteSpace(callerCwd))
            {
                string trimmedCwd = callerCwd.Trim();
                bool safeLocalCwd = !WorkspaceFactsCache.IsNetworkOrUncPath(trimmedCwd)
                    && !trimmedCwd.Any(char.IsControl)
                    && Path.IsPathRooted(trimmedCwd);

                if (safeLocalCwd &&
                    !string.Equals(trimmedCwd, snapshot.TerminalCwd, StringComparison.OrdinalIgnoreCase))
                {
                    effectiveCwd = trimmedCwd;
                    // Bounded single-directory cache/scan only (never scans E:\Workspace; handles deleted/unavailable/Unicode/spaced paths and linked worktrees safely).
                    effectiveFacts = _registry.FactsCache.GetOrScan(effectiveCwd, cancellationToken);
                    ProjectSummary? resolvedOwner = WorkstationContextBuilder.ResolveOwningProject(effectiveCwd, snapshot.KnownProjects);
                    effectiveProjectId = resolvedOwner?.Id;
                    effectiveProjectRoot = resolvedOwner?.FullPath;
                    effectiveVerificationProjectId = !string.IsNullOrWhiteSpace(effectiveProjectId) &&
                        snapshot.KnownUtavoProjectIds.Contains(effectiveProjectId, StringComparer.OrdinalIgnoreCase)
                        ? effectiveProjectId
                        : null;
                }
            }

            CompletionShellKind shell = snapshot.ShellKind;
            if (args.TryGetValue("shell", out string? rawShell) && !string.IsNullOrWhiteSpace(rawShell))
            {
                shell = rawShell.Trim().ToLowerInvariant() switch
                {
                    "pwsh" or "pwsh7" or "powershell7" => CompletionShellKind.PowerShell7,
                    "winps" or "powershell51" or "windowspowershell" => CompletionShellKind.WindowsPowerShell51,
                    "cmd" => CompletionShellKind.Cmd,
                    "tui" => CompletionShellKind.WorkCtlTui,
                    _ => snapshot.ShellKind
                };
            }

            IntelligenceSettings settings = _getSettings();

            using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadlineCts.CancelAfter(IntelligenceIpcConstants.CompletionDeadlineMs);

            IReadOnlyDictionary<string, CommandToolSpec>? runtimeOverrides = _discovery?.GetCachedRuntimeCatalogOverlay();

            var compReq = new StructuredCompletionRequest(
                CommandBuffer: buffer,
                CursorPosition: cursor,
                Shell: shell,
                SessionId: snapshot.SessionId,
                WorkspaceId: snapshot.WorkspaceId,
                TerminalCwd: effectiveCwd,
                ActiveProjectId: effectiveProjectId,
                ActiveProjectRoot: effectiveProjectRoot,
                VerificationProjectId: effectiveVerificationProjectId,
                ContextGeneration: snapshot.ContextGeneration,
                Mode: CompletionSurfaceMode.NativeShell,
                MaxItems: maxItems,
                KnownProjects: snapshot.KnownProjects,
                RuntimeToolOverrides: runtimeOverrides,
                EnableCommandKnowledge: settings.EnableCommandKnowledge,
                IncludeWorkspaceContext: settings.EnableWorkspaceContextIntelligence,
                EnableContextualRanking: settings.EnableContextualRanking,
                WorkspaceFacts: effectiveFacts,
                KnownUtavoProjectIds: snapshot.KnownUtavoProjectIds,
                CancellationToken: deadlineCts.Token);

            StructuredCompletionResult result = _completion.Complete(compReq, settings);

            // Re-verify live session authorization right before returning (MAJOR-02) so late responses
            // after pane/workspace/window close or shutdown never leak stale context.
            string? authToken = args.TryGetValue("sessionToken", out string? tok) ? tok : null;
            if (!_registry.TryAuthorizeSession(snapshot.SessionId, authToken, out _))
            {
                return Error(request, IpcErrorCodes.UnauthorizedSession,
                    "Session authorization was revoked before completion response could be returned.");
            }

            var dtoCandidates = new List<IntelligenceIpcCandidateDto>(result.Candidates.Count);
            foreach (StructuredCompletionCandidate c in result.Candidates)
            {
                dtoCandidates.Add(new IntelligenceIpcCandidateDto(
                    Label: c.Label,
                    InsertText: c.InsertText,
                    ReplaceStart: c.ReplaceStart,
                    ReplaceLength: c.ReplaceLength,
                    Category: c.Category.ToString(),
                    ToolId: c.ToolId,
                    Score: c.Score,
                    Risk: c.Risk.ToString(),
                    Provenance: c.Provenance.ToString(),
                    Reason: c.Reason,
                    Description: c.Description,
                    GhostSuffix: c.GhostSuffix,
                    IsDestructive: c.IsDestructive));
            }

            var payload = new IntelligenceIpcCompleteData(
                SessionId: snapshot.SessionId,
                ContextGeneration: snapshot.ContextGeneration,
                ReplaceStart: result.ReplaceStart,
                ReplaceLength: result.ReplaceLength,
                ActivePrefix: result.ActivePrefix,
                InlineGhostSuffix: result.InlineGhostSuffix,
                ElapsedMicroseconds: result.ElapsedMicroseconds,
                ContextIsolated: result.ContextIsolated,
                Candidates: dtoCandidates);

            return new IpcResponseEnvelope(
                ProtocolVersion: IpcProtocol.ProtocolVersion,
                RequestId: request.RequestId,
                Ok: true,
                Command: request.Command,
                InstanceId: InstanceId,
                StateRevision: snapshot.ContextGeneration,
                Data: payload);
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    private IpcResponseEnvelope HandleFeedback(IpcRequestEnvelope request, SessionIntelligenceContextSnapshot snapshot)
    {
        IntelligenceSettings settings = _getSettings();
        if (!settings.EnableSuggestionFeedbackCapture || _learningStore is null || !_learningStore.Enabled)
        {
            return new IpcResponseEnvelope(
                ProtocolVersion: IpcProtocol.ProtocolVersion,
                RequestId: request.RequestId,
                Ok: true,
                Command: request.Command,
                InstanceId: InstanceId,
                StateRevision: snapshot.ContextGeneration,
                Data: new { recorded = false, reason = "feedback_disabled" });
        }

        Dictionary<string, string> args = request.Arguments ?? [];
        string eventKind = args.TryGetValue("eventKind", out string? rawKind) && !string.IsNullOrWhiteSpace(rawKind)
            ? rawKind.Trim()
            : "Accepted";
        string commandStem = args.TryGetValue("commandStem", out string? rawStem) ? rawStem ?? string.Empty : string.Empty;

        // Strictly record ONLY normalized structural command stem and lifecycle kind (never raw buffers/arguments/paths).
        bool recorded = _learningStore.RecordStructuralFeedback(
            commandTextOrStem: commandStem,
            eventKind: eventKind,
            contextKind: CompletionSurfaceMode.NativeShell.ToString(),
            workingDirectory: snapshot.TerminalCwd);

        return new IpcResponseEnvelope(
            ProtocolVersion: IpcProtocol.ProtocolVersion,
            RequestId: request.RequestId,
            Ok: true,
            Command: request.Command,
            InstanceId: InstanceId,
            StateRevision: snapshot.ContextGeneration,
            Data: new { recorded, eventKind });
    }

    private IpcResponseEnvelope Error(IpcRequestEnvelope req, string code, string message) =>
        new(
            ProtocolVersion: IpcProtocol.ProtocolVersion,
            RequestId: req.RequestId,
            Ok: false,
            Command: req.Command,
            InstanceId: InstanceId,
            StateRevision: CurrentStateRevision,
            ErrorCode: code,
            ErrorMessage: message);
}
