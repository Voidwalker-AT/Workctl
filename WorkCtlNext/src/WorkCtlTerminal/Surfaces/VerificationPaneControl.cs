using WorkCtlNext.Intelligence;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using WorkCtlNext.Core;
using WorkCtlNext.Providers;
using WorkCtlNext.Workspaces;

namespace WorkCtlTerminal.Surfaces;

public enum VerificationOperationState
{
    Idle,
    Planning,
    PlanReady,
    Running,
    Stopping,
    Stopped,
    StopUnconfirmed,
    Completed,
    Failed,
    Unavailable
}

/// <summary>
/// Minimal native Verification &amp; Runtime Authority pane backed by frozen UTAVO v1.3.0 and ULVO v1.6.3.
/// Displays owning project, authoritative ULVO provider status vs project inspection/binding, UTAVO identity
/// (executable, version, effective DB path), and explicit on-demand UTAVO planning/verification/results commands.
/// Never auto-runs expensive or destructive actions and never invents project plans.
/// </summary>
public sealed class VerificationPaneControl : UserControl
{
    private readonly IProcessRunner _runner;
    private readonly UtavoProvider _utavoProvider;
    private readonly UlvoProvider _ulvoProvider;

    private readonly TextBlock _projectHeaderText;
    private readonly TextBlock _ulvoRuntimeText;
    private readonly TextBlock _diagnosticsDetailText;
    private readonly Border _diagnosticsPanel;
    private readonly TextBlock _statusLineText;
    private readonly TextBox _outputBox;
    private readonly Button _btnUtavoInfo;
    private readonly Button _btnUtavoDoctor;
    private readonly Button _btnUtavoInspect;
    private readonly Button _btnUtavoPlan;
    private readonly Button _btnUtavoVerify;
    private readonly Button _btnUtavoResults;
    private readonly Button _btnCancelRun;
    private readonly ComboBox _failureSelector;
    private readonly Button _btnOpenFailure;
    private readonly Button _btnOpenEvidence;
    private readonly Button _btnAcknowledgeDetachment;
    private readonly Button _btnRefreshUlvo;
    private readonly Button _btnToggleDiagnostics;

    private string _workingDirectory;
    private bool _hasValidWorkingDirectory;
    private string? _projectId;
    private string? _resolvedUtavoProjectId;
    private string? _resolvedProjectName;
    private string? _resolvedConsolidatedPlanId;
    private string? _planWorkingDirectory;
    private UtavoPlanBinding? _approvedPlanBinding;
    private UtavoVerifyReceiptSummary? _lastReceipt;
    private string? _previewableEvidenceFilePath;
    private bool _isRunning;
    private bool _isReservingOperation;
    private bool _isStopping;
    private bool _stopUnconfirmed;
    private bool _hasUnconfirmedTerminatedProcess;
    private int? _unconfirmedProcessId;
    private string? _unconfirmedScopeKey;
    private Task? _unconfirmedPreviousRunTask;
    private bool _initialRefreshStarted;
    private long _contextGeneration = 1;
    private long _ulvoRefreshSeq;
    private long _utavoRunSeq;
    private CancellationTokenSource? _ulvoCts;
    private CancellationTokenSource? _utavoCts;
    private Task? _activeUtavoTask;
    private string? _pinnedUtavoExe;
    private string? _pinnedUtavoIdentityKey;
    private string? _cachedUtavoVersion;

    private UtavoVerifyReceiptSummary? _previousReceipt;
    private UtavoRunComparison? _lastComparison;
    private VerifiedDiagnosticRecord? _selectedVerifiedDiagnostic;
    private IReadOnlyList<VerifiedDiagnosticRecord> _lastVerifiedDiagnostics = [];

    public event Action<string, int, string?>? OpenFailureLocationRequested;
    public event Action<string, string?, string?>? OpenEvidenceInPreviewRequested;
    public event Action<VerifiedDiagnosticRecord>? ExplainDiagnosticRequested;

    public UtavoRunComparison? LastComparison => _lastComparison;
    public VerifiedDiagnosticRecord? SelectedVerifiedDiagnostic => _selectedVerifiedDiagnostic;
    public IReadOnlyList<VerifiedDiagnosticRecord> LastVerifiedDiagnostics => _lastVerifiedDiagnostics;

    public WorkCtlNext.Intelligence.SharedIntelligenceService? SharedIntelligence { get; set; }

    public WorkCtlNext.Intelligence.VerificationIntelligenceAdvice? GetCurrentVerificationAdvice()
        => SharedIntelligence?.InspectVerificationNextActions(
            projectId: _resolvedUtavoProjectId ?? _projectId ?? string.Empty,
            planId: _resolvedConsolidatedPlanId,
            runId: _lastReceipt?.RunId,
            hasFailures: _lastReceipt is { Passed: false },
            hasVerifiedEvidencePath: !string.IsNullOrWhiteSpace(_previewableEvidenceFilePath));

    public VerificationOperationState OperationState { get; private set; } = VerificationOperationState.Idle;
    public PaneContextSyncMode ContextSyncMode { get; set; } = PaneContextSyncMode.FollowWorkspace;
    public long ContextGeneration => Volatile.Read(ref _contextGeneration);
    public bool HasUnconfirmedPreviousProcess => HasActiveUnconfirmedTermination();
    public int? UnconfirmedProcessId => _unconfirmedProcessId;
    public string? PreviewableEvidenceFilePath => _previewableEvidenceFilePath;
    public bool IsReservingOperation => _isReservingOperation;
    public UtavoFailureLocation? SelectedFailureLocation
    {
        get
        {
            IReadOnlyList<UtavoFailureLocation>? locs = _lastReceipt?.FailureLocations;
            if (locs is null || locs.Count == 0) return null;
            int idx = _failureSelector.SelectedIndex;
            return (idx >= 0 && idx < locs.Count) ? locs[idx] : locs[0];
        }
    }
    public string? SelectedFailureL4RunId => SelectedFailureLocation?.RunId ?? (_lastReceipt?.L4RunIds?.Count == 1 ? _lastReceipt.L4RunIds[0] : null);
    public TimeSpan VerificationRunTimeout { get; set; } = TimeSpan.FromSeconds(180);
    public TimeSpan CancelGraceWindow { get; set; } = TimeSpan.FromSeconds(3);
    public string WorkingDirectory => _workingDirectory;
    public bool HasValidWorkingDirectory => _hasValidWorkingDirectory;
    public string? LastVerificationSummary { get; private set; }
    public VerificationOperationKind? LastOperationKind { get; private set; }
    public UtavoVerifyReceiptSummary? LastReceipt => _lastReceipt;
    public UtavoPlanBinding? ApprovedPlanBinding => _approvedPlanBinding;
    public string? ResolvedUlvoRuntimeSummary { get; private set; }
    public string? ResolvedUtavoIdentitySummary { get; private set; }
    public string? ResolvedUtavoProjectId => _resolvedUtavoProjectId;
    public string? ResolvedConsolidatedPlanId => _resolvedConsolidatedPlanId;
    public string OutputText => _outputBox.Text;
    public bool HasProjectUlvoManifest => _hasValidWorkingDirectory && File.Exists(Path.Combine(_workingDirectory, ".ulvo", "manifest.toml"));

    public VerificationPaneControl(
        IProcessRunner runner,
        UtavoProvider utavoProvider,
        UlvoProvider ulvoProvider,
        string? projectId,
        string? workingDirectory)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _utavoProvider = utavoProvider ?? throw new ArgumentNullException(nameof(utavoProvider));
        _ulvoProvider = ulvoProvider ?? throw new ArgumentNullException(nameof(ulvoProvider));
        _projectId = string.IsNullOrWhiteSpace(projectId) ? null : projectId.Trim();
        _hasValidWorkingDirectory = !string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory);
        _workingDirectory = _hasValidWorkingDirectory
            ? Path.GetFullPath(workingDirectory!.Trim())
            : (workingDirectory?.Trim() ?? string.Empty);

        var root = new Grid();
        root.SetResourceReference(Panel.BackgroundProperty, "SurfacePanelBrush");
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Header: Project + concise ULVO/UTAVO runtime authority
        var header = new Border
        {
            Padding = new Thickness(10, 6, 10, 6),
            BorderThickness = new Thickness(0, 0, 0, 1)
        };
        header.SetResourceReference(Border.BackgroundProperty, "SurfaceNavBrush");
        header.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");

        var headerStack = new StackPanel();
        _projectHeaderText = new TextBlock
        {
            Text = FormatHeaderTitle(),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _projectHeaderText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        AutomationProperties.SetName(_projectHeaderText, "Verification Project Header");

        _ulvoRuntimeText = new TextBlock
        {
            Text = "Runtime Authority: Probing ULVO & UTAVO...",
            FontSize = 10.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 2, 0, 0)
        };
        _ulvoRuntimeText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        AutomationProperties.SetName(_ulvoRuntimeText, "Verification Runtime Summary");

        headerStack.Children.Add(_projectHeaderText);
        headerStack.Children.Add(_ulvoRuntimeText);
        header.Child = headerStack;
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        // Primary action bar (explicit on-demand execution; secondary diagnostics tucked under toggle)
        var actionBar = new Border
        {
            Padding = new Thickness(10, 5, 10, 5),
            BorderThickness = new Thickness(0, 0, 0, 1)
        };
        actionBar.SetResourceReference(Border.BackgroundProperty, "SurfacePanelBrush");
        actionBar.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");

        var barStack = new StackPanel();
        var buttons = new WrapPanel { Orientation = Orientation.Horizontal };
        _btnUtavoPlan = MakeButton("Plan Verify", "Verification Plan Verify", () => _ = PlanVerificationAsync());
        _btnUtavoVerify = MakeButton("Run Verified Plan", "Verification Run Verified Plan", () => _ = ExecuteApprovedVerificationAsync());
        _btnUtavoVerify.IsEnabled = false;
        _btnUtavoVerify.Visibility = Visibility.Collapsed;
        _btnUtavoResults = MakeButton("Results", "Verification Results", () => _ = LoadVerificationResultsAsync());
        _btnCancelRun = MakeButton("Cancel", "Verification Cancel", () => _ = CancelActiveRunAsync());
        _btnCancelRun.IsEnabled = false;
        _btnCancelRun.Visibility = Visibility.Collapsed;
        _failureSelector = new ComboBox
        {
            Margin = new Thickness(0, 0, 5, 3),
            Padding = new Thickness(6, 2, 6, 2),
            FontSize = 11,
            MaxWidth = 240,
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetName(_failureSelector, "Verification Failure Selector");
        _failureSelector.SelectionChanged += (_, _) => UpdateSelectedFailureEvidence();
        _btnOpenFailure = MakeButton("Open Failure", "Verification Open Failure Location", OnOpenFailureLocationClick);
        _btnOpenFailure.IsEnabled = false;
        _btnOpenFailure.Visibility = Visibility.Collapsed;
        _btnOpenEvidence = MakeButton("Open Evidence", "Verification Open Evidence in Preview", OnOpenEvidenceInPreviewClick);
        _btnOpenEvidence.IsEnabled = false;
        _btnOpenEvidence.Visibility = Visibility.Collapsed;
        _btnAcknowledgeDetachment = MakeButton("Acknowledge Detachment", "Verification Acknowledge Safe Detachment", AcknowledgeSafeDetachment);
        _btnAcknowledgeDetachment.IsEnabled = false;
        _btnAcknowledgeDetachment.Visibility = Visibility.Collapsed;
        _btnToggleDiagnostics = MakeButton("Details \u25BE", "Verification Toggle Diagnostics", ToggleDiagnosticsPanel);

        buttons.Children.Add(_btnUtavoPlan);
        buttons.Children.Add(_btnUtavoVerify);
        buttons.Children.Add(_btnUtavoResults);
        buttons.Children.Add(_btnCancelRun);
        buttons.Children.Add(_failureSelector);
        buttons.Children.Add(_btnOpenFailure);
        buttons.Children.Add(_btnOpenEvidence);
        buttons.Children.Add(_btnAcknowledgeDetachment);
        buttons.Children.Add(_btnToggleDiagnostics);

        _statusLineText = new TextBlock
        {
            Text = _hasValidWorkingDirectory
                ? $"Idle \u00B7 {ShortenPath(_workingDirectory)}"
                : "Unavailable \u00B7 No valid project directory",
            FontSize = 10.5,
            Margin = new Thickness(0, 3, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _statusLineText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        AutomationProperties.SetName(_statusLineText, "Verification Status Line");

        barStack.Children.Add(buttons);
        barStack.Children.Add(_statusLineText);
        actionBar.Child = barStack;
        Grid.SetRow(actionBar, 1);
        root.Children.Add(actionBar);

        // Collapsible secondary Diagnostics & Provider Identity drawer
        _diagnosticsPanel = new Border
        {
            Padding = new Thickness(10, 6, 10, 6),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Visibility = Visibility.Collapsed
        };
        _diagnosticsPanel.SetResourceReference(Border.BackgroundProperty, "SurfaceNavBrush");
        _diagnosticsPanel.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");

        var diagStack = new StackPanel();
        var diagButtons = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        _btnRefreshUlvo = MakeButton("Refresh Runtime", "Verification Refresh Providers", () => _ = RefreshUlvoRuntimeAsync());
        _btnUtavoInfo = MakeButton("utavo info", "Verification Diag Utavo Info", () => _ = RunUtavoCommandAsync(UtavoVerificationContract.BuildDiagnosticsArgs("info"), "utavo info", VerificationOperationKind.ProviderDiagnostics));
        _btnUtavoDoctor = MakeButton("utavo doctor", "Verification Diag Utavo Doctor", () => _ = RunUtavoCommandAsync(UtavoVerificationContract.BuildDiagnosticsArgs("doctor"), "utavo doctor", VerificationOperationKind.ProviderDiagnostics));
        _btnUtavoInspect = MakeButton("Inspect Project", "Verification Inspect Project", () => _ = RunUtavoCommandAsync(UtavoVerificationContract.BuildInspectArgs(_workingDirectory), $"utavo inspect \"{_workingDirectory}\"", VerificationOperationKind.ProjectInspection));
        diagButtons.Children.Add(_btnRefreshUlvo);
        diagButtons.Children.Add(_btnUtavoInfo);
        diagButtons.Children.Add(_btnUtavoDoctor);
        diagButtons.Children.Add(_btnUtavoInspect);

        _diagnosticsDetailText = new TextBlock
        {
            Text = "Provider identity details will appear after refresh.",
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 10.5,
            TextWrapping = TextWrapping.Wrap
        };
        _diagnosticsDetailText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        diagStack.Children.Add(diagButtons);
        diagStack.Children.Add(_diagnosticsDetailText);
        _diagnosticsPanel.Child = diagStack;
        Grid.SetRow(_diagnosticsPanel, 2);
        root.Children.Add(_diagnosticsPanel);

        // Bounded read-only output viewer
        _outputBox = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11.5,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(10, 8, 10, 8),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Text = _hasValidWorkingDirectory
                ? "Ready. Click 'Plan Verify' to resolve a registered UTAVO project and plan.\nULVO remains the runtime authority; UTAVO remains the verification authority."
                : "Project directory is unavailable or invalid. Switch to a valid project directory to verify."
        };
        _outputBox.SetResourceReference(Control.BackgroundProperty, "SurfaceTerminalBrush");
        _outputBox.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
        AutomationProperties.SetName(_outputBox, "Verification Output");
        Grid.SetRow(_outputBox, 3);
        root.Children.Add(_outputBox);

        OperationState = _hasValidWorkingDirectory ? VerificationOperationState.Idle : VerificationOperationState.Unavailable;
        SetRunning(false);

        Content = root;
        Loaded += (_, _) =>
        {
            if (_initialRefreshStarted) return;
            _initialRefreshStarted = true;
            _ = RefreshUlvoRuntimeAsync();
        };
    }

    private string FormatHeaderTitle()
    {
        string label = !string.IsNullOrWhiteSpace(_projectId)
            ? _projectId!
            : (_hasValidWorkingDirectory ? Path.GetFileName(_workingDirectory.TrimEnd('\\', '/')) : "No Project");
        return $"Verification \u00B7 {label}";
    }

    private static string ShortenPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "(none)";
        string trimmed = path.Trim().TrimEnd('\\', '/');
        if (trimmed.Length <= 42) return trimmed;
        string leaf = Path.GetFileName(trimmed);
        string? parentDir = Path.GetDirectoryName(trimmed);
        string parent = !string.IsNullOrWhiteSpace(parentDir) ? Path.GetFileName(parentDir) : string.Empty;
        return string.IsNullOrWhiteSpace(parent) ? $"...\\{leaf}" : $"...\\{parent}\\{leaf}";
    }

    private void ToggleDiagnosticsPanel()
    {
        bool show = _diagnosticsPanel.Visibility != Visibility.Visible;
        _diagnosticsPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        _btnToggleDiagnostics.Content = show ? "Details \u25B4" : "Details \u25BE";
    }

    public void ApplyWorkspaceProjectContext(string? projectId, string? workingDirectory, long contextGeneration)
    {
        if (ContextSyncMode != PaneContextSyncMode.FollowWorkspace)
            return;
        UpdateProjectContext(projectId, workingDirectory, contextGeneration);
    }

    public void UpdateProjectContext(string? projectId, string? workingDirectory, long? contextGeneration = null)
    {
        _projectId = string.IsNullOrWhiteSpace(projectId) ? null : projectId.Trim();
        _hasValidWorkingDirectory = !string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory);
        _workingDirectory = _hasValidWorkingDirectory
            ? Path.GetFullPath(workingDirectory!.Trim())
            : (workingDirectory?.Trim() ?? string.Empty);
        _contextGeneration = contextGeneration ?? (_contextGeneration + 1);

        // Clear all state, output, bindings, and receipts from the prior project context so Project A cannot leak into Project B.
        _resolvedUtavoProjectId = null;
        _resolvedProjectName = null;
        _resolvedConsolidatedPlanId = null;
        _planWorkingDirectory = null;
        _approvedPlanBinding = null;
        _previousReceipt = null;
        _lastComparison = null;
        _selectedVerifiedDiagnostic = null;
        _lastVerifiedDiagnostics = [];
        _lastReceipt = null;
        _previewableEvidenceFilePath = null;
        _failureSelector.Items.Clear();
        _failureSelector.Visibility = Visibility.Collapsed;
        LastVerificationSummary = null;
        LastOperationKind = null;
        _pinnedUtavoExe = null;
        _pinnedUtavoIdentityKey = null;

        // F-05: If an earlier project's verification process has not confirmed termination yet,
        // track it so conflicting verification runs are blocked until the prior process actually exits.
        if (_activeUtavoTask is not null && !_activeUtavoTask.IsCompleted)
        {
            Task priorTask = _activeUtavoTask;
            _unconfirmedPreviousRunTask = priorTask;
            _ = priorTask.ContinueWith(_ =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (ReferenceEquals(_unconfirmedPreviousRunTask, priorTask))
                    {
                        _unconfirmedPreviousRunTask = null;
                        SetRunning(_isRunning);
                    }
                });
            }, TaskScheduler.Default);
        }

        // Invalidate any in-flight ULVO probe, UTAVO command, or unconfirmed-stop continuation for the prior project context.
        Interlocked.Increment(ref _ulvoRefreshSeq);
        Interlocked.Increment(ref _utavoRunSeq);
        try { _ulvoCts?.Cancel(); } catch { }
        try { _utavoCts?.Cancel(); } catch { }
        _isStopping = false;
        _stopUnconfirmed = false;

        OperationState = _hasValidWorkingDirectory ? VerificationOperationState.Idle : VerificationOperationState.Unavailable;
        _projectHeaderText.Text = FormatHeaderTitle();
        _statusLineText.Text = _hasValidWorkingDirectory
            ? $"Idle \u00B7 {ShortenPath(_workingDirectory)}"
            : $"Unavailable \u00B7 Invalid directory: {(string.IsNullOrWhiteSpace(_workingDirectory) ? "(empty)" : _workingDirectory)}";
        _outputBox.Text = _hasValidWorkingDirectory
            ? $"Context switched to {_workingDirectory}.\nClick 'Plan Verify' to resolve a registered UTAVO project and plan."
            : "Verification unavailable: active project directory is empty or does not exist.";
        SetRunning(false);
    }

    public static void ResetUnconfirmedScopesForTests() => VerificationScopeGuard.Shared.ClearAll();

    private string?[] GetCurrentScopeTokens(string? explicitProjectKey = null, string? explicitProjectRoot = null)
        => [explicitProjectKey, _resolvedUtavoProjectId, _projectId, explicitProjectRoot, _planWorkingDirectory, _hasValidWorkingDirectory ? _workingDirectory : null];

    private bool HasActiveUnconfirmedTermination()
    {
        if (_unconfirmedPreviousRunTask is not null && !_unconfirmedPreviousRunTask.IsCompleted)
            return true;

        (string dbPath, _, _) = UtavoProvider.ResolveEffectiveDatabasePath();
        string?[] scopeTokens = GetCurrentScopeTokens();

        if (_hasUnconfirmedTerminatedProcess)
        {
            if (_unconfirmedProcessId.HasValue && VerificationScopeGuard.DefaultIsProcessConfirmedExited(_unconfirmedProcessId))
            {
                _hasUnconfirmedTerminatedProcess = false;
                _unconfirmedProcessId = null;
                VerificationScopeGuard.Shared.AcknowledgeSafeDetachment(dbPath, scopeTokens);
                _unconfirmedScopeKey = null;
            }
            else
            {
                return true;
            }
        }

        // R7.1 F-02: Checks all authoritative aliases (registeredProjectId, projectId, canonicalProjectRoot,
        // workingDirectory) and fails closed if scope is unresolved on a DB with an active unconfirmed process.
        return VerificationScopeGuard.Shared.HasActiveUnconfirmed(dbPath, scopeTokens);
    }

    private bool RecordUnconfirmedTerminationIfNeeded(SubprocessResult res, string? explicitProjectKey = null, string? explicitProjectRoot = null)
    {
        if (!((res.TimedOut || res.Cancelled || res.TerminationAttempted) && !res.TerminationConfirmed))
            return false;

        (string dbPath, _, _) = UtavoProvider.ResolveEffectiveDatabasePath();
        string?[] scopeTokens = GetCurrentScopeTokens(explicitProjectKey, explicitProjectRoot);
        VerificationScopeGuard.UnconfirmedScopeRecord rec = VerificationScopeGuard.Shared.RecordUnconfirmed(dbPath, res.ProcessId, scopeTokens);

        _hasUnconfirmedTerminatedProcess = true;
        _unconfirmedProcessId = res.ProcessId;
        _unconfirmedScopeKey = rec.AliasKeys.FirstOrDefault();
        _stopUnconfirmed = true;
        return true;
    }

    /// <summary>
    /// Documented explicit safe-detachment recovery action for unconfirmed process termination.
    /// Clears the pane and all shared (dbPath, projectId / canonicalProjectRoot / workingDirectory)
    /// unconfirmed guard aliases only when explicitly invoked.
    /// </summary>
    public void AcknowledgeSafeDetachment()
    {
        (string dbPath, _, _) = UtavoProvider.ResolveEffectiveDatabasePath();
        VerificationScopeGuard.Shared.AcknowledgeSafeDetachment(dbPath, GetCurrentScopeTokens());

        _hasUnconfirmedTerminatedProcess = false;
        _unconfirmedProcessId = null;
        _unconfirmedScopeKey = null;
        _stopUnconfirmed = false;
        if (_unconfirmedPreviousRunTask is not null && _unconfirmedPreviousRunTask.IsCompleted)
            _unconfirmedPreviousRunTask = null;

        OperationState = _hasValidWorkingDirectory ? VerificationOperationState.Idle : VerificationOperationState.Unavailable;
        _statusLineText.Text = _hasValidWorkingDirectory
            ? $"Safe detachment acknowledged \u00B7 {ShortenPath(_workingDirectory)}"
            : "Safe detachment acknowledged \u00B7 No valid project directory";
        SetRunning(false);
    }

    public UtavoRerunRequest? CreateExplicitRerunRequest(string databasePath, string? namedTestSelection = null, bool sourceEditedSincePreviousRun = true, bool explicitUserAuthorized = false)
    {
        if (_lastReceipt is null) return null;
        return UtavoRerunCoordinator.CreateExplicitRerunRequest(
            _lastReceipt,
            effectiveRuntimeId: null,
            databasePath: databasePath,
            namedTestSelection: namedTestSelection ?? SelectedFailureLocation?.TestName,
            previousApprovalStale: true,
            explicitUserAuthorized: explicitUserAuthorized,
            contextGeneration: ContextGeneration,
            sourceEditedSincePreviousRun: sourceEditedSincePreviousRun);
    }

    public UtavoRunComparison? RecordAndCompareReceipt(
        UtavoVerifyReceiptSummary currentReceipt,
        string? namedTestName = null,
        IReadOnlyDictionary<string, string>? previousTestOutcomes = null,
        IReadOnlyDictionary<string, string>? currentTestOutcomes = null)
    {
        ArgumentNullException.ThrowIfNull(currentReceipt);
        UtavoVerifyReceiptSummary? prev = _lastReceipt;
        _previousReceipt = prev;
        _lastReceipt = currentReceipt;
        _lastVerifiedDiagnostics = DeterministicDiagnosticParser.FromUtavoFailures(
            currentReceipt, _workingDirectory, effectiveRuntimeId: null, contextGeneration: ContextGeneration);
        _selectedVerifiedDiagnostic = _lastVerifiedDiagnostics.FirstOrDefault();

        if (prev is not null && string.Equals(prev.ProjectId, currentReceipt.ProjectId, StringComparison.OrdinalIgnoreCase))
        {
            _lastComparison = UtavoRerunCoordinator.CompareRuns(
                prev, currentReceipt, namedTestName,
                previousTestOutcomes: previousTestOutcomes,
                currentTestOutcomes: currentTestOutcomes);
            _statusLineText.Text = _lastComparison.Summary;
            return _lastComparison;
        }
        _lastComparison = null;
        return null;
    }

    private void UpdateSelectedFailureEvidence()
    {
        if (_lastReceipt is null)
        {
            _previewableEvidenceFilePath = null;
            _selectedVerifiedDiagnostic = null;
            return;
        }
        _selectedVerifiedDiagnostic = DeterministicDiagnosticParser.FromUtavoFailure(
            _lastReceipt, SelectedFailureLocation, _workingDirectory, contextGeneration: ContextGeneration);

        // R7.0 F-03 + R8.1E.1 F-06: Never substitute another L4 run's log; enforce EvidencePreviewOwnership.
        string? candidatePath = ResolvePreviewableEvidencePath(_lastReceipt, SelectedFailureL4RunId);
        if (!string.IsNullOrWhiteSpace(candidatePath))
        {
            var binding = new WorkCtlNext.Workspaces.EvidencePreviewBinding(
                _resolvedUtavoProjectId ?? _projectId,
                _workingDirectory,
                _lastReceipt.RunId,
                SelectedFailureL4RunId,
                ContextGeneration > 0 ? ContextGeneration : 1,
                candidatePath);
            var owned = WorkCtlNext.Workspaces.EvidencePreviewOwnership.ResolveForDisplay(
                binding,
                activeProjectId: _resolvedUtavoProjectId ?? _projectId,
                activeContextGeneration: ContextGeneration > 0 ? ContextGeneration : 1,
                activeProjectRoot: _workingDirectory);
            _previewableEvidenceFilePath = owned.Available ? owned.ResolvedPath : null;
        }
        else
        {
            _previewableEvidenceFilePath = null;
        }

        if (SelectedFailureLocation is not null && string.IsNullOrWhiteSpace(_previewableEvidenceFilePath))
        {
            string runTag = SelectedFailureLocation.RunId ?? Path.GetFileName(SelectedFailureLocation.FilePath);
            _statusLineText.Text = $"Evidence unavailable for selected failure ({runTag}).";
        }
        SetRunning(_isRunning);
    }

    public void SelectFailureIndex(int index)
    {
        if (index >= 0 && index < _failureSelector.Items.Count)
        {
            _failureSelector.SelectedIndex = index;
            UpdateSelectedFailureEvidence();
        }
    }

    public void RequestExplainSelectedFailure()
    {
        UpdateSelectedFailureEvidence();
        if (_selectedVerifiedDiagnostic is not null)
            ExplainDiagnosticRequested?.Invoke(_selectedVerifiedDiagnostic);
    }

    private void OnOpenFailureLocationClick()
    {
        UpdateSelectedFailureEvidence();
        UtavoFailureLocation? loc = SelectedFailureLocation;
        if (loc is null || string.IsNullOrWhiteSpace(loc.FilePath))
            return;

        bool hasExactLine = loc.LineNumber > 0;
        long gen = ContextGeneration > 0 ? ContextGeneration : 1;
        string activeProj = _resolvedUtavoProjectId ?? _projectId ?? "unknown";
        var proposal = new VerifiedActionProposal(
            ActionKind: hasExactLine ? VerifiedActionKind.OpenFailureLocation : VerifiedActionKind.OpenFileLocation,
            DiagnosticId: _selectedVerifiedDiagnostic?.DiagnosticId,
            ExpectedProjectId: activeProj,
            ExpectedRuntimeId: null,
            ExpectedSessionId: null,
            ExpectedContextGeneration: gen,
            TargetFilePath: loc.FilePath,
            TargetLine: hasExactLine ? loc.LineNumber : null);

        var auth = VerifiedActionAuthorizer.ValidateAndAuthorize(
            proposal, activeProj, null, null, gen, _workingDirectory);
        if (!auth.IsAllowed)
        {
            _statusLineText.Text = $"Open failure blocked: {auth.RejectionReason}";
            return;
        }
        if (!hasExactLine)
            _statusLineText.Text = "Exact source line unknown; opening file only.";
        OpenFailureLocationRequested?.Invoke(loc.FilePath, hasExactLine ? loc.LineNumber : 0, loc.TestName);
    }

    private void OnOpenEvidenceInPreviewClick()
    {
        UpdateSelectedFailureEvidence();
        if (string.IsNullOrWhiteSpace(_previewableEvidenceFilePath) || !File.Exists(_previewableEvidenceFilePath))
        {
            _statusLineText.Text = "Evidence unavailable for selected failure.";
            return;
        }
        OpenEvidenceInPreviewRequested?.Invoke(_previewableEvidenceFilePath, _lastReceipt?.RunId, _resolvedUtavoProjectId ?? _projectId);
    }

    private static Button MakeButton(string label, string automationName, Action onClick)
    {
        var b = new Button
        {
            Content = label,
            Margin = new Thickness(0, 0, 5, 3),
            Padding = new Thickness(7, 2, 7, 2),
            FontSize = 11,
            Cursor = System.Windows.Input.Cursors.Hand
        };
        b.SetResourceReference(Control.BackgroundProperty, "SurfaceTabInactiveBrush");
        b.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
        b.SetResourceReference(Control.BorderBrushProperty, "BorderSubtleBrush");
        AutomationProperties.SetName(b, automationName);
        b.Click += (_, _) => onClick();
        return b;
    }

    public async Task CancelActiveRunAsync()
    {
        if (!_isRunning || _isStopping) return;

        long capturedContextGen = _contextGeneration;
        _isStopping = true;
        _stopUnconfirmed = false;
        OperationState = VerificationOperationState.Stopping;
        SetRunning(true);
        _statusLineText.Text = $"Stopping \u00B7 Waiting for UTAVO process exit ({ShortenPath(_workingDirectory)})...";

        long cancelSeq = Interlocked.Increment(ref _utavoRunSeq);
        try { _utavoCts?.Cancel(); } catch { }

        Task? runningTask = _activeUtavoTask;
        bool confirmedExited = runningTask is null || runningTask.IsCompleted;
        if (runningTask is not null && !confirmedExited)
        {
            try
            {
                Task completed = await Task.WhenAny(runningTask, Task.Delay(CancelGraceWindow)).ConfigureAwait(true);
                confirmedExited = ReferenceEquals(completed, runningTask) || runningTask.IsCompleted;
            }
            catch
            {
                confirmedExited = runningTask.IsCompleted;
            }
        }

        // Generation-bound guard: if the user switched to Project B (or started a new context) while stopping Project A,
        // never overwrite Project B's status or operation state.
        if (_contextGeneration != capturedContextGen || Volatile.Read(ref _utavoRunSeq) != cancelSeq)
            return;

        _isStopping = false;
        // R7.0 F-01: Never release the guard merely because the wrapper Task completed if process termination was not confirmed.
        if (confirmedExited && !_hasUnconfirmedTerminatedProcess && !HasActiveUnconfirmedTermination())
        {
            _stopUnconfirmed = false;
            OperationState = _hasValidWorkingDirectory ? VerificationOperationState.Stopped : VerificationOperationState.Unavailable;
            SetRunning(false);
            _statusLineText.Text = $"Stopped \u00B7 {ShortenPath(_workingDirectory)}";
            return;
        }

        // Process exit was NOT confirmed within the grace window: enter StopUnconfirmed and keep conflicting actions disabled.
        _stopUnconfirmed = true;
        OperationState = VerificationOperationState.StopUnconfirmed;
        SetRunning(false);
        _statusLineText.Text = $"Stop Unconfirmed \u00B7 UTAVO process has not confirmed exit ({ShortenPath(_workingDirectory)})";

        if (runningTask is not null)
        {
            _ = runningTask.ContinueWith(_ =>
            {
                void FinalizeLateExit()
                {
                    if (_contextGeneration != capturedContextGen || Volatile.Read(ref _utavoRunSeq) != cancelSeq || !_stopUnconfirmed)
                        return;
                    _stopUnconfirmed = false;
                    OperationState = _hasValidWorkingDirectory ? VerificationOperationState.Stopped : VerificationOperationState.Unavailable;
                    SetRunning(false);
                    _statusLineText.Text = $"Stopped \u00B7 Process exit confirmed ({ShortenPath(_workingDirectory)})";
                }

                if (Dispatcher.CheckAccess())
                    FinalizeLateExit();
                else
                    Dispatcher.BeginInvoke(FinalizeLateExit);
            }, TaskScheduler.Default);
        }
    }

    private void SetRunning(bool running)
    {
        _isRunning = running;
        bool hasUnconfirmed = HasUnconfirmedPreviousProcess;
        bool blockedByStop = _isStopping || _stopUnconfirmed || hasUnconfirmed;
        bool canRunGlobal = !running && !_isReservingOperation && !blockedByStop;
        bool canRunProject = canRunGlobal && _hasValidWorkingDirectory;
        bool hasPlanForCurrentDir = canRunProject
            && _approvedPlanBinding is not null
            && !string.IsNullOrWhiteSpace(_resolvedUtavoProjectId)
            && !string.IsNullOrWhiteSpace(_resolvedConsolidatedPlanId)
            && string.Equals(_planWorkingDirectory, _workingDirectory, StringComparison.OrdinalIgnoreCase)
            && _approvedPlanBinding.ContextGeneration == _contextGeneration;

        bool hasFailureLocation = canRunGlobal
            && _lastReceipt?.FailureLocations is { Count: > 0 };
        bool hasPreviewableEvidence = canRunGlobal
            && !string.IsNullOrWhiteSpace(_previewableEvidenceFilePath)
            && File.Exists(_previewableEvidenceFilePath);
        bool canAcknowledgeDetachment = !running && !_isStopping && (_stopUnconfirmed || hasUnconfirmed);

        _btnUtavoInfo.IsEnabled = canRunGlobal;
        _btnUtavoDoctor.IsEnabled = canRunGlobal;
        _btnUtavoInspect.IsEnabled = canRunProject;
        _btnRefreshUlvo.IsEnabled = canRunGlobal;
        _btnUtavoPlan.IsEnabled = canRunProject;
        _btnUtavoVerify.IsEnabled = hasPlanForCurrentDir;
        _btnUtavoResults.IsEnabled = canRunProject;
        _btnCancelRun.IsEnabled = running && !_isStopping;
        _btnOpenFailure.IsEnabled = hasFailureLocation;
        _btnOpenFailure.Visibility = hasFailureLocation ? Visibility.Visible : Visibility.Collapsed;
        _btnOpenEvidence.IsEnabled = hasPreviewableEvidence;
        _btnOpenEvidence.Visibility = hasPreviewableEvidence ? Visibility.Visible : Visibility.Collapsed;
        _btnAcknowledgeDetachment.IsEnabled = canAcknowledgeDetachment;
        _btnAcknowledgeDetachment.Visibility = canAcknowledgeDetachment ? Visibility.Visible : Visibility.Collapsed;

        // Strictly operation-state-driven primary action bar (1 primary action + relevant secondary controls)
        if (_isStopping || OperationState == VerificationOperationState.Stopping)
        {
            _btnUtavoPlan.Visibility = Visibility.Collapsed;
            _btnUtavoVerify.Visibility = Visibility.Collapsed;
            _btnUtavoResults.Visibility = Visibility.Collapsed;
            _btnCancelRun.Visibility = Visibility.Visible;
            _btnCancelRun.Content = "Stopping...";
            return;
        }

        if (_stopUnconfirmed || OperationState == VerificationOperationState.StopUnconfirmed)
        {
            _btnUtavoPlan.Visibility = Visibility.Visible;
            _btnUtavoPlan.Content = "Plan Verify";
            _btnUtavoVerify.Visibility = Visibility.Collapsed;
            _btnUtavoResults.Visibility = Visibility.Visible;
            _btnCancelRun.Visibility = Visibility.Collapsed;
            return;
        }

        if (running || OperationState is VerificationOperationState.Planning or VerificationOperationState.Running)
        {
            _btnUtavoPlan.Visibility = Visibility.Collapsed;
            _btnUtavoVerify.Visibility = Visibility.Collapsed;
            _btnUtavoResults.Visibility = Visibility.Collapsed;
            _btnCancelRun.Visibility = Visibility.Visible;
            _btnCancelRun.Content = "Cancel";
            return;
        }

        _btnCancelRun.Visibility = Visibility.Collapsed;
        _btnCancelRun.Content = "Cancel";

        switch (OperationState)
        {
            case VerificationOperationState.PlanReady:
                _btnUtavoVerify.Visibility = Visibility.Visible;
                _btnUtavoVerify.Content = "Run Verified Plan";
                _btnUtavoPlan.Visibility = Visibility.Visible;
                _btnUtavoPlan.Content = "Re-Plan";
                _btnUtavoResults.Visibility = Visibility.Visible;
                break;

            case VerificationOperationState.Completed:
                _btnUtavoVerify.Visibility = hasPlanForCurrentDir ? Visibility.Visible : Visibility.Collapsed;
                _btnUtavoVerify.Content = "Run Again";
                _btnUtavoPlan.Visibility = Visibility.Visible;
                _btnUtavoPlan.Content = "Plan Verify";
                _btnUtavoResults.Visibility = Visibility.Visible;
                break;

            case VerificationOperationState.Failed:
                _btnUtavoPlan.Visibility = Visibility.Visible;
                _btnUtavoPlan.Content = "Plan Verify";
                _btnUtavoVerify.Visibility = hasPlanForCurrentDir ? Visibility.Visible : Visibility.Collapsed;
                _btnUtavoVerify.Content = "Retry Run";
                _btnUtavoResults.Visibility = Visibility.Visible;
                break;

            default: // Idle, Stopped, Unavailable
                _btnUtavoPlan.Visibility = Visibility.Visible;
                _btnUtavoPlan.Content = "Plan Verify";
                _btnUtavoVerify.Visibility = Visibility.Collapsed;
                _btnUtavoVerify.Content = "Run Verified Plan";
                _btnUtavoResults.Visibility = Visibility.Visible;
                break;
        }
    }

    public async Task RefreshUlvoRuntimeAsync()
    {
        long seq = Interlocked.Increment(ref _ulvoRefreshSeq);
        CancellationTokenSource? prev = Interlocked.Exchange(ref _ulvoCts, new CancellationTokenSource());
        try { prev?.Cancel(); prev?.Dispose(); } catch { }
        CancellationToken ct = _ulvoCts?.Token ?? CancellationToken.None;
        string capturedDir = _workingDirectory;
        bool validDir = _hasValidWorkingDirectory && Directory.Exists(capturedDir);

        try
        {
            UlvoStatusSummary status = await _ulvoProvider.GetStatusAsync(ct).ConfigureAwait(true);
            if (seq != Volatile.Read(ref _ulvoRefreshSeq) || ct.IsCancellationRequested)
                return;

            // Project-specific ULVO inspection (when directory is valid and ULVO is available)
            UlvoProjectInspection? projInspect = null;
            if (validDir && status.Status == ProviderStatus.Available)
            {
                try { projInspect = await _ulvoProvider.InspectProjectAsync(capturedDir, includeEnvStatus: false, cancellationToken: ct).ConfigureAwait(true); }
                catch (OperationCanceledException) { return; }
                catch { /* Keep provider status even if project inspect fails */ }
            }
            if (seq != Volatile.Read(ref _ulvoRefreshSeq) || ct.IsCancellationRequested)
                return;

            // UTAVO executable, version, and effective DB path (honoring UTAVO_DB_PATH)
            string? utavoExe = UtavoProvider.ResolveUtavoExecutable();
            (string dbPath, bool isIsolatedDb, string dbSource) = UtavoProvider.ResolveEffectiveDatabasePath();
            string identityKey = $"{utavoExe ?? "none"}|{dbPath}";
            if (!string.Equals(_pinnedUtavoIdentityKey, identityKey, StringComparison.OrdinalIgnoreCase))
            {
                _pinnedUtavoExe = utavoExe;
                _pinnedUtavoIdentityKey = identityKey;
                _cachedUtavoVersion = null;
            }
            if (!string.IsNullOrWhiteSpace(utavoExe) && File.Exists(utavoExe) && string.IsNullOrWhiteSpace(_cachedUtavoVersion))
            {
                SubprocessResult verRes = await _runner.RunAsync(utavoExe, ["--version"], workingDirectory: null, timeout: TimeSpan.FromSeconds(10), cancellationToken: ct).ConfigureAwait(true);
                if (seq != Volatile.Read(ref _ulvoRefreshSeq) || ct.IsCancellationRequested)
                    return;
                if (!verRes.StartFailed && verRes.ExitCode == 0 && !string.IsNullOrWhiteSpace(verRes.Stdout))
                    _cachedUtavoVersion = verRes.Stdout.Trim();
            }

            bool hasManifest = validDir && File.Exists(Path.Combine(capturedDir, ".ulvo", "manifest.toml"));
            string bindingText;
            if (!validDir)
            {
                bindingText = "No valid project dir";
            }
            else if (projInspect is not null && projInspect.Status == ProviderStatus.Available)
            {
                string rt = !string.IsNullOrWhiteSpace(projInspect.PythonVersion)
                    ? $"python {projInspect.PythonVersion}"
                    : (!string.IsNullOrWhiteSpace(projInspect.EnvironmentMode) ? projInspect.EnvironmentMode : (projInspect.NativeManifests.Count > 0 ? string.Join(",", projInspect.NativeManifests) : "no runtime bound"));
                string connState = projInspect.HasConnector ? $"bound ({projInspect.ComplianceVerdict ?? "manifest"})" : "unbound";
                bindingText = $"{connState}; {rt}";
            }
            else
            {
                bindingText = hasManifest ? ".ulvo/manifest.toml present" : "unbound (no .ulvo/manifest.toml)";
            }

            string ulvoCompact = status.Status == ProviderStatus.Available
                ? $"ULVO {status.Version ?? "available"} ({bindingText})"
                : $"ULVO {status.Status} ({bindingText})";
            string utavoCompact = !string.IsNullOrWhiteSpace(utavoExe) && File.Exists(utavoExe)
                ? $"UTAVO {_cachedUtavoVersion ?? "installed"} ({(isIsolatedDb ? $"isolated DB: {Path.GetFileName(dbPath)}" : "default DB")})"
                : "UTAVO unavailable";

            ResolvedUlvoRuntimeSummary = $"{ulvoCompact} | {utavoCompact}";
            ResolvedUtavoIdentitySummary = $"exe={utavoExe ?? "not found"} | version={_cachedUtavoVersion ?? "unknown"} | db={dbPath} ({dbSource})";
            _ulvoRuntimeText.Text = ResolvedUlvoRuntimeSummary;
            _diagnosticsDetailText.Text =
                $"ULVO: {status.Status} · ver={status.Version ?? "n/a"} · registered_total={status.RegisteredProjects} · project_binding={bindingText}\n" +
                $"UTAVO: {ResolvedUtavoIdentitySummary}\n" +
                $"Context Dir: {(validDir ? capturedDir : "(invalid/unavailable)")}";
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer refresh or project context change
        }
        catch (Exception ex)
        {
            if (seq != Volatile.Read(ref _ulvoRefreshSeq)) return;
            ResolvedUlvoRuntimeSummary = $"Provider probe error: {ex.Message}";
            _ulvoRuntimeText.Text = ResolvedUlvoRuntimeSummary;
        }
    }

    public static string FormatOutcomeLabel(VerificationOperationKind kind, int exitCode, bool timedOut, bool? receiptPassed = null, bool configurationRequired = false)
        => UtavoVerificationContract.FormatOutcomeLabel(kind, exitCode, timedOut, receiptPassed, configurationRequired);

    public async Task PlanVerificationAsync()
    {
        if (_isRunning || _isReservingOperation || _isStopping || _stopUnconfirmed) return;
        if (HasUnconfirmedPreviousProcess)
        {
            _statusLineText.Text = "Blocked: Previous project verification process has not confirmed termination yet. Wait for it to exit or acknowledge safe detachment.";
            SetRunning(false);
            return;
        }
        if (!_hasValidWorkingDirectory || !Directory.Exists(_workingDirectory))
        {
            OperationState = VerificationOperationState.Unavailable;
            _statusLineText.Text = "Unavailable · Active directory does not exist.";
            _outputBox.Text = $"Cannot plan verification: directory does not exist ({_workingDirectory}).";
            SetRunning(false);
            return;
        }

        string? utavoExe = ResolvePinnedUtavoExe();
        if (utavoExe is null) return;

        long runSeq = BeginUtavoRun(VerificationOperationState.Planning, out CancellationToken ct, out string capturedDir);
        long capturedContextGen = _contextGeneration;
        var sw = Stopwatch.StartNew();
        _statusLineText.Text = $"Planning · utavo project list + verify plan ({ShortenPath(capturedDir)})...";
        _outputBox.Text = $"[VerificationPlanning] {utavoExe}\n$ utavo project list --json\n(resolving registered UTAVO project for {capturedDir}...)\n";

        Task runTask = PlanVerificationCoreAsync(utavoExe, runSeq, capturedContextGen, capturedDir, sw, ct);
        _activeUtavoTask = runTask;
        await runTask.ConfigureAwait(true);
    }

    private async Task PlanVerificationCoreAsync(string utavoExe, long runSeq, long capturedContextGen, string capturedDir, Stopwatch sw, CancellationToken ct)
    {
        try
        {
            SubprocessResult listRes = await _runner.RunAsync(
                utavoExe,
                UtavoVerificationContract.BuildProjectListArgs(),
                workingDirectory: capturedDir,
                timeout: TimeSpan.FromSeconds(25),
                cancellationToken: ct).ConfigureAwait(true);

            if (runSeq != Volatile.Read(ref _utavoRunSeq) || _contextGeneration != capturedContextGen || ct.IsCancellationRequested)
                return;

            if (listRes.TimedOut || listRes.ExitCode != 0)
            {
                sw.Stop();
                OperationState = VerificationOperationState.Failed;
                string statusWord = FormatOutcomeLabel(VerificationOperationKind.VerificationPlanning, listRes.ExitCode, listRes.TimedOut, receiptPassed: false);
                LastOperationKind = VerificationOperationKind.VerificationPlanning;
                LastVerificationSummary = $"[VerificationPlanning] utavo project list: {statusWord} in {sw.ElapsedMilliseconds}ms";
                _statusLineText.Text = LastVerificationSummary;
                _outputBox.Text = $"[VerificationPlanning] {utavoExe}\n$ utavo project list --json\n[{statusWord} · {sw.ElapsedMilliseconds}ms]\n\n{CombineOutput(listRes)}";
                return;
            }

            UtavoProjectResolutionResult resolution = UtavoVerificationContract.ResolveRegisteredProject(listRes.Stdout ?? string.Empty, capturedDir);
            if (!resolution.IsResolved || resolution.MatchedProject is null)
            {
                sw.Stop();
                _resolvedUtavoProjectId = null;
                _resolvedProjectName = null;
                _resolvedConsolidatedPlanId = null;
                _planWorkingDirectory = null;
                _approvedPlanBinding = null;
                bool cfgRequired = resolution.MatchKind is UtavoProjectMatchKind.Unregistered or UtavoProjectMatchKind.Ambiguous;
                OperationState = resolution.MatchKind == UtavoProjectMatchKind.InvalidDirectory
                    ? VerificationOperationState.Unavailable
                    : VerificationOperationState.Failed;
                string statusWord = FormatOutcomeLabel(VerificationOperationKind.VerificationPlanning, 0, false, receiptPassed: false, configurationRequired: cfgRequired);
                LastOperationKind = VerificationOperationKind.VerificationPlanning;
                LastVerificationSummary = $"[VerificationPlanning] {statusWord}: {resolution.Message} ({sw.ElapsedMilliseconds}ms)";
                _statusLineText.Text = LastVerificationSummary;
                _outputBox.Text = $"[VerificationPlanning] {utavoExe}\n[{statusWord} · {resolution.MatchKind}]\n\n{resolution.Message}\n\nDirectory:\n  {capturedDir}\n\nRegister and classify the project explicitly in UTAVO before running verification:\n  utavo project add \"{capturedDir}\" --name <name>\n  utavo qualify classify <project_id> ...";
                return;
            }

            UtavoRegisteredProject project = resolution.MatchedProject;
            string canonicalProjectRoot = Directory.Exists(project.Path) ? Path.GetFullPath(project.Path) : capturedDir;
            _statusLineText.Text = $"Planning · utavo verify plan {project.ProjectId} --json ({resolution.MatchKind})...";
            SubprocessResult planRes = await _runner.RunAsync(
                utavoExe,
                UtavoVerificationContract.BuildVerifyPlanArgs(project.ProjectId),
                workingDirectory: canonicalProjectRoot,
                timeout: TimeSpan.FromSeconds(30),
                cancellationToken: ct).ConfigureAwait(true);
            sw.Stop();

            if (runSeq != Volatile.Read(ref _utavoRunSeq) || _contextGeneration != capturedContextGen || ct.IsCancellationRequested)
                return;

            UtavoVerifyPlanSummary summary = UtavoVerificationContract.ParseVerifyPlanOutput(
                project.ProjectId, planRes.ExitCode, planRes.Stdout ?? string.Empty, planRes.Stderr ?? string.Empty);

            if (summary.Succeeded && !string.IsNullOrWhiteSpace(summary.ConsolidatedPlanId))
            {
                (string effectiveDbPath, _, _) = UtavoProvider.ResolveEffectiveDatabasePath();
                IReadOnlyList<string> selectedSuiteIds = summary.SelectedSuites?.Select(s => s.SuiteId).ToList() ?? [];
                // Resolve provider version before binding if startup probe has not cached it yet,
                // preventing a spurious version-mismatch drift invalidation on Run Approved Plan.
                if (string.IsNullOrWhiteSpace(_cachedUtavoVersion) && !string.IsNullOrWhiteSpace(utavoExe) && File.Exists(utavoExe))
                {
                    SubprocessResult verRes = await _runner.RunAsync(utavoExe, ["--version"], workingDirectory: null, timeout: TimeSpan.FromSeconds(10), cancellationToken: ct).ConfigureAwait(true);
                    if (runSeq != Volatile.Read(ref _utavoRunSeq) || _contextGeneration != capturedContextGen || ct.IsCancellationRequested)
                        return;
                    if (!verRes.StartFailed && verRes.ExitCode == 0 && !string.IsNullOrWhiteSpace(verRes.Stdout))
                        _cachedUtavoVersion = verRes.Stdout.Trim();
                }
                string? exeSha = await UtavoProvider.ComputeBoundedExecutableSha256Async(utavoExe, ct).ConfigureAwait(true);
                if (runSeq != Volatile.Read(ref _utavoRunSeq) || _contextGeneration != capturedContextGen || ct.IsCancellationRequested)
                    return;

                _resolvedUtavoProjectId = project.ProjectId;
                _resolvedProjectName = project.Name;
                _resolvedConsolidatedPlanId = summary.ConsolidatedPlanId;
                _planWorkingDirectory = capturedDir;
                _approvedPlanBinding = new UtavoPlanBinding(
                    RealExecutablePath: utavoExe,
                    ProviderVersion: _cachedUtavoVersion,
                    EffectiveDatabasePath: effectiveDbPath,
                    RegisteredProjectId: project.ProjectId,
                    CanonicalProjectRoot: canonicalProjectRoot,
                    ConsolidatedPlanId: summary.ConsolidatedPlanId,
                    SelectedSuiteIds: selectedSuiteIds,
                    Policy: summary.Policy,
                    Seed: summary.Seed,
                    ContextGeneration: capturedContextGen,
                    ExecutableSha256: exeSha);
                OperationState = VerificationOperationState.PlanReady;
                string statusWord = FormatOutcomeLabel(VerificationOperationKind.VerificationPlanning, 0, false, receiptPassed: true);
                LastOperationKind = VerificationOperationKind.VerificationPlanning;
                string suiteNote = selectedSuiteIds.Count > 0
                    ? $"suites={string.Join(",", selectedSuiteIds)}"
                    : "suites=none (qualification only)";
                LastVerificationSummary = $"[VerificationPlanning] {statusWord} · project={project.Name} plan={summary.ConsolidatedPlanId} · {suiteNote} ({sw.ElapsedMilliseconds}ms)";
                _statusLineText.Text = LastVerificationSummary;
                _outputBox.Text = $"[VerificationPlanning] {utavoExe}\n$ utavo verify plan {project.ProjectId} --json\n[{statusWord} · {sw.ElapsedMilliseconds}ms]\nProject: {project.Name} ({project.ProjectId})\nCanonical Root: {canonicalProjectRoot}\nMatch: {resolution.MatchKind}\nConsolidated Plan ID: {summary.ConsolidatedPlanId}\nSelected Suites: {(selectedSuiteIds.Count > 0 ? string.Join(", ", selectedSuiteIds) : "(none)")}\nClick 'Run Verified Plan' to execute with explicit approval.\n\n{CombineOutput(planRes)}";
            }
            else
            {
                _resolvedUtavoProjectId = project.ProjectId;
                _resolvedProjectName = project.Name;
                _resolvedConsolidatedPlanId = null;
                _planWorkingDirectory = null;
                _approvedPlanBinding = null;
                OperationState = VerificationOperationState.Failed;
                string statusWord = FormatOutcomeLabel(VerificationOperationKind.VerificationPlanning, planRes.ExitCode, planRes.TimedOut, receiptPassed: false, configurationRequired: summary.ConfigurationRequired);
                LastOperationKind = VerificationOperationKind.VerificationPlanning;
                LastVerificationSummary = $"[VerificationPlanning] {statusWord} · {summary.Message} ({sw.ElapsedMilliseconds}ms)";
                _statusLineText.Text = LastVerificationSummary;
                _outputBox.Text = $"[VerificationPlanning] {utavoExe}\n$ utavo verify plan {project.ProjectId} --json\n[{statusWord} · {sw.ElapsedMilliseconds}ms]\nProject: {project.Name} ({project.ProjectId})\n\n{summary.Message}\n\n{CombineOutput(planRes)}";
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled due to explicit Cancel, project switch, or newer command
        }
        catch (Exception ex)
        {
            if (runSeq != Volatile.Read(ref _utavoRunSeq) || _contextGeneration != capturedContextGen) return;
            sw.Stop();
            OperationState = VerificationOperationState.Failed;
            LastOperationKind = VerificationOperationKind.VerificationPlanning;
            LastVerificationSummary = $"[VerificationPlanning] ERROR ({ex.Message})";
            _statusLineText.Text = LastVerificationSummary;
            _outputBox.Text = $"Error planning UTAVO verification: {ex.Message}";
        }
        finally
        {
            if (runSeq == Volatile.Read(ref _utavoRunSeq) && _contextGeneration == capturedContextGen)
                SetRunning(false);
        }
    }

    public async Task ExecuteApprovedVerificationAsync()
    {
        // R7.0 F-04: Reject concurrent invocations immediately if already reserving or running.
        if (_isRunning || _isReservingOperation || _isStopping || _stopUnconfirmed) return;
        if (!_hasValidWorkingDirectory || !Directory.Exists(_workingDirectory))
        {
            OperationState = VerificationOperationState.Unavailable;
            _statusLineText.Text = "Unavailable · Active directory does not exist.";
            SetRunning(false);
            return;
        }

        if (HasUnconfirmedPreviousProcess)
        {
            _statusLineText.Text = "Blocked: Previous project verification process has not confirmed termination yet. Wait for it to exit or acknowledge safe detachment.";
            SetRunning(false);
            return;
        }

        if (_approvedPlanBinding is null
            || string.IsNullOrWhiteSpace(_resolvedUtavoProjectId)
            || string.IsNullOrWhiteSpace(_resolvedConsolidatedPlanId)
            || !string.Equals(_planWorkingDirectory, _workingDirectory, StringComparison.OrdinalIgnoreCase))
        {
            _statusLineText.Text = "CONFIGURATION REQUIRED: Run 'Plan Verify' for the active project before executing verification.";
            SetRunning(false);
            return;
        }

        // F-04: Never fall back to an unrelated directory if the approved canonical root disappeared.
        if (string.IsNullOrWhiteSpace(_approvedPlanBinding.CanonicalProjectRoot) || !Directory.Exists(_approvedPlanBinding.CanonicalProjectRoot))
        {
            _approvedPlanBinding = null;
            _resolvedConsolidatedPlanId = null;
            OperationState = VerificationOperationState.Unavailable;
            _statusLineText.Text = "Plan invalidated: Approved canonical project root no longer exists on disk. Run 'Plan Verify' again.";
            SetRunning(false);
            return;
        }

        string? utavoExe = ResolvePinnedUtavoExe();
        if (utavoExe is null) return;

        // R7.0 F-04: Reserve the operation BEFORE awaiting executable hash/identity checks so rapid double-clicks
        // or concurrent replan/project-switch races cannot overlap or execute a stale plan.
        _isReservingOperation = true;
        SetRunning(false);
        bool startedRun = false;
        long preProbeGen = _contextGeneration;
        long preProbeRunSeq = Volatile.Read(ref _utavoRunSeq);
        UtavoPlanBinding preProbePlan = _approvedPlanBinding;
        string preProbeProjectId = _resolvedUtavoProjectId;
        string preProbePlanId = _resolvedConsolidatedPlanId;
        string preProbeDir = _workingDirectory;

        try
        {
            string? currentExeSha = await UtavoProvider.ComputeBoundedExecutableSha256Async(utavoExe, CancellationToken.None).ConfigureAwait(true);

            // Revalidate every binding invariant after the async identity/hash probe.
            if (_contextGeneration != preProbeGen
                || Volatile.Read(ref _utavoRunSeq) != preProbeRunSeq
                || !ReferenceEquals(_approvedPlanBinding, preProbePlan)
                || _isStopping
                || _stopUnconfirmed
                || HasUnconfirmedPreviousProcess
                || !string.Equals(_workingDirectory, preProbeDir, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(_resolvedUtavoProjectId, preProbeProjectId, StringComparison.Ordinal)
                || !string.Equals(_resolvedConsolidatedPlanId, preProbePlanId, StringComparison.Ordinal)
                || !Directory.Exists(preProbePlan.CanonicalProjectRoot))
            {
                return;
            }

            string? revalidatedExe = ResolvePinnedUtavoExe();
            if (revalidatedExe is null || !string.Equals(revalidatedExe, utavoExe, StringComparison.OrdinalIgnoreCase))
            {
                _approvedPlanBinding = null;
                _resolvedConsolidatedPlanId = null;
                OperationState = VerificationOperationState.Idle;
                _statusLineText.Text = "Plan invalidated: UTAVO executable changed during pre-run verification. Run 'Plan Verify' again.";
                return;
            }

            (string effectiveDbPath, _, _) = UtavoProvider.ResolveEffectiveDatabasePath();
            var currentBinding = new UtavoPlanBinding(
                RealExecutablePath: utavoExe,
                ProviderVersion: _cachedUtavoVersion,
                EffectiveDatabasePath: effectiveDbPath,
                RegisteredProjectId: _resolvedUtavoProjectId,
                CanonicalProjectRoot: preProbePlan.CanonicalProjectRoot,
                ConsolidatedPlanId: _resolvedConsolidatedPlanId,
                SelectedSuiteIds: preProbePlan.SelectedSuiteIds,
                Policy: preProbePlan.Policy,
                Seed: preProbePlan.Seed,
                ContextGeneration: _contextGeneration,
                ExecutableSha256: currentExeSha);

            if (!preProbePlan.Matches(currentBinding, out string? mismatchReason))
            {
                _approvedPlanBinding = null;
                _resolvedConsolidatedPlanId = null;
                OperationState = VerificationOperationState.Idle;
                _statusLineText.Text = $"Plan invalidated: {mismatchReason ?? "provider or project context changed."} Run 'Plan Verify' again.";
                return;
            }

            UtavoPlanBinding boundPlan = preProbePlan;
            string projectId = boundPlan.RegisteredProjectId;
            string planId = boundPlan.ConsolidatedPlanId;
            string executionRoot = boundPlan.CanonicalProjectRoot;
            IReadOnlyList<string> args = UtavoVerificationContract.BuildVerifyRunArgs(projectId, planId);
            string displayCommand = $"utavo verify run {projectId} --approve --plan-id {planId} --json";

            _isReservingOperation = false;
            startedRun = true;
            long runSeq = BeginUtavoRun(VerificationOperationState.Running, out CancellationToken ct, out _);
            long capturedContextGen = _contextGeneration;
            var sw = Stopwatch.StartNew();
            _statusLineText.Text = $"Running · {displayCommand} (timeout {(int)VerificationRunTimeout.TotalSeconds}s)...";
            _outputBox.Text = $"[ProjectVerification] {utavoExe}\n$ {displayCommand}\nCanonical Root: {executionRoot}\n(running approved verification plan; timeout {(int)VerificationRunTimeout.TotalSeconds}s...)\n";

            Task runTask = ExecuteApprovedVerificationCoreAsync(utavoExe, boundPlan, args, displayCommand, runSeq, capturedContextGen, executionRoot, sw, ct);
            _activeUtavoTask = runTask;
            await runTask.ConfigureAwait(true);
        }
        finally
        {
            if (_isReservingOperation)
            {
                _isReservingOperation = false;
            }
            if (!startedRun)
            {
                SetRunning(_isRunning);
            }
        }
    }

    private async Task ExecuteApprovedVerificationCoreAsync(
        string utavoExe,
        UtavoPlanBinding boundPlan,
        IReadOnlyList<string> args,
        string displayCommand,
        long runSeq,
        long capturedContextGen,
        string executionRoot,
        Stopwatch sw,
        CancellationToken ct)
    {
        try
        {
            SubprocessResult res = await _runner.RunAsync(
                utavoExe,
                args,
                workingDirectory: executionRoot,
                timeout: VerificationRunTimeout,
                cancellationToken: ct).ConfigureAwait(true);
            sw.Stop();

            // R7.0 F-01: Record unconfirmed process termination even if cancelled or superseded so neither this pane
            // nor a sibling pane sharing (effectiveDbPath, projectId) can launch a conflicting run until exit is confirmed
            // or the user explicitly acknowledges safe detachment.
            if (RecordUnconfirmedTerminationIfNeeded(res, boundPlan.RegisteredProjectId, boundPlan.CanonicalProjectRoot))
            {
                if (runSeq == Volatile.Read(ref _utavoRunSeq) && _contextGeneration == capturedContextGen)
                {
                    OperationState = VerificationOperationState.StopUnconfirmed;
                    LastOperationKind = VerificationOperationKind.ProjectVerification;
                    LastVerificationSummary = $"[ProjectVerification] STOP UNCONFIRMED (PID {res.ProcessId?.ToString() ?? "unknown"}) · Process exit not confirmed ({sw.ElapsedMilliseconds}ms)";
                    _statusLineText.Text = LastVerificationSummary;
                    _outputBox.Text = $"[ProjectVerification] {utavoExe}\n$ {displayCommand}\n[STOP UNCONFIRMED · {sw.ElapsedMilliseconds}ms]\nTermination was attempted but exit could not be confirmed (PID {res.ProcessId?.ToString() ?? "unknown"}).\nConflicting verification runs are blocked until the process exits or you invoke 'Acknowledge Detachment'.\n\n{CombineOutput(res)}";
                }
                return;
            }

            if (runSeq != Volatile.Read(ref _utavoRunSeq) || _contextGeneration != capturedContextGen || ct.IsCancellationRequested)
                return;

            UtavoVerifyReceiptSummary receipt = UtavoVerificationContract.ParseVerifyRunOutput(
                res.ExitCode,
                res.Stdout ?? string.Empty,
                res.Stderr ?? string.Empty,
                expectedProjectId: boundPlan.RegisteredProjectId,
                expectedPlanId: boundPlan.ConsolidatedPlanId,
                canonicalProjectRoot: boundPlan.CanonicalProjectRoot,
                expectedSuiteIds: boundPlan.SelectedSuiteIds,
                expectedPolicy: boundPlan.Policy,
                expectedSeed: boundPlan.Seed);

            _lastReceipt = receipt;
            _failureSelector.Items.Clear();
            if (receipt.FailureLocations is { Count: > 0 })
            {
                foreach (UtavoFailureLocation loc in receipt.FailureLocations)
                    _failureSelector.Items.Add($"{Path.GetFileName(loc.FilePath)}:{loc.LineNumber}");
                _failureSelector.SelectedIndex = 0;
                _failureSelector.Visibility = receipt.FailureLocations.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            }
            else
            {
                _failureSelector.Visibility = Visibility.Collapsed;
            }
            _previewableEvidenceFilePath = ResolvePreviewableEvidencePath(receipt, SelectedFailureLocation?.RunId);

            string statusWord = receipt.VerdictKind == UtavoVerificationVerdictKind.QualificationPassedNoProjectSuite
                ? "QUALIFICATION ONLY — NO PROJECT SUITE EXECUTED"
                : FormatOutcomeLabel(VerificationOperationKind.ProjectVerification, res.ExitCode, res.TimedOut, receiptPassed: receipt.Passed);
            string headline = receipt.DisplayHeadline ?? statusWord;
            OperationState = (!res.TimedOut && receipt.Passed) ? VerificationOperationState.Completed : VerificationOperationState.Failed;
            LastOperationKind = VerificationOperationKind.ProjectVerification;
            LastVerificationSummary = $"[ProjectVerification] {headline} · {receipt.Summary} ({sw.ElapsedMilliseconds}ms)";
            _statusLineText.Text = LastVerificationSummary;

            string failureSection = receipt.FailureLocations is { Count: > 0 }
                ? "\nFailure Locations:\n" + string.Join("\n", receipt.FailureLocations.Select(f =>
                    $"  - {Path.GetFileName(f.FilePath)}:{f.LineNumber}{(string.IsNullOrWhiteSpace(f.Summary) ? "" : $" · {f.Summary}")}"))
                : string.Empty;
            string evidenceSection = !string.IsNullOrWhiteSpace(_previewableEvidenceFilePath)
                ? $"\nPreviewable Evidence: {_previewableEvidenceFilePath}"
                : string.Empty;

            _outputBox.Text = $"[ProjectVerification] {utavoExe}\n$ {displayCommand}\n[{statusWord} · {sw.ElapsedMilliseconds}ms]\nVerdict: {headline}\nReceipt: {receipt.Summary}{failureSection}{evidenceSection}\n\n{CombineOutput(res)}";
        }
        catch (OperationCanceledException)
        {
            // Cancelled due to explicit Cancel, project switch, or newer command
        }
        catch (Exception ex)
        {
            if (runSeq != Volatile.Read(ref _utavoRunSeq) || _contextGeneration != capturedContextGen) return;
            sw.Stop();
            OperationState = VerificationOperationState.Failed;
            LastOperationKind = VerificationOperationKind.ProjectVerification;
            LastVerificationSummary = $"[ProjectVerification] ERROR ({ex.Message})";
            _statusLineText.Text = LastVerificationSummary;
            _outputBox.Text = $"Error executing UTAVO verification: {ex.Message}";
        }
        finally
        {
            if (runSeq == Volatile.Read(ref _utavoRunSeq) && _contextGeneration == capturedContextGen)
                SetRunning(false);
        }
    }

    private static string? ResolvePreviewableEvidencePath(UtavoVerifyReceiptSummary receipt, string? preferredL4RunId = null)
    {
        static string? FindPreviewableFileInDir(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return null;
            string stdout = Path.Combine(dir, "stdout.log");
            if (File.Exists(stdout)) return stdout;
            string stderr = Path.Combine(dir, "stderr.log");
            if (File.Exists(stderr)) return stderr;
            return Directory.EnumerateFiles(dir)
                .FirstOrDefault(f => f.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
                    || f.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                    || f.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                    || f.EndsWith(".md", StringComparison.OrdinalIgnoreCase));
        }

        // R7.0 F-03: When a specific failure's L4 run ID is requested, strictly resolve ONLY that run's evidence.
        // Never substitute another L4 run's log or generic receipt evidence when the selected run's evidence is missing.
        if (!string.IsNullOrWhiteSpace(preferredL4RunId))
        {
            if (receipt.L4EvidenceDirsByRunId is not null
                && receipt.L4EvidenceDirsByRunId.TryGetValue(preferredL4RunId, out string? exactDir))
            {
                return FindPreviewableFileInDir(exactDir);
            }
            return null;
        }

        if (receipt.L4EvidenceDirsByRunId is not null)
        {
            foreach (string dir in receipt.L4EvidenceDirsByRunId.Values)
            {
                string? file = FindPreviewableFileInDir(dir);
                if (!string.IsNullOrWhiteSpace(file)) return file;
            }
        }
        if (!string.IsNullOrWhiteSpace(receipt.EvidencePath))
        {
            if (File.Exists(receipt.EvidencePath)) return receipt.EvidencePath;
            string? file = FindPreviewableFileInDir(receipt.EvidencePath);
            if (!string.IsNullOrWhiteSpace(file)) return file;
        }
        return null;
    }

    public async Task LoadVerificationResultsAsync()
    {
        if (_isRunning || _isReservingOperation || _isStopping || _stopUnconfirmed) return;
        if (HasUnconfirmedPreviousProcess)
        {
            _statusLineText.Text = "Blocked: Previous project verification process has not confirmed termination yet. Wait for it to exit or acknowledge safe detachment.";
            SetRunning(false);
            return;
        }
        if (!_hasValidWorkingDirectory || !Directory.Exists(_workingDirectory))
        {
            OperationState = VerificationOperationState.Unavailable;
            _statusLineText.Text = "Unavailable · Active directory does not exist.";
            SetRunning(false);
            return;
        }

        string? utavoExe = ResolvePinnedUtavoExe();
        if (utavoExe is null) return;

        long runSeq = BeginUtavoRun(VerificationOperationState.Running, out CancellationToken ct, out string capturedDir);
        var sw = Stopwatch.StartNew();
        _statusLineText.Text = "Running · resolving UTAVO project & listing runs...";
        _outputBox.Text = $"[VerificationResults] {utavoExe}\n(loading UTAVO verification history for {capturedDir}...)\n";

        Task runTask = LoadVerificationResultsCoreAsync(utavoExe, runSeq, capturedDir, sw, ct);
        _activeUtavoTask = runTask;
        await runTask.ConfigureAwait(true);
    }

    private async Task LoadVerificationResultsCoreAsync(string utavoExe, long runSeq, string capturedDir, Stopwatch sw, CancellationToken ct)
    {
        try
        {
            string? projectId = string.Equals(_planWorkingDirectory, capturedDir, StringComparison.OrdinalIgnoreCase)
                ? _resolvedUtavoProjectId
                : null;

            if (string.IsNullOrWhiteSpace(projectId))
            {
                SubprocessResult listRes = await _runner.RunAsync(
                    utavoExe,
                    UtavoVerificationContract.BuildProjectListArgs(),
                    workingDirectory: capturedDir,
                    timeout: TimeSpan.FromSeconds(25),
                    cancellationToken: ct).ConfigureAwait(true);

                if (runSeq != Volatile.Read(ref _utavoRunSeq) || ct.IsCancellationRequested)
                    return;

                UtavoProjectResolutionResult resolution = UtavoVerificationContract.ResolveRegisteredProject(listRes.Stdout ?? string.Empty, capturedDir);
                if (listRes.ExitCode != 0 || !resolution.IsResolved || resolution.MatchedProject is null)
                {
                    sw.Stop();
                    OperationState = VerificationOperationState.Failed;
                    string statusWord = FormatOutcomeLabel(VerificationOperationKind.VerificationResults, listRes.ExitCode, listRes.TimedOut, configurationRequired: listRes.ExitCode == 0);
                    LastOperationKind = VerificationOperationKind.VerificationResults;
                    LastVerificationSummary = $"[VerificationResults] {statusWord} · {resolution.Message} ({sw.ElapsedMilliseconds}ms)";
                    _statusLineText.Text = LastVerificationSummary;
                    _outputBox.Text = $"[VerificationResults] {utavoExe}\n[{statusWord}]\n\n{resolution.Message}\n\n{CombineOutput(listRes)}";
                    return;
                }
                projectId = resolution.MatchedProject.ProjectId;
            }

            IReadOnlyList<string> args = UtavoVerificationContract.BuildVerifyListArgs(projectId);
            string displayCommand = $"utavo verify list --project-id {projectId} --json";
            SubprocessResult res = await _runner.RunAsync(
                utavoExe,
                args,
                workingDirectory: capturedDir,
                timeout: TimeSpan.FromSeconds(25),
                cancellationToken: ct).ConfigureAwait(true);
            sw.Stop();

            if (runSeq != Volatile.Read(ref _utavoRunSeq) || ct.IsCancellationRequested)
                return;

            string statusWord2 = FormatOutcomeLabel(VerificationOperationKind.VerificationResults, res.ExitCode, res.TimedOut);
            OperationState = (!res.TimedOut && res.ExitCode == 0) ? VerificationOperationState.Completed : VerificationOperationState.Failed;
            LastOperationKind = VerificationOperationKind.VerificationResults;
            LastVerificationSummary = $"[VerificationResults] {displayCommand}: {statusWord2} in {sw.ElapsedMilliseconds}ms";
            _statusLineText.Text = LastVerificationSummary;
            _outputBox.Text = $"[VerificationResults] {utavoExe}\n$ {displayCommand}\n[{statusWord2} · {sw.ElapsedMilliseconds}ms]\n\n{CombineOutput(res)}";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (runSeq != Volatile.Read(ref _utavoRunSeq)) return;
            sw.Stop();
            OperationState = VerificationOperationState.Failed;
            LastOperationKind = VerificationOperationKind.VerificationResults;
            LastVerificationSummary = $"[VerificationResults] ERROR ({ex.Message})";
            _statusLineText.Text = LastVerificationSummary;
            _outputBox.Text = $"Error loading UTAVO verification results: {ex.Message}";
        }
        finally
        {
            if (runSeq == Volatile.Read(ref _utavoRunSeq))
                SetRunning(false);
        }
    }

    private string? ResolvePinnedUtavoExe()
    {
        string? currentExe = UtavoProvider.ResolveUtavoExecutable();
        (string dbPath, _, _) = UtavoProvider.ResolveEffectiveDatabasePath();
        string identityKey = $"{currentExe ?? "none"}|{dbPath}";
        if (!string.Equals(_pinnedUtavoIdentityKey, identityKey, StringComparison.OrdinalIgnoreCase))
        {
            _pinnedUtavoExe = currentExe;
            _pinnedUtavoIdentityKey = identityKey;
            _cachedUtavoVersion = null;
        }

        string? utavoExe = _pinnedUtavoExe;
        if (string.IsNullOrWhiteSpace(utavoExe) || !File.Exists(utavoExe))
        {
            _pinnedUtavoExe = null;
            OperationState = VerificationOperationState.Unavailable;
            _statusLineText.Text = "Unavailable · UTAVO executable not found.";
            _outputBox.Text = "utavo.exe was not found on PATH or Scoop shims.";
            return null;
        }
        return utavoExe;
    }

    private long BeginUtavoRun(VerificationOperationState nextState, out CancellationToken ct, out string capturedDir)
    {
        long runSeq = Interlocked.Increment(ref _utavoRunSeq);
        CancellationTokenSource? prev = Interlocked.Exchange(ref _utavoCts, new CancellationTokenSource());
        try { prev?.Cancel(); prev?.Dispose(); } catch { }
        ct = _utavoCts?.Token ?? CancellationToken.None;
        capturedDir = _workingDirectory;
        OperationState = nextState;
        SetRunning(true);
        return runSeq;
    }

    private static string CombineOutput(SubprocessResult res)
    {
        string combined = string.IsNullOrWhiteSpace(res.Stderr)
            ? (res.Stdout ?? string.Empty)
            : $"{res.Stdout}\n--- stderr ---\n{res.Stderr}";
        if (combined.Length > 32_768)
            combined = combined[..32_768] + "\n... (output truncated at 32 KB)";
        return combined.Trim();
    }

    public async Task RunUtavoCommandAsync(
        IReadOnlyList<string> args,
        string displayCommand,
        VerificationOperationKind operationKind = VerificationOperationKind.ProviderDiagnostics)
    {
        if (_isRunning || _isReservingOperation || _isStopping || _stopUnconfirmed) return;
        if (HasUnconfirmedPreviousProcess)
        {
            _statusLineText.Text = "Blocked: Previous project verification process has not confirmed termination yet. Wait for it to exit or acknowledge safe detachment.";
            SetRunning(false);
            return;
        }
        string? utavoExe = ResolvePinnedUtavoExe();
        if (utavoExe is null) return;

        long runSeq = BeginUtavoRun(VerificationOperationState.Running, out CancellationToken ct, out string capturedDir);
        string? effectiveDir = _hasValidWorkingDirectory && Directory.Exists(capturedDir) ? capturedDir : null;
        var sw = Stopwatch.StartNew();
        _statusLineText.Text = $"Running [{operationKind}]: {displayCommand} ...";
        _outputBox.Text = $"[{operationKind}] {utavoExe}\n$ {displayCommand}\n(running...)\n";

        Task runTask = RunUtavoCommandCoreAsync(utavoExe, args, displayCommand, operationKind, runSeq, effectiveDir, sw, ct);
        _activeUtavoTask = runTask;
        await runTask.ConfigureAwait(true);
    }

    private async Task RunUtavoCommandCoreAsync(
        string utavoExe,
        IReadOnlyList<string> args,
        string displayCommand,
        VerificationOperationKind operationKind,
        long runSeq,
        string? effectiveDir,
        Stopwatch sw,
        CancellationToken ct)
    {
        try
        {
            SubprocessResult res = await _runner.RunAsync(
                utavoExe,
                args,
                workingDirectory: effectiveDir,
                timeout: TimeSpan.FromSeconds(25),
                cancellationToken: ct).ConfigureAwait(true);
            sw.Stop();

            // Drop stale output if project context changed or a newer run superseded this one
            if (runSeq != Volatile.Read(ref _utavoRunSeq) || ct.IsCancellationRequested)
                return;

            string combined = CombineOutput(res);
            string statusWord = FormatOutcomeLabel(operationKind, res.ExitCode, res.TimedOut);
            OperationState = (!res.TimedOut && res.ExitCode == 0) ? VerificationOperationState.Completed : VerificationOperationState.Failed;
            LastOperationKind = operationKind;
            LastVerificationSummary = $"[{operationKind}] {displayCommand}: {statusWord} in {sw.ElapsedMilliseconds}ms";
            _statusLineText.Text = LastVerificationSummary;
            _outputBox.Text = $"[{operationKind}] {utavoExe}\n$ {displayCommand}\n[{statusWord} · {sw.ElapsedMilliseconds}ms]\n\n{combined}";
        }
        catch (OperationCanceledException)
        {
            // Cancelled due to project switch or newer command; drop stale UI update
        }
        catch (Exception ex)
        {
            if (runSeq != Volatile.Read(ref _utavoRunSeq)) return;
            sw.Stop();
            OperationState = VerificationOperationState.Failed;
            LastOperationKind = operationKind;
            LastVerificationSummary = $"[{operationKind}] {displayCommand}: ERROR ({ex.Message})";
            _statusLineText.Text = LastVerificationSummary;
            _outputBox.Text = $"Error executing UTAVO: {ex.Message}";
        }
        finally
        {
            if (runSeq == Volatile.Read(ref _utavoRunSeq))
                SetRunning(false);
        }
    }
}
