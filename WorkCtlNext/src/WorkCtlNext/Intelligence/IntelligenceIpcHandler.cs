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
    IReadOnlyList<IntelligenceIpcCandidateDto> Candidates,
    string SnapshotStatus = "Ready");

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

    /// <summary>
    /// Internal test-only boundary invoked after completion and before post-completion re-verification (R8.2A A0-04).
    /// Null in production (zero overhead).
    /// </summary>
    internal Func<CancellationToken, Task>? OnBeforePostCompleteReverifyAsync { get; set; }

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
        if (_discovery is not null)
        {
            _registry.AttachDefaultDiscovery(_discovery);
            // Warm static curated catalog and shared overlay at handler startup rather than
            // paying cold static-constructor + JIT cost inside the 45ms first-keystroke deadline.
            _ = _discovery.GetSharedDynamicProviderOverlay();
        }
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
        // Single end-to-end request deadline covering queueing, context resolution, completion, and validation (R7.3A).
        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadlineCts.CancelAfter(IntelligenceIpcConstants.CompletionDeadlineMs);

        bool entered;
        try
        {
            entered = await _concurrencyGate.WaitAsync(15, deadlineCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Error(request, IpcErrorCodes.ServerBusy, "Intelligence completion deadline exceeded while queued.");
        }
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

            // Phase 3.1 Sec 17: Mark THIS specific session as having verified live IPC responsiveness.
            _registry.RecordLiveQueryVerified(snapshot.SessionId);

            // Optional caller-provided CWD hint (e.g. from PSReadLine before OSC 9;9 arrives),
            // validated for safety and never allowed to touch UNC paths, relative paths, control chars,
            // cross-session state, or broad workspace scans. Project ownership is ALWAYS re-resolved
            // against the registry's authoritative KnownProjects (never trusted from the client).
            string? effectiveCwd = snapshot.TerminalCwd;
            SessionWorkspaceFacts? effectiveFacts = snapshot.WorkspaceFacts;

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
                    // R8.1F: Never block the warm IPC keystroke hot path with synchronous filesystem scans.
                    // Return warm cached facts immediately when available, or Empty while coalescing a background refresh.
                    SessionWorkspaceFacts? cachedFacts = _registry.FactsCache.TryGetCached(effectiveCwd);
                    if (cachedFacts is not null)
                    {
                        effectiveFacts = cachedFacts;
                    }
                    else
                    {
                        effectiveFacts = SessionWorkspaceFacts.Empty;
                        _registry.FactsCache.RequestBackgroundRefresh(effectiveCwd);
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(effectiveCwd))
            {
                SessionWorkspaceFacts? warmCachedFacts = _registry.FactsCache.TryGetCached(effectiveCwd);
                if (warmCachedFacts is not null &&
                    (effectiveFacts is null || warmCachedFacts.CapturedAtUtc > effectiveFacts.CapturedAtUtc))
                {
                    effectiveFacts = warmCachedFacts;
                }
            }

            // Authoritative project & UTAVO mapping without arbitrary first-project fallback (R7.3A).
            AuthoritativeProjectMapping mapping = SessionIntelligenceRegistry.ResolveAuthoritativeProjectMapping(
                effectiveCwd,
                snapshot.KnownProjects,
                snapshot.KnownUtavoProjectIds);
            string? effectiveProjectId = mapping.OwningProjectId;
            string? effectiveProjectRoot = mapping.OwningProjectRoot;
            string? effectiveVerificationProjectId = mapping.VerificationProjectId;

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

            // Authoritative hot-path composition (B1 + Phase 2.0 H1): consume immutable PreparedCompletionSnapshot
            // with zero synchronous subprocess spawning. On a cold session with known EffectivePath, allow a strict
            // bounded first-call readiness wait (zero subprocesses) so first completion succeeds cleanly or abstains
            // with explicit SnapshotStatus = Initializing.
            IReadOnlyDictionary<string, CommandToolSpec>? runtimeOverrides = null;
            IntelligenceSnapshotStatus snapshotStatus = IntelligenceSnapshotStatus.Ready;
            bool hasPrepared = _registry.TryGetPreparedSnapshot(snapshot.SessionId, snapshot.ContextGeneration, out PreparedCompletionSnapshot? prepared);
            bool needsWorkspaceEnrichment = hasPrepared &&
                prepared is not null &&
                prepared.ReadinessStage < PreparedSnapshotReadinessStage.WorkspaceEnriched &&
                RequiresWorkspaceEnrichment(buffer);

            if ((!hasPrepared || needsWorkspaceEnrichment) &&
                _discovery is not null &&
                snapshot.EffectivePath is not null)
            {
                PreparedCompletionSnapshot? fallbackStaged = prepared;
                try
                {
                    (PreparedCompletionSnapshot? awaited, IntelligenceSnapshotStatus awaitedStatus) = await _registry.TryAwaitOrRefreshPreparedSnapshotAsync(
                        snapshot.SessionId,
                        _discovery,
                        TimeSpan.FromMilliseconds(Math.Min(35, Math.Max(10, IntelligenceIpcConstants.CompletionDeadlineMs - 10))),
                        deadlineCts.Token,
                        minimumStage: needsWorkspaceEnrichment
                            ? PreparedSnapshotReadinessStage.WorkspaceEnriched
                            : PreparedSnapshotReadinessStage.ProviderReady).ConfigureAwait(false);
                    if (awaited is not null)
                    {
                        prepared = awaited;
                        snapshotStatus = awaitedStatus;
                    }
                    else if (!needsWorkspaceEnrichment && fallbackStaged is not null)
                    {
                        prepared = fallbackStaged;
                        snapshotStatus = IntelligenceSnapshotStatus.Ready;
                    }
                    else
                    {
                        // Section 10: Never report Ready for manifest-dependent requests when only ProviderReady is available.
                        prepared = null;
                        snapshotStatus = awaitedStatus == IntelligenceSnapshotStatus.Ready
                            ? IntelligenceSnapshotStatus.Initializing
                            : awaitedStatus;
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    if (!needsWorkspaceEnrichment && fallbackStaged is not null)
                    {
                        prepared = fallbackStaged;
                        snapshotStatus = IntelligenceSnapshotStatus.Ready;
                    }
                    else
                    {
                        prepared = null;
                        snapshotStatus = IntelligenceSnapshotStatus.Initializing;
                    }
                }
            }
            else if (hasPrepared &&
                     prepared is not null &&
                     prepared.ReadinessStage < PreparedSnapshotReadinessStage.WorkspaceEnriched &&
                     _discovery is not null &&
                     snapshot.EffectivePath is not null)
            {
                // Keep Stage 2/3 workspace enrichment progressing off the hot path while consuming Stage 1 ProviderReady immediately.
                _registry.RequestBackgroundPreparedSnapshotRefresh(snapshot.SessionId, _discovery, warmProviders: false);
            }

            if (prepared is not null)
            {
                snapshotStatus = IntelligenceSnapshotStatus.Ready;
                runtimeOverrides = prepared.ProviderCapabilities;
                if (string.Equals(effectiveCwd, snapshot.TerminalCwd, StringComparison.OrdinalIgnoreCase) &&
                    (prepared.ProjectManifest.DetectedEcosystems.Count > 0 ||
                     prepared.ProjectManifest.Capabilities.Count > 0 ||
                     effectiveFacts.ManifestSnapshot is not null ||
                     effectiveFacts.HasNodeProject))
                {
                    bool effectiveManifestIsFresher =
                        effectiveFacts.ManifestSnapshot is not null &&
                        effectiveFacts.CapturedAtUtc > prepared.CapturedAtUtc &&
                        !string.Equals(
                            effectiveFacts.ManifestSnapshot.ManifestIdentityStamp,
                            prepared.ProjectManifest.ManifestIdentityStamp,
                            StringComparison.Ordinal);

                    if (effectiveManifestIsFresher)
                    {
                        // Never revert a fresher workspace manifest scan back to an older prepared snapshot;
                        // trigger a non-blocking background refresh so the prepared snapshot converges.
                        if (_discovery is not null)
                            _registry.RequestBackgroundPreparedSnapshotRefresh(snapshot.SessionId, _discovery, warmProviders: false);
                    }
                    else
                    {
                        string[] refreshedNpmActions = prepared.ProjectManifest.Capabilities
                            .Where(c => string.Equals(c.RunnerTool, "npm", StringComparison.OrdinalIgnoreCase))
                            .Select(c => c.ActionName)
                            .Distinct(StringComparer.Ordinal)
                            .ToArray();
                        effectiveFacts = effectiveFacts with
                        {
                            ManifestSnapshot = prepared.ProjectManifest,
                            DeclaredActions = refreshedNpmActions
                        };
                    }
                }
            }
            else if (_discovery is not null)
            {
                // Snapshot missing or expired: schedule non-blocking bounded refresh off the hot path.
                _registry.RequestBackgroundPreparedSnapshotRefresh(snapshot.SessionId, _discovery, warmProviders: false);

                if (snapshot.EffectivePath is not null &&
                    _registry.TryGetCachedSessionToolOverlay(snapshot.SessionId, snapshot.ContextGeneration, out var cachedOverlay))
                {
                    runtimeOverrides = cachedOverlay;
                    snapshotStatus = IntelligenceSnapshotStatus.Ready;
                }
                else
                {
                    // Never run synchronous PATH scan on hot path, and never promote global provider overlay
                    // as actionable when session PATH is unknown or session overlay is unavailable.
                    runtimeOverrides = ProviderKnowledgeDiscoveryService.FailClosedUnavailableOverlay;
                    snapshotStatus = snapshot.EffectivePath is not null
                        ? IntelligenceSnapshotStatus.Initializing
                        : IntelligenceSnapshotStatus.Unavailable;
                }
            }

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

            Func<CancellationToken, Task>? testBoundary = OnBeforePostCompleteReverifyAsync;
            if (testBoundary is not null)
            {
                await testBoundary(cancellationToken).ConfigureAwait(false);
            }

            // Re-verify live session authorization AND exact identity + ContextGeneration right before returning (R7.3A).
            // Discard stale results if CWD, project, generation, pane, workspace, or window changed mid-request.
            string? authToken = args.TryGetValue("sessionToken", out string? tok) ? tok : null;
            if (!_registry.TryAuthorizeSession(snapshot.SessionId, authToken, out SessionIntelligenceContextSnapshot? postSnapshot) ||
                postSnapshot is null)
            {
                return Error(request, IpcErrorCodes.UnauthorizedSession,
                    "Session authorization was revoked before completion response could be returned.");
            }

            if (postSnapshot.ContextGeneration != snapshot.ContextGeneration ||
                !string.Equals(postSnapshot.WindowId, snapshot.WindowId, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(postSnapshot.WorkspaceId, snapshot.WorkspaceId, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(postSnapshot.PaneId, snapshot.PaneId, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(postSnapshot.TerminalCwd, snapshot.TerminalCwd, StringComparison.OrdinalIgnoreCase))
            {
                return Error(request, IpcErrorCodes.StaleContext,
                    $"Session context changed during completion (gen {snapshot.ContextGeneration} -> {postSnapshot.ContextGeneration}); stale response discarded.");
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
                Candidates: dtoCandidates,
                SnapshotStatus: snapshotStatus.ToString());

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
        args.TryGetValue("catalogCommandId", out string? catalogCommandId);
        args.TryGetValue("catalogSubcommandId", out string? catalogSubcommandId);
        args.TryGetValue("suggestionId", out string? suggestionId);
        args.TryGetValue("suggestionCategory", out string? suggestionCategory);
        args.TryGetValue("predictionSessionId", out string? predictionSessionId);

        // Strictly record ONLY validated structural catalog identifiers and lifecycle kind (never raw buffers/arguments/paths).
        bool recorded = _learningStore.RecordStructuralFeedback(
            commandTextOrStem: commandStem,
            eventKind: eventKind,
            contextKind: CompletionSurfaceMode.NativeShell.ToString(),
            workingDirectory: snapshot.TerminalCwd,
            catalogCommandId: catalogCommandId,
            catalogSubcommandId: catalogSubcommandId,
            suggestionId: suggestionId,
            suggestionCategory: suggestionCategory,
            predictionSessionId: predictionSessionId);

        return new IpcResponseEnvelope(
            ProtocolVersion: IpcProtocol.ProtocolVersion,
            RequestId: request.RequestId,
            Ok: true,
            Command: request.Command,
            InstanceId: InstanceId,
            StateRevision: snapshot.ContextGeneration,
            Data: new { recorded, eventKind });
    }

    private static bool RequiresWorkspaceEnrichment(string? buffer)
    {
        if (string.IsNullOrWhiteSpace(buffer))
            return false;
        ReadOnlySpan<char> trimmed = buffer.AsSpan().TrimStart();
        int ws = trimmed.IndexOfAny(' ', '\t');
        ReadOnlySpan<char> head = ws >= 0 ? trimmed[..ws] : trimmed;
        return head.Equals("npm", StringComparison.OrdinalIgnoreCase)
            || head.Equals("pnpm", StringComparison.OrdinalIgnoreCase)
            || head.Equals("yarn", StringComparison.OrdinalIgnoreCase)
            || head.Equals("bun", StringComparison.OrdinalIgnoreCase)
            || head.Equals("npx", StringComparison.OrdinalIgnoreCase)
            || head.Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            || head.Equals("cargo", StringComparison.OrdinalIgnoreCase)
            || head.Equals("python", StringComparison.OrdinalIgnoreCase)
            || head.Equals("python3", StringComparison.OrdinalIgnoreCase)
            || head.Equals("py", StringComparison.OrdinalIgnoreCase)
            || head.Equals("pytest", StringComparison.OrdinalIgnoreCase)
            || head.Equals("uv", StringComparison.OrdinalIgnoreCase)
            || head.Equals("poetry", StringComparison.OrdinalIgnoreCase)
            || head.Equals("make", StringComparison.OrdinalIgnoreCase)
            || head.Equals("just", StringComparison.OrdinalIgnoreCase)
            || head.Equals("docker", StringComparison.OrdinalIgnoreCase)
            || head.Equals("docker-compose", StringComparison.OrdinalIgnoreCase)
            || head.Equals("go", StringComparison.OrdinalIgnoreCase);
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
