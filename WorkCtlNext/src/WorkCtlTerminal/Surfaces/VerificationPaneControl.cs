using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using WorkCtlNext.Core;
using WorkCtlNext.Providers;

namespace WorkCtlTerminal.Surfaces;

/// <summary>
/// Minimal native Verification &amp; Runtime Authority pane backed by frozen UTAVO v1.3.0 and ULVO v1.6.3.
/// Displays owning project, authoritative ULVO provider status vs project manifest binding, and explicit
/// on-demand UTAVO diagnostics/inspection/planning/verification/results commands (never auto-runs expensive
/// or destructive actions and never invents project plans).
/// </summary>
public sealed class VerificationPaneControl : UserControl
{
    private readonly IProcessRunner _runner;
    private readonly UtavoProvider _utavoProvider;
    private readonly UlvoProvider _ulvoProvider;

    private readonly TextBlock _projectHeaderText;
    private readonly TextBlock _ulvoRuntimeText;
    private readonly TextBlock _statusLineText;
    private readonly TextBox _outputBox;
    private readonly Button _btnUtavoInfo;
    private readonly Button _btnUtavoDoctor;
    private readonly Button _btnUtavoInspect;
    private readonly Button _btnUtavoPlan;
    private readonly Button _btnUtavoVerify;
    private readonly Button _btnUtavoResults;
    private readonly Button _btnCancelRun;
    private readonly Button _btnRefreshUlvo;

    private string _workingDirectory;
    private string? _projectId;
    private string? _resolvedUtavoProjectId;
    private string? _resolvedConsolidatedPlanId;
    private string? _planWorkingDirectory;
    private bool _isRunning;
    private bool _initialRefreshStarted;
    private long _ulvoRefreshSeq;
    private long _utavoRunSeq;
    private CancellationTokenSource? _ulvoCts;
    private CancellationTokenSource? _utavoCts;
    private string? _pinnedUtavoExe;

    public string? LastVerificationSummary { get; private set; }
    public VerificationOperationKind? LastOperationKind { get; private set; }
    public string? ResolvedUlvoRuntimeSummary { get; private set; }
    public bool HasProjectUlvoManifest => File.Exists(Path.Combine(_workingDirectory, ".ulvo", "manifest.toml"));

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
        _projectId = projectId;
        _workingDirectory = !string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory)
            ? workingDirectory
            : Environment.CurrentDirectory;

        var root = new Grid();
        root.SetResourceReference(Panel.BackgroundProperty, "SurfacePanelBrush");
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Header: Project + ULVO authoritative runtime
        var header = new Border
        {
            Padding = new Thickness(10, 7, 10, 7),
            BorderThickness = new Thickness(0, 0, 0, 1)
        };
        header.SetResourceReference(Border.BackgroundProperty, "SurfaceNavBrush");
        header.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");

        var headerStack = new StackPanel();
        _projectHeaderText = new TextBlock
        {
            Text = $"Verification (UTAVO) · {(_projectId ?? Path.GetFileName(_workingDirectory))}",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _projectHeaderText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        _ulvoRuntimeText = new TextBlock
        {
            Text = "ULVO Runtime Authority: Click 'Refresh ULVO' or inspect project binding",
            FontSize = 10.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 2, 0, 0)
        };
        _ulvoRuntimeText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        headerStack.Children.Add(_projectHeaderText);
        headerStack.Children.Add(_ulvoRuntimeText);
        header.Child = headerStack;
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        // Action bar (explicit on-demand execution)
        var actionBar = new Border
        {
            Padding = new Thickness(10, 5, 10, 5),
            BorderThickness = new Thickness(0, 0, 0, 1)
        };
        actionBar.SetResourceReference(Border.BackgroundProperty, "SurfacePanelBrush");
        actionBar.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");

        var barStack = new StackPanel();
        var buttons = new WrapPanel { Orientation = Orientation.Horizontal };
        _btnUtavoInfo = MakeButton("Diag: utavo info", () => _ = RunUtavoCommandAsync(UtavoVerificationContract.BuildDiagnosticsArgs("info"), "utavo info", VerificationOperationKind.ProviderDiagnostics));
        _btnUtavoDoctor = MakeButton("Diag: utavo doctor", () => _ = RunUtavoCommandAsync(UtavoVerificationContract.BuildDiagnosticsArgs("doctor"), "utavo doctor", VerificationOperationKind.ProviderDiagnostics));
        _btnUtavoInspect = MakeButton("Inspect Project", () => _ = RunUtavoCommandAsync(UtavoVerificationContract.BuildInspectArgs(_workingDirectory), $"utavo inspect \"{_workingDirectory}\"", VerificationOperationKind.ProjectInspection));
        _btnUtavoPlan = MakeButton("Plan Verify", () => _ = PlanVerificationAsync());
        _btnUtavoVerify = MakeButton("Run Verified Plan", () => _ = ExecuteApprovedVerificationAsync());
        _btnUtavoVerify.IsEnabled = false;
        _btnUtavoResults = MakeButton("Results", () => _ = LoadVerificationResultsAsync());
        _btnCancelRun = MakeButton("Cancel", CancelActiveRun);
        _btnCancelRun.IsEnabled = false;
        _btnRefreshUlvo = MakeButton("Refresh ULVO", () => _ = RefreshUlvoRuntimeAsync());
        buttons.Children.Add(_btnUtavoInfo);
        buttons.Children.Add(_btnUtavoDoctor);
        buttons.Children.Add(_btnUtavoInspect);
        buttons.Children.Add(_btnUtavoPlan);
        buttons.Children.Add(_btnUtavoVerify);
        buttons.Children.Add(_btnUtavoResults);
        buttons.Children.Add(_btnCancelRun);
        buttons.Children.Add(_btnRefreshUlvo);

        _statusLineText = new TextBlock
        {
            Text = $"Idle · Project Dir: {_workingDirectory}",
            FontSize = 10.5,
            Margin = new Thickness(0, 4, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _statusLineText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        barStack.Children.Add(buttons);
        barStack.Children.Add(_statusLineText);
        actionBar.Child = barStack;
        Grid.SetRow(actionBar, 1);
        root.Children.Add(actionBar);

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
            Text = "Ready. Select a UTAVO action above to inspect or verify this project.\nULVO remains the runtime authority; UTAVO remains the verification authority."
        };
        _outputBox.SetResourceReference(Control.BackgroundProperty, "SurfaceTerminalBrush");
        _outputBox.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
        Grid.SetRow(_outputBox, 2);
        root.Children.Add(_outputBox);

        Content = root;
        Loaded += (_, _) =>
        {
            if (_initialRefreshStarted) return;
            _initialRefreshStarted = true;
            _ = RefreshUlvoRuntimeAsync();
        };
    }

    public void UpdateProjectContext(string? projectId, string? workingDirectory)
    {
        if (!string.IsNullOrWhiteSpace(projectId))
            _projectId = projectId;
        if (!string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory))
            _workingDirectory = workingDirectory;
        _projectHeaderText.Text = $"Verification (UTAVO) · {(_projectId ?? Path.GetFileName(_workingDirectory))}";
        _statusLineText.Text = $"Idle · Project Dir: {_workingDirectory}";
        // Clear any resolved UTAVO plan from the prior project context so Project A cannot execute under Project B.
        _resolvedUtavoProjectId = null;
        _resolvedConsolidatedPlanId = null;
        _planWorkingDirectory = null;
        // Invalidate any in-flight ULVO probe or UTAVO command for the prior project context
        Interlocked.Increment(ref _ulvoRefreshSeq);
        Interlocked.Increment(ref _utavoRunSeq);
        try { _ulvoCts?.Cancel(); } catch { }
        try { _utavoCts?.Cancel(); } catch { }
        SetRunning(false);
    }

    private static Button MakeButton(string label, Action onClick)
    {
        var b = new Button
        {
            Content = label,
            Margin = new Thickness(0, 0, 6, 4),
            Padding = new Thickness(8, 3, 8, 3),
            FontSize = 11,
            Cursor = System.Windows.Input.Cursors.Hand
        };
        b.SetResourceReference(Control.BackgroundProperty, "SurfaceTabInactiveBrush");
        b.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
        b.SetResourceReference(Control.BorderBrushProperty, "BorderSubtleBrush");
        b.Click += (_, _) => onClick();
        return b;
    }

    private void CancelActiveRun()
    {
        Interlocked.Increment(ref _utavoRunSeq);
        try { _utavoCts?.Cancel(); } catch { }
        SetRunning(false);
        _statusLineText.Text = $"Cancelled · Project Dir: {_workingDirectory}";
    }

    private void SetRunning(bool running)
    {
        _isRunning = running;
        _btnUtavoInfo.IsEnabled = !running;
        _btnUtavoDoctor.IsEnabled = !running;
        _btnUtavoInspect.IsEnabled = !running;
        _btnUtavoPlan.IsEnabled = !running;
        bool hasPlanForCurrentDir = !string.IsNullOrWhiteSpace(_resolvedUtavoProjectId)
            && !string.IsNullOrWhiteSpace(_resolvedConsolidatedPlanId)
            && string.Equals(_planWorkingDirectory, _workingDirectory, StringComparison.OrdinalIgnoreCase);
        _btnUtavoVerify.IsEnabled = !running && hasPlanForCurrentDir;
        _btnUtavoResults.IsEnabled = !running;
        _btnCancelRun.IsEnabled = running;
        _btnRefreshUlvo.IsEnabled = !running;
    }

    public async Task RefreshUlvoRuntimeAsync()
    {
        long seq = Interlocked.Increment(ref _ulvoRefreshSeq);
        CancellationTokenSource? prev = Interlocked.Exchange(ref _ulvoCts, new CancellationTokenSource());
        try { prev?.Cancel(); prev?.Dispose(); } catch { }
        CancellationToken ct = _ulvoCts?.Token ?? CancellationToken.None;
        string capturedDir = _workingDirectory;

        try
        {
            UlvoStatusSummary status = await _ulvoProvider.GetStatusAsync(ct).ConfigureAwait(true);
            if (seq != Volatile.Read(ref _ulvoRefreshSeq) || ct.IsCancellationRequested)
                return;

            bool hasManifest = File.Exists(Path.Combine(capturedDir, ".ulvo", "manifest.toml"));
            string bindingText = hasManifest
                ? "Project Binding: .ulvo/manifest.toml present"
                : "Project Binding: Unbound (no .ulvo/manifest.toml)";

            if (status.Status != ProviderStatus.Available)
            {
                ResolvedUlvoRuntimeSummary = $"ULVO Provider: {status.Status} | {bindingText}";
                _ulvoRuntimeText.Text = $"ULVO Provider: {status.Status} ({status.Error?.Message ?? "unavailable"}) · {bindingText}";
                return;
            }

            string providerSummary = !string.IsNullOrWhiteSpace(status.CurrentProject)
                ? $"Active: {status.CurrentProject}"
                : $"{status.RegisteredProjects} registered";
            ResolvedUlvoRuntimeSummary = $"ULVO Provider: {status.Version ?? "available"} ({providerSummary}) | {bindingText}";
            _ulvoRuntimeText.Text = ResolvedUlvoRuntimeSummary;
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer refresh or project context change
        }
        catch (Exception ex)
        {
            if (seq != Volatile.Read(ref _ulvoRefreshSeq)) return;
            ResolvedUlvoRuntimeSummary = $"ULVO probe error: {ex.Message}";
            _ulvoRuntimeText.Text = ResolvedUlvoRuntimeSummary;
        }
    }

    public static string FormatOutcomeLabel(VerificationOperationKind kind, int exitCode, bool timedOut, bool? receiptPassed = null, bool configurationRequired = false)
        => UtavoVerificationContract.FormatOutcomeLabel(kind, exitCode, timedOut, receiptPassed, configurationRequired);

    public async Task PlanVerificationAsync()
    {
        if (_isRunning) return;
        string? utavoExe = ResolvePinnedUtavoExe();
        if (utavoExe is null) return;

        long runSeq = BeginUtavoRun(out CancellationToken ct, out string capturedDir);
        var sw = Stopwatch.StartNew();
        _statusLineText.Text = $"Running [VerificationPlanning]: utavo project list + verify plan ...";
        _outputBox.Text = $"[VerificationPlanning] {utavoExe}\n$ utavo project list --json\n(resolving registered UTAVO project for {capturedDir}...)\n";

        try
        {
            SubprocessResult listRes = await _runner.RunAsync(
                utavoExe,
                UtavoVerificationContract.BuildProjectListArgs(),
                workingDirectory: capturedDir,
                timeout: TimeSpan.FromSeconds(25),
                cancellationToken: ct).ConfigureAwait(true);

            if (runSeq != Volatile.Read(ref _utavoRunSeq) || ct.IsCancellationRequested)
                return;

            if (listRes.TimedOut || listRes.ExitCode != 0)
            {
                sw.Stop();
                string statusWord = FormatOutcomeLabel(VerificationOperationKind.VerificationPlanning, listRes.ExitCode, listRes.TimedOut);
                LastOperationKind = VerificationOperationKind.VerificationPlanning;
                LastVerificationSummary = $"[VerificationPlanning] utavo project list: {statusWord} in {sw.ElapsedMilliseconds}ms";
                _statusLineText.Text = LastVerificationSummary;
                _outputBox.Text = $"[VerificationPlanning] {utavoExe}\n$ utavo project list --json\n[{statusWord} · {sw.ElapsedMilliseconds}ms]\n\n{CombineOutput(listRes)}";
                return;
            }

            if (!UtavoVerificationContract.TryMatchRegisteredProject(listRes.Stdout ?? string.Empty, capturedDir, out UtavoRegisteredProject? project) || project is null)
            {
                sw.Stop();
                _resolvedUtavoProjectId = null;
                _resolvedConsolidatedPlanId = null;
                _planWorkingDirectory = null;
                string statusWord = FormatOutcomeLabel(VerificationOperationKind.VerificationPlanning, 0, false, configurationRequired: true);
                LastOperationKind = VerificationOperationKind.VerificationPlanning;
                LastVerificationSummary = $"[VerificationPlanning] {statusWord}: Project not registered in UTAVO ({sw.ElapsedMilliseconds}ms)";
                _statusLineText.Text = LastVerificationSummary;
                _outputBox.Text = $"[VerificationPlanning] {utavoExe}\n[{statusWord}]\n\nDirectory is not registered in UTAVO:\n  {capturedDir}\n\nRegister and classify the project explicitly in UTAVO before running verification:\n  utavo project add \"{capturedDir}\" --name <name>\n  utavo qualify classify <project_id> ...";
                return;
            }

            _statusLineText.Text = $"Running [VerificationPlanning]: utavo verify plan {project.ProjectId} --json ...";
            SubprocessResult planRes = await _runner.RunAsync(
                utavoExe,
                UtavoVerificationContract.BuildVerifyPlanArgs(project.ProjectId),
                workingDirectory: capturedDir,
                timeout: TimeSpan.FromSeconds(30),
                cancellationToken: ct).ConfigureAwait(true);
            sw.Stop();

            if (runSeq != Volatile.Read(ref _utavoRunSeq) || ct.IsCancellationRequested)
                return;

            UtavoVerifyPlanSummary summary = UtavoVerificationContract.ParseVerifyPlanOutput(
                project.ProjectId, planRes.ExitCode, planRes.Stdout ?? string.Empty, planRes.Stderr ?? string.Empty);

            if (summary.Succeeded && !string.IsNullOrWhiteSpace(summary.ConsolidatedPlanId))
            {
                _resolvedUtavoProjectId = project.ProjectId;
                _resolvedConsolidatedPlanId = summary.ConsolidatedPlanId;
                _planWorkingDirectory = capturedDir;
                string statusWord = FormatOutcomeLabel(VerificationOperationKind.VerificationPlanning, 0, false);
                LastOperationKind = VerificationOperationKind.VerificationPlanning;
                LastVerificationSummary = $"[VerificationPlanning] {statusWord} · project={project.Name} plan={summary.ConsolidatedPlanId} ({sw.ElapsedMilliseconds}ms)";
                _statusLineText.Text = LastVerificationSummary;
                _outputBox.Text = $"[VerificationPlanning] {utavoExe}\n$ utavo verify plan {project.ProjectId} --json\n[{statusWord} · {sw.ElapsedMilliseconds}ms]\nProject: {project.Name} ({project.ProjectId})\nConsolidated Plan ID: {summary.ConsolidatedPlanId}\nClick 'Run Verified Plan' to execute with explicit approval.\n\n{CombineOutput(planRes)}";
            }
            else
            {
                _resolvedUtavoProjectId = project.ProjectId;
                _resolvedConsolidatedPlanId = null;
                _planWorkingDirectory = null;
                string statusWord = FormatOutcomeLabel(VerificationOperationKind.VerificationPlanning, planRes.ExitCode, planRes.TimedOut, configurationRequired: summary.ConfigurationRequired);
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
            if (runSeq != Volatile.Read(ref _utavoRunSeq)) return;
            sw.Stop();
            LastOperationKind = VerificationOperationKind.VerificationPlanning;
            LastVerificationSummary = $"[VerificationPlanning] ERROR ({ex.Message})";
            _statusLineText.Text = LastVerificationSummary;
            _outputBox.Text = $"Error planning UTAVO verification: {ex.Message}";
        }
        finally
        {
            if (runSeq == Volatile.Read(ref _utavoRunSeq))
                SetRunning(false);
        }
    }

    public async Task ExecuteApprovedVerificationAsync()
    {
        if (_isRunning) return;
        if (string.IsNullOrWhiteSpace(_resolvedUtavoProjectId)
            || string.IsNullOrWhiteSpace(_resolvedConsolidatedPlanId)
            || !string.Equals(_planWorkingDirectory, _workingDirectory, StringComparison.OrdinalIgnoreCase))
        {
            _statusLineText.Text = "CONFIGURATION REQUIRED: Run 'Plan Verify' for the active project before executing verification.";
            return;
        }

        string? utavoExe = ResolvePinnedUtavoExe();
        if (utavoExe is null) return;

        string projectId = _resolvedUtavoProjectId;
        string planId = _resolvedConsolidatedPlanId;
        IReadOnlyList<string> args = UtavoVerificationContract.BuildVerifyRunArgs(projectId, planId);
        string displayCommand = $"utavo verify run {projectId} --approve --plan-id {planId} --json";

        long runSeq = BeginUtavoRun(out CancellationToken ct, out string capturedDir);
        var sw = Stopwatch.StartNew();
        _statusLineText.Text = $"Running [ProjectVerification]: {displayCommand} ...";
        _outputBox.Text = $"[ProjectVerification] {utavoExe}\n$ {displayCommand}\n(running approved verification plan...)\n";

        try
        {
            SubprocessResult res = await _runner.RunAsync(
                utavoExe,
                args,
                workingDirectory: capturedDir,
                timeout: TimeSpan.FromSeconds(60),
                cancellationToken: ct).ConfigureAwait(true);
            sw.Stop();

            if (runSeq != Volatile.Read(ref _utavoRunSeq) || ct.IsCancellationRequested)
                return;

            UtavoVerifyReceiptSummary receipt = UtavoVerificationContract.ParseVerifyRunOutput(
                res.ExitCode, res.Stdout ?? string.Empty, res.Stderr ?? string.Empty);
            string statusWord = FormatOutcomeLabel(VerificationOperationKind.ProjectVerification, res.ExitCode, res.TimedOut, receiptPassed: receipt.Passed);
            LastOperationKind = VerificationOperationKind.ProjectVerification;
            LastVerificationSummary = $"[ProjectVerification] {statusWord} · {receipt.Summary} ({sw.ElapsedMilliseconds}ms)";
            _statusLineText.Text = LastVerificationSummary;
            _outputBox.Text = $"[ProjectVerification] {utavoExe}\n$ {displayCommand}\n[{statusWord} · {sw.ElapsedMilliseconds}ms]\nReceipt: {receipt.Summary}\n\n{CombineOutput(res)}";
        }
        catch (OperationCanceledException)
        {
            // Cancelled due to explicit Cancel, project switch, or newer command
        }
        catch (Exception ex)
        {
            if (runSeq != Volatile.Read(ref _utavoRunSeq)) return;
            sw.Stop();
            LastOperationKind = VerificationOperationKind.ProjectVerification;
            LastVerificationSummary = $"[ProjectVerification] ERROR ({ex.Message})";
            _statusLineText.Text = LastVerificationSummary;
            _outputBox.Text = $"Error executing UTAVO verification: {ex.Message}";
        }
        finally
        {
            if (runSeq == Volatile.Read(ref _utavoRunSeq))
                SetRunning(false);
        }
    }

    public async Task LoadVerificationResultsAsync()
    {
        if (_isRunning) return;
        string? utavoExe = ResolvePinnedUtavoExe();
        if (utavoExe is null) return;

        long runSeq = BeginUtavoRun(out CancellationToken ct, out string capturedDir);
        var sw = Stopwatch.StartNew();
        _statusLineText.Text = "Running [VerificationResults]: resolving UTAVO project & listing runs ...";
        _outputBox.Text = $"[VerificationResults] {utavoExe}\n(loading UTAVO verification history for {capturedDir}...)\n";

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

                if (listRes.ExitCode != 0 || !UtavoVerificationContract.TryMatchRegisteredProject(listRes.Stdout ?? string.Empty, capturedDir, out UtavoRegisteredProject? project) || project is null)
                {
                    sw.Stop();
                    string statusWord = FormatOutcomeLabel(VerificationOperationKind.VerificationResults, listRes.ExitCode, listRes.TimedOut, configurationRequired: listRes.ExitCode == 0);
                    LastOperationKind = VerificationOperationKind.VerificationResults;
                    LastVerificationSummary = $"[VerificationResults] {statusWord} ({sw.ElapsedMilliseconds}ms)";
                    _statusLineText.Text = LastVerificationSummary;
                    _outputBox.Text = $"[VerificationResults] {utavoExe}\n[{statusWord}]\n\nNo registered UTAVO project matched {capturedDir}.\n\n{CombineOutput(listRes)}";
                    return;
                }
                projectId = project.ProjectId;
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
        string? utavoExe = _pinnedUtavoExe ?? UtavoProvider.ResolveUtavoExecutable();
        if (string.IsNullOrWhiteSpace(utavoExe) || !File.Exists(utavoExe))
        {
            _pinnedUtavoExe = null;
            _statusLineText.Text = "UTAVO executable not found.";
            _outputBox.Text = "utavo.exe was not found on PATH or Scoop shims.";
            return null;
        }
        _pinnedUtavoExe = utavoExe;
        return utavoExe;
    }

    private long BeginUtavoRun(out CancellationToken ct, out string capturedDir)
    {
        long runSeq = Interlocked.Increment(ref _utavoRunSeq);
        CancellationTokenSource? prev = Interlocked.Exchange(ref _utavoCts, new CancellationTokenSource());
        try { prev?.Cancel(); prev?.Dispose(); } catch { }
        ct = _utavoCts?.Token ?? CancellationToken.None;
        capturedDir = _workingDirectory;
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
        if (_isRunning) return;
        string? utavoExe = _pinnedUtavoExe ?? UtavoProvider.ResolveUtavoExecutable();
        if (string.IsNullOrWhiteSpace(utavoExe) || !File.Exists(utavoExe))
        {
            _pinnedUtavoExe = null;
            _statusLineText.Text = "UTAVO executable not found.";
            _outputBox.Text = "utavo.exe was not found on PATH or Scoop shims.";
            return;
        }
        _pinnedUtavoExe = utavoExe;

        long runSeq = Interlocked.Increment(ref _utavoRunSeq);
        CancellationTokenSource? prev = Interlocked.Exchange(ref _utavoCts, new CancellationTokenSource());
        try { prev?.Cancel(); prev?.Dispose(); } catch { }
        CancellationToken ct = _utavoCts?.Token ?? CancellationToken.None;
        string capturedDir = _workingDirectory;

        SetRunning(true);
        var sw = Stopwatch.StartNew();
        _statusLineText.Text = $"Running [{operationKind}]: {displayCommand} ...";
        _outputBox.Text = $"[{operationKind}] {utavoExe}\n$ {displayCommand}\n(running...)\n";

        try
        {
            SubprocessResult res = await _runner.RunAsync(
                utavoExe,
                args,
                workingDirectory: capturedDir,
                timeout: TimeSpan.FromSeconds(25),
                cancellationToken: ct).ConfigureAwait(true);
            sw.Stop();

            // Drop stale output if project context changed or a newer run superseded this one
            if (runSeq != Volatile.Read(ref _utavoRunSeq) || ct.IsCancellationRequested)
                return;

            string combined = string.IsNullOrWhiteSpace(res.Stderr)
                ? (res.Stdout ?? string.Empty)
                : $"{res.Stdout}\n--- stderr ---\n{res.Stderr}";
            if (combined.Length > 32_768)
                combined = combined[..32_768] + "\n... (output truncated at 32 KB)";

            string statusWord = FormatOutcomeLabel(operationKind, res.ExitCode, res.TimedOut);
            LastOperationKind = operationKind;
            LastVerificationSummary = $"[{operationKind}] {displayCommand}: {statusWord} in {sw.ElapsedMilliseconds}ms";
            _statusLineText.Text = LastVerificationSummary;
            _outputBox.Text = $"[{operationKind}] {utavoExe}\n$ {displayCommand}\n[{statusWord} · {sw.ElapsedMilliseconds}ms]\n\n{combined.Trim()}";
        }
        catch (OperationCanceledException)
        {
            // Cancelled due to project switch or newer command; drop stale UI update
        }
        catch (Exception ex)
        {
            if (runSeq != Volatile.Read(ref _utavoRunSeq)) return;
            sw.Stop();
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
