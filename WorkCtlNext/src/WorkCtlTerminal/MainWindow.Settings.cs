using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using WorkCtlNext.Assistant;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Observability;
using WorkCtlNext.Providers;
using WorkCtlNext.TerminalEngine;

namespace WorkCtlTerminal;

public partial class MainWindow
{
    private sealed record SettingsCategoryItem(string Id, string Group, string Title, string AccentBrushKey);

    private static readonly SettingsCategoryItem[] AllSettingsCategories =
    [
        new("startup", "GENERAL", "Startup & Profiles", "AccentNeutralBrush"),
        new("appearance", "APPEARANCE", "Theme & Font", "AccentNeutralBrush"),
        new("terminal", "TERMINAL", "Behavior & I/O", "AccentNeutralBrush"),
        new("shortcuts", "SHORTCUTS", "Keybindings", "AccentNeutralBrush"),
        new("intelligence", "SUGGESTIONS & AI", "Suggestions", "AccentAiBrush"),
        new("assistant", "SUGGESTIONS & AI", "Local AI", "AccentAiBrush"),
        new("learning", "SUGGESTIONS & AI", "Feedback & Learning", "AccentAiBrush"),
        new("security", "SUGGESTIONS & AI", "Privacy & Safety", "AccentWarningBrush"),
        new("modules", "TOOLS & INTEGRATIONS", "Modules", "AccentFilesBrush"),
        new("integrations", "TOOLS & INTEGRATIONS", "Integrations", "AccentDevelopmentBrush"),
        new("performance", "TOOLS & INTEGRATIONS", "Performance", "AccentPackagesBrush"),
        new("agent", "TOOLS & INTEGRATIONS", "Agent CLI", "AccentDevelopmentBrush"),
        new("diagnostics", "TOOLS & INTEGRATIONS", "Diagnostics", "AccentNeutralBrush")
    ];

    private string? _capturingShortcutActionId;

    private readonly WorkCtlSettingsStore _settingsStore;
    private readonly AsyncRequestGate _settingsGate = new();
    private WorkCtlSettings _effectiveSettings = WorkCtlSettings.CreateDefaults();
    private ShortcutLookupSnapshot _shortcutLookup = ShortcutRegistry.DefaultLookupSnapshot;
    private WorkCtlSettings? _settingsDraft;
    private long _loadedSettingsRevision = 1;
    private bool _settingsDirty;
    private string _activeSettingsCategoryId = "startup";
    private List<SettingsCategoryItem> _visibleSettingsCategories = [.. AllSettingsCategories];
    private string? _lastSettingsLoadNotice;

    private void RefreshShortcutLookupSnapshot()
    {
        _shortcutLookup = ShortcutRegistry.CreateLookupSnapshot(_effectiveSettings.Shortcuts);
    }

    private void InitializeSettingsOnStartup()
    {
        SettingsLoadResult load = _settingsStore.Load();
        _effectiveSettings = load.Settings;
        _loadedSettingsRevision = load.Settings.Revision;
        SyncKnownNamedLayoutRevisions(load.Settings);
        if (load.Warnings.Count > 0)
            _lastSettingsLoadNotice = string.Join(" ", load.Warnings);
        ApplyEffectiveSettings(_effectiveSettings);
    }

    private void ApplyEffectiveSettings(WorkCtlSettings s)
    {
        RefreshShortcutLookupSnapshot();
        ApplyThemeAndAppearancePreview(s.Appearance);

        foreach (WorkCtlTerminal.Workspaces.TerminalPaneRuntime term in _paneRegistry.GetAllTerminals())
        {
            term.Canvas.CopyOnSelect = s.Terminal.CopyOnSelect;
            term.Canvas.ConfirmMultilinePaste = s.Terminal.ConfirmMultilinePaste;
        }

        _taskSortMode = s.Modules.TaskManagerDefaultSort;
        _services.UpdateActiveIntelligenceSettings(s.Intelligence);
        _assistantService.ApplySettings(s.Assistant);
        _learningStore.Enabled = s.Learning.Enabled || s.Intelligence.EnableSuggestionFeedbackCapture;
        if (_learningStore.Enabled)
            _learningStore.LoadFromDisk();

        _renderTimer.Interval = s.Performance.ReducedBackgroundActivity
            ? TimeSpan.FromMilliseconds(33)
            : TimeSpan.FromMilliseconds(16);

        ApplyModuleVisibilitySettings(s.Modules);
        UpdateTopBarTooltips(s.Shortcuts);
        bool needReadOnlyIpc = s.LiveControl.Enabled
            || s.Intelligence.EnableNativePowerShellCompletion
            || s.Intelligence.EnableNativePowerShellPredictor;
        _services.ApplyLiveControlEnabled(needReadOnlyIpc, s.LiveControl.Enabled && s.LiveControl.AllowMutations);
    }

    private static bool IsEffectiveHighContrast(AppearanceSettings a)
        => a.Theme.Equals("HighContrast", StringComparison.OrdinalIgnoreCase) || SystemParameters.HighContrast;

    private void OnSystemParametersChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(SystemParameters.HighContrast), StringComparison.Ordinal))
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (!_windowClosed)
                    ApplyThemeAndAppearancePreview(_effectiveSettings.Appearance);
            });
        }
    }

    private void ApplyThemeAndAppearancePreview(AppearanceSettings a)
    {
        bool hc = IsEffectiveHighContrast(a);

        void SetBrush(string key, string hex)
        {
            if (ColorConverter.ConvertFromString(hex) is Color c)
            {
                var b = new SolidColorBrush(c);
                b.Freeze();
                Application.Current.Resources[key] = b;
            }
        }

        if (hc)
        {
            SetBrush("SurfaceWindowBrush", "#000000");
            SetBrush("SurfaceTerminalBrush", "#000000");
            SetBrush("SurfaceEditorBrush", "#000000");
            SetBrush("SurfaceBgBrush", "#000000");
            SetBrush("SurfaceNavBrush", "#080808");
            SetBrush("SurfaceSecondaryBrush", "#080808");
            SetBrush("SurfacePanelBrush", "#121212");
            SetBrush("SurfaceElevatedBrush", "#121212");
            SetBrush("SurfaceControlBrush", "#1E1E1E");
            SetBrush("SurfaceHoverBrush", "#2E2E2E");
            SetBrush("SurfaceSelectedBrush", "#3A3A3A");
            SetBrush("SurfaceSelectionBrush", "#3A3A3A");
            SetBrush("SurfaceTabInactiveBrush", "#080808");
            SetBrush("SurfaceBadgeBrush", "#1E1E1E");
            SetBrush("SurfaceOverlayDrawerBrush", "#F5000000");
            SetBrush("SurfaceOverlayDialogBrush", "#F5000000");
            SetBrush("SurfaceConfirmBackdropBrush", "#CC000000");
            SetBrush("SurfaceBackdropScrimBrush", "#B8000000");
            SetBrush("ScrollThumbBrush", "#8C8C8C");
            SetBrush("ScrollThumbHoverBrush", "#BDBDBD");
            SetBrush("ScrollThumbDragBrush", "#FFFFFF");
            SetBrush("TextPrimaryBrush", "#FFFFFF");
            SetBrush("TextSecondaryBrush", "#E0E0E0");
            SetBrush("TextMutedBrush", "#BDBDBD");
            SetBrush("BorderSubtleBrush", "#8C8C8C");
            SetBrush("BorderFocusBrush", "#FFFFFF");
        }
        else
        {
            SetBrush("SurfaceWindowBrush", "#101113");
            SetBrush("SurfaceTerminalBrush", "#0C0C0D");
            SetBrush("SurfaceEditorBrush", "#101113");
            SetBrush("SurfaceBgBrush", "#0C0C0D");
            SetBrush("SurfaceNavBrush", "#17181A");
            SetBrush("SurfaceSecondaryBrush", "#17181A");
            SetBrush("SurfacePanelBrush", "#1C1D20");
            SetBrush("SurfaceElevatedBrush", "#1C1D20");
            SetBrush("SurfaceControlBrush", "#222428");
            SetBrush("SurfaceHoverBrush", "#26282C");
            SetBrush("SurfaceSelectedBrush", "#30343A");
            SetBrush("SurfaceSelectionBrush", "#30343A");
            SetBrush("SurfaceTabInactiveBrush", "#17181A");
            SetBrush("SurfaceBadgeBrush", "#222428");
            SetBrush("SurfaceOverlayDrawerBrush", "#F5141414");
            SetBrush("SurfaceOverlayDialogBrush", "#F50E0E0E");
            SetBrush("SurfaceConfirmBackdropBrush", "#B80A0B0C");
            SetBrush("SurfaceBackdropScrimBrush", "#990A0B0C");
            SetBrush("ScrollThumbBrush", "#303338");
            SetBrush("ScrollThumbHoverBrush", "#4C5058");
            SetBrush("ScrollThumbDragBrush", "#646974");
            SetBrush("TextPrimaryBrush", "#EEEEEE");
            SetBrush("TextSecondaryBrush", "#A5A8AE");
            SetBrush("TextMutedBrush", "#9DA3AE");
            SetBrush("BorderSubtleBrush", "#34363A");
            SetBrush("BorderFocusBrush", "#5E6672");
        }

        if (a.CategoryAccentsEnabled)
        {
            SetBrush("AccentFilesBrush", "#81A1C1");
            SetBrush("AccentDevelopmentBrush", "#B48EAD");
            SetBrush("AccentPackagesBrush", "#88C0D0");
            SetBrush("AccentAiBrush", "#C4B5D4");
        }
        else
        {
            string neutral = hc ? "#FFFFFF" : "#BDBDBD";
            SetBrush("AccentFilesBrush", neutral);
            SetBrush("AccentDevelopmentBrush", neutral);
            SetBrush("AccentPackagesBrush", neutral);
            SetBrush("AccentAiBrush", neutral);
        }

        foreach (WorkCtlTerminal.Workspaces.TerminalPaneRuntime term in _paneRegistry.GetAllTerminals())
        {
            term.Canvas.ApplyAppearance(a.FontFamily, a.FontSize, a.LineSpacingMultiplier, a.CursorShape, hc);
        }
    }

    private void ApplyModuleVisibilitySettings(ModulesSettings m)
    {
        // Visibility is enforced dynamically in the compact Tools menu and Command Palette
        // without destroying backends or crowding the terminal-first toolbar.
        _ = m;
    }

    private static string FormatLabelWithChord(string baseLabel, IReadOnlyDictionary<string, string> shortcuts, string actionId)
    {
        string chord = ShortcutRegistry.GetChord(shortcuts, actionId);
        return string.IsNullOrEmpty(chord) ? baseLabel : $"{baseLabel} ({chord})";
    }

    private void UpdateTopBarTooltips(IReadOnlyDictionary<string, string> shortcuts)
    {
        BtnNewDefaultTab.ToolTip = FormatLabelWithChord("New Default Shell Tab", shortcuts, "terminal.new_tab");
        BtnProfilePicker.ToolTip = FormatLabelWithChord("Shell Profile Picker", shortcuts, "terminal.profile_picker");
        BtnWorkspaceMenu.ToolTip = FormatLabelWithChord("Workspace & Preset Menu", shortcuts, "workspace.preset_picker");
        BtnToolsMenu.ToolTip = FormatLabelWithChord("Workstation Tools & Modules", shortcuts, "open.tools");
        BtnShortcutsRef.ToolTip = FormatLabelWithChord("Keyboard Shortcut Quick Reference", shortcuts, "open.shortcut_reference");
        BtnTopSettings.ToolTip = FormatLabelWithChord("Open Settings", shortcuts, "open.settings");
        if (_activeTerminalRuntime is { } activeTerm)
            UpdateProfileFooter(activeTerm);
        if (ShortcutRefOverlay.Visibility == Visibility.Visible)
            PopulateShortcutReference(ShortcutRefSearchBox.Text);
    }

    private void UpdateAdaptiveOverlayLayout()
    {
        double w = ActualWidth;
        bool narrow = w > 0 && w < 960;

        void ApplyToDrawer(Border drawer)
        {
            if (narrow)
            {
                drawer.HorizontalAlignment = HorizontalAlignment.Stretch;
                drawer.Width = double.NaN;
                drawer.BorderThickness = new Thickness(0);
            }
            else
            {
                drawer.HorizontalAlignment = HorizontalAlignment.Right;
                drawer.Width = Math.Clamp(w * 0.44, 420, 620);
                drawer.BorderThickness = new Thickness(1, 0, 0, 0);
            }
        }

        ApplyToDrawer(ModuleOverlay);
        ApplyToDrawer(AssistantOverlay);
    }

    private void OnNewDefaultTab(object sender, RoutedEventArgs e)
        => OpenNewTab(_effectiveSettings.Startup.ResolveShellProfile(), ResolveDefaultStartingDirectory());

    private void OnOpenProfilePicker(object sender, RoutedEventArgs e) => OpenProfilePickerMenu();

    private void OpenProfilePickerMenu()
    {
        var menu = new ContextMenu
        {
            Background = SemanticBrush("SurfaceSecondaryBrush"),
            Foreground = SemanticBrush("TextPrimaryBrush"),
            BorderBrush = SemanticBrush("BorderSubtleBrush")
        };

        void AddProfile(string label, TerminalShellProfile profile)
        {
            string exe = ResolveShellExecutableForDisplay(profile);
            bool found = File.Exists(exe) || exe.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase);
            var mi = new MenuItem
            {
                Header = $"{label}  ({(found ? Path.GetFileName(exe) : "fallback")})",
                Foreground = SemanticBrush("TextPrimaryBrush"),
                Background = SemanticBrush("SurfaceSecondaryBrush")
            };
            mi.Click += (_, _) => OpenNewTab(profile, ResolveDefaultStartingDirectory());
            menu.Items.Add(mi);
        }

        AddProfile("PowerShell 7 (Recommended)", TerminalShellProfile.PowerShell);
        AddProfile("Windows PowerShell 5.1", TerminalShellProfile.WindowsPowerShell);
        AddProfile("Command Prompt (CMD)", TerminalShellProfile.Cmd);

        menu.PlacementTarget = BtnProfilePicker;
        menu.IsOpen = true;
    }

    private void OnOpenToolsMenu(object sender, RoutedEventArgs e) => OpenToolsMenu();

    private void OpenToolsMenu()
    {
        var vis = new HashSet<string>(_effectiveSettings.Modules.VisibleCategories, StringComparer.OrdinalIgnoreCase);
        IReadOnlyDictionary<string, string> sc = _effectiveSettings.Shortcuts;
        string Chord(string id) => ShortcutRegistry.GetChord(sc, id);

        var menu = new ContextMenu
        {
            Background = SemanticBrush("SurfaceSecondaryBrush"),
            Foreground = SemanticBrush("TextPrimaryBrush"),
            BorderBrush = SemanticBrush("BorderSubtleBrush")
        };

        void AddTool(string category, string label, string actionId, Action onClick)
        {
            var mi = new MenuItem
            {
                Header = $"[{category}]  {label}",
                InputGestureText = Chord(actionId),
                Foreground = SemanticBrush("TextPrimaryBrush"),
                Background = SemanticBrush("SurfaceSecondaryBrush")
            };
            mi.Click += (_, _) => onClick();
            menu.Items.Add(mi);
        }

        if (vis.Contains("Machine")) AddTool("Machine", "Task Manager", "open.tasks", ToggleTasksOverlay);
        if (vis.Contains("Filesystem")) AddTool("Files", "Files Explorer", "open.files", ToggleFilesOverlay);
        if (vis.Contains("Development")) AddTool("Development", "Projects & Runtimes (WSCTL / ULVO / UTAVO)", "open.projects", ToggleProjectsOverlay);
        if (vis.Contains("Development")) AddTool("Development", "Development Services (Read-Only)", "open.services", OpenDevelopmentServicesSurface);
        if (vis.Contains("Packages")) AddTool("Packages", "Packages (WinGet & Scoop)", "open.packages", TogglePackagesOverlay);
        if (vis.Contains("Intelligence")) AddTool("Intelligence", "Local AI Assistant", "open.assistant", () => ToggleAssistantOverlay());
        if (vis.Contains("Reference")) AddTool("Reference", "Unified Command Guide", "open.guide", ToggleGuideOverlay);
        menu.Items.Add(new Separator());
        AddTool("Navigation", "Command Palette", "open.palette", ToggleCommandPalette);
        AddTool("Navigation", "Keyboard Shortcut Reference", "open.shortcut_reference", ToggleShortcutReference);

        menu.PlacementTarget = BtnToolsMenu;
        menu.IsOpen = true;
    }

    private void OnToggleShortcutReference(object sender, RoutedEventArgs e) => ToggleShortcutReference();

    private void OnCloseShortcutReference(object sender, RoutedEventArgs e) => CloseShortcutReference();

    private void OnShortcutRefOpenEditor(object sender, RoutedEventArgs e)
    {
        CloseShortcutReference();
        ToggleSettingsOverlay("shortcuts");
    }

    private void OnShortcutRefSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (ShortcutRefOverlay.Visibility == Visibility.Visible)
            PopulateShortcutReference(ShortcutRefSearchBox.Text);
    }

    private void ToggleShortcutReference()
    {
        if (ShortcutRefOverlay.Visibility == Visibility.Visible)
        {
            CloseShortcutReference();
            return;
        }
        ShortcutRefSearchBox.Text = string.Empty;
        PopulateShortcutReference(null);
        ShortcutRefOverlay.Visibility = Visibility.Visible;
        ShortcutRefSearchBox.Focus();
    }

    private void CloseShortcutReference()
    {
        ShortcutRefOverlay.Visibility = Visibility.Collapsed;
        FocusActivePane();
    }

    private void ReleaseFocusToWorkCtlChrome()
    {
        _focusReleasedToChrome = true;
        BtnToolsMenu.Focus();
        Keyboard.Focus(BtnToolsMenu);
        string focusChord = ShortcutRegistry.GetChord(_effectiveSettings.Shortcuts, "terminal.focus");
        string returnHint = string.IsNullOrEmpty(focusChord)
            ? "Click the terminal to return focus."
            : $"Press {focusChord} to return focus to terminal.";
        StatusText.Text = $"Focus released to WorkCtl chrome (active shell unchanged). {returnHint}";
    }

    private sealed record ShortcutRefRowData(
        string ActionId,
        string Label,
        string Category,
        string ScopeText,
        string ChordDisplay,
        string StateLabel,
        string OwnershipNote,
        string Description,
        string SearchHaystack);

    private void OnShortcutRefSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ShortcutRefList.SelectedItem is ListBoxItem { Tag: ShortcutRefRowData row })
        {
            TxtShortcutRefDetail.Text =
                $"{row.Label}  ({row.ChordDisplay})\n" +
                $"Category: {row.Category} · Context: {row.ScopeText} · State: {row.StateLabel}\n" +
                $"Ownership: {row.OwnershipNote}\n" +
                $"{row.Description}";
            ShortcutRefDetailPanel.Visibility = Visibility.Visible;
        }
        else
        {
            ShortcutRefDetailPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void PopulateShortcutReference(string? filter)
    {
        ShortcutRefList.Items.Clear();
        ShortcutRefDetailPanel.Visibility = Visibility.Collapsed;

        ShortcutScope activeScope = GetActiveShortcutScope();
        ForegroundInputRoutingMode routingMode = _effectiveSettings.Terminal.ResolveForegroundInputRoutingMode();
        string escChord = ShortcutRegistry.GetChord(_effectiveSettings.Shortcuts, "terminal.release_focus_to_workctl");
        string escDisplay = string.IsNullOrEmpty(escChord) ? "(Unbound)" : escChord;
        string ctrlWState = _effectiveSettings.Terminal.EnableCtrlWCloseTab
            ? "Enabled (WorkCtl-owned panes only; never Neovim/foreground/alt-screen)"
            : "Disabled in Settings";
        TxtShortcutRefSubtitle.Text =
            $"Active Context: {activeScope} · Foreground Routing: {routingMode} · Escape Hatch: {escDisplay} · Ctrl+W Close Tab: {ctrlWState}";

        string q = (filter ?? string.Empty).Trim();
        var rows = new List<ShortcutRefRowData>(ShortcutRegistry.Actions.Count + ShortcutRegistry.ShellOwnedShortcuts.Count + 2);

        // Detect active shortcut conflicts across overlapping scopes
        var conflictIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var boundList = ShortcutRegistry.Actions
            .Select(a => (Action: a, Chord: ShortcutRegistry.GetChord(_effectiveSettings.Shortcuts, a.ActionId)))
            .Where(x => !string.IsNullOrEmpty(x.Chord))
            .ToList();
        for (int i = 0; i < boundList.Count; i++)
        {
            for (int j = i + 1; j < boundList.Count; j++)
            {
                if (string.Equals(boundList[i].Chord, boundList[j].Chord, StringComparison.OrdinalIgnoreCase) &&
                    ShortcutRegistry.ScopesOverlap(boundList[i].Action.Scope, boundList[j].Action.Scope))
                {
                    conflictIds.Add(boundList[i].Action.ActionId);
                    conflictIds.Add(boundList[j].Action.ActionId);
                }
            }
        }

        // Explicit Ctrl+W policy entry (reflects live EnableCtrlWCloseTab setting & ownership guardrails)
        bool ctrlWEnabled = _effectiveSettings.Terminal.EnableCtrlWCloseTab;
        rows.Add(new ShortcutRefRowData(
            ActionId: "workspace.close_focused_tab.ctrl_w",
            Label: "Close Focused Tab",
            Category: "Workspace",
            ScopeText: "Terminal / Surface",
            ChordDisplay: "Ctrl+W",
            StateLabel: ctrlWEnabled ? "Active" : "Disabled",
            OwnershipNote: ctrlWEnabled
                ? "WorkCtl closes the focused pane/tab only when WorkCtl owns input; never intercepts Neovim, foreground apps, alternate-screen apps, modals, overlays, or Unknown states."
                : "Disabled via Settings (Terminal > Enable Ctrl+W Close Tab). Passed through to shell/apps; use Alt+Shift+W or tab context menu to close panes.",
            Description: "Closes the active pane/session tab with running-process and last-tab safeguards.",
            SearchHaystack: "workspace.close_focused_tab.ctrl_w close focused tab workspace terminal ctrl+w neovim ownership"));

        foreach (ShortcutActionDescriptor act in ShortcutRegistry.Actions)
        {
            string chord = ShortcutRegistry.GetChord(_effectiveSettings.Shortcuts, act.ActionId);
            bool isUnbound = string.IsNullOrEmpty(chord);
            string chordDisplay = isUnbound ? "(Unbound)" : chord;
            bool isOverride = ShortcutRegistry.IsCustomized(_effectiveSettings.Shortcuts, act.ActionId);
            bool isConflict = conflictIds.Contains(act.ActionId);

            string stateLabel = isConflict
                ? "Conflict"
                : isUnbound
                    ? "Disabled"
                    : isOverride
                        ? "Custom"
                        : "Default";

            string ownershipNote = act.Scope == ShortcutScope.Terminal
                ? $"WorkCtl terminal action (routing mode: {routingMode}; yields to foreground/alternate-screen apps)."
                : $"WorkCtl {act.Scope} shortcut.";

            rows.Add(new ShortcutRefRowData(
                ActionId: act.ActionId,
                Label: act.Label,
                Category: act.Category,
                ScopeText: act.Scope.ToString(),
                ChordDisplay: chordDisplay,
                StateLabel: stateLabel,
                OwnershipNote: ownershipNote,
                Description: act.Description,
                SearchHaystack: $"{act.ActionId} {act.Label} {act.Category} {act.Scope} {chordDisplay} {stateLabel} {act.Description}"));
        }

        foreach ((string chord, string owner, string reason) in ShortcutRegistry.ShellOwnedShortcuts)
        {
            rows.Add(new ShortcutRefRowData(
                ActionId: $"shell.{chord.ToLowerInvariant()}",
                Label: owner,
                Category: "Shell Owned",
                ScopeText: "Native Shell",
                ChordDisplay: chord,
                StateLabel: "Shell Owned",
                OwnershipNote: "Protected native shell shortcut — never intercepted by WorkCtl.",
                Description: reason,
                SearchHaystack: $"shell owned native psreadline {chord} {owner} {reason}"));
        }

        string? lastCategory = null;
        foreach (ShortcutRefRowData row in rows)
        {
            if (!string.IsNullOrEmpty(q) && !row.SearchHaystack.Contains(q, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!string.Equals(lastCategory, row.Category, StringComparison.OrdinalIgnoreCase))
            {
                lastCategory = row.Category;
                var headerItem = new ListBoxItem
                {
                    IsEnabled = false,
                    Focusable = false,
                    Padding = new Thickness(6, 8, 6, 3),
                    Content = new TextBlock
                    {
                        Text = row.Category.ToUpperInvariant(),
                        FontSize = 10,
                        FontWeight = FontWeights.SemiBold,
                        FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                        Foreground = TryFindResource("TextMutedBrush") as Brush ?? Brushes.Gray
                    }
                };
                ShortcutRefList.Items.Add(headerItem);
            }

            ShortcutRefList.Items.Add(BuildShortcutReferenceRowItem(row));
        }

        if (ShortcutRefList.Items.Count == 0)
        {
            ShortcutRefList.Items.Add(new ListBoxItem
            {
                IsEnabled = false,
                Padding = new Thickness(10, 12, 10, 12),
                Content = new TextBlock
                {
                    Text = $"No keyboard shortcuts match \"{q}\". Try searching by action, chord (e.g. Ctrl+W), category, or context.",
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = TryFindResource("TextSecondaryBrush") as Brush ?? Brushes.Gray
                }
            });
        }
    }

    private ListBoxItem BuildShortcutReferenceRowItem(ShortcutRefRowData row)
    {
        var grid = new Grid { Margin = new Thickness(2, 3, 2, 3) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftStack = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
        leftStack.Children.Add(new TextBlock
        {
            Text = row.Label,
            FontWeight = FontWeights.SemiBold,
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = TryFindResource("TextPrimaryBrush") as Brush ?? Brushes.White
        });
        leftStack.Children.Add(new TextBlock
        {
            Text = row.Description,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 1, 0, 0),
            Foreground = TryFindResource("TextSecondaryBrush") as Brush ?? Brushes.LightGray
        });
        Grid.SetColumn(leftStack, 0);
        grid.Children.Add(leftStack);

        var rightPanel = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        // Context pill
        rightPanel.Children.Add(new Border
        {
            Background = TryFindResource("SurfaceSecondaryBrush") as Brush ?? Brushes.DimGray,
            BorderBrush = TryFindResource("BorderSubtleBrush") as Brush ?? Brushes.Gray,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(0, 0, 6, 0),
            Child = new TextBlock
            {
                Text = row.ScopeText,
                FontSize = 10,
                Foreground = TryFindResource("TextSecondaryBrush") as Brush ?? Brushes.LightGray
            }
        });

        // State / ownership pill
        Brush stateFg = row.StateLabel switch
        {
            "Conflict" => TryFindResource("AccentErrorBrush") as Brush ?? Brushes.IndianRed,
            "Custom" => TryFindResource("AccentAiBrush") as Brush ?? Brushes.CornflowerBlue,
            "Disabled" => TryFindResource("AccentWarningBrush") as Brush ?? Brushes.Goldenrod,
            "Shell Owned" => TryFindResource("TextMutedBrush") as Brush ?? Brushes.Gray,
            _ => TryFindResource("TextSecondaryBrush") as Brush ?? Brushes.Silver
        };
        rightPanel.Children.Add(new Border
        {
            Background = TryFindResource("SurfaceElevatedBrush") as Brush ?? Brushes.DimGray,
            BorderBrush = TryFindResource("BorderSubtleBrush") as Brush ?? Brushes.Gray,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(0, 0, 8, 0),
            Child = new TextBlock
            {
                Text = row.StateLabel,
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Foreground = stateFg
            }
        });

        // Keycap chord badge
        rightPanel.Children.Add(new Border
        {
            Background = TryFindResource("SurfaceSelectionBrush") as Brush ?? Brushes.DarkSlateGray,
            BorderBrush = TryFindResource("BorderSubtleBrush") as Brush ?? Brushes.Gray,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(8, 2, 8, 2),
            MinWidth = 72,
            Child = new TextBlock
            {
                Text = row.ChordDisplay,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = TryFindResource("TextPrimaryBrush") as Brush ?? Brushes.White
            }
        });

        Grid.SetColumn(rightPanel, 1);
        grid.Children.Add(rightPanel);

        return new ListBoxItem
        {
            Content = grid,
            Tag = row,
            ToolTip = $"{row.Label} ({row.ChordDisplay}) — {row.OwnershipNote}",
            Padding = new Thickness(8, 5, 8, 5),
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
    }

    private void OnToggleSettings(object sender, RoutedEventArgs e) => ToggleSettingsOverlay();

    private void ToggleSettingsOverlay(string? initialCategory = null)
    {
        if (SettingsOverlay.Visibility == Visibility.Visible)
        {
            CancelAndCloseSettings();
            return;
        }

        CloseOverlay();
        CloseAssistantOverlay();

        _settingsDraft = _effectiveSettings.Clone();
        _settingsDirty = false;
        _activeSettingsCategoryId = initialCategory ?? _activeSettingsCategoryId;
        SettingsSearchBox.Text = string.Empty;
        SettingsValidationBanner.Visibility = Visibility.Collapsed;
        UpdateDirtyIndicator();
        PopulateSettingsCategories(null);
        SettingsOverlay.Visibility = Visibility.Visible;
        SettingsSearchBox.Focus();
    }

    private void CancelAndCloseSettings(bool forceDiscard = false)
    {
        if (!forceDiscard && _settingsDirty)
        {
            ShowDarkConfirmation(
                "Unsaved Settings",
                "You have unsaved Settings changes. Discard changes and restore previous appearance?",
                "Discard",
                () => CancelAndCloseSettings(forceDiscard: true));
            return;
        }

        _capturingShortcutActionId = null;
        _settingsGate.CancelCurrent();
        _settingsDraft = null;
        _settingsDirty = false;
        // Revert any live Appearance preview immediately!
        ApplyEffectiveSettings(_effectiveSettings);
        SettingsOverlay.Visibility = Visibility.Collapsed;
        FocusActivePane();
        StatusText.Text = "Settings closed — active shell session preserved.";
    }

    private void CancelShortcutCaptureIfActive()
    {
        if (_capturingShortcutActionId is null)
            return;
        _capturingShortcutActionId = null;
        if (SettingsOverlay.Visibility == Visibility.Visible && _settingsDraft is not null)
            RenderSettingsPage("shortcuts", SettingsSearchBox.Text);
    }

    private void MarkSettingsDirty(bool previewAppearance = false)
    {
        _settingsDirty = true;
        UpdateDirtyIndicator();
        if (previewAppearance && _settingsDraft is not null)
        {
            ApplyThemeAndAppearancePreview(_settingsDraft.Appearance);
            _telemetryLogger.Emit(
                "WorkCtlTerminal",
                TelemetryCategory.EssentialDiagnostics,
                DiagnosticSeverity.Info,
                "settings.theme_preview",
                _settingsDraft.Appearance.Theme.Equals("HighContrast", StringComparison.OrdinalIgnoreCase)
                    ? "high_contrast"
                    : "quiet_graphite");
        }
    }

    private void UpdateDirtyIndicator()
    {
        TxtSettingsDirtyState.Text = _settingsDirty ? "● Unsaved changes" : "All changes saved";
        TxtSettingsDirtyState.Foreground = SemanticBrush(_settingsDirty ? "AccentWarningBrush" : "TextSecondaryBrush");
    }

    private void PopulateSettingsCategories(string? searchQuery)
    {
        IReadOnlyList<SettingsSearchEntry> matches = SettingsSearchCatalog.Search(searchQuery);
        var matchedIds = new HashSet<string>(matches.Select(m => m.CategoryId), StringComparer.OrdinalIgnoreCase);

        _visibleSettingsCategories = string.IsNullOrWhiteSpace(searchQuery)
            ? [.. AllSettingsCategories]
            : AllSettingsCategories.Where(c => matchedIds.Contains(c.Id)).ToList();

        SettingsCategoryList.Items.Clear();
        ListBoxItem? itemToSelect = null;
        string? lastGroup = null;

        foreach (SettingsCategoryItem cat in _visibleSettingsCategories)
        {
            if (!string.Equals(lastGroup, cat.Group, StringComparison.Ordinal))
            {
                var header = new ListBoxItem
                {
                    Content = new TextBlock
                    {
                        Text = cat.Group,
                        FontSize = 10,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = SemanticBrush("TextMutedBrush"),
                        Margin = new Thickness(4, lastGroup is null ? 2 : 10, 4, 2)
                    },
                    IsEnabled = false,
                    Focusable = false,
                    IsHitTestVisible = false,
                    Padding = new Thickness(4, 2, 4, 2),
                    Background = Brushes.Transparent
                };
                SettingsCategoryList.Items.Add(header);
                lastGroup = cat.Group;
            }

            var pageItem = new ListBoxItem
            {
                Content = cat.Title,
                Tag = cat.Id,
                Padding = new Thickness(14, 6, 8, 6),
                FontSize = 12
            };
            System.Windows.Automation.AutomationProperties.SetName(pageItem, $"{cat.Group}: {cat.Title}");
            SettingsCategoryList.Items.Add(pageItem);

            if (itemToSelect is null || cat.Id.Equals(_activeSettingsCategoryId, StringComparison.OrdinalIgnoreCase))
            {
                if (cat.Id.Equals(_activeSettingsCategoryId, StringComparison.OrdinalIgnoreCase) || itemToSelect is null)
                    itemToSelect = pageItem;
            }
        }

        if (itemToSelect is not null && itemToSelect.Tag is string selectedId)
        {
            SettingsCategoryList.SelectedItem = itemToSelect;
            _activeSettingsCategoryId = selectedId;
            RenderSettingsPage(_activeSettingsCategoryId, searchQuery);
        }
        else
        {
            SettingsContentHost.Children.Clear();
            SettingsContentHost.Children.Add(MakeHelpText($"No settings match '{searchQuery}'. Try 'larger text', 'disable AI', 'CMD', or 'slow packages'."));
        }
    }

    private void OnSettingsSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (SettingsOverlay.Visibility != Visibility.Visible) return;
        PopulateSettingsCategories(SettingsSearchBox.Text);
    }

    private void OnSettingsCategoryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SettingsCategoryList.SelectedItem is not ListBoxItem { Tag: string catId })
            return;
        _activeSettingsCategoryId = catId;
        RenderSettingsPage(_activeSettingsCategoryId, SettingsSearchBox.Text);
    }

    private void OnSettingsCancel(object sender, RoutedEventArgs e) => CancelAndCloseSettings();

    private void OnSettingsApply(object sender, RoutedEventArgs e) => SaveSettingsDraft(closeAfterSave: false);

    private void OnSettingsSaveAndClose(object sender, RoutedEventArgs e) => SaveSettingsDraft(closeAfterSave: true);

    private void SaveSettingsDraft(bool closeAfterSave)
    {
        if (_settingsDraft is null) return;

        SettingsValidationResult val = WorkCtlSettingsValidator.Validate(_settingsDraft);
        if (!val.IsValid)
        {
            TxtSettingsValidationMessage.Text = "Cannot save invalid settings: " +
                string.Join(" | ", val.Errors.Select(err => $"{err.Field}: {err.Message}"));
            SettingsValidationBanner.Visibility = Visibility.Visible;
            return;
        }

        SettingsSaveResult save = _settingsStore.Save(_settingsDraft, _loadedSettingsRevision, forceOverwrite: false);
        if (save.IsBusy)
        {
            _telemetryLogger.Emit("WorkCtlTerminal", TelemetryCategory.EssentialDiagnostics, DiagnosticSeverity.Warning, "settings.saved", "busy");
            TxtSettingsValidationMessage.Text = save.ErrorMessage ?? "Settings file is currently locked by another WorkCtl process. Your pending changes were preserved — retry saving shortly.";
            SettingsValidationBanner.Visibility = Visibility.Visible;
            StatusText.Text = "Settings file busy; pending edits preserved — retry Save.";
            return;
        }
        if (save.ConflictDetected)
        {
            PromptRevisionBoundOverwrite(save, closeAfterSave);
            return;
        }

        CompleteSettingsSave(save, closeAfterSave);
    }

    private void PromptRevisionBoundOverwrite(SettingsSaveResult conflictResult, bool closeAfterSave)
    {
        long approvedConflictRevision = conflictResult.SavedRevision;
        ShowDarkConfirmation(
            conflictResult.StaleOverwriteApproval ? "Settings Changed Again" : "Settings Conflict Detected",
            $"{conflictResult.ErrorMessage}\n\nOverwrite disk revision {approvedConflictRevision} with your current draft?",
            "Overwrite",
            () =>
            {
                if (_settingsDraft is null) return;
                SettingsSaveResult forced = _settingsStore.Save(
                    _settingsDraft,
                    _loadedSettingsRevision,
                    forceOverwrite: true,
                    expectedConflictRevision: approvedConflictRevision);
                CompleteSettingsSave(forced, closeAfterSave);
            });
    }

    private void CompleteSettingsSave(SettingsSaveResult save, bool closeAfterSave)
    {
        if (_settingsDraft is null) return;
        if (save.IsBusy)
        {
            _telemetryLogger.Emit("WorkCtlTerminal", TelemetryCategory.EssentialDiagnostics, DiagnosticSeverity.Warning, "settings.saved", "busy");
            TxtSettingsValidationMessage.Text = save.ErrorMessage ?? "Settings file is currently locked by another WorkCtl process. Your pending changes were preserved — retry saving shortly.";
            SettingsValidationBanner.Visibility = Visibility.Visible;
            StatusText.Text = "Settings file busy; pending edits preserved — retry Save.";
            return;
        }
        if (save.StaleOverwriteApproval || save.ConflictDetected)
        {
            _telemetryLogger.Emit("WorkCtlTerminal", TelemetryCategory.EssentialDiagnostics, DiagnosticSeverity.Warning, "settings.saved", "conflict_stale");
            PromptRevisionBoundOverwrite(save, closeAfterSave);
            return;
        }
        if (!save.Succeeded)
        {
            _telemetryLogger.Emit("WorkCtlTerminal", TelemetryCategory.EssentialDiagnostics, DiagnosticSeverity.Warning, "settings.saved", "failed");
            TxtSettingsValidationMessage.Text = save.ErrorMessage ?? "Settings save failed.";
            SettingsValidationBanner.Visibility = Visibility.Visible;
            return;
        }

        SettingsValidationBanner.Visibility = Visibility.Collapsed;
        _effectiveSettings = _settingsDraft.Clone();
        _loadedSettingsRevision = save.SavedRevision;
        _settingsDirty = false;
        ApplyEffectiveSettings(_effectiveSettings);
        UpdateDirtyIndicator();
        _telemetryLogger.Emit("WorkCtlTerminal", TelemetryCategory.EssentialDiagnostics, DiagnosticSeverity.Info, "settings.saved", "ok");
        StatusText.Text = $"Settings saved (rev {save.SavedRevision}) to {_settingsStore.SettingsFilePath}";

        if (closeAfterSave)
        {
            _settingsGate.CancelCurrent();
            SettingsOverlay.Visibility = Visibility.Collapsed;
            FocusActivePane();
        }
    }

    private void OnSettingsRestoreSection(object sender, RoutedEventArgs e)
    {
        if (_settingsDraft is null) return;
        WorkCtlSettings defs = WorkCtlSettings.CreateDefaults();
        switch (_activeSettingsCategoryId)
        {
            case "startup": _settingsDraft.Startup = defs.Startup; break;
            case "appearance": _settingsDraft.Appearance = defs.Appearance; break;
            case "terminal": _settingsDraft.Terminal = defs.Terminal; break;
            case "shortcuts": _settingsDraft.Shortcuts = defs.Shortcuts; break;
            case "modules": _settingsDraft.Modules = defs.Modules; break;
            case "assistant": _settingsDraft.Assistant = defs.Assistant; break;
            case "learning": _settingsDraft.Learning = defs.Learning; break;
            case "performance": _settingsDraft.Performance = defs.Performance; break;
            case "agent": _settingsDraft.Agent = defs.Agent; break;
        }
        MarkSettingsDirty(previewAppearance: _activeSettingsCategoryId == "appearance");
        RenderSettingsPage(_activeSettingsCategoryId, SettingsSearchBox.Text);
    }

    private void OnSettingsRestoreAll(object sender, RoutedEventArgs e)
    {
        if (_settingsDraft is null) return;
        ShowDarkConfirmation(
            "Restore All Defaults",
            "Restore all WorkCtl settings to their factory defaults? Click Save to persist.",
            "Restore Defaults",
            () =>
            {
                _settingsDraft = WorkCtlSettings.CreateDefaults();
                MarkSettingsDirty(previewAppearance: true);
                RenderSettingsPage(_activeSettingsCategoryId, SettingsSearchBox.Text);
            });
    }

    // --- Page Rendering Helpers ---

    private TextBlock MakeSectionHeader(string title, string subtitle)
    {
        var tb = new TextBlock
        {
            Text = title,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = SemanticBrush("TextPrimaryBrush"),
            Margin = new Thickness(0, 0, 0, 4)
        };
        SettingsContentHost.Children.Add(tb);
        SettingsContentHost.Children.Add(new TextBlock
        {
            Text = subtitle,
            FontSize = 11,
            Foreground = SemanticBrush("TextSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });
        return tb;
    }

    private TextBlock MakeHelpText(string text, string brushKey = "TextSecondaryBrush") => new()
    {
        Text = text,
        FontSize = 11,
        Foreground = SemanticBrush(brushKey),
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 2, 0, 8)
    };

    private void AddSettingRow(string label, string description, string timingTag, UIElement control)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 2) };
        header.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = SemanticBrush("TextPrimaryBrush"),
            VerticalAlignment = VerticalAlignment.Center
        });
        header.Children.Add(new TextBlock
        {
            Text = $"  [{timingTag}]",
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 10,
            Foreground = SemanticBrush("TextSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center
        });
        panel.Children.Add(header);
        panel.Children.Add(new TextBlock
        {
            Text = description,
            FontSize = 11,
            Foreground = SemanticBrush("TextSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 5)
        });
        panel.Children.Add(control);
        SettingsContentHost.Children.Add(panel);
    }

    private ComboBox MakeCombo(IEnumerable<string> options, string selected, Action<string> onChange)
    {
        var cb = new ComboBox
        {
            Width = 300,
            HorizontalAlignment = HorizontalAlignment.Left,
            FontSize = 12,
            Padding = new Thickness(6, 3, 6, 3)
        };
        foreach (string o in options) cb.Items.Add(o);
        cb.SelectedItem = selected;
        cb.SelectionChanged += (_, _) =>
        {
            if (cb.SelectedItem is string val) onChange(val);
        };
        return cb;
    }

    private TextBox MakeTextBox(string initial, double width, Action<string> onChange)
    {
        var tb = new TextBox
        {
            Text = initial,
            Width = width,
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = SemanticBrush("SurfaceSecondaryBrush"),
            Foreground = SemanticBrush("TextPrimaryBrush"),
            BorderBrush = SemanticBrush("BorderSubtleBrush"),
            CaretBrush = SemanticBrush("TextPrimaryBrush"),
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 12,
            Padding = new Thickness(6, 4, 6, 4)
        };
        tb.TextChanged += (_, _) => onChange(tb.Text);
        return tb;
    }

    private CheckBox MakeCheckBox(string text, bool isChecked, Action<bool> onChange)
    {
        var chk = new CheckBox
        {
            Content = text,
            IsChecked = isChecked,
            Foreground = SemanticBrush("TextPrimaryBrush"),
            FontSize = 12
        };
        chk.Checked += (_, _) => onChange(true);
        chk.Unchecked += (_, _) => onChange(false);
        return chk;
    }

    private void RenderSettingsPage(string categoryId, string? searchQuery)
    {
        SettingsContentHost.Children.Clear();
        if (_settingsDraft is null) return;
        WorkCtlSettings d = _settingsDraft;

        if (!string.IsNullOrWhiteSpace(_lastSettingsLoadNotice))
        {
            SettingsContentHost.Children.Add(MakeHelpText($"Settings Load Notice: {_lastSettingsLoadNotice}", "AccentWarningBrush"));
        }

        switch (categoryId)
        {
            case "startup": RenderStartupPage(d); break;
            case "appearance": RenderAppearancePage(d); break;
            case "terminal": RenderTerminalPage(d); break;
            case "shortcuts": RenderShortcutsPage(d, searchQuery); break;
            case "modules": RenderModulesPage(d); break;
            case "integrations": RenderIntegrationsPage(); break;
            case "intelligence": RenderIntelligencePage(d); break;
            case "assistant": RenderAssistantPage(d); break;
            case "learning": RenderLearningPage(d); break;
            case "performance": RenderPerformancePage(d); break;
            case "security": RenderSecurityPage(); break;
            case "agent": RenderAgentPage(d); break;
            case "diagnostics": RenderDiagnosticsPage(d); break;
        }
    }

    private void RenderStartupPage(WorkCtlSettings d)
    {
        MakeSectionHeader("Startup & Shell Profiles", "Configure default shell, starting directory, and tab closing confirmation. Changing defaults never restarts active shells.");

        AddSettingRow("Default Shell", "Shell profile launched when opening a new tab. Prefers PowerShell 7 when available.", "NEW TABS",
            MakeCombo(["PowerShell7", "WindowsPowerShell", "Cmd"], d.Startup.DefaultShell, v => { d.Startup.DefaultShell = v; MarkSettingsDirty(); }));

        AddSettingRow("Starting Directory Mode", "Directory used for newly created terminal tabs.", "NEW TABS",
            MakeCombo(["WorkspaceRoot", "Inherit", "Custom"], d.Startup.StartingDirectoryMode, v => { d.Startup.StartingDirectoryMode = v; MarkSettingsDirty(); }));

        AddSettingRow("Custom Starting Directory", "Required only when Starting Directory Mode is set to Custom.", "NEW TABS",
            MakeTextBox(d.Startup.CustomStartingDirectory ?? string.Empty, 460, v => { d.Startup.CustomStartingDirectory = string.IsNullOrWhiteSpace(v) ? null : v.Trim(); MarkSettingsDirty(); }));

        AddSettingRow("Close Running Tab Confirmation", "Prompt before closing a tab with an active foreground command or child process.", "IMMEDIATE",
            MakeCheckBox("Confirm before closing a busy terminal tab", d.Startup.ConfirmCloseRunningTab, v => { d.Startup.ConfirmCloseRunningTab = v; MarkSettingsDirty(); }));

        AddSettingRow("Restore Workspace Layout on Startup", "Restore your saved named workspace layout on startup with fresh sessions (commands are never replayed). Saving a layout never auto-enables this.", "NEXT LAUNCH",
            MakeCheckBox("Restore saved named layout on startup", d.Layout.RestoreWorkspaceLayoutOnStartup, v =>
            {
                d.Layout.RestoreWorkspaceLayoutOnStartup = v;
                d.Layout.RestoreLayoutOnStartup = v;
                MarkSettingsDirty();
            }));

        AddSettingRow("Session Short Alias (wc)", "Opt-in session-scoped 'wc' alias for 'workctl' inside WorkCtl terminals (disabled by default; never shadows existing PATH commands).", "NEW TABS",
            MakeCheckBox("Enable opt-in session-scoped 'wc' alias", d.Terminal.EnableShortWcAlias, v => { d.Terminal.EnableShortWcAlias = v; MarkSettingsDirty(); }));

        SettingsContentHost.Children.Add(MakeHelpText("Detected Shell Profiles (read-only verification):", "TextPrimaryBrush"));
        foreach ((TerminalShellProfile p, string label) in new[] {
            (TerminalShellProfile.PowerShell, "PowerShell 7 (pwsh.exe)"),
            (TerminalShellProfile.WindowsPowerShell, "Windows PowerShell 5.1 (powershell.exe)"),
            (TerminalShellProfile.Cmd, "Command Prompt (cmd.exe)") })
        {
            string exe = ResolveShellExecutableForDisplay(p);
            string status = File.Exists(exe) || exe.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase) ? "Detected" : "Fallback / PATH";
            SettingsContentHost.Children.Add(MakeHelpText($"• {label}: [{status}] → {exe}"));
        }
    }

    private static string ResolveShellExecutableForDisplay(TerminalShellProfile profile)
    {
        string target = profile switch
        {
            TerminalShellProfile.PowerShell => "pwsh.exe",
            TerminalShellProfile.WindowsPowerShell => "powershell.exe",
            _ => "cmd.exe"
        };
        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                string candidate = Path.Combine(dir, target);
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return target;
    }

    private void RenderAppearancePage(WorkCtlSettings d)
    {
        MakeSectionHeader("Appearance & Accessibility", "Predominantly monochrome chrome with restrained semantic accents. Native terminal ANSI output is always preserved. Preview reverts on Cancel.");

        AddSettingRow("Application Theme", "Graphite (default near-black monochrome) or High Contrast (>= 4.5:1 text contrast).", "IMMEDIATE · LIVE PREVIEW",
            MakeCombo(["Graphite", "HighContrast"], d.Appearance.Theme, v => { d.Appearance.Theme = v; MarkSettingsDirty(previewAppearance: true); }));

        AddSettingRow("Semantic Category Accents", "Subtle 2px bars, badges, and status indicators for Files, Dev, Packages, and AI.", "IMMEDIATE · LIVE PREVIEW",
            MakeCheckBox("Enable restrained category accents", d.Appearance.CategoryAccentsEnabled, v => { d.Appearance.CategoryAccentsEnabled = v; MarkSettingsDirty(previewAppearance: true); }));

        AddSettingRow("Terminal Font Family", "Monospace font fallback chain for the ConPTY cell grid.", "IMMEDIATE · LIVE PREVIEW",
            MakeTextBox(d.Appearance.FontFamily, 380, v => { d.Appearance.FontFamily = v; MarkSettingsDirty(previewAppearance: true); }));

        AddSettingRow("Terminal Font Size (10–26 pt)", "Base font size for terminal output and zoom reset.", "IMMEDIATE · LIVE PREVIEW",
            MakeTextBox(d.Appearance.FontSize.ToString("F0"), 100, v =>
            {
                if (double.TryParse(v, out double fs)) { d.Appearance.FontSize = fs; MarkSettingsDirty(previewAppearance: fs is >= 10 and <= 26); }
            }));

        AddSettingRow("Line Spacing Multiplier (1.0–1.6)", "Vertical cell height multiplier.", "IMMEDIATE · LIVE PREVIEW",
            MakeTextBox(d.Appearance.LineSpacingMultiplier.ToString("F2"), 100, v =>
            {
                if (double.TryParse(v, out double ls)) { d.Appearance.LineSpacingMultiplier = ls; MarkSettingsDirty(previewAppearance: ls is >= 1.0 and <= 1.6); }
            }));

        AddSettingRow("Cursor Shape", "Cursor indicator rendered at the active shell cell.", "IMMEDIATE · LIVE PREVIEW",
            MakeCombo(["Underline", "Block", "Bar"], d.Appearance.CursorShape, v => { d.Appearance.CursorShape = v; MarkSettingsDirty(previewAppearance: true); }));

        AddSettingRow("Interface Density & Reduced Motion", "Compact chrome spacing and reduced motion preference.", "IMMEDIATE",
            MakeCheckBox("Reduced motion (disables non-essential animations)", d.Appearance.ReducedMotion, v => { d.Appearance.ReducedMotion = v; MarkSettingsDirty(); }));

        // Live Terminal Appearance Preview Box
        var previewBorder = new Border
        {
            Background = SemanticBrush("SurfaceSecondaryBrush"),
            BorderBrush = SemanticBrush("BorderSubtleBrush"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10),
            Margin = new Thickness(0, 6, 0, 8)
        };
        var pStack = new StackPanel();
        pStack.Children.Add(new TextBlock { Text = "LIVE APPEARANCE PREVIEW (reverts on Cancel)", FontSize = 10, Foreground = SemanticBrush("TextSecondaryBrush"), Margin = new Thickness(0, 0, 0, 6) });
        pStack.Children.Add(new TextBlock { Text = "PS E:\\Workspace\\Active\\WorkCtlNext> git status -sb", FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = Math.Clamp(d.Appearance.FontSize, 10, 26), Foreground = SemanticBrush("TextPrimaryBrush") });
        pStack.Children.Add(new TextBlock { Text = "[DIR] src/WorkCtlNext   [READY] 0 warnings   [WARN] Unsaved draft   [ERROR] Blocked path", FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 11, Foreground = SemanticBrush("AccentFilesBrush"), Margin = new Thickness(0, 4, 0, 0) });
        pStack.Children.Add(new TextBlock { Text = "Error red (#E58088) · Warning (#EBCB8B) · Success (#A3BE8C) · AI (#C4B5D4)", FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 11, Foreground = SemanticBrush("AccentErrorBrush"), Margin = new Thickness(0, 2, 0, 0) });
        previewBorder.Child = pStack;
        SettingsContentHost.Children.Add(previewBorder);
    }

    private void RenderTerminalPage(WorkCtlSettings d)
    {
        MakeSectionHeader("Terminal Input & Output", "Configure scrollback capacity, foreground input routing, selection copy, and multiline paste protection. Security-critical prompt-readiness checks cannot be disabled.");

        string escChord = ShortcutRegistry.GetChord(d.Shortcuts, "terminal.release_focus_to_workctl");
        string escDisplay = string.IsNullOrEmpty(escChord) ? "(Unbound)" : escChord;
        AddSettingRow("Foreground App Input Routing", $"Controls whether WorkCtl yields terminal shortcuts to interactive foreground console and TUI apps (vim/neovim/htop/less/python/ssh) when active. Escape hatch ({escDisplay}) always returns focus to WorkCtl.", "IMMEDIATE",
            MakeCombo(["Auto", "TerminalPriority", "WorkCtlPriority"], d.Terminal.ForegroundInputRoutingMode, v => { d.Terminal.ForegroundInputRoutingMode = v; MarkSettingsDirty(); }));

        AddSettingRow("Scrollback Capacity (200–20,000 lines)", "Lines retained per terminal buffer.", "NEW TABS",
            MakeTextBox(d.Terminal.ScrollbackCapacity.ToString(), 120, v =>
            {
                if (int.TryParse(v, out int cap)) { d.Terminal.ScrollbackCapacity = cap; MarkSettingsDirty(); }
            }));

        AddSettingRow("Copy on Select", "Automatically copy selected terminal text to clipboard when releasing the mouse button (default: Off).", "IMMEDIATE",
            MakeCheckBox("Enable Copy on Select", d.Terminal.CopyOnSelect, v => { d.Terminal.CopyOnSelect = v; MarkSettingsDirty(); }));

        AddSettingRow("Multiline Paste Confirmation", "Prompt before sending multiline clipboard text to the active shell (default: On).", "IMMEDIATE",
            MakeCheckBox("Confirm before pasting multiple lines", d.Terminal.ConfirmMultilinePaste, v => { d.Terminal.ConfirmMultilinePaste = v; MarkSettingsDirty(); }));

        string activeInt = _activeTerminalRuntime is null
            ? "No active tab"
            : $"{_activeTerminalRuntime.Label}: {(_activeTerminalRuntime.Buffer.HasShellIntegration ? "Verified (OSC 133 active)" : (_activeTerminalRuntime.Profile == TerminalShellProfile.Cmd ? "Unsupported (CMD fail-closed COPY fallback)" : "Unverified / Waiting for prompt"))}";
        SettingsContentHost.Children.Add(MakeHelpText($"Active Shell Integration Status: {activeInt}", "TextPrimaryBrush"));

        AddSettingRow("Live Native Command Control (Local Named Pipe IPC)", "Allows local same-user WorkCtl CLI (wctl) commands to inspect this running WorkCtl instance over a local-only Windows Named Pipe. Disabling keeps WorkCtl fully usable standalone.", "IMMEDIATE",
            MakeCheckBox("Enable local live command control (read-only by default)", d.LiveControl.Enabled, v => { d.LiveControl.Enabled = v; MarkSettingsDirty(); }));

        AddSettingRow("Live Control Mutations (Opt-In)", "Allows local same-user wctl commands to perform controlled non-destructive UI mutations (new/switch workspace, split/focus/maximize pane, open surface). Default: Off. Arbitrary shell execution and raw stdin injection remain permanently disabled.", "IMMEDIATE",
            MakeCheckBox("Allow controlled live UI mutations (opt-in)", d.LiveControl.AllowMutations, v => { d.LiveControl.AllowMutations = v; MarkSettingsDirty(); }));

        string ipcDiag = $"Live Control: {(_services.IsLiveControlRunning ? "Enabled" : "Disabled")} · Mutations: {(_services.IsLiveControlMutationsEnabled ? "Opted-In" : "Disabled (Read-Only)")} · Protocol: v{WorkCtlNext.Ipc.IpcProtocol.ProtocolVersion} · Instance: {_services.InstanceId} · Endpoint: {(_services.IsLiveControlRunning ? (_services.ActivePipeName ?? "active") : "stopped")}";
        SettingsContentHost.Children.Add(MakeHelpText(ipcDiag, "TextSecondaryBrush"));
    }

    private void RenderShortcutsPage(WorkCtlSettings d, string? searchQuery)
    {
        MakeSectionHeader("Keyboard Shortcuts", "One authoritative registry across MainWindow, Tools menu, Palette, Quick Reference, and Settings. Click Capture to press a key chord (Esc or window focus loss cancels). AltGr, OS-reserved, and native shell chords are protected.");

        ShortcutMigrationPreview migration = ShortcutRegistry.PreviewR5Migration(d);
        if (migration.MigrationAvailable && !d.ShortcutMigrationDismissed)
        {
            bool hasConflicts = migration.Conflicts is { Count: > 0 };
            var migBorder = new Border
            {
                Padding = new Thickness(10),
                Margin = new Thickness(0, 0, 0, 10),
                CornerRadius = new CornerRadius(4),
                Background = SemanticBrush("SurfaceSecondaryBrush"),
                BorderBrush = SemanticBrush(hasConflicts ? "AccentErrorBrush" : "AccentWarningBrush"),
                BorderThickness = new Thickness(1)
            };
            var migStack = new StackPanel();
            migStack.Children.Add(new TextBlock
            {
                Text = hasConflicts
                    ? $"R5 Recommended Keyboard Defaults — {migration.Conflicts!.Count} Conflict(s) Detected"
                    : $"R5 Recommended Keyboard Defaults Available ({migration.ProposedUpdates.Count} update(s))",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = SemanticBrush(hasConflicts ? "AccentErrorBrush" : "AccentWarningBrush")
            });
            migStack.Children.Add(MakeHelpText(hasConflicts
                ? "Adopting R5 defaults would collide with one or more of your custom bindings. No bindings were changed. Choose how to proceed:"
                : "Your existing R4 bindings have been preserved. Adopting R5 defaults aligns WorkCtl with Windows Terminal conventions (Ctrl+Shift+T new tab, Ctrl+Shift+A select all, Ctrl+Shift+I assistant, Ctrl+Shift+Space escape hatch) while keeping your custom overrides."));

            if (hasConflicts && migration.Conflicts is not null)
            {
                string conflictSummary = string.Join("; ", migration.Conflicts.Select(c => $"{c.ActionId} ({c.Chord}): {c.Reason}"));
                migStack.Children.Add(MakeHelpText(conflictSummary, "AccentErrorBrush"));
            }

            var migButtons = new WrapPanel();
            if (!hasConflicts)
            {
                migButtons.Children.Add(MakeDrawerButton("Adopt R5 Defaults (Preserve Custom)", (_, _) =>
                {
                    ShortcutMigrationPreview applied = ShortcutRegistry.ApplyR5RecommendedDefaults(d, ShortcutMigrationResolution.AdoptNonConflictingOnly);
                    if (applied.Applied)
                    {
                        MarkSettingsDirty();
                        RenderSettingsPage("shortcuts", searchQuery);
                    }
                }));
            }
            else
            {
                migButtons.Children.Add(MakeDrawerButton("Adopt & Overwrite Conflicting Custom", (_, _) =>
                {
                    ShortcutMigrationPreview applied = ShortcutRegistry.ApplyR5RecommendedDefaults(d, ShortcutMigrationResolution.AdoptAndOverwriteConflictingCustom);
                    if (applied.Applied)
                    {
                        MarkSettingsDirty();
                        RenderSettingsPage("shortcuts", searchQuery);
                    }
                }));
            }
            migButtons.Children.Add(MakeDrawerButton("Keep Legacy R4 Bindings", (_, _) =>
            {
                ShortcutRegistry.ApplyR5RecommendedDefaults(d, ShortcutMigrationResolution.KeepLegacy);
                MarkSettingsDirty();
                RenderSettingsPage("shortcuts", searchQuery);
            }));
            migStack.Children.Add(migButtons);
            migBorder.Child = migStack;
            SettingsContentHost.Children.Add(migBorder);
        }

        var topActions = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        topActions.Children.Add(MakeDrawerButton(FormatLabelWithChord("Open Quick Reference", d.Shortcuts, "open.shortcut_reference"), (_, _) => { CancelAndCloseSettings(); ToggleShortcutReference(); }));
        topActions.Children.Add(MakeDrawerButton("Restore All Shortcut Defaults", (_, _) =>
        {
            ShowDarkConfirmation(
                "Reset All Keyboard Shortcuts",
                "Restore all keyboard shortcuts to R5.1 factory defaults and clear custom overrides? Click Save to persist.",
                "Reset All Shortcuts",
                () =>
                {
                    d.Shortcuts = ShortcutRegistry.CreateDefaultBindings();
                    d.ShortcutOverrides.Clear();
                    d.ShortcutDefaultsVersion = ShortcutRegistry.CurrentDefaultsVersion;
                    d.ShortcutMigrationDismissed = true;
                    _capturingShortcutActionId = null;
                    MarkSettingsDirty();
                    RenderSettingsPage("shortcuts", searchQuery);
                });
        }));
        SettingsContentHost.Children.Add(topActions);

        if (_capturingShortcutActionId is not null)
        {
            SettingsContentHost.Children.Add(MakeHelpText($"● CAPTURING SHORTCUT FOR '{_capturingShortcutActionId}' — press your desired key chord now (Esc or switching windows cancels; keys will not be sent to the shell).", "AccentWarningBrush"));
        }

        IReadOnlyList<ShortcutConflict> conflicts = ShortcutRegistry.ValidateBindings(d.Shortcuts);
        if (conflicts.Count > 0)
            SettingsContentHost.Children.Add(MakeHelpText("Conflicts detected: " + string.Join("; ", conflicts.Select(c => $"[{c.Kind}] {c.ActionId}: {c.Reason}")), "AccentErrorBrush"));

        var conflictByAction = conflicts.GroupBy(c => c.ActionId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        foreach (IGrouping<string, ShortcutActionDescriptor> catGroup in ShortcutRegistry.Actions.GroupBy(a => a.Category))
        {
            var matching = new List<ShortcutActionDescriptor>();
            foreach (ShortcutActionDescriptor act in catGroup)
            {
                string current = ShortcutRegistry.GetChord(d.Shortcuts, act.ActionId);
                if (!string.IsNullOrWhiteSpace(searchQuery) &&
                    !act.Label.Contains(searchQuery, StringComparison.OrdinalIgnoreCase) &&
                    !act.ActionId.Contains(searchQuery, StringComparison.OrdinalIgnoreCase) &&
                    !current.Contains(searchQuery, StringComparison.OrdinalIgnoreCase) &&
                    !act.Category.Contains(searchQuery, StringComparison.OrdinalIgnoreCase) &&
                    !act.Scope.ToString().Contains(searchQuery, StringComparison.OrdinalIgnoreCase) &&
                    !"shortcut hotkey keybinding".Contains(searchQuery, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                matching.Add(act);
            }

            if (matching.Count == 0) continue;

            string catName = catGroup.Key;
            var catHeader = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 4) };
            catHeader.Children.Add(new TextBlock
            {
                Text = catName.ToUpperInvariant(),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = SemanticBrush("AccentNeutralBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            });
            catHeader.Children.Add(MakeDrawerButton($"Reset {catName}", (_, _) =>
            {
                ShowDarkConfirmation(
                    $"Reset {catName} Shortcuts",
                    $"Reset all shortcuts in category '{catName}' to R5.1 defaults?",
                    "Reset Category",
                    () =>
                    {
                        foreach (ShortcutActionDescriptor a in ShortcutRegistry.Actions.Where(x => x.Category.Equals(catName, StringComparison.OrdinalIgnoreCase)))
                        {
                            d.Shortcuts[a.ActionId] = a.DefaultChord;
                            d.ShortcutOverrides.RemoveAll(id => id.Equals(a.ActionId, StringComparison.OrdinalIgnoreCase));
                        }
                        _capturingShortcutActionId = null;
                        MarkSettingsDirty();
                        RenderSettingsPage("shortcuts", searchQuery);
                    });
            }));
            SettingsContentHost.Children.Add(catHeader);

            foreach (ShortcutActionDescriptor act in matching)
            {
                string current = ShortcutRegistry.GetChord(d.Shortcuts, act.ActionId);
                bool isOverride = ShortcutRegistry.IsCustomized(d.Shortcuts, act.ActionId);
                string badge = isOverride ? "Override" : "Default";
                bool isCapturing = string.Equals(_capturingShortcutActionId, act.ActionId, StringComparison.OrdinalIgnoreCase);

                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
                row.Children.Add(new TextBlock
                {
                    Text = $"[{act.Scope,-11}] {act.Label,-26} ({badge})",
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    FontSize = 11,
                    Foreground = SemanticBrush(isOverride ? "AccentWarningBrush" : "TextPrimaryBrush"),
                    Width = 350,
                    VerticalAlignment = VerticalAlignment.Center
                });
                row.Children.Add(MakeTextBox(string.IsNullOrEmpty(current) ? "" : current, 130, v =>
                {
                    string norm = ShortcutRegistry.NormalizeChord(v);
                    d.Shortcuts[act.ActionId] = norm;
                    d.ShortcutOverrides.RemoveAll(id => id.Equals(act.ActionId, StringComparison.OrdinalIgnoreCase));
                    if (!string.Equals(norm, act.DefaultChord, StringComparison.OrdinalIgnoreCase))
                        d.ShortcutOverrides.Add(act.ActionId);
                    MarkSettingsDirty();
                }));
                row.Children.Add(MakeDrawerButton(isCapturing ? "Listening..." : "Capture", (_, _) =>
                {
                    _capturingShortcutActionId = isCapturing ? null : act.ActionId;
                    RenderSettingsPage("shortcuts", searchQuery);
                }));
                if (act.AllowEmpty)
                {
                    row.Children.Add(MakeDrawerButton("Clear", (_, _) =>
                    {
                        d.Shortcuts[act.ActionId] = string.Empty;
                        d.ShortcutOverrides.RemoveAll(id => id.Equals(act.ActionId, StringComparison.OrdinalIgnoreCase));
                        d.ShortcutOverrides.Add(act.ActionId);
                        _capturingShortcutActionId = null;
                        MarkSettingsDirty();
                        RenderSettingsPage("shortcuts", searchQuery);
                    }));
                }
                row.Children.Add(MakeDrawerButton("Reset", (_, _) =>
                {
                    d.Shortcuts[act.ActionId] = act.DefaultChord;
                    d.ShortcutOverrides.RemoveAll(id => id.Equals(act.ActionId, StringComparison.OrdinalIgnoreCase));
                    _capturingShortcutActionId = null;
                    MarkSettingsDirty();
                    RenderSettingsPage("shortcuts", searchQuery);
                }));
                SettingsContentHost.Children.Add(row);

                if (conflictByAction.TryGetValue(act.ActionId, out List<ShortcutConflict>? actConflicts))
                {
                    SettingsContentHost.Children.Add(MakeHelpText("   ⚠ " + string.Join(" | ", actConflicts.Select(c => $"[{c.Kind}] {c.Reason}")), "AccentErrorBrush"));
                }
            }
        }

        SettingsContentHost.Children.Add(MakeHelpText("Protected Shell & AltGr Rules: Ctrl+C, Tab, Ctrl+R, Ctrl+A (in terminal), Enter, normal typing, OS-reserved chords (Ctrl+Shift+Esc), and Ctrl+Alt+<printable> (AltGr) are never stolen."));
    }

    private void RenderModulesPage(WorkCtlSettings d)
    {
        MakeSectionHeader("Workstation Modules", "Show or hide implemented management drawers and tune Task Manager, Files, and Packages defaults. Hiding a module does not alter providers.");

        var vis = new HashSet<string>(d.Modules.VisibleCategories, StringComparer.OrdinalIgnoreCase);
        var visPanel = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        foreach (string cat in ModulesSettings.AllCategories)
        {
            var chk = MakeCheckBox(cat + "   ", vis.Contains(cat), isChecked =>
            {
                if (isChecked) { if (!d.Modules.VisibleCategories.Contains(cat, StringComparer.OrdinalIgnoreCase)) d.Modules.VisibleCategories.Add(cat); }
                else { d.Modules.VisibleCategories.RemoveAll(x => x.Equals(cat, StringComparison.OrdinalIgnoreCase)); }
                MarkSettingsDirty();
            });
            visPanel.Children.Add(chk);
        }
        AddSettingRow("Visible Module Categories", "Controls top-bar module buttons without disabling CLI or providers.", "IMMEDIATE", visPanel);

        AddSettingRow("Task Manager Default Sort", "Default sort column when opening Task Manager (CPU uses live sampled utilization).", "NEXT MODULE OPEN",
            MakeCombo(["mem", "cpu", "pid", "name"], d.Modules.TaskManagerDefaultSort, v => { d.Modules.TaskManagerDefaultSort = v; MarkSettingsDirty(); }));

        AddSettingRow("Task Manager Display Limit (20–500)", "Maximum rows displayed after full-snapshot Name/PID search.", "IMMEDIATE",
            MakeTextBox(d.Modules.TaskManagerResultLimit.ToString(), 100, v => { if (int.TryParse(v, out int n)) { d.Modules.TaskManagerResultLimit = n; MarkSettingsDirty(); } }));

        AddSettingRow("Files Explorer Preferences", "Show hidden files and directories-first ordering (ProtectedPathPolicy always enforced).", "NEXT MODULE OPEN",
            MakeCheckBox("Show hidden files in Files Explorer", d.Modules.FilesShowHidden, v => { d.Modules.FilesShowHidden = v; MarkSettingsDirty(); }));

        AddSettingRow("Packages Default Provider Filter", "Keep WinGet and Scoop strictly separated.", "NEXT MODULE OPEN",
            MakeCombo(["All", "Scoop", "WinGet"], d.Modules.PackagesDefaultProviderFilter, v => { d.Modules.PackagesDefaultProviderFilter = v; MarkSettingsDirty(); }));

        AddSettingRow("Packages Cache Lifetime (5–600 seconds)", "Reduces repeated WinGet/Scoop polling latency.", "FUTURE REFRESHES",
            MakeTextBox(d.Modules.PackagesCacheTtlSeconds.ToString(), 100, v => { if (int.TryParse(v, out int n)) { d.Modules.PackagesCacheTtlSeconds = n; MarkSettingsDirty(); } }));
    }

    private void RenderIntegrationsPage()
    {
        MakeSectionHeader("Integrations (Read-Only)", "Verify availability of authoritative local tools without modifying their registries or configs.");

        var statusOutput = new TextBlock
        {
            Text = "Click 'Check Connections (Read-Only)' to run bounded asynchronous provider checks.",
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11,
            Foreground = SemanticBrush("TextSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 8)
        };

        Button checkBtn = MakeDrawerButton("Check Connections (Read-Only)", (_, _) =>
        {
            AsyncRequestTicket ticket = _settingsGate.Begin(TimeSpan.FromSeconds(12));
            statusOutput.Text = "Checking WSCTL, ULVO, UTAVO, Git, PowerShell, and CMD asynchronously...";
            _ = Task.Run(async () =>
            {
                using (ticket)
                {
                    try
                    {
                        Task<WsctlProjectsResult> wsTask = _wsctlProvider.GetProjectsAsync(ticket.Token);
                        Task<UlvoStatusSummary> ulvoTask = _ulvoProvider.GetStatusAsync(ticket.Token);
                        Task<UtavoStatusResult> utavoTask = _utavoProvider.GetStatusAsync(ticket.Token);
                        await Task.WhenAll(wsTask, ulvoTask, utavoTask).ConfigureAwait(false);

                        WsctlProjectsResult ws = await wsTask;
                        UlvoStatusSummary ulvo = await ulvoTask;
                        UtavoStatusResult utavo = await utavoTask;

                        long gen = ticket.Generation;
                        _ = Dispatcher.BeginInvoke(() =>
                        {
                            if (_windowClosed || !_settingsGate.IsCurrent(gen)) return;
                            statusOutput.Text = string.Join(Environment.NewLine, [
                                $"• WSCTL   : {ws.Status} ({ws.Projects.Count} projects) · Authoritative project registry",
                                $"• ULVO    : {ulvo.Status} ({ulvo.Version ?? "n/a"}) · Authoritative Python/env runtime",
                                $"• UTAVO   : {utavo.Status} ({utavo.Version ?? "n/a"}) · Authoritative verification/tool orchestrator",
                                $"• PowerShell 7 : {ResolveShellExecutableForDisplay(TerminalShellProfile.PowerShell)}",
                                $"• WinPS 5.1    : {ResolveShellExecutableForDisplay(TerminalShellProfile.WindowsPowerShell)}",
                                $"• CMD          : {ResolveShellExecutableForDisplay(TerminalShellProfile.Cmd)}",
                                $"Checked at {DateTimeOffset.Now:HH:mm:ss} (read-only, non-mutating)."
                            ]);
                        });
                    }
                    catch (OperationCanceledException) { }
                }
            });
        });

        SettingsContentHost.Children.Add(checkBtn);
        SettingsContentHost.Children.Add(statusOutput);
    }

    private void RenderIntelligencePage(WorkCtlSettings d)
    {
        MakeSectionHeader("Unified Intelligence & Native Shell", "Single deterministic intelligence engine shared across Terminal, Files, Projects, Verification, Assistant, and Command Palette. Plain Terminal remains the default; experimental native shell integration and outcome assistance are strictly opt-in and never modify $PROFILE or global PATH.");

        SettingsContentHost.Children.Add(MakeHelpText("SHELL SUGGESTIONS", "TextPrimaryBrush"));

        AddSettingRow("Native PowerShell Autocomplete (Experimental · Opt-In)", "Session-scoped Register-ArgumentCompleter over warm local Named Pipe IPC ONLY (zero subprocess fallback; never modifies $PROFILE; PowerShell 7 & WinPS 5.1).", "NEW TABS",
            MakeCheckBox("Enable native PowerShell argument completion (workctl, wctl, ulvo, utavo, wsctl)", d.Intelligence.EnableNativePowerShellCompletion, v => { d.Intelligence.EnableNativePowerShellCompletion = v; MarkSettingsDirty(); }));

        AddSettingRow("Native Inline Ghost-Text Predictions (Experimental · Opt-In · pwsh 7+)", "Session-scoped dynamic ICommandPredictor via PSReadLine HistoryAndPlugin over warm local IPC (PowerShell 7+ only; never auto-executes; disabled by default).", "NEW TABS · PWSH 7+",
            MakeCheckBox("Enable PowerShell 7 inline predictions (ICommandPredictor)", d.Intelligence.EnableNativePowerShellPredictor, v => { d.Intelligence.EnableNativePowerShellPredictor = v; MarkSettingsDirty(); }));

        SettingsContentHost.Children.Add(MakeHelpText("CONTEXTUAL ASSISTANCE", "TextPrimaryBrush"));

        AddSettingRow("Command Knowledge Catalog", "Authoritative version-aware command/subcommand/option contracts for workctl, ulvo, utavo, wsctl, git, dotnet, python, node, npm, and system tools.", "IMMEDIATE",
            MakeCheckBox("Enable unified command knowledge", d.Intelligence.EnableCommandKnowledge, v => { d.Intelligence.EnableCommandKnowledge = v; MarkSettingsDirty(); }));

        AddSettingRow("Workspace Context Intelligence", "Use cached per-session Git branches, project manifests, runtime bindings, and authoritative UTAVO mappings without hot-path disk scans.", "IMMEDIATE",
            MakeCheckBox("Enable workspace context intelligence", d.Intelligence.EnableWorkspaceContextIntelligence, v => { d.Intelligence.EnableWorkspaceContextIntelligence = v; MarkSettingsDirty(); }));

        AddSettingRow("Contextual Ranking", "Rank safe, workspace-relevant commands and options higher while keeping destructive actions suppressed on broad prefixes.", "IMMEDIATE",
            MakeCheckBox("Enable contextual ranking", d.Intelligence.EnableContextualRanking, v => { d.Intelligence.EnableContextualRanking = v; MarkSettingsDirty(); }));

        AddSettingRow("Command Outcome & Error Assistance (Opt-In)", "Capture session-scoped command lifecycle outcomes (OSC 133 / $? / $LASTEXITCODE) in a bounded in-memory ring buffer and offer insert-only contextual recovery advice on meaningful failures (never persists raw command buffers or raw stderr).", "NEW PANES · PWSH 7+",
            MakeCheckBox("Enable command outcome and error assistance", d.Intelligence.EnableOutcomeAssistance, v => { d.Intelligence.EnableOutcomeAssistance = v; MarkSettingsDirty(); }));

        SettingsContentHost.Children.Add(MakeHelpText("LEARNING AND PRIVACY", "TextPrimaryBrush"));

        AddSettingRow("Save Structural Feedback (Opt-In)", "Record ONLY validated catalog command/subcommand IDs and correlated lifecycle events (Returned/Displayed/Accepted/Succeeded/Failed). Never stores arbitrary arguments, raw command buffers, or private paths.", "IMMEDIATE",
            MakeCheckBox("Enable opt-in structural suggestion feedback", d.Intelligence.EnableSuggestionFeedbackCapture, v => { d.Intelligence.EnableSuggestionFeedbackCapture = v; MarkSettingsDirty(); }));

        AddSettingRow("Reviewed Training Export (Opt-In)", "Allow explicitly reviewed, redacted structural diagnostics export (disabled by default).", "FUTURE REQUESTS",
            MakeCheckBox("Enable reviewed training export", d.Intelligence.EnableReviewedTrainingExport, v => { d.Intelligence.EnableReviewedTrainingExport = v; MarkSettingsDirty(); }));

        AddSettingRow("Diagnostic Intelligence Telemetry (Opt-In)", "Emit bounded local latency/availability counters without raw command buffers or sensitive paths (disabled by default).", "IMMEDIATE",
            MakeCheckBox("Enable diagnostic intelligence telemetry", d.Intelligence.EnableDiagnosticIntelligenceTelemetry, v => { d.Intelligence.EnableDiagnosticIntelligenceTelemetry = v; MarkSettingsDirty(); }));

        string ipcStatus = _services.IsLiveControlRunning ? $"Warm IPC Active ({_services.ActivePipeName})" : "Warm IPC Standby (starts when LiveControl or Native Shell is enabled)";
        int liveSessions = _services.SessionIntelligence.ActiveSessionCount;
        bool predictorDllPresent = System.IO.File.Exists(WorkCtlNext.ShellIntegration.PowerShellIntegrationScripts.ResolvePredictorAssemblyPath());
        WorkCtlTerminal.Workspaces.TerminalPaneRuntime? activeTerm = _activeTerminalRuntime;
        SessionDiagnosticsState activeDiag = _services.SessionIntelligence.GetSessionDiagnosticsState(activeTerm?.SessionId);
        TerminalShellProfile activeProfile = activeTerm?.Profile ?? TerminalShellProfile.PowerShell;
        bool activeIsPwsh7 = activeTerm is not null && activeTerm.Profile == TerminalShellProfile.PowerShell;
        var activationReport = WorkCtlNext.ShellIntegration.PowerShellIntegrationScripts.EvaluateActivationStatus(
            d.Intelligence,
            isPowerShell7: activeIsPwsh7,
            ipcPipeReady: _services.IsLiveControlRunning,
            predictorAssemblyPresent: predictorDllPresent,
            scriptInjected: activeDiag.IntegrationScriptInjected,
            liveQueryVerified: activeDiag.LiveQueryVerified);
        string activationLabel = activeTerm is not null
            ? FormatTruthfulPaneDiagnosticsLabel(activeProfile, activeDiag, activationReport, d.Intelligence)
            : "Unavailable";
        IReadOnlyList<ReviewedLearningCandidate> reviewCands = _learningStore.GetReviewCandidates();
        int pendingReviews = reviewCands.Count(c => c.State == LearningReviewState.PendingReview);
        int approvedReviews = reviewCands.Count(c => c.State == LearningReviewState.Approved);
        KnowledgeFreshnessState ulvoFresh = _services.ProviderDiscovery.GetFreshnessState("ulvo");
        KnowledgeFreshnessState utavoFresh = _services.ProviderDiscovery.GetFreshnessState("utavo");

        SettingsContentHost.Children.Add(MakeHelpText("DETAILS & REVIEWED LEARNING", "TextPrimaryBrush"));
        SettingsContentHost.Children.Add(MakeHelpText($"• Intelligence Status: {activationLabel} — {activationReport.Detail}", "TextPrimaryBrush"));
        SettingsContentHost.Children.Add(MakeHelpText($"• Runtime Status: {ipcStatus}  |  Registered Sessions: {liveSessions}", "TextPrimaryBrush"));
        SettingsContentHost.Children.Add(MakeHelpText($"• Knowledge Freshness: ULVO={ulvoFresh} · UTAVO={utavoFresh}  |  Reviewed Learning: {approvedReviews} approved, {pendingReviews} pending review (zero auto-promotion/training)."));
        SettingsContentHost.Children.Add(MakeHelpText("• Privacy & Safety Invariants: Zero subprocess fallback · Zero $PROFILE edits · Zero global PATH changes · Zero auto-execution · Zero raw buffer/stderr persistence · CMD/Neovim ownership preserved."));
    }

    private void RenderAssistantPage(WorkCtlSettings d)
    {
        MakeSectionHeader("AI Assistant (Local-Only R8.1)", "Default: DeterministicOnly. Loopback-only local inference (Ollama native / OpenAI-compatible), BM25 lexical RAG, single-flight concurrency gate, zero auto-execution.");

        AddSettingRow("Assistant Mode", "Deterministic advisor remains primary; local LLM is optional and never overwrites verified catalog commands.", "IMMEDIATE",
            MakeCombo(["Disabled", "DeterministicOnly", "DeterministicWithLocalAiExplanation", "GroundedLocalAiFallback"], d.Assistant.Mode, v => { d.Assistant.Mode = v; MarkSettingsDirty(); }));

        AddSettingRow("Local API Profile", "Auto detects Ollama native (/api/chat, port 11434) vs OpenAI-compatible (/v1/chat/completions).", "IMMEDIATE",
            MakeCombo(["Auto", "OllamaNative", "OpenAiCompatible"], d.Assistant.ApiProfile, v => { d.Assistant.ApiProfile = v; MarkSettingsDirty(); }));

        AddSettingRow("Resource-Aware Routing", "DeterministicFirst keeps fast verified paths; AutoResourceAware escalates complex queries only when free RAM permits.", "IMMEDIATE",
            MakeCombo(["DeterministicFirst", "Lightweight", "AutoResourceAware"], d.Assistant.RoutingMode, v => { d.Assistant.RoutingMode = v; MarkSettingsDirty(); }));

        AddSettingRow("Local Loopback Endpoint (http:// loopback only)", "Strictly restricted to 127.0.0.1 / localhost / ::1. Remote endpoints and redirects are blocked.", "IMMEDIATE",
            MakeTextBox(d.Assistant.LocalEndpointUrl, 440, v => { d.Assistant.LocalEndpointUrl = v.Trim(); MarkSettingsDirty(); }));

        AddSettingRow("Lightweight Model Name", "Primary fast local model (e.g. qwen3:1.7b or qwen2.5-coder-1.5b-instruct-q4_k_m.gguf).", "IMMEDIATE",
            MakeTextBox(d.Assistant.ModelName, 360, v => { d.Assistant.ModelName = v.Trim(); MarkSettingsDirty(); }));

        AddSettingRow("Deeper Reasoning Model Name", "Optional escalation model for complex troubleshooting when free RAM permits (e.g. qwen3:4b).", "IMMEDIATE",
            MakeTextBox(d.Assistant.DeeperModelName, 360, v => { d.Assistant.DeeperModelName = v.Trim(); MarkSettingsDirty(); }));

        AddSettingRow("Context Window (num_ctx, 512–8,192)", "Bounded token window sent to Ollama native runtime (2,048 recommended for 4 GiB VRAM).", "IMMEDIATE",
            MakeTextBox(d.Assistant.NumCtx.ToString(), 100, v => { if (int.TryParse(v, out int n)) { d.Assistant.NumCtx = n; MarkSettingsDirty(); } }));

        AddSettingRow("Model Keep-Alive (0–1,800 seconds)", "How long Ollama retains the model in VRAM after a request (0 = immediate unload).", "IMMEDIATE",
            MakeTextBox(d.Assistant.KeepAliveSeconds.ToString(), 100, v => { if (int.TryParse(v, out int n)) { d.Assistant.KeepAliveSeconds = n; MarkSettingsDirty(); } }));

        AddSettingRow("Request Timeout (3–120 seconds)", "Maximum overall wait time per assistant request.", "IMMEDIATE",
            MakeTextBox(d.Assistant.RequestTimeoutSeconds.ToString(), 100, v => { if (int.TryParse(v, out int n)) { d.Assistant.RequestTimeoutSeconds = n; MarkSettingsDirty(); } }));

        AddSettingRow("Context Budget (500–8,000 chars)", "Bounded local context packet submitted when local AI is enabled (secrets always excluded).", "IMMEDIATE",
            MakeTextBox(d.Assistant.ContextBudgetChars.ToString(), 100, v => { if (int.TryParse(v, out int n)) { d.Assistant.ContextBudgetChars = n; MarkSettingsDirty(); } }));

        AddSettingRow("Streaming & Lightweight BM25 RAG", "Stream local tokens incrementally and ground prompts with local BM25 Guide/Catalog retrieval.", "IMMEDIATE",
            MakeCheckBox("Enable streaming responses", d.Assistant.EnableStreaming, v => { d.Assistant.EnableStreaming = v; MarkSettingsDirty(); }));

        AddSettingRow("Lightweight Lexical RAG", "Attach top-K BM25-matched local GuideCatalog & CommandKnowledgeCatalog snippets (project-isolated).", "IMMEDIATE",
            MakeCheckBox("Enable local BM25 retrieval", d.Assistant.EnableLightweightRag, v => { d.Assistant.EnableLightweightRag = v; MarkSettingsDirty(); }));

        AddSettingRow("Thinking Mode (Opt-In)", "Off by default for Qwen3 to keep latency low; enable only for deeper troubleshooting.", "IMMEDIATE",
            MakeCheckBox("Allow model thinking tokens on deeper tier", d.Assistant.EnableThinkingMode, v => { d.Assistant.EnableThinkingMode = v; MarkSettingsDirty(); }));

        var aiActionRow = new WrapPanel { Margin = new Thickness(0, 4, 0, 8) };
        aiActionRow.Children.Add(MakeDrawerButton("Unload Configured Models (keep_alive=0)", async (_, _) =>
        {
            StatusText.Text = "Requesting local Ollama unload for configured models...";
            LocalModelUnloadSummary res = await _assistantService.UnloadConfiguredModelsAsync(d.Assistant);
            StatusText.Text = res.Summary;
        }));
        SettingsContentHost.Children.Add(aiActionRow);

        // Bounded Context Preview
        string previewCtx = $"Shell: {_activeTerminalRuntime?.Profile.ToString() ?? d.Startup.DefaultShell} | CWD: {_activeTerminalRuntime?.Buffer.CurrentWorkingDirectory ?? _currentFileBrowserDir} | Secret files (.env, .pem, .key, id_rsa) excluded.";
        SettingsContentHost.Children.Add(MakeHelpText($"Bounded Context Preview: {previewCtx}"));
    }

    private void RenderLearningPage(WorkCtlSettings d)
    {
        MakeSectionHeader("Learning & Completion", "Local frequency heuristic for Unified Command Guide ranking — NOT a trained ML model. Disabled by default; never imports external PowerShell history.");

        AddSettingRow("Opt-In Local Frequency Heuristic", "Records only sanitized command stems (never raw secrets/flags) when you accept commands in WorkCtl.", "IMMEDIATE",
            MakeCheckBox("Enable opt-in Guide ranking heuristic", d.Learning.Enabled, v => { d.Learning.Enabled = v; MarkSettingsDirty(); }));

        LocalLearningStats stats = _learningStore.GetStats();
        SettingsContentHost.Children.Add(MakeHelpText($"Current Retained Data: {stats.EventCount} events across {stats.UniqueStems} unique command stems. (Note: hashed paths are pseudonymized, not cryptographically anonymous.)"));

        var btnRow = new WrapPanel { Margin = new Thickness(0, 4, 0, 8) };
        btnRow.Children.Add(MakeDrawerButton("Inspect Retained Stems", (_, _) => InspectLocalLearning()));
        btnRow.Children.Add(MakeDrawerButton("Clear Learning Data", (_, _) => { ClearLocalLearning(); RenderSettingsPage("learning", null); }));
        SettingsContentHost.Children.Add(btnRow);
    }

    private void RenderPerformancePage(WorkCtlSettings d)
    {
        MakeSectionHeader("Performance & Measured Resources", "Live measured metrics for this WorkCtl process (no fabricated GPU or idle polling).");

        using Process proc = Process.GetCurrentProcess();
        double wsMb = proc.WorkingSet64 / (1024.0 * 1024.0);
        SettingsContentHost.Children.Add(MakeHelpText($"• Application Working Set: {wsMb:F1} MB  |  Active Terminal Sessions: {_paneRegistry.GetAllTerminals().Count}  |  Scrollback Budget: {d.Terminal.ScrollbackCapacity} lines/tab  |  Packages Cache TTL: {d.Modules.PackagesCacheTtlSeconds}s", "TextPrimaryBrush"));

        AddSettingRow("Reduced Background Activity", "Reduces UI render cadence from 60 Hz (16 ms) to 30 Hz (33 ms) to lower idle wakeups.", "IMMEDIATE",
            MakeCheckBox("Enable reduced background activity", d.Performance.ReducedBackgroundActivity, v => { d.Performance.ReducedBackgroundActivity = v; MarkSettingsDirty(); }));
    }

    private void RenderSecurityPage()
    {
        MakeSectionHeader("Security & Privacy (Non-Configurable Invariants)", "WorkCtl's native shell runs with your standard Windows user permissions and is NOT a sandbox. The following WorkCtl-managed safeguards cannot be disabled:");

        string[] invariants =
        [
            "• Protected-Process & PID+CreationTime Identity Verification (prevents PID-reuse termination).",
            "• ProtectedPathPolicy (blocks unsafe destructive mutations on critical system/user paths).",
            "• Safe Package Target Validation & WinGet/Scoop separation (no shell injection).",
            "• Shell Prompt-Readiness & OSC 133 Fail-Closed Guards (blocks insertion into busy/multiline/Read-Host prompts).",
            "• Assistant Automatic-Execution Prohibition (INSERT never appends Enter; stale context disables Insert).",
            "• Loopback-Only Local AI Endpoint Enforcement (no redirects, no proxy, no remote upload).",
            "• Read-Only Structured Agent CLI (no agent filesystem mutation or process kill)."
        ];
        foreach (string line in invariants)
            SettingsContentHost.Children.Add(MakeHelpText(line, "TextPrimaryBrush"));
    }

    private void RenderAgentPage(WorkCtlSettings d)
    {
        MakeSectionHeader("Agent Interface (Structured CLI)", "Read-only JSON capabilities for AI coding agents. Explicit CLI flags always override these defaults.");

        AddSettingRow("Default Structured Output Mode", "Compact mode reduces token overhead by ~76% on process listings.", "FUTURE CLI CALLS",
            MakeCombo(["Compact", "Detailed"], d.Agent.DefaultOutputMode, v => { d.Agent.DefaultOutputMode = v; MarkSettingsDirty(); }));

        AddSettingRow("Default Result Limit (5–500)", "Bounded default item count for structured agent listings.", "FUTURE CLI CALLS",
            MakeTextBox(d.Agent.DefaultResultLimit.ToString(), 100, v => { if (int.TryParse(v, out int n)) { d.Agent.DefaultResultLimit = n; MarkSettingsDirty(); } }));

        string agentGuide = "workctl-next tasks list --json | workctl-next storage volumes --json | workctl-next assist-context --json";
        SettingsContentHost.Children.Add(MakeHelpText($"Example Commands: {agentGuide}"));
        SettingsContentHost.Children.Add(MakeDrawerButton("Copy Agent Instructions", (_, _) => SafeCopyToClipboard(agentGuide)));
    }

    private void RenderDiagnosticsPage(WorkCtlSettings d)
    {
        MakeSectionHeader("Diagnostics & About", "WorkCtl Native Windows Terminal · https://github.com/Voidwalker-AT/Workctl");

        WorkCtlVersionSnapshot ver = WorkCtlVersionInfo.GetCurrent();
        string exePath = Environment.ProcessPath ?? "workctl-terminal.exe";
        SettingsContentHost.Children.Add(MakeHelpText($"• Version: {ver.Version}  |  Commit: {ver.Commit}  |  Runtime: .NET {Environment.Version}", "TextPrimaryBrush"));
        SettingsContentHost.Children.Add(MakeHelpText($"• Executable: {exePath}"));
        SettingsContentHost.Children.Add(MakeHelpText($"• Effective Settings Path: {_settingsStore.SettingsFilePath} (Revision {_loadedSettingsRevision})"));
        SettingsContentHost.Children.Add(MakeHelpText("• Redaction Policy: Diagnostic exports redact private user paths, usernames, credentials, API tokens, emails, command history, conversations, and ULVO vault secrets."));

        ConPtyTerminalSession.SessionCommandDiagnosticsInfo? termDiag = _activeTerminalRuntime?.Session.CommandDiagnostics;
        if (termDiag is not null)
        {
            string workctlRes = termDiag.EffectiveWorkctlResolution ?? (termDiag.ShimPlan.CreateWorkctlShim ? "Active (session shim)" : (termDiag.ShimPlan.WorkctlSkippedReason ?? "Skipped"));
            string wctlRes = termDiag.EffectiveWctlResolution ?? (termDiag.ShimPlan.CreateWctlShim ? "Active (session shim)" : (termDiag.ShimPlan.WctlSkippedReason ?? "Skipped"));
            string wcRes = termDiag.EffectiveWcResolution ?? (termDiag.ShimPlan.CreateWcShim ? "Active (opt-in session shim)" : (termDiag.ShimPlan.WcSkippedReason ?? "Disabled"));
            string collisionStatus = termDiag.PowerShellCollisionStatus ?? "Live shell state not inspected";
            SettingsContentHost.Children.Add(MakeHelpText($"• Active Shell: {termDiag.ResolvedProfile} -> {termDiag.ShellExecutable}", "TextPrimaryBrush"));
            SettingsContentHost.Children.Add(MakeHelpText($"• Candidate CLI Executable: {termDiag.ResolvedCliExecutable ?? "(unavailable)"}  |  Session PATH Mode: {termDiag.PathInjectionMode}"));
            SettingsContentHost.Children.Add(MakeHelpText($"• Effective Command Resolution: workctl=[{workctlRes}]  |  wctl=[{wctlRes}]  |  wc=[{wcRes}]"));
            SettingsContentHost.Children.Add(MakeHelpText($"• Shell Collision Inspection: {collisionStatus}"));
        }

        var actions = new WrapPanel { Margin = new Thickness(0, 6, 0, 12) };
        actions.Children.Add(MakeDrawerButton("Copy Redacted Diagnostics", (_, _) =>
        {
            ConPtyTerminalSession.SessionCommandDiagnosticsInfo? td = _activeTerminalRuntime?.Session.CommandDiagnostics;
            string cmdDiag = td is null
                ? "ActiveShell: (none)"
                : $"ActiveShell: {td.ResolvedProfile} ({DiagnosticsRedactor.RedactPath(td.ShellExecutable)})\n" +
                  $"CandidateCli: {DiagnosticsRedactor.RedactPath(td.ResolvedCliExecutable ?? "(none)")}\n" +
                  $"SessionPathMode: {td.PathInjectionMode}\n" +
                  $"EffectiveWorkctl: {DiagnosticsRedactor.Redact(td.EffectiveWorkctlResolution ?? (td.ShimPlan.CreateWorkctlShim ? "Active (session shim)" : (td.ShimPlan.WorkctlSkippedReason ?? "Skipped")))}\n" +
                  $"EffectiveWctl: {DiagnosticsRedactor.Redact(td.EffectiveWctlResolution ?? (td.ShimPlan.CreateWctlShim ? "Active (session shim)" : (td.ShimPlan.WctlSkippedReason ?? "Skipped")))}\n" +
                  $"EffectiveWc: {DiagnosticsRedactor.Redact(td.EffectiveWcResolution ?? (td.ShimPlan.CreateWcShim ? "Active (opt-in session shim)" : (td.ShimPlan.WcSkippedReason ?? "Disabled")))}\n" +
                  $"ShellCollisionInspection: {td.PowerShellCollisionStatus ?? "Live shell state not inspected"}";
            string rawDiag =
                $"WorkCtl Diagnostics (Redacted)\n" +
                $"Version: {ver.Version}\n" +
                $"Commit: {ver.Commit}\n" +
                $"Runtime: .NET {Environment.Version}\n" +
                $"Theme: {d.Appearance.Theme}\n" +
                $"DefaultShell: {d.Startup.DefaultShell}\n" +
                $"ForegroundInputRouting: {d.Terminal.ForegroundInputRoutingMode}\n" +
                $"ShortcutDefaultsVersion: {d.ShortcutDefaultsVersion}\n" +
                $"AssistantMode: {d.Assistant.Mode}\n" +
                $"ActiveTabs: {_paneRegistry.GetAllTerminals().Count}\n" +
                $"SettingsRevision: {_loadedSettingsRevision}\n" +
                $"{cmdDiag}";
            SafeCopyToClipboard(DiagnosticsRedactor.Redact(rawDiag));
        }));
        actions.Children.Add(MakeDrawerButton("Open Settings Folder", (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(_settingsStore.SettingsDirectory);
                Process.Start(new ProcessStartInfo("explorer.exe", _settingsStore.SettingsDirectory) { UseShellExecute = true });
            }
            catch (Exception ex) { StatusText.Text = $"Could not open folder: {ex.Message}"; }
        }));
        actions.Children.Add(MakeDrawerButton("Export Safe Settings...", (_, _) =>
        {
            var dlg = new SaveFileDialog { Filter = "JSON Files (*.json)|*.json", FileName = "workctl-settings-export.json" };
            if (dlg.ShowDialog() == true)
            {
                SettingsSaveResult res = _settingsStore.ExportSafeSettings(d, dlg.FileName);
                StatusText.Text = res.Succeeded ? $"Exported validated settings to {dlg.FileName}" : (res.ErrorMessage ?? "Export failed.");
            }
        }));
        actions.Children.Add(MakeDrawerButton("Import Validated Settings...", (_, _) =>
        {
            var dlg = new OpenFileDialog { Filter = "JSON Files (*.json)|*.json" };
            if (dlg.ShowDialog() == true)
            {
                var (imported, errors, _) = _settingsStore.ImportValidatedSettings(dlg.FileName);
                if (imported is null || errors.Count > 0)
                {
                    TxtSettingsValidationMessage.Text = "Import rejected: " + string.Join(" | ", errors.Select(x => $"{x.Field}: {x.Message}"));
                    SettingsValidationBanner.Visibility = Visibility.Visible;
                }
                else
                {
                    _settingsDraft = imported;
                    SettingsValidationBanner.Visibility = Visibility.Collapsed;
                    MarkSettingsDirty(previewAppearance: true);
                    RenderSettingsPage(_activeSettingsCategoryId, null);
                    StatusText.Text = "Imported validated settings into draft — review and click Save to persist.";
                }
            }
        }));
        SettingsContentHost.Children.Add(actions);
    }
}
