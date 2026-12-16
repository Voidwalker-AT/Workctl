using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using WorkCtlNext.Workspaces;

namespace WorkCtlTerminal.Workspaces;

/// <summary>
/// Native WPF recursive Grid + GridSplitter renderer for DynamicWorkspaceEngine.
/// Implements Quiet Graphite Contextual Chrome Emergence (0px chrome for a single default
/// terminal; compact 28px split header and one-level internal tab strip for split or
/// multi-tab workspaces) and preserves live IPaneRuntime controls across focus changes,
/// internal tab switches, splitter drags, and maximize/restore transitions.
/// </summary>
public sealed class WorkspaceViewportControl : Grid
{
    private sealed class GroupChromeHost
    {
        public required string GroupId { get; init; }
        public required int PaneIndex { get; set; }
        public required Border OuterBorder { get; init; }
        public required Border HeaderBorder { get; init; }
        public required StackPanel ActionsPanel { get; init; }
        public required StackPanel TabsPanel { get; init; }
        public required Button PaneMenuButton { get; init; }
        public required Button MaximizedPillButton { get; init; }
        public required ContentControl BodyHost { get; init; }
        public string? MountedPaneId { get; set; }
    }

    private double _laptopSplitRatio = 0.54;
    public double LaptopSplitRatio => _laptopSplitRatio;
    private readonly Dictionary<string, GroupChromeHost> _groupHosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ContentControl _bareSingleHost = new() { Focusable = false };
    private readonly HashSet<string> _lastVisiblePaneIds = new(StringComparer.OrdinalIgnoreCase);
    private StackPanel? _compactGroupSwitcherPanel;
    private ContextMenu? _activeAddTabMenu;
    private string? _lastStructureKey;
    private string? _bareMountedPaneId;

    public int StructuralRebuildCount { get; private set; }
    public bool IsAddTabMenuOpen => _activeAddTabMenu?.IsOpen == true;
    public Func<WorkspaceTabState, WorkspacePaneDescriptor, IPaneRuntime>? ResolvePaneRuntime { get; set; }
    public Func<string, IPaneRuntime?>? LookupPaneRuntime { get; set; }

    public event Action<string>? PaneFocused;
    public event Action<string, string>? InternalTabSelected;
    public event Action<string, WorkspacePaneType>? AddInternalTabRequested;
    public event Action<string, SplitOrientation>? SplitPaneRequested;
    public event Action<string>? ClosePaneRequested;
    public event Action<string>? ToggleMaximizeRequested;
    public event Action<string, double>? SplitRatioChanged;
    public event Action<string>? SplitEqualizeRequested;

    public WorkspaceViewportControl()
    {
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        SetResourceReference(BackgroundProperty, "SurfaceTerminalBrush");
    }

    public void SyncFromWorkspace(WorkspaceTabState? ws, bool focusActivePane = false)
    {
        if (ws is null)
        {
            ClearVisualTree();
            return;
        }

        bool isBareSingleTerminal = !ws.Root.IsSplit
            && string.IsNullOrWhiteSpace(ws.MaximizedPaneId)
            && ws.Root.TabGroup is { Tabs.Count: 1 } singleGroup
            && singleGroup.Tabs[0].PaneType == WorkspacePaneType.Terminal;

        bool isCompactSinglePane = !isBareSingleTerminal
            && string.IsNullOrWhiteSpace(ws.MaximizedPaneId)
            && ws.Root.IsSplit
            && ws.AdaptiveMode == WorkspaceAdaptiveMode.Compact;

        bool isLaptopCodingView = !isBareSingleTerminal
            && !isCompactSinglePane
            && string.IsNullOrWhiteSpace(ws.MaximizedPaneId)
            && ws.Root.IsSplit
            && ws.AdaptiveMode == WorkspaceAdaptiveMode.Laptop
            && (string.Equals(ws.PresetName, "CodingWorkspace", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ws.PresetName, "QuadWorkspace", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ws.PresetName, "Coding4Pane", StringComparison.OrdinalIgnoreCase));

        string structureKey = ComputeStructureKey(ws, isBareSingleTerminal, isCompactSinglePane, isLaptopCodingView);
        if (string.Equals(structureKey, _lastStructureKey, StringComparison.Ordinal))
        {
            if (isBareSingleTerminal)
            {
                MountBareSingleTerminal(ws, focusActivePane);
            }
            else
            {
                if (isCompactSinglePane)
                    RebuildCompactGroupSwitcher(ws, isLaptopMode: false);
                else if (isLaptopCodingView)
                    RebuildCompactGroupSwitcher(ws, isLaptopMode: true);
                UpdateGroupHostsInPlace(ws, focusActivePane);
            }
            return;
        }

        // Structural layout changed (split, close, maximize/restore, adaptive mode, or workspace switch):
        // Detach live pane visuals first so they are reused without recreating sessions.
        DetachMountedVisuals();
        Children.Clear();
        _groupHosts.Clear();
        _compactGroupSwitcherPanel = null;
        _bareMountedPaneId = null;
        _lastStructureKey = structureKey;
        StructuralRebuildCount++;

        if (isBareSingleTerminal)
        {
            Children.Add(_bareSingleHost);
            MountBareSingleTerminal(ws, focusActivePane);
            return;
        }

        if (!string.IsNullOrWhiteSpace(ws.MaximizedPaneId))
        {
            PaneTabGroup? maxGroup = DynamicWorkspaceEngine.EnumerateGroups(ws.Root)
                .FirstOrDefault(g => g.Tabs.Any(t => string.Equals(t.PaneId, ws.MaximizedPaneId, StringComparison.OrdinalIgnoreCase)));
            if (maxGroup is not null)
            {
                GroupChromeHost host = CreateGroupChromeHost(ws, maxGroup, paneIndex: 1, isMaximizedView: true);
                _groupHosts[maxGroup.GroupId] = host;
                Children.Add(host.OuterBorder);
                UpdateGroupHostsInPlace(ws, focusActivePane);
                return;
            }
        }

        if (isCompactSinglePane)
        {
            List<PaneTabGroup> allGroups = DynamicWorkspaceEngine.EnumerateGroups(ws.Root).ToList();
            PaneTabGroup activeGroup = allGroups.FirstOrDefault(g => string.Equals(g.GroupId, ws.ActiveGroupId, StringComparison.OrdinalIgnoreCase))
                ?? allGroups[0];
            int activeIdx = allGroups.IndexOf(activeGroup) + 1;

            var compactDock = new DockPanel { LastChildFill = true };
            var switcherBar = new Border
            {
                Height = 26,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(6, 0, 6, 0)
            };
            switcherBar.SetResourceReference(Border.BackgroundProperty, "SurfacePanelBrush");
            switcherBar.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");
            DockPanel.SetDock(switcherBar, Dock.Top);

            var switcherPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            _compactGroupSwitcherPanel = switcherPanel;
            switcherBar.Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = switcherPanel
            };
            AutomationProperties.SetName(switcherBar, "Compact Pane Switcher");

            GroupChromeHost host = CreateGroupChromeHost(ws, activeGroup, paneIndex: activeIdx, isMaximizedView: false);
            _groupHosts[activeGroup.GroupId] = host;

            compactDock.Children.Add(switcherBar);
            compactDock.Children.Add(host.OuterBorder);
            Children.Add(compactDock);

            RebuildCompactGroupSwitcher(ws, isLaptopMode: false);
            UpdateGroupHostsInPlace(ws, focusActivePane);
            return;
        }

        if (isLaptopCodingView)
        {
            List<PaneTabGroup> allGroups = DynamicWorkspaceEngine.EnumerateGroups(ws.Root).ToList();
            if (allGroups.Count >= 2)
            {
                // Primary left slot: Editor group (or first group). Secondary right slot: active non-editor group (defaults to Terminal).
                PaneTabGroup primaryGroup = allGroups.FirstOrDefault(g => g.Tabs.Any(t => t.PaneType == WorkspacePaneType.Editor)) ?? allGroups[0];
                PaneTabGroup secondaryGroup = allGroups.FirstOrDefault(g => !string.Equals(g.GroupId, primaryGroup.GroupId, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(g.GroupId, ws.ActiveGroupId, StringComparison.OrdinalIgnoreCase))
                    ?? allGroups.FirstOrDefault(g => !string.Equals(g.GroupId, primaryGroup.GroupId, StringComparison.OrdinalIgnoreCase)
                        && g.Tabs.Any(t => t.PaneType == WorkspacePaneType.Terminal))
                    ?? allGroups.First(g => !string.Equals(g.GroupId, primaryGroup.GroupId, StringComparison.OrdinalIgnoreCase));

                var laptopDock = new DockPanel { LastChildFill = true };
                var switcherBar = new Border
                {
                    Height = 26,
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(6, 0, 6, 0)
                };
                switcherBar.SetResourceReference(Border.BackgroundProperty, "SurfacePanelBrush");
                switcherBar.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");
                DockPanel.SetDock(switcherBar, Dock.Top);

                var switcherPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                _compactGroupSwitcherPanel = switcherPanel;
                switcherBar.Child = new ScrollViewer
                {
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    Content = switcherPanel
                };
                AutomationProperties.SetName(switcherBar, "Laptop Coding Role Switcher");

                var splitGrid = new Grid { SnapsToDevicePixels = true, UseLayoutRounding = true };
                double primaryRatio = Math.Clamp(_laptopSplitRatio, 0.25, 0.75);
                var colPrimary = new ColumnDefinition { Width = new GridLength(primaryRatio, GridUnitType.Star), MinWidth = WorkspaceLayoutLimits.MinPaneWidthPx };
                var colSplitter = new ColumnDefinition { Width = new GridLength(6) };
                var colSecondary = new ColumnDefinition { Width = new GridLength(1.0 - primaryRatio, GridUnitType.Star), MinWidth = WorkspaceLayoutLimits.MinPaneWidthPx };
                splitGrid.ColumnDefinitions.Add(colPrimary);
                splitGrid.ColumnDefinitions.Add(colSplitter);
                splitGrid.ColumnDefinitions.Add(colSecondary);

                GroupChromeHost primaryHost = CreateGroupChromeHost(ws, primaryGroup, paneIndex: allGroups.IndexOf(primaryGroup) + 1, isMaximizedView: false);
                GroupChromeHost secondaryHost = CreateGroupChromeHost(ws, secondaryGroup, paneIndex: allGroups.IndexOf(secondaryGroup) + 1, isMaximizedView: false);
                _groupHosts[primaryGroup.GroupId] = primaryHost;
                _groupHosts[secondaryGroup.GroupId] = secondaryHost;

                Grid.SetColumn(primaryHost.OuterBorder, 0);
                var laptopSplitter = new GridSplitter
                {
                    Width = 6,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch,
                    ResizeDirection = GridResizeDirection.Columns,
                    ResizeBehavior = GridResizeBehavior.PreviousAndNext,
                    ShowsPreview = false,
                    Focusable = true,
                    IsTabStop = true,
                    KeyboardIncrement = 24,
                    Cursor = Cursors.SizeWE
                };
                void PersistLaptopSplitRatio()
                {
                    double totalActual = colPrimary.ActualWidth + colSecondary.ActualWidth;
                    if (totalActual > 1.0)
                    {
                        _laptopSplitRatio = Math.Clamp(colPrimary.ActualWidth / totalActual, 0.25, 0.75);
                        return;
                    }
                    if (colPrimary.Width.IsStar && colSecondary.Width.IsStar)
                    {
                        double totalStar = colPrimary.Width.Value + colSecondary.Width.Value;
                        if (totalStar > 0.001)
                            _laptopSplitRatio = Math.Clamp(colPrimary.Width.Value / totalStar, 0.25, 0.75);
                    }
                }
                laptopSplitter.DragCompleted += (_, _) => PersistLaptopSplitRatio();
                laptopSplitter.KeyUp += (_, e) =>
                {
                    if (e.Key is Key.Left or Key.Right)
                        PersistLaptopSplitRatio();
                };
                laptopSplitter.SetResourceReference(Control.BackgroundProperty, "BorderSubtleBrush");
                AutomationProperties.SetName(laptopSplitter, "Laptop Split Divider");
                Grid.SetColumn(laptopSplitter, 1);
                Grid.SetColumn(secondaryHost.OuterBorder, 2);

                splitGrid.Children.Add(primaryHost.OuterBorder);
                splitGrid.Children.Add(laptopSplitter);
                splitGrid.Children.Add(secondaryHost.OuterBorder);

                laptopDock.Children.Add(switcherBar);
                laptopDock.Children.Add(splitGrid);
                Children.Add(laptopDock);

                RebuildCompactGroupSwitcher(ws, isLaptopMode: true);
                UpdateGroupHostsInPlace(ws, focusActivePane);
                return;
            }
        }

        int paneCounter = 0;
        int splitCounter = 0;
        UIElement rootElement = BuildNodeVisual(ws, ws.Root, ref paneCounter, ref splitCounter);
        Children.Add(rootElement);
        UpdateGroupHostsInPlace(ws, focusActivePane);
    }

    private void RebuildCompactGroupSwitcher(WorkspaceTabState ws, bool isLaptopMode)
    {
        if (_compactGroupSwitcherPanel is null) return;
        _compactGroupSwitcherPanel.Children.Clear();

        var badge = new TextBlock
        {
            Text = isLaptopMode ? "Laptop view \u00B7 4-pane preserved:" : "Compact view \u00B7 split preserved:",
            FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        badge.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _compactGroupSwitcherPanel.Children.Add(badge);

        List<PaneTabGroup> groups = DynamicWorkspaceEngine.EnumerateGroups(ws.Root).ToList();
        for (int i = 0; i < groups.Count; i++)
        {
            PaneTabGroup g = groups[i];
            bool isActive = string.Equals(g.GroupId, ws.ActiveGroupId, StringComparison.OrdinalIgnoreCase);
            bool isMounted = _groupHosts.ContainsKey(g.GroupId);
            WorkspacePaneDescriptor? ap = g.ActivePane;
            string conciseRole = ap?.PaneType switch
            {
                WorkspacePaneType.Editor => "Editor",
                WorkspacePaneType.Terminal => "Terminal",
                WorkspacePaneType.Files => "Files",
                WorkspacePaneType.Verification => "Tests",
                WorkspacePaneType.VisualPreview => "Preview",
                _ => ap?.Title ?? $"Pane {i + 1}"
            };
            string indepTag = ap is not null && ap.ContextSyncMode == PaneContextSyncMode.Independent && !string.IsNullOrWhiteSpace(ap.ProjectId)
                ? $" [{ap.ProjectId}]"
                : string.Empty;
            string label = conciseRole + indepTag;
            string suffix = isLaptopMode && !isMounted ? " \u2022" : string.Empty;
            string capturedGroupId = g.GroupId;

            var btn = new Button
            {
                Content = $"{i + 1}: {label}{suffix}",
                FontSize = 10,
                FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal,
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(0, 0, 4, 0),
                Focusable = true,
                IsTabStop = true,
                ToolTip = isLaptopMode
                    ? (isMounted ? $"Focus visible Pane {i + 1} ({label})" : $"Reveal offscreen Pane {i + 1} ({label})")
                    : $"Switch compact view to Pane {i + 1} ({label})"
            };
            btn.SetResourceReference(Control.BackgroundProperty, isActive ? "SurfaceSelectedBrush" : "SurfaceControlBrush");
            btn.SetResourceReference(Control.ForegroundProperty, isActive ? "TextPrimaryBrush" : "TextSecondaryBrush");
            AutomationProperties.SetName(btn, $"Compact Switch Pane {i + 1}: {label}");
            btn.Click += (_, _) => PaneFocused?.Invoke(capturedGroupId);
            _compactGroupSwitcherPanel.Children.Add(btn);
        }

        if (isLaptopMode && !string.IsNullOrWhiteSpace(ws.ActiveGroupId))
        {
            string activeGroupId = ws.ActiveGroupId;
            var btnFullWidth = new Button
            {
                Content = "Full Width",
                FontSize = 10,
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(6, 0, 0, 0),
                Focusable = false,
                ToolTip = "Expand active pane to full width (toggle maximize)"
            };
            btnFullWidth.SetResourceReference(Control.BackgroundProperty, "SurfaceControlBrush");
            btnFullWidth.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
            AutomationProperties.SetName(btnFullWidth, "Toggle Laptop Full Width");
            btnFullWidth.Click += (_, _) => ToggleMaximizeRequested?.Invoke(activeGroupId);
            _compactGroupSwitcherPanel.Children.Add(btnFullWidth);
        }
    }

    public void ForceResetStructureCache()
    {
        _lastStructureKey = null;
    }

    private void ClearVisualTree()
    {
        DetachMountedVisuals();
        Children.Clear();
        _groupHosts.Clear();
        _bareMountedPaneId = null;
        _lastStructureKey = null;
    }

    private void DetachMountedVisuals()
    {
        if (!string.IsNullOrWhiteSpace(_bareMountedPaneId))
        {
            if (LookupPaneRuntime?.Invoke(_bareMountedPaneId) is { } bareRt && bareRt.LifecycleState is PaneLifecycleState.Active or PaneLifecycleState.Mounted)
                bareRt.LifecycleState = PaneLifecycleState.Inactive;
        }
        if (_bareSingleHost.Content is FrameworkElement bareEl)
        {
            WpfReparentingHelper.DetachFromVisualParent(bareEl);
            _bareSingleHost.Content = null;
        }
        foreach (GroupChromeHost host in _groupHosts.Values)
        {
            if (!string.IsNullOrWhiteSpace(host.MountedPaneId) &&
                LookupPaneRuntime?.Invoke(host.MountedPaneId) is { } rt &&
                rt.LifecycleState is PaneLifecycleState.Active or PaneLifecycleState.Mounted)
            {
                rt.LifecycleState = PaneLifecycleState.Inactive;
            }
            if (host.BodyHost.Content is FrameworkElement el)
            {
                WpfReparentingHelper.DetachFromVisualParent(el);
                host.BodyHost.Content = null;
            }
            host.MountedPaneId = null;
        }
        _lastVisiblePaneIds.Clear();
    }

    private void MountBareSingleTerminal(WorkspaceTabState ws, bool focusActivePane)
    {
        WorkspacePaneDescriptor? pane = ws.Root.TabGroup?.ActivePane;
        if (pane is null || ResolvePaneRuntime is null) return;

        foreach (string prevId in _lastVisiblePaneIds)
        {
            if (!string.Equals(prevId, pane.PaneId, StringComparison.OrdinalIgnoreCase) &&
                LookupPaneRuntime?.Invoke(prevId) is { } prevRt &&
                prevRt.LifecycleState is PaneLifecycleState.Active or PaneLifecycleState.Mounted)
            {
                prevRt.LifecycleState = PaneLifecycleState.Inactive;
            }
        }
        _lastVisiblePaneIds.Clear();
        _lastVisiblePaneIds.Add(pane.PaneId);

        IPaneRuntime runtime = ResolvePaneRuntime(ws, pane);
        if (!string.Equals(_bareMountedPaneId, pane.PaneId, StringComparison.OrdinalIgnoreCase) ||
            !ReferenceEquals(_bareSingleHost.Content, runtime.VisualRoot))
        {
            WpfReparentingHelper.DetachFromVisualParent(runtime.VisualRoot);
            _bareSingleHost.Content = runtime.VisualRoot;
            _bareMountedPaneId = pane.PaneId;
        }
        runtime.LifecycleState = PaneLifecycleState.Active;
        if (runtime is TerminalPaneRuntime termRt)
            termRt.Dirty = true;

        if (focusActivePane)
            runtime.FocusContent();
    }

    private UIElement BuildNodeVisual(WorkspaceTabState ws, WorkspaceLayoutNode node, ref int paneCounter, ref int splitCounter)
    {
        if (!node.IsSplit)
        {
            paneCounter++;
            PaneTabGroup group = node.TabGroup ?? new PaneTabGroup();
            GroupChromeHost host = CreateGroupChromeHost(ws, group, paneCounter, isMaximizedView: false);
            _groupHosts[group.GroupId] = host;
            return host.OuterBorder;
        }

        splitCounter++;
        int currentSplitIndex = splitCounter;
        double ratio = Math.Clamp(node.Ratio, WorkspaceLayoutLimits.MinSplitRatio, WorkspaceLayoutLimits.MaxSplitRatio);
        string nodeId = node.NodeId;

        var grid = new Grid { SnapsToDevicePixels = true, UseLayoutRounding = true };
        UIElement firstVisual = BuildNodeVisual(ws, node.First!, ref paneCounter, ref splitCounter);
        UIElement secondVisual = BuildNodeVisual(ws, node.Second!, ref paneCounter, ref splitCounter);

        if (node.Orientation == SplitOrientation.Vertical)
        {
            // Side-by-side columns with 12 DIP splitter hit target over 1 DIP Quiet Graphite hairline
            grid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(ratio, GridUnitType.Star),
                MinWidth = WorkspaceLayoutLimits.MinPaneWidthPx
            });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            grid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(1.0 - ratio, GridUnitType.Star),
                MinWidth = WorkspaceLayoutLimits.MinPaneWidthPx
            });

            Grid.SetColumn(firstVisual, 0);
            Grid.SetColumn(secondVisual, 2);

            var splitter = CreateSplitter(isVerticalBar: true, currentSplitIndex, nodeId);
            Grid.SetColumn(splitter, 1);
            splitter.DragCompleted += (_, _) =>
            {
                double total = grid.ColumnDefinitions[0].ActualWidth + grid.ColumnDefinitions[2].ActualWidth;
                if (total > 10)
                {
                    double nextRatio = Math.Clamp(grid.ColumnDefinitions[0].ActualWidth / total, WorkspaceLayoutLimits.MinSplitRatio, WorkspaceLayoutLimits.MaxSplitRatio);
                    grid.ColumnDefinitions[0].Width = new GridLength(nextRatio, GridUnitType.Star);
                    grid.ColumnDefinitions[2].Width = new GridLength(1.0 - nextRatio, GridUnitType.Star);
                    SplitRatioChanged?.Invoke(nodeId, nextRatio);
                }
            };

            grid.Children.Add(firstVisual);
            grid.Children.Add(splitter);
            grid.Children.Add(secondVisual);
        }
        else
        {
            // Top / bottom rows with 12 DIP splitter hit target over 1 DIP Quiet Graphite hairline
            grid.RowDefinitions.Add(new RowDefinition
            {
                Height = new GridLength(ratio, GridUnitType.Star),
                MinHeight = WorkspaceLayoutLimits.MinPaneHeightPx
            });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(12) });
            grid.RowDefinitions.Add(new RowDefinition
            {
                Height = new GridLength(1.0 - ratio, GridUnitType.Star),
                MinHeight = WorkspaceLayoutLimits.MinPaneHeightPx
            });

            Grid.SetRow(firstVisual, 0);
            Grid.SetRow(secondVisual, 2);

            var splitter = CreateSplitter(isVerticalBar: false, currentSplitIndex, nodeId);
            Grid.SetRow(splitter, 1);
            splitter.DragCompleted += (_, _) =>
            {
                double total = grid.RowDefinitions[0].ActualHeight + grid.RowDefinitions[2].ActualHeight;
                if (total > 10)
                {
                    double nextRatio = Math.Clamp(grid.RowDefinitions[0].ActualHeight / total, WorkspaceLayoutLimits.MinSplitRatio, WorkspaceLayoutLimits.MaxSplitRatio);
                    grid.RowDefinitions[0].Height = new GridLength(nextRatio, GridUnitType.Star);
                    grid.RowDefinitions[2].Height = new GridLength(1.0 - nextRatio, GridUnitType.Star);
                    SplitRatioChanged?.Invoke(nodeId, nextRatio);
                }
            };

            grid.Children.Add(firstVisual);
            grid.Children.Add(splitter);
            grid.Children.Add(secondVisual);
        }

        return grid;
    }

    private GridSplitter CreateSplitter(bool isVerticalBar, int splitIndex, string splitNodeId)
    {
        var splitter = new GridSplitter
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            ResizeDirection = isVerticalBar ? GridResizeDirection.Columns : GridResizeDirection.Rows,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext,
            ShowsPreview = false,
            Cursor = isVerticalBar ? Cursors.SizeWE : Cursors.SizeNS,
            Background = Brushes.Transparent,
            Focusable = false,
            ToolTip = "Drag to resize pane \u00B7 Double-click to equalize 50/50"
        };
        AutomationProperties.SetName(splitter, $"Pane Splitter {splitIndex}");

        // 12 DIP transparent hit target with 1 DIP centered Quiet Graphite hairline (2 DIP accent on hover)
        var template = new ControlTemplate(typeof(GridSplitter));
        var rootGrid = new FrameworkElementFactory(typeof(Grid));
        rootGrid.SetValue(BackgroundProperty, Brushes.Transparent);

        var hairline = new FrameworkElementFactory(typeof(Border), "PART_Hairline");
        hairline.SetResourceReference(Border.BackgroundProperty, "BorderSubtleBrush");
        if (isVerticalBar)
        {
            hairline.SetValue(WidthProperty, 1.0);
            hairline.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
            hairline.SetValue(VerticalAlignmentProperty, VerticalAlignment.Stretch);
        }
        else
        {
            hairline.SetValue(HeightProperty, 1.0);
            hairline.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            hairline.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        }
        rootGrid.AppendChild(hairline);
        template.VisualTree = rootGrid;

        var hoverTrigger = new Trigger { Property = IsMouseOverProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("ActivePaneIndicatorBrush"), "PART_Hairline"));
        hoverTrigger.Setters.Add(new Setter(isVerticalBar ? WidthProperty : HeightProperty, 2.0, "PART_Hairline"));
        template.Triggers.Add(hoverTrigger);

        splitter.Template = template;
        splitter.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2)
            {
                SplitEqualizeRequested?.Invoke(splitNodeId);
                e.Handled = true;
            }
        };
        return splitter;
    }

    private GroupChromeHost CreateGroupChromeHost(WorkspaceTabState ws, PaneTabGroup group, int paneIndex, bool isMaximizedView)
    {
        string groupId = group.GroupId;

        var outerBorder = new Border
        {
            BorderThickness = new Thickness(1),
            SnapsToDevicePixels = true,
            UseLayoutRounding = true
        };
        outerBorder.SetResourceReference(Border.BackgroundProperty, "SurfaceTerminalBrush");
        outerBorder.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");
        AutomationProperties.SetName(outerBorder, $"Workspace Pane {paneIndex}");

        outerBorder.PreviewMouseDown += (_, _) =>
        {
            if (_activeAddTabMenu?.IsOpen == true) return;
            PaneFocused?.Invoke(groupId);
        };

        var dock = new DockPanel { LastChildFill = true };

        // 28px Quiet Graphite pane header with subtle top active-pane accent bar
        var headerBorder = new Border
        {
            Height = 28,
            BorderThickness = new Thickness(0, 2, 0, 1),
            Padding = new Thickness(4, 0, 4, 0)
        };
        headerBorder.SetResourceReference(Border.BackgroundProperty, "SurfaceNavBrush");
        headerBorder.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");
        DockPanel.SetDock(headerBorder, Dock.Top);

        var headerDock = new DockPanel { LastChildFill = true };

        // Right-side compact action buttons using crisp vector Path iconography
        var actionsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(actionsPanel, Dock.Right);

        var maximizedPill = new Button
        {
            Content = "Maximized - Restore",
            FontSize = 10,
            Padding = new Thickness(6, 1, 6, 1),
            Margin = new Thickness(2, 0, 4, 0),
            Visibility = isMaximizedView ? Visibility.Visible : Visibility.Collapsed,
            ToolTip = "Restore Split Layout (Alt+Shift+Z)",
            Focusable = false
        };
        AutomationProperties.SetName(maximizedPill, "Maximized - Restore");
        maximizedPill.Click += (_, _) => ToggleMaximizeRequested?.Invoke(groupId);
        actionsPanel.Children.Add(maximizedPill);

        Button btnAddTab = MakeHeaderVectorButton(
            "IconNewTab",
            $"Add Internal Tab (Pane {paneIndex})",
            "Add Internal Tab (Alt+Shift+T)",
            (sender, _) => OpenAddInternalTabMenu(sender as Button, groupId));
        btnAddTab.PreviewMouseDown += (sender, e) =>
        {
            // Prevent outerBorder.PreviewMouseDown focus transition from closing the popup menu on mouse click
            if (e.ChangedButton == MouseButton.Left)
            {
                OpenAddInternalTabMenu(sender as Button, groupId);
                e.Handled = true;
            }
        };
        actionsPanel.Children.Add(btnAddTab);

        Button btnPaneMenu = MakeHeaderTextButton(
            "\u22EF",
            $"Pane Actions (Pane {paneIndex})",
            "Pane Layout Actions (Split / Maximize)",
            (sender, _) => OpenPaneActionsMenu(sender as Button, groupId, isMaximizedView));
        btnPaneMenu.PreviewMouseDown += (sender, e) =>
        {
            if (e.ChangedButton == MouseButton.Left)
            {
                OpenPaneActionsMenu(sender as Button, groupId, isMaximizedView);
                e.Handled = true;
            }
        };
        actionsPanel.Children.Add(btnPaneMenu);

        Button btnClose = MakeHeaderVectorButton(
            "IconClose",
            $"Close Pane (Pane {paneIndex})",
            "Close Active Pane (Alt+Shift+W)",
            (_, _) =>
            {
                string? activePaneId = group.ActivePane?.PaneId;
                if (!string.IsNullOrWhiteSpace(activePaneId))
                    ClosePaneRequested?.Invoke(activePaneId);
            });
        actionsPanel.Children.Add(btnClose);

        // Left-side internal tab strip
        var tabsScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        var tabsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        tabsScroll.Content = tabsPanel;

        headerDock.Children.Add(actionsPanel);
        headerDock.Children.Add(tabsScroll);
        headerBorder.Child = headerDock;

        var bodyHost = new ContentControl { Focusable = false };

        dock.Children.Add(headerBorder);
        dock.Children.Add(bodyHost);
        outerBorder.Child = dock;

        return new GroupChromeHost
        {
            GroupId = groupId,
            PaneIndex = paneIndex,
            OuterBorder = outerBorder,
            HeaderBorder = headerBorder,
            ActionsPanel = actionsPanel,
            TabsPanel = tabsPanel,
            PaneMenuButton = btnPaneMenu,
            MaximizedPillButton = maximizedPill,
            BodyHost = bodyHost
        };
    }

    private void OpenPaneActionsMenu(Button? anchor, string groupId, bool isMaximizedView)
    {
        if (_activeAddTabMenu?.IsOpen == true)
        {
            _activeAddTabMenu.IsOpen = false;
            return;
        }

        var menu = new ContextMenu();
        menu.SetResourceReference(Control.BackgroundProperty, "SurfacePanelBrush");
        menu.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
        menu.SetResourceReference(Control.BorderBrushProperty, "BorderSubtleBrush");

        void AddItem(string header, Action action, string? automationName = null)
        {
            var mi = new MenuItem { Header = header };
            AutomationProperties.SetName(mi, automationName ?? header);
            mi.Click += (_, _) => action();
            menu.Items.Add(mi);
        }

        AddItem("Split Pane Right (Alt+Shift+V)", () => SplitPaneRequested?.Invoke(groupId, SplitOrientation.Vertical), "Split Pane Right");
        AddItem("Split Pane Down (Alt+Shift+H)", () => SplitPaneRequested?.Invoke(groupId, SplitOrientation.Horizontal), "Split Pane Down");
        menu.Items.Add(new Separator());
        AddItem(
            isMaximizedView ? "Restore Pane (Alt+Shift+Z)" : "Maximize Pane (Alt+Shift+Z)",
            () => ToggleMaximizeRequested?.Invoke(groupId),
            isMaximizedView ? "Restore Pane" : "Maximize Pane");

        if (anchor is not null)
        {
            menu.PlacementTarget = anchor;
            menu.Placement = PlacementMode.Bottom;
        }
        _activeAddTabMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeAddTabMenu, menu))
                _activeAddTabMenu = null;
        };
        menu.IsOpen = true;
    }

    private static Button MakeHeaderTextButton(string text, string automationName, string tooltip, RoutedEventHandler onClick)
    {
        var btn = new Button
        {
            Content = new TextBlock { Text = text, FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center },
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Width = 22,
            Height = 20,
            Padding = new Thickness(2, 0, 2, 0),
            Margin = new Thickness(1, 0, 1, 0),
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Focusable = false
        };
        btn.SetResourceReference(Control.ForegroundProperty, "TextSecondaryBrush");
        AutomationProperties.SetName(btn, automationName);
        btn.Click += onClick;
        return btn;
    }

    private void OpenAddInternalTabMenu(Button? anchor, string groupId)
    {
        if (_activeAddTabMenu?.IsOpen == true)
        {
            _activeAddTabMenu.IsOpen = false;
            return;
        }

        var menu = new ContextMenu();
        menu.SetResourceReference(Control.BackgroundProperty, "SurfacePanelBrush");
        menu.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
        menu.SetResourceReference(Control.BorderBrushProperty, "BorderSubtleBrush");

        void AddItem(string header, WorkspacePaneType paneType)
        {
            var mi = new MenuItem { Header = header };
            AutomationProperties.SetName(mi, header);
            mi.Click += (_, _) => AddInternalTabRequested?.Invoke(groupId, paneType);
            menu.Items.Add(mi);
        }

        AddItem("New Terminal Tab", WorkspacePaneType.Terminal);
        AddItem("New Files Tab", WorkspacePaneType.Files);
        AddItem("New Projects Tab", WorkspacePaneType.Projects);

        if (anchor is not null)
        {
            menu.PlacementTarget = anchor;
            menu.Placement = PlacementMode.Bottom;
        }
        _activeAddTabMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeAddTabMenu, menu))
                _activeAddTabMenu = null;
        };
        menu.IsOpen = true;
    }

    private void UpdateGroupHostsInPlace(WorkspaceTabState ws, bool focusActivePane)
    {
        bool isMaximized = !string.IsNullOrWhiteSpace(ws.MaximizedPaneId);
        List<PaneTabGroup> groups = DynamicWorkspaceEngine.EnumerateGroups(ws.Root).ToList();
        var nextVisiblePaneIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < groups.Count; i++)
        {
            PaneTabGroup group = groups[i];
            if (!_groupHosts.TryGetValue(group.GroupId, out GroupChromeHost? host))
                continue;

            int paneIdx = isMaximized ? 1 : (i + 1);
            host.PaneIndex = paneIdx;
            bool isActiveGroup = string.Equals(ws.ActiveGroupId, group.GroupId, StringComparison.OrdinalIgnoreCase);

            host.OuterBorder.BorderThickness = isActiveGroup ? new Thickness(1.5) : new Thickness(1);
            host.OuterBorder.SetResourceReference(Border.BorderBrushProperty, isActiveGroup ? "BorderFocusBrush" : "BorderSubtleBrush");
            host.OuterBorder.SetResourceReference(Border.BackgroundProperty, group.ActivePane?.PaneType == WorkspacePaneType.Editor ? "SurfaceEditorBrush" : "SurfaceTerminalBrush");
            host.HeaderBorder.BorderThickness = isActiveGroup ? new Thickness(0, 3, 0, 1) : new Thickness(0, 1, 0, 1);
            host.HeaderBorder.SetResourceReference(Border.BorderBrushProperty, isActiveGroup ? "ActivePaneIndicatorBrush" : "BorderSubtleBrush");
            host.HeaderBorder.SetResourceReference(Border.BackgroundProperty, isActiveGroup ? "SurfacePanelBrush" : "SurfaceNavBrush");
            host.ActionsPanel.Opacity = isActiveGroup ? 1.0 : 0.45;
            AutomationProperties.SetName(host.HeaderBorder, isActiveGroup ? "Active Pane Header" : $"Pane {paneIdx} Header");
            host.MaximizedPillButton.Visibility = isMaximized ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(host.PaneMenuButton, $"Pane Actions (Pane {paneIdx})");

            // Rebuild compact internal tab strip pills (lightweight)
            host.TabsPanel.Children.Clear();
            string? activePaneId = group.ActivePane?.PaneId;

            for (int t = 0; t < group.Tabs.Count; t++)
            {
                WorkspacePaneDescriptor tab = group.Tabs[t];
                bool isTabActive = string.Equals(tab.PaneId, activePaneId, StringComparison.OrdinalIgnoreCase);
                string capturedGroupId = group.GroupId;
                string capturedPaneId = tab.PaneId;

                var tabBorder = new Border
                {
                    BorderThickness = new Thickness(0, 0, 0, isTabActive ? 2 : 0),
                    CornerRadius = new CornerRadius(3, 3, 0, 0),
                    Margin = new Thickness(0, 1, 3, 0),
                    Padding = new Thickness(6, 1, 4, 1)
                };
                tabBorder.SetResourceReference(Border.BackgroundProperty, isTabActive ? "SurfaceControlBrush" : "SurfaceNavBrush");
                tabBorder.SetResourceReference(Border.BorderBrushProperty, isActiveGroup ? "ActivePaneIndicatorBrush" : "BorderFocusBrush");

                var tabRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

                var titleBlock = new TextBlock
                {
                    Text = tab.Title,
                    MaxWidth = 140,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    FontSize = 11,
                    FontWeight = isTabActive ? FontWeights.SemiBold : FontWeights.Normal,
                    VerticalAlignment = VerticalAlignment.Center
                };
                titleBlock.SetResourceReference(TextBlock.ForegroundProperty, isTabActive ? "TextPrimaryBrush" : "TextSecondaryBrush");

                var selectBtn = new Button
                {
                    Content = titleBlock,
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(2, 1, 4, 1),
                    Cursor = Cursors.Hand,
                    Focusable = false,
                    ToolTip = string.IsNullOrWhiteSpace(tab.WorkingDirectory) ? tab.Title : $"{tab.Title}\n{tab.WorkingDirectory}"
                };
                AutomationProperties.SetName(selectBtn, $"Pane {paneIdx} Tab {t + 1}: {tab.Title}");
                selectBtn.Click += (_, _) => InternalTabSelected?.Invoke(capturedGroupId, capturedPaneId);
                tabRow.Children.Add(selectBtn);

                if (group.Tabs.Count > 1)
                {
                    var closeTabBtn = new Button
                    {
                        Content = CreateVectorIcon("IconClose", 9),
                        Background = Brushes.Transparent,
                        BorderThickness = new Thickness(0),
                        Padding = new Thickness(3, 1, 3, 1),
                        Cursor = Cursors.Hand,
                        ToolTip = $"Close {tab.Title}",
                        Focusable = false
                    };
                    closeTabBtn.SetResourceReference(Control.ForegroundProperty, "TextMutedBrush");
                    AutomationProperties.SetName(closeTabBtn, $"Close Pane {paneIdx} Tab {t + 1}");
                    closeTabBtn.Click += (_, _) => ClosePaneRequested?.Invoke(capturedPaneId);
                    tabRow.Children.Add(closeTabBtn);
                }

                tabBorder.Child = tabRow;
                host.TabsPanel.Children.Add(tabBorder);
            }

            // Mount or preserve active pane runtime visual WITHOUT recreating sessions
            WorkspacePaneDescriptor? activePane = group.ActivePane;
            if (activePane is not null && ResolvePaneRuntime is not null)
            {
                nextVisiblePaneIds.Add(activePane.PaneId);
                IPaneRuntime runtime = ResolvePaneRuntime(ws, activePane);
                if (!string.Equals(host.MountedPaneId, activePane.PaneId, StringComparison.OrdinalIgnoreCase) ||
                    !ReferenceEquals(host.BodyHost.Content, runtime.VisualRoot))
                {
                    WpfReparentingHelper.DetachFromVisualParent(runtime.VisualRoot);
                    host.BodyHost.Content = runtime.VisualRoot;
                    host.MountedPaneId = activePane.PaneId;
                }
                PaneLifecycleState prevState = runtime.LifecycleState;
                runtime.LifecycleState = isActiveGroup ? PaneLifecycleState.Active : PaneLifecycleState.Mounted;
                if (prevState == PaneLifecycleState.Inactive && runtime is TerminalPaneRuntime termRt)
                    termRt.Dirty = true;
                if (focusActivePane && isActiveGroup)
                    runtime.FocusContent();
            }
        }

        // Transition any previously visible pane that is now hidden (non-active internal tab, maximized-out, or compact-hidden) to Inactive
        foreach (string prevPaneId in _lastVisiblePaneIds)
        {
            if (!nextVisiblePaneIds.Contains(prevPaneId) &&
                LookupPaneRuntime?.Invoke(prevPaneId) is { } hiddenRt &&
                hiddenRt.LifecycleState is PaneLifecycleState.Active or PaneLifecycleState.Mounted)
            {
                hiddenRt.LifecycleState = PaneLifecycleState.Inactive;
            }
        }
        _lastVisiblePaneIds.Clear();
        foreach (string id in nextVisiblePaneIds)
            _lastVisiblePaneIds.Add(id);
    }

    private static Path CreateVectorIcon(string resourceKey, double size)
    {
        var path = new Path
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.4,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (Application.Current?.TryFindResource(resourceKey) is Geometry geo)
            path.Data = geo;
        path.SetResourceReference(Shape.StrokeProperty, "TextSecondaryBrush");
        return path;
    }

    private static Button MakeHeaderVectorButton(string iconResourceKey, string automationName, string tooltip, RoutedEventHandler onClick)
    {
        var btn = new Button
        {
            Content = CreateVectorIcon(iconResourceKey, 11),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Width = 22,
            Height = 20,
            Padding = new Thickness(3),
            Margin = new Thickness(1, 0, 1, 0),
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Focusable = false
        };
        btn.SetResourceReference(Control.ForegroundProperty, "TextSecondaryBrush");
        AutomationProperties.SetName(btn, automationName);
        btn.Click += onClick;
        return btn;
    }

    private static string ComputeStructureKey(WorkspaceTabState ws, bool isBareSingleTerminal, bool isCompactSinglePane, bool isLaptopCodingView)
    {
        var sb = new StringBuilder();
        string modeKey = isBareSingleTerminal
            ? "BARE"
            : (isCompactSinglePane
                ? $"COMPACT:{ws.ActiveGroupId}"
                : (isLaptopCodingView ? $"LAPTOP:{ws.ActiveGroupId}" : "CHROME"));
        sb.Append(ws.WorkspaceId).Append('|')
          .Append(modeKey).Append('|')
          .Append(ws.MaximizedPaneId ?? string.Empty).Append('|');
        AppendNodeSkeleton(ws.Root, sb);
        return sb.ToString();
    }

    private static void AppendNodeSkeleton(WorkspaceLayoutNode? node, StringBuilder sb)
    {
        if (node is null) { sb.Append("N;"); return; }
        if (node.IsSplit)
        {
            sb.Append(node.Orientation == SplitOrientation.Vertical ? "V(" : "H(")
              .Append(node.NodeId).Append(':');
            AppendNodeSkeleton(node.First, sb);
            AppendNodeSkeleton(node.Second, sb);
            sb.Append(");");
        }
        else
        {
            sb.Append("L(").Append(node.TabGroup?.GroupId ?? string.Empty).Append(");");
        }
    }
}
