namespace WorkCtlNext.Intelligence;

public sealed record ActiveFailureHintState(
    string SessionId,
    string PaneId,
    string OutcomeId,
    string? ProjectId,
    long ContextGeneration,
    string Message);

/// <summary>
/// Tracks the currently displayed failure status hint bound to
/// (SessionId, PaneId, OutcomeId, ProjectId, ContextGeneration) so stale failure hints
/// are cleared immediately on subsequent success, CWD/context change, pane switch,
/// session close, or explicit dismissal — without erasing bounded outcome history.
/// </summary>
public sealed class FailureStatusHintTracker
{
    public const int MaxDismissedOutcomeIds = 512;

    private readonly object _sync = new();
    private readonly HashSet<string> _dismissedOutcomeIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _dismissedOrder = new();
    private readonly Dictionary<string, List<string>> _dismissedBySession = new(StringComparer.OrdinalIgnoreCase);
    private ActiveFailureHintState? _activeHint;

    public int DismissedCount
    {
        get
        {
            lock (_sync)
            {
                return _dismissedOutcomeIds.Count;
            }
        }
    }

    public ActiveFailureHintState? ActiveHint
    {
        get
        {
            lock (_sync)
            {
                return _activeHint;
            }
        }
    }

    public bool IsDismissed(string? outcomeId)
    {
        if (string.IsNullOrWhiteSpace(outcomeId))
            return false;

        lock (_sync)
        {
            return _dismissedOutcomeIds.Contains(outcomeId);
        }
    }

    public bool DismissOutcome(string? outcomeId, string? sessionId = null)
    {
        if (string.IsNullOrWhiteSpace(outcomeId))
            return false;

        lock (_sync)
        {
            string? effectiveSession = !string.IsNullOrWhiteSpace(sessionId)
                ? sessionId
                : (_activeHint is not null && string.Equals(_activeHint.OutcomeId, outcomeId, StringComparison.OrdinalIgnoreCase)
                    ? _activeHint.SessionId
                    : null);

            if (_dismissedOutcomeIds.Add(outcomeId))
            {
                _dismissedOrder.Enqueue(outcomeId);
                if (!string.IsNullOrWhiteSpace(effectiveSession))
                {
                    if (!_dismissedBySession.TryGetValue(effectiveSession, out List<string>? list))
                    {
                        list = [];
                        _dismissedBySession[effectiveSession] = list;
                    }
                    list.Add(outcomeId);
                }

                while (_dismissedOutcomeIds.Count > MaxDismissedOutcomeIds && _dismissedOrder.Count > 0)
                {
                    string oldest = _dismissedOrder.Dequeue();
                    _dismissedOutcomeIds.Remove(oldest);
                }
            }

            if (_activeHint is not null && string.Equals(_activeHint.OutcomeId, outcomeId, StringComparison.OrdinalIgnoreCase))
            {
                _activeHint = null;
                return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Processes a newly recorded command outcome for <paramref name="sessionId"/>.
    /// Returns true if the status bar should update (<paramref name="newMessage"/> non-null)
    /// or clear (<paramref name="clearStatus"/> true).
    /// </summary>
    public bool HandleOutcomeRecorded(
        string? activeSessionId,
        string? activePaneId,
        string sessionId,
        CommandOutcomeAssessment assessment,
        out string? newMessage,
        out bool clearStatus)
    {
        newMessage = null;
        clearStatus = false;

        if (string.IsNullOrWhiteSpace(activeSessionId) ||
            string.IsNullOrWhiteSpace(activePaneId) ||
            !string.Equals(activeSessionId, sessionId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        lock (_sync)
        {
            if (assessment.Outcome.ObservedSuccess == true)
            {
                if (_activeHint is not null &&
                    string.Equals(_activeHint.SessionId, sessionId, StringComparison.OrdinalIgnoreCase))
                {
                    _activeHint = null;
                    clearStatus = true;
                    return true;
                }
                return false;
            }

            if (assessment.Outcome.ObservedSuccess != false)
                return false;

            if (_dismissedOutcomeIds.Contains(assessment.Outcome.OutcomeId))
                return false;

            string hint = $"Last command failed ({assessment.Outcome.ErrorCategory}): {assessment.Outcome.SymptomSummary}";
            if (assessment.Recommendations.Count > 0)
                hint += " — Ctrl+Shift+P for recovery actions or Ask Assistant.";

            _activeHint = new ActiveFailureHintState(
                SessionId: sessionId,
                PaneId: activePaneId,
                OutcomeId: assessment.Outcome.OutcomeId,
                ProjectId: assessment.Outcome.ProjectId,
                ContextGeneration: assessment.Outcome.ContextGeneration,
                Message: hint);
            newMessage = hint;
            return true;
        }
    }

    public bool HandleContextChanged(string sessionId, long newContextGeneration)
    {
        lock (_sync)
        {
            if (_activeHint is null)
                return false;

            if (string.Equals(_activeHint.SessionId, sessionId, StringComparison.OrdinalIgnoreCase) &&
                _activeHint.ContextGeneration != newContextGeneration)
            {
                _activeHint = null;
                return true;
            }
            return false;
        }
    }

    public bool HandleActivePaneChanged(string? newSessionId, string? newPaneId)
    {
        lock (_sync)
        {
            if (_activeHint is null)
                return false;

            if (!string.Equals(_activeHint.SessionId, newSessionId ?? string.Empty, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(_activeHint.PaneId, newPaneId ?? string.Empty, StringComparison.OrdinalIgnoreCase))
            {
                _activeHint = null;
                return true;
            }
            return false;
        }
    }

    public bool HandleSessionClosed(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return false;

        lock (_sync)
        {
            if (_dismissedBySession.Remove(sessionId, out List<string>? sessionOutcomes))
            {
                foreach (string id in sessionOutcomes)
                    _dismissedOutcomeIds.Remove(id);
            }

            if (_activeHint is null)
                return false;

            if (string.Equals(_activeHint.SessionId, sessionId, StringComparison.OrdinalIgnoreCase))
            {
                _activeHint = null;
                return true;
            }
            return false;
        }
    }

    public bool HandleWorkspaceClosed(string? projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            return false;

        lock (_sync)
        {
            if (_activeHint is not null &&
                string.Equals(_activeHint.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
            {
                _activeHint = null;
                return true;
            }
            return false;
        }
    }

    public void ClearAll()
    {
        lock (_sync)
        {
            _activeHint = null;
            _dismissedOutcomeIds.Clear();
            _dismissedOrder.Clear();
            _dismissedBySession.Clear();
        }
    }
}


/// <summary>
/// R8.1E compact contextual failure presentation model (no permanent AI panel).
/// Primary action: Open failure; Secondary action: Explain; Details collapsed by default.
/// </summary>
public sealed record ContextualFailureMarkerModel(
    string DiagnosticId,
    string FailureStatus,
    string CodeOrTestName,
    string VerifiedExplanation,
    string? FilePath,
    int? Line,
    int? Column,
    string PrimaryActionLabel,
    string SecondaryActionLabel,
    string? ProjectId,
    string? EffectiveRuntimeId,
    string? RunId,
    string? EvidenceReference,
    bool DetailsExpandedByDefault = false,
    bool CanOpenLocation = false)
{
    public static ContextualFailureMarkerModel FromDiagnostic(VerifiedDiagnosticRecord diag)
    {
        ArgumentNullException.ThrowIfNull(diag);
        string codeOrTest = !string.IsNullOrWhiteSpace(diag.DiagnosticCode)
            ? diag.DiagnosticCode!
            : (!string.IsNullOrWhiteSpace(diag.CommandOrSuiteId) ? diag.CommandOrSuiteId! : "Failure");
        string explanation = !string.IsNullOrWhiteSpace(diag.AuthoritativeExplanation)
            ? diag.AuthoritativeExplanation!
            : diag.Summary;
        return new ContextualFailureMarkerModel(
            DiagnosticId: diag.DiagnosticId,
            FailureStatus: string.Equals(diag.Severity, "warning", StringComparison.OrdinalIgnoreCase) ? "Warning" : "Failed",
            CodeOrTestName: codeOrTest,
            VerifiedExplanation: explanation,
            FilePath: diag.FilePath,
            Line: diag.Line,
            Column: diag.Column,
            PrimaryActionLabel: "Open failure",
            SecondaryActionLabel: "Explain",
            ProjectId: diag.ProjectId,
            EffectiveRuntimeId: diag.EffectiveRuntimeId,
            RunId: diag.ConsolidatedRunId ?? diag.L4RunId,
            EvidenceReference: diag.EvidenceReference,
            DetailsExpandedByDefault: false,
            CanOpenLocation: !string.IsNullOrWhiteSpace(diag.FilePath));
    }
}
