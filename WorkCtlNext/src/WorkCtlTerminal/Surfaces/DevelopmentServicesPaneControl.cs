using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using WorkCtlNext.Intelligence;

namespace WorkCtlTerminal.Surfaces;

/// <summary>
/// Phase 4B Stage B2: Lightweight, read-only Quiet Graphite Development Services surface.
/// Uses semantic theme tokens exclusively (no hardcoded colors).
/// Displays observed terminal-owned development services and static declared hints distinctly,
/// tucks technical process identity behind Details, never displays raw command lines or secrets,
/// and provides zero start/stop/restart/kill lifecycle mutation controls.
/// </summary>
public sealed class DevelopmentServicesPaneControl : UserControl
{
    private readonly TextBlock _headlineText;
    private readonly TextBlock _subheadlineText;
    private readonly TextBlock _statusBanner;
    private readonly StackPanel _listHost;
    private readonly ISystemBrowserLauncher _browserLauncher;
    private readonly IEndpointActionAuthority _actionAuthority;

    private DevelopmentServiceSurfaceModel _currentModel = DevelopmentServiceSurfacePresenter.BuildSurfaceModel(null);
    private Func<ObservedDevelopmentService, bool>? _revalidateOwnership;
    private Func<ActionableEndpointIdentity, CancellationToken, Task<EndpointRevalidationContext>>? _revalidateEndpointAsync;
    private CancellationTokenSource? _actionCts;

    public event Action? RefreshRequested;
    public event Action<string>? FocusTerminalPaneRequested;
    public event Action<string>? RevealComponentRootRequested;
    public event Action<ContextualServicePreviewModel>? PreviewServiceRequested;
    public event Action<string>? StatusMessagePublished;

    public DevelopmentServiceSurfaceModel CurrentModel => _currentModel;

    public DevelopmentServicesPaneControl(
        ISystemBrowserLauncher? browserLauncher = null,
        IEndpointActionAuthority? actionAuthority = null)
    {
        _browserLauncher = browserLauncher ?? new ShellExecuteSystemBrowserLauncher();
        _actionAuthority = actionAuthority ?? DevelopmentServiceActionAuthority.Shared;

        var root = new Grid();
        root.SetResourceReference(Panel.BackgroundProperty, "SurfacePanelBrush");
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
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
        _headlineText = new TextBlock
        {
            Text = "Development Services",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _headlineText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        _subheadlineText = new TextBlock
        {
            Text = "Read-only observation of terminal-owned services (zero HTTP probes).",
            FontSize = 10.5,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _subheadlineText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        titleStack.Children.Add(_headlineText);
        titleStack.Children.Add(_subheadlineText);
        Grid.SetColumn(titleStack, 0);
        headerGrid.Children.Add(titleStack);

        Button btnRefresh = MakeActionButton("Refresh", () => RefreshRequested?.Invoke());
        btnRefresh.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(btnRefresh, 1);
        headerGrid.Children.Add(btnRefresh);

        header.Child = headerGrid;
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        // Transient feedback banner
        _statusBanner = new TextBlock
        {
            Visibility = Visibility.Collapsed,
            FontSize = 11,
            Padding = new Thickness(10, 5, 10, 5),
            TextWrapping = TextWrapping.Wrap
        };
        _statusBanner.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        Grid.SetRow(_statusBanner, 1);
        root.Children.Add(_statusBanner);

        // Scrollable card list
        _listHost = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Margin = new Thickness(10, 8, 10, 10)
        };

        var scroller = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _listHost
        };
        Grid.SetRow(scroller, 2);
        root.Children.Add(scroller);

        Content = root;
        RenderModel(_currentModel);
    }

    public void ConfigureOwnershipRevalidator(Func<ObservedDevelopmentService, bool>? revalidator)
    {
        _revalidateOwnership = revalidator;
    }

    public void ConfigureEndpointRevalidator(
        Func<ActionableEndpointIdentity, CancellationToken, Task<EndpointRevalidationContext>>? revalidatorAsync)
    {
        _revalidateEndpointAsync = revalidatorAsync;
    }

    public void DisposeLifecycle()
    {
        CancellationTokenSource? cts = Interlocked.Exchange(ref _actionCts, null);
        try { cts?.Cancel(); cts?.Dispose(); } catch { }
        _revalidateEndpointAsync = null;
        _revalidateOwnership = null;
    }

    public void ShowLoading()
    {
        RenderModel(DevelopmentServiceSurfacePresenter.BuildSurfaceModel(null, isLoading: true));
    }

    public void UpdateSnapshot(SessionDevelopmentServiceSnapshot? snapshot, string? sessionDisplayName = null)
    {
        RenderModel(DevelopmentServiceSurfacePresenter.BuildSurfaceModel(snapshot, isLoading: false, sessionDisplayName: sessionDisplayName));
    }

    public void UpdateWorkspaceSnapshots(
        IReadOnlyList<(string SessionLabel, SessionDevelopmentServiceSnapshot? Snapshot)> sessionSnapshots,
        string workspaceLabel,
        bool isCachedFallback = false)
    {
        RenderModel(DevelopmentServiceSurfacePresenter.BuildWorkspaceSurfaceModel(
            sessionSnapshots,
            workspaceLabel,
            isLoading: false,
            isCachedFallback: isCachedFallback));
    }

    public void RenderModel(DevelopmentServiceSurfaceModel model)
    {
        _currentModel = model ?? DevelopmentServiceSurfacePresenter.BuildSurfaceModel(null);
        _headlineText.Text = _currentModel.Headline;
        _subheadlineText.Text = string.IsNullOrWhiteSpace(_currentModel.ObservationScopeLabel)
            ? _currentModel.Subheadline
            : $"{_currentModel.ObservationScopeLabel} · {_currentModel.Subheadline}";
        _listHost.Children.Clear();

        if (_currentModel.State is DevelopmentServiceSurfaceState.Empty or DevelopmentServiceSurfaceState.Loading or DevelopmentServiceSurfaceState.Unknown)
        {
            AddStateCard(_currentModel.Headline, _currentModel.Subheadline, "TextSecondaryBrush");
            return;
        }

        if (_currentModel.State == DevelopmentServiceSurfaceState.Error)
        {
            AddStateCard(_currentModel.Headline, _currentModel.ErrorMessage ?? _currentModel.Subheadline, "AccentWarningBrush");
        }

        if (_currentModel.LiveServices.Count > 0)
        {
            AddSectionHeader("Observed Services (Owned by Terminal)");
            foreach (DevelopmentServiceCardViewModel card in _currentModel.LiveServices)
            {
                _listHost.Children.Add(BuildServiceCard(card));
            }
        }

        if (_currentModel.DeclaredHints.Count > 0)
        {
            AddSectionHeader("Declared Service Hints (Static Config Only — Not Running)");
            foreach (DevelopmentServiceCardViewModel hint in _currentModel.DeclaredHints)
            {
                _listHost.Children.Add(BuildServiceCard(hint));
            }
        }
    }

    private void AddSectionHeader(string title)
    {
        var tb = new TextBlock
        {
            Text = title,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 4, 0, 6)
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _listHost.Children.Add(tb);
    }

    private void AddStateCard(string title, string detail, string accentBrushKey)
    {
        var border = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 4, 0, 8)
        };
        border.SetResourceReference(Border.BackgroundProperty, "SurfaceControlBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");

        var sp = new StackPanel();
        var t = new TextBlock { Text = title, FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4), TextWrapping = TextWrapping.Wrap };
        t.SetResourceReference(TextBlock.ForegroundProperty, accentBrushKey);
        var d = new TextBlock { Text = detail, FontSize = 11, TextWrapping = TextWrapping.Wrap };
        d.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        sp.Children.Add(t);
        sp.Children.Add(d);
        border.Child = sp;
        _listHost.Children.Add(border);
    }

    private UIElement BuildServiceCard(DevelopmentServiceCardViewModel card)
    {
        var border = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 8)
        };
        border.SetResourceReference(Border.BackgroundProperty, "SurfaceControlBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");

        var stack = new StackPanel();

        // Top row: Name + lifecycle badge
        var topGrid = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var nameText = new TextBlock
        {
            Text = card.DisplayName,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        nameText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        Grid.SetColumn(nameText, 0);
        topGrid.Children.Add(nameText);

        var badgeBorder = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(6, 1, 6, 1),
            Margin = new Thickness(8, 0, 0, 0)
        };
        badgeBorder.SetResourceReference(Border.BackgroundProperty, "SurfaceNavBrush");
        badgeBorder.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");

        var badgeText = new TextBlock
        {
            Text = card.LifecycleBadgeText,
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold
        };
        string badgeBrush = card.LifecycleState switch
        {
            DevServiceLifecycleState.Running or DevServiceLifecycleState.Responding => "AccentSuccessBrush",
            DevServiceLifecycleState.Failed => "AccentErrorBrush",
            DevServiceLifecycleState.Starting => "AccentWarningBrush",
            _ => "TextMutedBrush"
        };
        badgeText.SetResourceReference(TextBlock.ForegroundProperty, badgeBrush);
        badgeBorder.Child = badgeText;
        Grid.SetColumn(badgeBorder, 1);
        topGrid.Children.Add(badgeBorder);
        stack.Children.Add(topGrid);

        // Metadata line: Component · Runtime · Owning session
        var metaText = new TextBlock
        {
            Text = $"{card.ComponentName} · {card.RuntimeLabel} · {card.OwningSessionLabel}",
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 3)
        };
        metaText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        stack.Children.Add(metaText);

        // Observed endpoint line
        var epText = new TextBlock
        {
            Text = $"Endpoint: {card.ObservedEndpointLabel}",
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6)
        };
        epText.SetResourceReference(TextBlock.ForegroundProperty, card.IsLiveObserved ? "TextPrimaryBrush" : "TextMutedBrush");
        stack.Children.Add(epText);

        // Read-only contextual action bar (zero start/stop/restart/kill controls)
        var actions = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };

        if (!string.IsNullOrWhiteSpace(card.PaneId))
        {
            actions.Children.Add(MakeActionButton("Focus Terminal", () => FocusTerminalPaneRequested?.Invoke(card.PaneId!)));
        }
        if (!string.IsNullOrWhiteSpace(card.ComponentRoot))
        {
            actions.Children.Add(MakeActionButton("Reveal Component", () => RevealComponentRootRequested?.Invoke(card.ComponentRoot!)));
        }
        if (card.CanCopyVerifiedEndpoint && !string.IsNullOrWhiteSpace(card.VerifiedEndpointDisplay))
        {
            actions.Children.Add(MakeActionButton("Copy Verified Endpoint", () =>
            {
                try
                {
                    Clipboard.SetText(card.VerifiedEndpointDisplay!);
                    PublishStatus($"Copied verified endpoint: {card.VerifiedEndpointDisplay}");
                }
                catch
                {
                    PublishStatus("Could not copy endpoint to clipboard.");
                }
            }));
        }

        actions.Children.Add(MakeActionButton("Preview", () =>
        {
            ContextualServicePreviewModel previewModel = card.IsLiveObserved && card.SourceService is not null
                ? ContextualServicePreviewBuilder.BuildFromObservedService(card.SourceService, card.PrimaryEndpoint, _revalidateOwnership)
                : card.SourceDeclaredHint is not null
                    ? ContextualServicePreviewBuilder.BuildFromDeclaredHint(card.SourceDeclaredHint)
                    : ContextualServicePreviewBuilder.BuildUnavailable(card.DisplayName, "No endpoint details available.");
            PreviewServiceRequested?.Invoke(previewModel);
        }));

        if (card.IsLiveObserved)
        {
            Button btnOpen = MakeActionButton("Open in Browser", () => TryOpenInSystemBrowser(card));
            btnOpen.IsEnabled = card.CanOpenInBrowser;
            if (!card.CanOpenInBrowser && !string.IsNullOrWhiteSpace(card.BrowserOpenDeniedReason))
                btnOpen.ToolTip = card.BrowserOpenDeniedReason;
            actions.Children.Add(btnOpen);
        }

        stack.Children.Add(actions);

        // Technical identity behind Details expander
        var detailsExpander = new Expander
        {
            Header = "Details",
            IsExpanded = false,
            FontSize = 11,
            Margin = new Thickness(0, 2, 0, 0)
        };
        detailsExpander.SetResourceReference(Control.ForegroundProperty, "TextMutedBrush");

        var detailsText = new TextBlock
        {
            Text = string.Join("\n", card.DetailLines),
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 10.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(8, 4, 4, 2)
        };
        detailsText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        detailsExpander.Content = detailsText;
        stack.Children.Add(detailsExpander);

        border.Child = stack;
        return border;
    }

    private async void TryOpenInSystemBrowser(DevelopmentServiceCardViewModel card)
    {
        if (_revalidateEndpointAsync is null)
        {
            // Fail closed through shared authority (zero launches when revalidator is missing)
            BrowserLaunchDecision denied = _actionAuthority.TryExecuteBrowserLaunch(
                new EndpointActionRequest(
                    Service: card.SourceService,
                    Endpoint: card.PrimaryEndpoint,
                    ExpectedIdentity: card.EndpointIdentity,
                    ExplicitUserGesture: true,
                    RevalidateOwnership: null,
                    RouteName: "services_pane"),
                _browserLauncher,
                out _,
                out _);
            PublishStatus(denied.UserMessage);
            return;
        }

        CancellationTokenSource nextCts = new();
        CancellationTokenSource? prevCts = Interlocked.Exchange(ref _actionCts, nextCts);
        try { prevCts?.Cancel(); prevCts?.Dispose(); } catch { }

        (BrowserLaunchDecision decision, bool launched, string? launchError) =
            await _actionAuthority.TryExecuteBrowserLaunchAsync(
                service: card.SourceService,
                endpoint: card.PrimaryEndpoint,
                expectedIdentity: card.EndpointIdentity,
                explicitUserGesture: true,
                revalidateAsync: _revalidateEndpointAsync,
                launcher: _browserLauncher,
                wildcardMappingVerified: false,
                routeName: "services_pane",
                cancellationToken: nextCts.Token,
                isContextStillValid: () => !nextCts.IsCancellationRequested && ReferenceEquals(_actionCts, nextCts)).ConfigureAwait(true);

        if (launched && decision.Allowed)
        {
            PublishStatus($"Opened verified loopback endpoint in system browser: {decision.SanitizedUri?.AbsoluteUri}");
        }
        else
        {
            PublishStatus(launchError ?? decision.UserMessage);
        }
    }

    private void PublishStatus(string message)
    {
        _statusBanner.Text = message;
        _statusBanner.Visibility = Visibility.Visible;
        StatusMessagePublished?.Invoke(message);
    }

    private static Button MakeActionButton(string label, Action onClick)
    {
        var btn = new Button
        {
            Content = label,
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(0, 0, 6, 4),
            FontSize = 11
        };
        btn.SetResourceReference(Control.BackgroundProperty, "SurfaceNavBrush");
        btn.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
        btn.SetResourceReference(Control.BorderBrushProperty, "BorderSubtleBrush");
        btn.Click += (_, _) => onClick();
        return btn;
    }
}
