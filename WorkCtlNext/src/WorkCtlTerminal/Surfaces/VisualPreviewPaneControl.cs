using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Workspaces;

namespace WorkCtlTerminal.Surfaces;

/// <summary>
/// Native Quiet Graphite Visual Preview pane backed strictly by VisualPreviewService.
/// Supports bounded PNG/JPEG/BMP/GIF images (Fit, Actual Size, Zoom) and scrollable
/// read-only plain text / Markdown / JSON / CSV / test artifacts. Never embeds active HTML/SVG/JS.
/// </summary>
public sealed class VisualPreviewPaneControl : UserControl
{
    private readonly VisualPreviewService _previewService = new();
    private readonly TextBlock _titleText;
    private readonly TextBlock _metaText;
    private readonly TextBlock _stateText;
    private readonly ScrollViewer _imageScroller;
    private readonly Image _imageControl;
    private readonly ScaleTransform _imageScale = new(1.0, 1.0);
    private readonly TextBox _textPreview;
    private readonly ScrollViewer _serviceEndpointScroller;
    private readonly StackPanel _serviceEndpointPanel;
    private readonly Button _btnFit;
    private readonly Button _btnActual;
    private readonly Button _btnZoomOut;
    private readonly Button _btnZoomIn;
    private readonly ISystemBrowserLauncher _browserLauncher = new ShellExecuteSystemBrowserLauncher();
    private ContextualServicePreviewModel? _currentServicePreview;
    private LoopbackApiInspectorSession? _apiInspector;

    private string? _currentPath;
    private string? _projectId;
    private string? _projectRoot;
    private string? _previewRunId;
    private string? _previewL4RunId;
    private long _contextGeneration;
    private long _activeSeq;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _serviceActionCts;
    private bool _fitMode = true;
    private double _zoom = 1.0;

    public string? CurrentFilePath => _currentPath;
    public string? PreviewProjectId => _projectId;
    public string? PreviewProjectRoot => _projectRoot;
    public string? PreviewRunId => _previewRunId;
    public string? PreviewL4RunId => _previewL4RunId;
    public long PreviewContextGeneration => _contextGeneration;
    public PreviewLifecycleState State { get; private set; } = PreviewLifecycleState.Requested;
    public string? LastError { get; private set; }
    public int? RenderedWidthPx { get; private set; }
    public int? RenderedHeightPx { get; private set; }
    public string? RenderedTextPreview => _textPreview.Visibility == Visibility.Visible ? _textPreview.Text : null;

    public VisualPreviewPaneControl()
    {
        var root = new Grid();
        root.SetResourceReference(Panel.BackgroundProperty, "SurfacePanelBrush");
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Compact header toolbar
        var header = new Border
        {
            Padding = new Thickness(10, 6, 10, 6),
            BorderThickness = new Thickness(0, 0, 0, 1)
        };
        header.SetResourceReference(Border.BackgroundProperty, "SurfaceNavBrush");
        header.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");

        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel { Orientation = Orientation.Vertical };
        _titleText = new TextBlock
        {
            Text = "Visual Preview",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _titleText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        _metaText = new TextBlock
        {
            Text = "Select an image or text file from Files or run wctl open preview <file>",
            FontSize = 10.5,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _metaText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        titleStack.Children.Add(_titleText);
        titleStack.Children.Add(_metaText);
        Grid.SetColumn(titleStack, 0);
        headerGrid.Children.Add(titleStack);

        var controls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _btnFit = MakeButton("Fit", () => { _fitMode = true; _zoom = 1.0; ApplyImageZoom(); });
        _btnActual = MakeButton("100%", () => { _fitMode = false; _zoom = 1.0; ApplyImageZoom(); });
        _btnZoomOut = MakeButton("−", () => { _fitMode = false; _zoom = Math.Max(0.25, _zoom - 0.25); ApplyImageZoom(); });
        _btnZoomIn = MakeButton("+", () => { _fitMode = false; _zoom = Math.Min(4.0, _zoom + 0.25); ApplyImageZoom(); });
        Button btnReload = MakeButton("Reload", () => { if (!string.IsNullOrWhiteSpace(_currentPath)) _ = LoadFileAsync(_currentPath, _projectId, _previewRunId); });
        controls.Children.Add(_btnFit);
        controls.Children.Add(_btnActual);
        controls.Children.Add(_btnZoomOut);
        controls.Children.Add(_btnZoomIn);
        controls.Children.Add(btnReload);
        Grid.SetColumn(controls, 1);
        headerGrid.Children.Add(controls);

        header.Child = headerGrid;
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        // Content host
        var contentHost = new Grid();
        Grid.SetRow(contentHost, 1);

        _stateText = new TextBlock
        {
            Text = "No file loaded.\nSupported: PNG, JPEG, BMP, GIF, plain text, Markdown, JSON, CSV, logs.\nActive HTML/SVG/JS and sensitive files are blocked by policy.",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(20)
        };
        _stateText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        _imageControl = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            LayoutTransform = _imageScale
        };
        RenderOptions.SetBitmapScalingMode(_imageControl, BitmapScalingMode.HighQuality);

        _imageScroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Visibility = Visibility.Collapsed,
            Padding = new Thickness(8),
            Content = _imageControl
        };

        _textPreview = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 12,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(12, 8, 12, 8),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Visibility = Visibility.Collapsed
        };
        _textPreview.SetResourceReference(Control.BackgroundProperty, "SurfaceTerminalBrush");
        _textPreview.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");

        _serviceEndpointPanel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Margin = new Thickness(14, 12, 14, 12)
        };
        _serviceEndpointScroller = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Visibility = Visibility.Collapsed,
            Content = _serviceEndpointPanel
        };

        contentHost.Children.Add(_imageScroller);
        contentHost.Children.Add(_textPreview);
        contentHost.Children.Add(_serviceEndpointScroller);
        contentHost.Children.Add(_stateText);
        root.Children.Add(contentHost);

        Content = root;
        SetImageControlsEnabled(false);
    }

    public PreviewTargetKind CurrentTargetKind { get; private set; } = PreviewTargetKind.StaticDocument;
    public ContextualServicePreviewModel? CurrentServicePreview => _currentServicePreview;

    /// <summary>
    /// Phase 4B.1: Displays a contextual service endpoint card inside the existing Preview pane.
    /// Zero WebView2, zero embedded browser, zero HTTP requests from WorkCtl.
    /// Explicit user-triggered system browser launch is strictly gated by the shared
    /// <see cref="IEndpointActionAuthority"/> and fails closed if fresh revalidation is missing.
    /// </summary>
    public void ShowServiceEndpointPreview(
        ContextualServicePreviewModel model,
        ISystemBrowserLauncher? launcherOverride = null,
        Func<ObservedDevelopmentService, bool>? revalidateOwnership = null,
        Func<ActionableEndpointIdentity, CancellationToken, Task<EndpointRevalidationContext>>? revalidateEndpointAsync = null,
        IEndpointActionAuthority? actionAuthority = null)
    {
        CancelPendingLoad();
        _currentPath = null;
        _currentServicePreview = model ?? ContextualServicePreviewBuilder.BuildUnavailable("Unavailable Endpoint", "No service preview provided.");
        CurrentTargetKind = _currentServicePreview.TargetKind;
        State = PreviewLifecycleState.Rendered;
        LastError = null;

        _titleText.Text = _currentServicePreview.Title;
        _metaText.Text = $"{_currentServicePreview.StatusBadge} · {_currentServicePreview.Subtitle}";
        SetImageControlsEnabled(false);

        _imageScroller.Visibility = Visibility.Collapsed;
        _textPreview.Visibility = Visibility.Collapsed;
        _stateText.Visibility = Visibility.Collapsed;
        _serviceEndpointPanel.Children.Clear();

        var card = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(14, 12, 14, 12)
        };
        card.SetResourceReference(Border.BackgroundProperty, "SurfaceControlBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");

        var stack = new StackPanel();
        var heading = new TextBlock
        {
            Text = $"{_currentServicePreview.Title} — {_currentServicePreview.StatusBadge}",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6)
        };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        stack.Children.Add(heading);

        var epText = new TextBlock
        {
            Text = _currentServicePreview.EndpointDisplay,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        };
        epText.SetResourceReference(TextBlock.ForegroundProperty, "AccentInfoBrush");
        stack.Children.Add(epText);

        var summaryBlock = new TextBlock
        {
            Text = string.Join("\n", _currentServicePreview.SummaryLines),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        };
        summaryBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        stack.Children.Add(summaryBlock);

        var feedbackText = new TextBlock
        {
            Visibility = Visibility.Collapsed,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0)
        };
        feedbackText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        var actionRow = new WrapPanel { Orientation = Orientation.Horizontal };
        ISystemBrowserLauncher effectiveLauncher = launcherOverride ?? _browserLauncher;
        IEndpointActionAuthority effectiveAuthority = actionAuthority ?? DevelopmentServiceActionAuthority.Shared;
        ContextualServicePreviewModel capturedModel = _currentServicePreview;

        Button btnOpenBrowser = MakeButton("Open in System Browser", async () =>
        {
            BrowserLaunchDecision dec;
            bool launched;
            string? err;

            if (!ReferenceEquals(_currentServicePreview, capturedModel) ||
                capturedModel.TargetKind != PreviewTargetKind.ObservedOwnedEndpoint)
            {
                feedbackText.Text = "Cannot open in browser: preview is no longer active.";
                feedbackText.Visibility = Visibility.Visible;
                return;
            }

            if (revalidateEndpointAsync is not null)
            {
                var actionCts = new CancellationTokenSource();
                CancellationTokenSource? prevActionCts = Interlocked.Exchange(ref _serviceActionCts, actionCts);
                try { prevActionCts?.Cancel(); prevActionCts?.Dispose(); } catch { }

                (dec, launched, err) = await effectiveAuthority.TryExecuteBrowserLaunchAsync(
                    service: capturedModel.SourceService,
                    endpoint: capturedModel.SourceEndpoint,
                    expectedIdentity: capturedModel.EndpointIdentity,
                    explicitUserGesture: true,
                    revalidateAsync: revalidateEndpointAsync,
                    launcher: effectiveLauncher,
                    wildcardMappingVerified: false,
                    routeName: "preview_pane",
                    cancellationToken: actionCts.Token,
                    isContextStillValid: () =>
                        !actionCts.IsCancellationRequested &&
                        ReferenceEquals(_serviceActionCts, actionCts) &&
                        ReferenceEquals(_currentServicePreview, capturedModel) &&
                        _currentServicePreview?.TargetKind == PreviewTargetKind.ObservedOwnedEndpoint).ConfigureAwait(true);

                if (!ReferenceEquals(_currentServicePreview, capturedModel))
                    return;
            }
            else
            {
                // P1: Fail closed through shared authority when no fresh authoritative async revalidator
                // was supplied (legacy boolean revalidateOwnership is presentation-only and never launches).
                dec = effectiveAuthority.TryExecuteBrowserLaunch(
                    new EndpointActionRequest(
                        Service: capturedModel.SourceService,
                        Endpoint: capturedModel.SourceEndpoint,
                        ExpectedIdentity: capturedModel.EndpointIdentity,
                        ExplicitUserGesture: true,
                        RevalidateOwnership: null,
                        RouteName: "preview_pane"),
                    effectiveLauncher,
                    out launched,
                    out err);
            }

            feedbackText.Text = launched && dec.Allowed
                ? $"Opened in system browser: {dec.SanitizedUri?.AbsoluteUri}"
                : (err ?? dec.UserMessage);
            feedbackText.Visibility = Visibility.Visible;
        });
        bool hasRevalidator = revalidateEndpointAsync is not null;
        btnOpenBrowser.IsEnabled = _currentServicePreview.CanOpenInBrowser && hasRevalidator;
        if (!btnOpenBrowser.IsEnabled)
        {
            btnOpenBrowser.ToolTip = !hasRevalidator
                ? "Fresh ownership revalidation is not configured for this preview."
                : _currentServicePreview.BrowserOpenDeniedReason;
        }
        actionRow.Children.Add(btnOpenBrowser);

        if (_currentServicePreview.TargetKind == PreviewTargetKind.ObservedOwnedEndpoint &&
            !string.IsNullOrWhiteSpace(_currentServicePreview.EndpointDisplay))
        {
            actionRow.Children.Add(MakeButton("Copy Verified Endpoint", () =>
            {
                try
                {
                    Clipboard.SetText(_currentServicePreview.EndpointDisplay);
                    feedbackText.Text = $"Copied verified endpoint: {_currentServicePreview.EndpointDisplay}";
                    feedbackText.Visibility = Visibility.Visible;
                }
                catch
                {
                    feedbackText.Text = "Could not copy endpoint to clipboard.";
                    feedbackText.Visibility = Visibility.Visible;
                }
            }));
        }

        stack.Children.Add(actionRow);
        stack.Children.Add(feedbackText);
        card.Child = stack;
        _serviceEndpointPanel.Children.Add(card);

        // Phase F1 / 4C: Compact contextual Loopback API Inspector (HTTP-only, explicit user action, zero auto-requests)
        if (_currentServicePreview.TargetKind == PreviewTargetKind.ObservedOwnedEndpoint)
        {
            _serviceEndpointPanel.Children.Add(BuildLoopbackApiInspectorCard(
                capturedModel,
                revalidateEndpointAsync,
                effectiveAuthority));
        }

        _serviceEndpointScroller.Visibility = Visibility.Visible;
    }

    private Border BuildLoopbackApiInspectorCard(
        ContextualServicePreviewModel capturedModel,
        Func<ActionableEndpointIdentity, CancellationToken, Task<EndpointRevalidationContext>>? revalidateEndpointAsync,
        IEndpointActionAuthority effectiveAuthority)
    {
        var inspectorCard = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 10, 0, 0)
        };
        inspectorCard.SetResourceReference(Border.BackgroundProperty, "SurfaceControlBrush");
        inspectorCard.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");

        var rootStack = new StackPanel();
        var title = new TextBlock
        {
            Text = "Local API Inspector (Explicit Request Only)",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 6)
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        rootStack.Children.Add(title);

        var requestRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        requestRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        requestRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        requestRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        requestRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var methodBox = new ComboBox
        {
            Width = 74,
            FontSize = 11,
            SelectedIndex = 0,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        methodBox.Items.Add("GET");
        methodBox.Items.Add("HEAD");
        Grid.SetColumn(methodBox, 0);
        requestRow.Children.Add(methodBox);

        var pathBox = new TextBox
        {
            Text = "/",
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11.5,
            Margin = new Thickness(6, 0, 6, 0),
            Padding = new Thickness(6, 3, 6, 3),
            VerticalContentAlignment = VerticalAlignment.Center,
            ToolTip = "Relative API path and optional query string (e.g. /health or /api/items?limit=10)"
        };
        pathBox.SetResourceReference(Control.BackgroundProperty, "SurfaceTerminalBrush");
        pathBox.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
        pathBox.SetResourceReference(Control.BorderBrushProperty, "BorderSubtleBrush");
        Grid.SetColumn(pathBox, 1);
        requestRow.Children.Add(pathBox);

        var statusLine = new TextBlock
        {
            Text = revalidateEndpointAsync is null
                ? "Endpoint ownership verification is not available for this preview."
                : "Ready. Select GET or HEAD and click Inspect to send a bounded local request.",
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6)
        };
        statusLine.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        var headersBox = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11,
            MaxHeight = 110,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 0, 0, 6),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Visibility = Visibility.Collapsed
        };
        headersBox.SetResourceReference(Control.BackgroundProperty, "SurfaceTerminalBrush");
        headersBox.SetResourceReference(Control.ForegroundProperty, "TextSecondaryBrush");
        headersBox.SetResourceReference(Control.BorderBrushProperty, "BorderSubtleBrush");

        var bodyBox = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11.5,
            MaxHeight = 260,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 6, 8, 6),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Visibility = Visibility.Collapsed
        };
        bodyBox.SetResourceReference(Control.BackgroundProperty, "SurfaceTerminalBrush");
        bodyBox.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
        bodyBox.SetResourceReference(Control.BorderBrushProperty, "BorderSubtleBrush");

        _apiInspector?.Dispose();
        _apiInspector = new LoopbackApiInspectorSession(effectiveAuthority);
        LoopbackApiInspectorSession capturedSession = _apiInspector;
        long activeCardRequestToken = 0;

        Button? btnCancel = null;
        btnCancel = MakeButton("Cancel", () =>
        {
            activeCardRequestToken++;
            capturedSession.CancelActive();
            statusLine.Text = "Cancelling request...";
            btnCancel!.IsEnabled = false;
        });
        btnCancel.IsEnabled = false;

        Button btnInspect = MakeButton("Inspect", async () =>
        {
            if (!ReferenceEquals(_currentServicePreview, capturedModel) ||
                !ReferenceEquals(_apiInspector, capturedSession))
            {
                statusLine.Text = "Endpoint preview is no longer active.";
                headersBox.Visibility = Visibility.Collapsed;
                bodyBox.Visibility = Visibility.Collapsed;
                return;
            }

            long myToken = ++activeCardRequestToken;
            LoopbackApiMethod method = string.Equals(methodBox.SelectedItem as string, "HEAD", StringComparison.OrdinalIgnoreCase)
                ? LoopbackApiMethod.Head
                : LoopbackApiMethod.Get;

            btnCancel.IsEnabled = true;
            statusLine.Text = $"Sending {method.ToString().ToUpperInvariant()} {pathBox.Text}...";
            headersBox.Visibility = Visibility.Collapsed;
            bodyBox.Visibility = Visibility.Collapsed;

            LoopbackApiResponse resp = await capturedSession.ExecuteAsync(
                new LoopbackApiRequest(
                    Service: capturedModel.SourceService,
                    Endpoint: capturedModel.SourceEndpoint,
                    ExpectedIdentity: capturedModel.EndpointIdentity,
                    Method: method,
                    RelativeTarget: pathBox.Text,
                    ExplicitUserGesture: true,
                    WindowOrWorkspaceId: capturedModel.EndpointIdentity?.WorkspaceId ?? capturedModel.SourceService?.WorkspaceId,
                    PreviewPaneId: capturedModel.SourceService?.PaneId),
                revalidateEndpointAsync).ConfigureAwait(true);

            if (!ReferenceEquals(_currentServicePreview, capturedModel) ||
                !ReferenceEquals(_apiInspector, capturedSession) ||
                activeCardRequestToken != myToken ||
                resp.Outcome == LoopbackApiOutcome.ContextInvalidated)
            {
                return;
            }

            btnCancel.IsEnabled = false;
            statusLine.Text = $"{resp.UserMessage} ({resp.Timing.TotalMs:0.#} ms)";

            if (resp.Headers.Count > 0)
            {
                headersBox.Text = string.Join("\n", resp.Headers.Select(h => $"{h.Name}: {h.Value}"));
                headersBox.Visibility = Visibility.Visible;
            }
            if (!string.IsNullOrEmpty(resp.RenderedBodyText))
            {
                bodyBox.Text = resp.RenderedBodyText;
                bodyBox.Visibility = Visibility.Visible;
            }
        });
        btnInspect.IsEnabled = revalidateEndpointAsync is not null;

        Grid.SetColumn(btnInspect, 2);
        Grid.SetColumn(btnCancel, 3);
        requestRow.Children.Add(btnInspect);
        requestRow.Children.Add(btnCancel);

        rootStack.Children.Add(requestRow);
        rootStack.Children.Add(statusLine);
        rootStack.Children.Add(headersBox);
        rootStack.Children.Add(bodyBox);
        inspectorCard.Child = rootStack;
        return inspectorCard;
    }

    private static Button MakeButton(string text, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(4, 0, 0, 0),
            FontSize = 11,
            BorderThickness = new Thickness(1)
        };
        btn.SetResourceReference(Control.BackgroundProperty, "SurfaceControlBrush");
        btn.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
        btn.SetResourceReference(Control.BorderBrushProperty, "BorderSubtleBrush");
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void SetImageControlsEnabled(bool enabled)
    {
        _btnFit.IsEnabled = enabled;
        _btnActual.IsEnabled = enabled;
        _btnZoomOut.IsEnabled = enabled;
        _btnZoomIn.IsEnabled = enabled;
    }

    private void ApplyImageZoom()
    {
        if (_fitMode)
        {
            _imageControl.Stretch = Stretch.Uniform;
            _imageScale.ScaleX = 1.0;
            _imageScale.ScaleY = 1.0;
        }
        else
        {
            _imageControl.Stretch = Stretch.None;
            _imageScale.ScaleX = _zoom;
            _imageScale.ScaleY = _zoom;
        }
    }

    public void CancelPendingLoad()
    {
        Interlocked.Increment(ref _activeSeq);
        CancellationTokenSource? prevCts = Interlocked.Exchange(ref _loadCts, null);
        try { prevCts?.Cancel(); prevCts?.Dispose(); } catch { }
        CancelPendingServiceAction();
        if (State is PreviewLifecycleState.Requested or PreviewLifecycleState.Validating or PreviewLifecycleState.Loading)
            State = PreviewLifecycleState.Cancelled;
    }

    private void CancelPendingServiceAction()
    {
        CancellationTokenSource? prevAction = Interlocked.Exchange(ref _serviceActionCts, null);
        try { prevAction?.Cancel(); prevAction?.Dispose(); } catch { }
        LoopbackApiInspectorSession? prevInspector = Interlocked.Exchange(ref _apiInspector, null);
        try { prevInspector?.Dispose(); } catch { }
    }

    public Task LoadFileAsync(
        string filePath,
        string? projectId = null,
        string? runId = null,
        string? projectRoot = null,
        string? l4RunId = null,
        long contextGeneration = 0)
        => LoadCoreAsync(filePath, preloaded: null, projectId: projectId, runId: runId, projectRoot: projectRoot, l4RunId: l4RunId, contextGeneration: contextGeneration);

    public Task LoadPreloadedAsync(
        VisualPreviewResult preloaded,
        string? projectId = null,
        string? runId = null,
        string? projectRoot = null,
        string? l4RunId = null,
        long contextGeneration = 0)
        => LoadCoreAsync(preloaded.FilePath, preloaded: preloaded, projectId: projectId, runId: runId, projectRoot: projectRoot, l4RunId: l4RunId, contextGeneration: contextGeneration);

    /// <summary>
    /// F-01/F-02: Clears stale preview content when a FollowWorkspace preview pane's workspace switches
    /// to a different project so Project A artifacts are never displayed under Project B identity.
    /// </summary>
    /// <summary>
    /// Phase 4B.1: Immediately invalidates a contextual service endpoint preview when the
    /// exact service or listening endpoint becomes unavailable, exits, or changes ownership.
    /// </summary>
    public void InvalidateServiceEndpointPreview(string reason)
    {
        CancelPendingServiceAction();
        if (_currentServicePreview is null)
            return;

        string title = _currentServicePreview.Title;
        ObservedDevelopmentService? svc = _currentServicePreview.SourceService;
        ObservedServiceEndpoint? ep = _currentServicePreview.SourceEndpoint;
        ShowServiceEndpointPreview(
            ContextualServicePreviewBuilder.BuildUnavailable(title, reason, svc, ep));
    }

    public void ClearForProjectContextChange(string? newProjectId, string? newProjectRoot, long contextGeneration)
    {
        CancelPendingLoad();
        _currentPath = null;
        _currentServicePreview = null;
        _serviceEndpointPanel.Children.Clear();
        _serviceEndpointScroller.Visibility = Visibility.Collapsed;
        _projectId = newProjectId;
        _projectRoot = newProjectRoot;
        _previewRunId = null;
        _previewL4RunId = null;
        _contextGeneration = contextGeneration;
        LastError = null;
        RenderedWidthPx = null;
        RenderedHeightPx = null;
        State = PreviewLifecycleState.Requested;
        _titleText.Text = "Visual Preview";
        _metaText.Text = string.IsNullOrWhiteSpace(newProjectId)
            ? "No artifact selected"
            : $"Project: {newProjectId} · Select a file or verification artifact to preview";
        _stateText.Text = "Context switched. Select an artifact from the active project.";
        _stateText.Visibility = Visibility.Visible;
        _imageScroller.Visibility = Visibility.Collapsed;
        _textPreview.Visibility = Visibility.Collapsed;
        _serviceEndpointScroller.Visibility = Visibility.Collapsed;
        _currentServicePreview = null;
        CurrentTargetKind = PreviewTargetKind.StaticDocument;
        SetImageControlsEnabled(false);
    }

    private async Task LoadCoreAsync(
        string filePath,
        VisualPreviewResult? preloaded,
        string? projectId,
        string? runId,
        string? projectRoot,
        string? l4RunId,
        long contextGeneration)
    {
        CancelPendingServiceAction();
        _currentPath = filePath;
        _currentServicePreview = null;
        _serviceEndpointScroller.Visibility = Visibility.Collapsed;
        CurrentTargetKind = VisualPreviewService.ClassifyFileTargetKind(filePath, runId);
        _projectId = string.IsNullOrWhiteSpace(projectId) ? null : projectId.Trim();
        _projectRoot = string.IsNullOrWhiteSpace(projectRoot) ? null : projectRoot.Trim();
        _previewRunId = string.IsNullOrWhiteSpace(runId) ? null : runId.Trim();
        _previewL4RunId = string.IsNullOrWhiteSpace(l4RunId) ? null : l4RunId.Trim();
        _contextGeneration = contextGeneration;
        LastError = null;
        RenderedWidthPx = null;
        RenderedHeightPx = null;
        State = PreviewLifecycleState.Requested;

        // R8.1E.1 F-06: When loading run-bound verification evidence, enforce strict EvidencePreviewOwnership
        // (project, root, consolidated run, L4 run, generation, and run membership). Fail closed to "Evidence unavailable".
        if (!string.IsNullOrWhiteSpace(_previewRunId) || !string.IsNullOrWhiteSpace(_previewL4RunId))
        {
            var binding = new EvidencePreviewBinding(_projectId, _projectRoot, _previewRunId, _previewL4RunId, _contextGeneration, _currentPath);
            EvidencePreviewResolution owned = EvidencePreviewOwnership.ResolveForDisplay(
                binding,
                activeProjectId: _projectId,
                activeContextGeneration: _contextGeneration,
                activeProjectRoot: _projectRoot);
            if (!owned.Available)
            {
                _currentPath = null;
                LastError = owned.RejectionReason ?? "Evidence unavailable";
                State = PreviewLifecycleState.Failed;
                _titleText.Text = "Visual Preview";
                _metaText.Text = "Evidence unavailable";
                _stateText.Text = $"Evidence unavailable ({LastError}).";
                _stateText.Visibility = Visibility.Visible;
                _imageScroller.Visibility = Visibility.Collapsed;
                _textPreview.Visibility = Visibility.Collapsed;
                SetImageControlsEnabled(false);
                return;
            }
            filePath = owned.ResolvedPath ?? filePath;
            _currentPath = filePath;
        }

        CancellationTokenSource nextCts = new();
        CancellationTokenSource? prevCts = Interlocked.Exchange(ref _loadCts, nextCts);
        try { prevCts?.Cancel(); prevCts?.Dispose(); } catch { }
        CancellationToken ct = nextCts.Token;

        string projSuffix = string.IsNullOrWhiteSpace(_projectId) ? string.Empty : $" · proj={_projectId}";
        string runSuffix = string.IsNullOrWhiteSpace(_previewRunId) ? string.Empty : $" · run={_previewRunId}";
        string l4Suffix = string.IsNullOrWhiteSpace(_previewL4RunId) ? string.Empty : $" · l4={_previewL4RunId}";
        _titleText.Text = Path.GetFileName(filePath);
        _metaText.Text = $"Validating preview...{projSuffix}{runSuffix}{l4Suffix}";
        _stateText.Text = "Loading...";
        _stateText.Visibility = Visibility.Visible;
        _imageScroller.Visibility = Visibility.Collapsed;
        _textPreview.Visibility = Visibility.Collapsed;
        SetImageControlsEnabled(false);

        long seq = _previewService.BeginRequest();
        _activeSeq = seq;
        State = preloaded is null ? PreviewLifecycleState.Validating : PreviewLifecycleState.Loading;

        if (preloaded is null && !File.Exists(filePath))
        {
            State = PreviewLifecycleState.Failed;
            LastError = $"Target file no longer exists on disk: {filePath}";
            _metaText.Text = $"Missing file · Recovery needed{runSuffix}";
            _stateText.Text = $"Preview target is missing.\n{filePath}\n\nRestore or recreate the file and click Reload, or select another file from Files.";
            _stateText.Visibility = Visibility.Visible;
            return;
        }

        try
        {
            VisualPreviewResult result = preloaded is not null
                ? preloaded
                : await Task.Run(() => _previewService.LoadPreview(filePath, seq, ct), ct).ConfigureAwait(true);

            if (ct.IsCancellationRequested || result.IsStale || _activeSeq != seq)
            {
                if (_activeSeq == seq) State = PreviewLifecycleState.Cancelled;
                return;
            }

            if (!result.Succeeded)
            {
                State = PreviewLifecycleState.Failed;
                LastError = result.ErrorMessage ?? "Preview unavailable.";
                _metaText.Text = $"Failed · {result.Kind} · {LastError}{runSuffix}";
                _stateText.Text = LastError;
                _stateText.Visibility = Visibility.Visible;
                return;
            }

            if (result.Kind == PreviewKind.RasterImage)
            {
                State = PreviewLifecycleState.Loading;
                if (result.ImageBytes is null || result.ImageBytes.Length == 0)
                {
                    State = PreviewLifecycleState.Failed;
                    LastError = "Validated image buffer was empty.";
                    _metaText.Text = $"Failed · Image decode error{runSuffix}";
                    _stateText.Text = LastError;
                    _stateText.Visibility = Visibility.Visible;
                    return;
                }

                byte[] exactBytes = result.ImageBytes;
                // Decode bounded raster image off the UI thread and Freeze() for safe WPF UI thread handoff.
                (BitmapImage? bmp, string? decodeErr) = await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        using var ms = new MemoryStream(exactBytes, writable: false);
                        var image = new BitmapImage();
                        image.BeginInit();
                        image.CacheOption = BitmapCacheOption.OnLoad;
                        image.StreamSource = ms;
                        image.EndInit();
                        image.Freeze();
                        return (image, (string?)null);
                    }
                    catch (Exception ex)
                    {
                        return ((BitmapImage?)null, ex.Message);
                    }
                }, ct).ConfigureAwait(true);

                if (ct.IsCancellationRequested || _activeSeq != seq)
                {
                    if (_activeSeq == seq) State = PreviewLifecycleState.Cancelled;
                    return;
                }

                if (bmp is null)
                {
                    State = PreviewLifecycleState.Failed;
                    LastError = decodeErr ?? "Could not decode image.";
                    _metaText.Text = $"Failed · Image decode error{runSuffix}";
                    _stateText.Text = $"Could not decode image: {LastError}";
                    _stateText.Visibility = Visibility.Visible;
                    return;
                }

                _imageControl.Source = bmp;
                _fitMode = true;
                _zoom = 1.0;
                ApplyImageZoom();

                RenderedWidthPx = bmp.PixelWidth;
                RenderedHeightPx = bmp.PixelHeight;
                State = PreviewLifecycleState.Rendered;
                _metaText.Text = $"Rendered · Image · {bmp.PixelWidth}×{bmp.PixelHeight} px · {FormatBytes(result.FileSizeBytes)}" +
                    (string.IsNullOrWhiteSpace(projectId) ? "" : $" · {projectId}") + runSuffix;
                _stateText.Visibility = Visibility.Collapsed;
                _textPreview.Visibility = Visibility.Collapsed;
                _imageScroller.Visibility = Visibility.Visible;
                SetImageControlsEnabled(true);
                return;
            }

            if (result.Kind is PreviewKind.PlainText or PreviewKind.Markdown or PreviewKind.Json or PreviewKind.Csv)
            {
                _textPreview.Text = result.TextContent ?? string.Empty;
                State = PreviewLifecycleState.Rendered;
                _metaText.Text = $"Rendered · {result.Kind} · {FormatBytes(result.FileSizeBytes)}" +
                    (result.Truncated ? " · Truncated to 64 KB" : "") +
                    (string.IsNullOrWhiteSpace(projectId) ? "" : $" · {projectId}") + runSuffix;
                _stateText.Visibility = Visibility.Collapsed;
                _imageScroller.Visibility = Visibility.Collapsed;
                _textPreview.Visibility = Visibility.Visible;
                SetImageControlsEnabled(false);
            }
        }
        catch (OperationCanceledException)
        {
            if (_activeSeq == seq)
                State = PreviewLifecycleState.Cancelled;
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F2} MB";
    }
}
