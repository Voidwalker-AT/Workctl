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
    private readonly HashSet<string> _dismissedOutcomeIds = new(StringComparer.OrdinalIgnoreCase);

    public ActiveFailureHintState? ActiveHint { get; private set; }

    public bool IsDismissed(string? outcomeId) =>
        !string.IsNullOrWhiteSpace(outcomeId) && _dismissedOutcomeIds.Contains(outcomeId);

    public bool DismissOutcome(string? outcomeId)
    {
        if (string.IsNullOrWhiteSpace(outcomeId))
            return false;

        _dismissedOutcomeIds.Add(outcomeId);
        if (ActiveHint is not null && string.Equals(ActiveHint.OutcomeId, outcomeId, StringComparison.OrdinalIgnoreCase))
        {
            ActiveHint = null;
            return true;
        }
        return false;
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

        if (assessment.Outcome.ObservedSuccess == true)
        {
            if (ActiveHint is not null &&
                string.Equals(ActiveHint.SessionId, sessionId, StringComparison.OrdinalIgnoreCase))
            {
                ActiveHint = null;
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

        ActiveHint = new ActiveFailureHintState(
            SessionId: sessionId,
            PaneId: activePaneId,
            OutcomeId: assessment.Outcome.OutcomeId,
            ProjectId: assessment.Outcome.ProjectId,
            ContextGeneration: assessment.Outcome.ContextGeneration,
            Message: hint);
        newMessage = hint;
        return true;
    }

    public bool HandleContextChanged(string sessionId, long newContextGeneration)
    {
        if (ActiveHint is null)
            return false;

        if (string.Equals(ActiveHint.SessionId, sessionId, StringComparison.OrdinalIgnoreCase) &&
            ActiveHint.ContextGeneration != newContextGeneration)
        {
            ActiveHint = null;
            return true;
        }
        return false;
    }

    public bool HandleActivePaneChanged(string? newSessionId, string? newPaneId)
    {
        if (ActiveHint is null)
            return false;

        if (!string.Equals(ActiveHint.SessionId, newSessionId ?? string.Empty, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(ActiveHint.PaneId, newPaneId ?? string.Empty, StringComparison.OrdinalIgnoreCase))
        {
            ActiveHint = null;
            return true;
        }
        return false;
    }

    public bool HandleSessionClosed(string? sessionId)
    {
        if (ActiveHint is null || string.IsNullOrWhiteSpace(sessionId))
            return false;

        if (string.Equals(ActiveHint.SessionId, sessionId, StringComparison.OrdinalIgnoreCase))
        {
            ActiveHint = null;
            return true;
        }
        return false;
    }
}
