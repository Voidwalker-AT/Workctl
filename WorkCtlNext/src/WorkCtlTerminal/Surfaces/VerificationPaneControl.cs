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
/// Displays owning project, authoritative ULVO runtime binding, and explicit on-demand UTAVO verification
/// commands (never auto-runs expensive or destructive actions).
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
    private readonly Button _btnRefreshUlvo;

    private string _workingDirectory;
    private string? _projectId;
    private bool _isRunning;
    private bool _initialRefreshStarted;
    private long _ulvoRefreshSeq;
    private CancellationTokenSource? _ulvoCts;

    public string? LastVerificationSummary { get; private set; }
    public string? ResolvedUlvoRuntimeSummary { get; private set; }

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
        _btnUtavoInfo = MakeButton("utavo info", () => _ = RunUtavoCommandAsync(["info"], "utavo info"));
        _btnUtavoDoctor = MakeButton("utavo doctor", () => _ = RunUtavoCommandAsync(["doctor"], "utavo doctor"));
        _btnUtavoInspect = MakeButton("utavo inspect", () => _ = RunUtavoCommandAsync(["inspect", _workingDirectory], $"utavo inspect \"{_workingDirectory}\""));
        _btnRefreshUlvo = MakeButton("Refresh ULVO", () => _ = RefreshUlvoRuntimeAsync());
        buttons.Children.Add(_btnUtavoInfo);
        buttons.Children.Add(_btnUtavoDoctor);
        buttons.Children.Add(_btnUtavoInspect);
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
        // Invalidate any in-flight ULVO probe for the prior project context
        Interlocked.Increment(ref _ulvoRefreshSeq);
        try { _ulvoCts?.Cancel(); } catch { }
    }

    private static Button MakeButton(string label, Action onClick)
    {
        var btn = new Button
        {
            Content = label,
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(0, 0, 6, 2),
            FontSize = 11,
            BorderThickness = new Thickness(1)
        };
        btn.SetResourceReference(Control.BackgroundProperty, "SurfaceControlBrush");
        btn.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
        btn.SetResourceReference(Control.BorderBrushProperty, "BorderSubtleBrush");
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void SetRunning(bool running)
    {
        _isRunning = running;
        _btnUtavoInfo.IsEnabled = !running;
        _btnUtavoDoctor.IsEnabled = !running;
        _btnUtavoInspect.IsEnabled = !running;
        _btnRefreshUlvo.IsEnabled = !running;
    }

    public async Task RefreshUlvoRuntimeAsync()
    {
        long seq = Interlocked.Increment(ref _ulvoRefreshSeq);
        CancellationTokenSource? prev = Interlocked.Exchange(ref _ulvoCts, new CancellationTokenSource());
        try { prev?.Cancel(); prev?.Dispose(); } catch { }
        CancellationToken ct = _ulvoCts?.Token ?? CancellationToken.None;

        try
        {
            UlvoStatusSummary status = await _ulvoProvider.GetStatusAsync(ct).ConfigureAwait(true);
            if (seq != Volatile.Read(ref _ulvoRefreshSeq) || ct.IsCancellationRequested)
                return;
            if (status.Status != ProviderStatus.Available)
            {
                ResolvedUlvoRuntimeSummary = $"ULVO {status.Status}";
                _ulvoRuntimeText.Text = $"ULVO Runtime Authority: {status.Status} ({status.Error?.Message ?? "unavailable"})";
                return;
            }

            string projSummary = !string.IsNullOrWhiteSpace(status.CurrentProject)
                ? $"Project: {status.CurrentProject}"
                : $"{status.RegisteredProjects} registered project(s)";
            ResolvedUlvoRuntimeSummary = $"ULVO {status.Version ?? "available"} · {projSummary}";
            _ulvoRuntimeText.Text = $"ULVO Runtime Authority: {ResolvedUlvoRuntimeSummary}";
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

    public async Task RunUtavoCommandAsync(IReadOnlyList<string> args, string displayCommand)
    {
        if (_isRunning) return;
        string? utavoExe = UtavoProvider.ResolveUtavoExecutable();
        if (string.IsNullOrWhiteSpace(utavoExe))
        {
            _statusLineText.Text = "UTAVO executable not found.";
            _outputBox.Text = "utavo.exe was not found on PATH or Scoop shims.";
            return;
        }

        SetRunning(true);
        var sw = Stopwatch.StartNew();
        _statusLineText.Text = $"Running: {displayCommand} ...";
        _outputBox.Text = $"$ {displayCommand}\n(running...)\n";

        try
        {
            SubprocessResult res = await _runner.RunAsync(
                utavoExe,
                args,
                workingDirectory: _workingDirectory,
                timeout: TimeSpan.FromSeconds(25),
                cancellationToken: CancellationToken.None).ConfigureAwait(true);
            sw.Stop();

            string combined = string.IsNullOrWhiteSpace(res.Stderr)
                ? (res.Stdout ?? string.Empty)
                : $"{res.Stdout}\n--- stderr ---\n{res.Stderr}";
            if (combined.Length > 32_768)
                combined = combined[..32_768] + "\n... (output truncated at 32 KB)";

            string statusWord = res.TimedOut ? "TIMED OUT" : (res.ExitCode == 0 ? "PASSED (exit 0)" : $"FAILED (exit {res.ExitCode})");
            LastVerificationSummary = $"{displayCommand}: {statusWord} in {sw.ElapsedMilliseconds}ms";
            _statusLineText.Text = LastVerificationSummary;
            _outputBox.Text = $"$ {displayCommand}\n[{statusWord} · {sw.ElapsedMilliseconds}ms]\n\n{combined.Trim()}";
        }
        catch (Exception ex)
        {
            sw.Stop();
            LastVerificationSummary = $"{displayCommand}: ERROR ({ex.Message})";
            _statusLineText.Text = LastVerificationSummary;
            _outputBox.Text = $"Error executing UTAVO: {ex.Message}";
        }
        finally
        {
            SetRunning(false);
        }
    }
}
