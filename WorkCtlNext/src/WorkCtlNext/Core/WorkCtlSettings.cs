using System.Text.Json;
using System.Text.Json.Serialization;
using WorkCtlNext.Assistant;
using WorkCtlNext.TerminalEngine;
using WorkCtlNext.Workspaces;

namespace WorkCtlNext.Core;

public enum SettingApplyTiming
{
    Immediate,
    NewTerminalTabs,
    NextModuleOpen,
    FutureRequests,
    RestartRequired
}

public sealed class WorkCtlSettings
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public long Revision { get; set; } = 1;

    public StartupSettings Startup { get; set; } = new();
    public AppearanceSettings Appearance { get; set; } = new();
    public TerminalSettings Terminal { get; set; } = new();
    public int ShortcutDefaultsVersion { get; set; } = ShortcutRegistry.CurrentDefaultsVersion;
    public bool ShortcutMigrationDismissed { get; set; }
    public List<string> ShortcutOverrides { get; set; } = [];
    public Dictionary<string, string> Shortcuts { get; set; } = ShortcutRegistry.CreateDefaultBindings();
    public ModulesSettings Modules { get; set; } = new();
    public AssistantSettings Assistant { get; set; } = new();
    public LearningSettings Learning { get; set; } = new();
    public PerformanceSettings Performance { get; set; } = new();
    public AgentSettings Agent { get; set; } = new();
    public WorkspaceIntelligenceSettings Workspace { get; set; } = new();
    public ObservabilitySettings Observability { get; set; } = new();
    public WorkspaceLayoutSettings Layout { get; set; } = new();
    public LiveControlSettings LiveControl { get; set; } = new();
    public IntelligenceSettings Intelligence { get; set; } = new();

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownFields { get; set; }

    public static WorkCtlSettings CreateDefaults() => new();

    public WorkCtlSettings Clone()
    {
        string json = JsonSerializer.Serialize(this, WorkCtlSettingsStore.SerializerOptions);
        return JsonSerializer.Deserialize<WorkCtlSettings>(json, WorkCtlSettingsStore.SerializerOptions) ?? CreateDefaults();
    }
}

public sealed class StartupSettings
{
    public string DefaultShell { get; set; } = "PowerShell7";
    public string StartingDirectoryMode { get; set; } = "WorkspaceRoot";
    public string? CustomStartingDirectory { get; set; }
    public bool ConfirmCloseRunningTab { get; set; } = true;
    /// <summary>
    /// Independent safeguard for active Neovim editor panes (default: true).
    /// Disabling general ConfirmCloseRunningTab does not disable editor close protection.
    /// </summary>
    public bool ConfirmCloseActiveEditor { get; set; } = true;

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownFields { get; set; }

    public TerminalShellProfile ResolveShellProfile() => DefaultShell switch
    {
        "WindowsPowerShell" => TerminalShellProfile.WindowsPowerShell,
        "Cmd" => TerminalShellProfile.Cmd,
        _ => TerminalShellProfile.PowerShell
    };
}

public sealed class AppearanceSettings
{
    public string Theme { get; set; } = "Graphite";
    public bool CategoryAccentsEnabled { get; set; } = true;
    public string FontFamily { get; set; } = "Cascadia Mono, Consolas, Courier New";
    public double FontSize { get; set; } = 14.0;
    public double LineSpacingMultiplier { get; set; } = 1.0;
    public string CursorShape { get; set; } = "Underline";
    public string Density { get; set; } = "Standard";
    public bool ReducedMotion { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownFields { get; set; }
}

public sealed class LiveControlSettings
{
    public bool Enabled { get; set; } = true;
    /// <summary>
    /// Explicit opt-in for controlled live UI mutations over local IPC (default: false).
    /// Read-only inspection remains available when Enabled is true.
    /// Arbitrary shell execution and raw stdin injection remain permanently disabled.
    /// </summary>
    public bool AllowMutations { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownFields { get; set; }
}

public sealed class TerminalSettings
{
    public int ScrollbackCapacity { get; set; } = 2000;
    public bool CopyOnSelect { get; set; }
    public bool ConfirmMultilinePaste { get; set; } = true;
    /// <summary>
    /// Foreground terminal input routing policy: Auto (default), TerminalPriority, or WorkCtlPriority.
    /// </summary>
    public string ForegroundInputRoutingMode { get; set; } = "Auto";
    /// <summary>
    /// Opt-in session-scoped 'wc' shorthand alias inside WorkCtl shells. Disabled by default to avoid shadowing POSIX wc.
    /// </summary>
    public bool EnableShortWcAlias { get; set; }
    /// <summary>
    /// Allows Ctrl+W to close the focused tab when WorkCtl owns terminal input (never intercepts Neovim,
    /// alternate-screen apps, foreground apps, or Unknown states). Disable to preserve PSReadLine Emacs Ctrl+W.
    /// </summary>
    public bool EnableCtrlWCloseTab { get; set; } = true;

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownFields { get; set; }

    public ForegroundInputRoutingMode ResolveForegroundInputRoutingMode() => ForegroundInputRoutingMode switch
    {
        var s when s.Equals("TerminalPriority", StringComparison.OrdinalIgnoreCase) => Core.ForegroundInputRoutingMode.TerminalPriority,
        var s when s.Equals("WorkCtlPriority", StringComparison.OrdinalIgnoreCase) => Core.ForegroundInputRoutingMode.WorkCtlPriority,
        _ => Core.ForegroundInputRoutingMode.Auto
    };
}

public sealed class ModulesSettings
{
    public static readonly string[] AllCategories =
        ["Machine", "Filesystem", "Development", "Packages", "Intelligence", "Reference"];

    public List<string> VisibleCategories { get; set; } = [.. AllCategories];
    public string TaskManagerDefaultSort { get; set; } = "mem";
    public int TaskManagerResultLimit { get; set; } = 80;
    public bool FilesShowHidden { get; set; }
    public bool FilesDirectoriesFirst { get; set; } = true;
    public string PackagesDefaultProviderFilter { get; set; } = "All";
    public int PackagesCacheTtlSeconds { get; set; } = 45;
    public int PackagesResultLimit { get; set; } = 200;

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownFields { get; set; }
}

public sealed class AssistantSettings
{
    public string Mode { get; set; } = "DeterministicOnly";
    public string ApiProfile { get; set; } = "Auto";
    public string RoutingMode { get; set; } = "DeterministicFirst";
    public string LocalEndpointUrl { get; set; } = "http://127.0.0.1:11434/api/chat";
    public string ModelName { get; set; } = "qwen3:1.7b";
    public string DeeperModelName { get; set; } = "qwen3:4b";
    public int RequestTimeoutSeconds { get; set; } = 30;
    public int MaxResponseTokens { get; set; } = 256;
    public int ContextBudgetChars { get; set; } = 2000;
    public int NumCtx { get; set; } = 2048;
    public int KeepAliveSeconds { get; set; } = 120;
    public bool EnableThinkingMode { get; set; }
    public bool EnableStreaming { get; set; } = true;
    public bool EnableLightweightRag { get; set; } = true;

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownFields { get; set; }
}

public sealed class LearningSettings
{
    public bool Enabled { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownFields { get; set; }
}

/// <summary>
/// R7.1 Unified Intelligence and Native Shell Integration settings.
/// Deterministic command knowledge and workspace context intelligence are enabled by default;
/// native PowerShell completion/predictor prototypes, suggestion feedback capture,
/// reviewed training export, and diagnostic intelligence telemetry are strictly OPT-IN (false by default).
/// </summary>
public sealed class IntelligenceSettings
{
    public bool EnableCommandKnowledge { get; set; } = true;
    public bool EnableWorkspaceContextIntelligence { get; set; } = true;
    public bool EnableContextualRanking { get; set; } = true;
    public bool EnableNativePowerShellCompletion { get; set; }
    public bool EnableNativePowerShellPredictor { get; set; }
    public bool EnableOutcomeAssistance { get; set; }
    public bool EnableSuggestionFeedbackCapture { get; set; }
    public bool EnableReviewedTrainingExport { get; set; }
    public bool EnableDiagnosticIntelligenceTelemetry { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownFields { get; set; }
}

public sealed class PerformanceSettings
{
    public bool ReducedBackgroundActivity { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownFields { get; set; }
}

public sealed class AgentSettings
{
    public string DefaultOutputMode { get; set; } = "Compact";
    public int DefaultResultLimit { get; set; } = 25;

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownFields { get; set; }
}

public sealed record SettingsValidationError(string Field, string Message);

public sealed record SettingsValidationResult(bool IsValid, IReadOnlyList<SettingsValidationError> Errors);

public sealed record SettingsSearchEntry(
    string CategoryId,
    string CategoryTitle,
    string Title,
    string Description,
    string Keywords,
    SettingApplyTiming Timing);

public static class WorkCtlSettingsValidator
{
    private static readonly HashSet<string> ValidShells = new(StringComparer.OrdinalIgnoreCase)
        { "PowerShell7", "WindowsPowerShell", "Cmd" };
    private static readonly HashSet<string> ValidDirModes = new(StringComparer.OrdinalIgnoreCase)
        { "Inherit", "WorkspaceRoot", "Custom" };
    private static readonly HashSet<string> ValidThemes = new(StringComparer.OrdinalIgnoreCase)
        { "Graphite", "HighContrast" };
    private static readonly HashSet<string> ValidCursorShapes = new(StringComparer.OrdinalIgnoreCase)
        { "Underline", "Block", "Bar" };
    private static readonly HashSet<string> ValidDensities = new(StringComparer.OrdinalIgnoreCase)
        { "Compact", "Standard" };
    private static readonly HashSet<string> ValidTaskSorts = new(StringComparer.OrdinalIgnoreCase)
        { "mem", "cpu", "pid", "name" };
    private static readonly HashSet<string> ValidPkgFilters = new(StringComparer.OrdinalIgnoreCase)
        { "All", "Scoop", "WinGet" };
    private static readonly HashSet<string> ValidAssistantModes = new(StringComparer.OrdinalIgnoreCase)
        { "Disabled", "DeterministicOnly", "DeterministicWithLocalAiExplanation", "GroundedLocalAiFallback" };
    private static readonly HashSet<string> ValidAgentModes = new(StringComparer.OrdinalIgnoreCase)
        { "Compact", "Detailed" };
    private static readonly HashSet<string> ValidForegroundRoutingModes = new(StringComparer.OrdinalIgnoreCase)
        { "Auto", "TerminalPriority", "WorkCtlPriority" };

    public static SettingsValidationResult Validate(WorkCtlSettings settings)
    {
        var errors = new List<SettingsValidationError>();

        if (settings.SchemaVersion < 1 || settings.SchemaVersion > WorkCtlSettings.CurrentSchemaVersion)
            errors.Add(new("SchemaVersion", $"Unsupported schema version {settings.SchemaVersion}; supported version is 1."));

        if (!ValidShells.Contains(settings.Startup.DefaultShell))
            errors.Add(new("Startup.DefaultShell", $"Invalid default shell '{settings.Startup.DefaultShell}'."));

        if (!ValidDirModes.Contains(settings.Startup.StartingDirectoryMode))
            errors.Add(new("Startup.StartingDirectoryMode", $"Invalid starting directory mode '{settings.Startup.StartingDirectoryMode}'."));

        if (settings.Startup.StartingDirectoryMode.Equals("Custom", StringComparison.OrdinalIgnoreCase))
        {
            string? dir = settings.Startup.CustomStartingDirectory;
            if (string.IsNullOrWhiteSpace(dir))
                errors.Add(new("Startup.CustomStartingDirectory", "Custom starting directory is required when mode is Custom."));
            else if (dir.Any(char.IsControl) || !Path.IsPathFullyQualified(dir))
                errors.Add(new("Startup.CustomStartingDirectory", "Custom starting directory must be a fully qualified path without control characters."));
            else if (!Directory.Exists(dir))
                errors.Add(new("Startup.CustomStartingDirectory", $"Custom starting directory does not exist: {dir}"));
        }

        if (!ValidThemes.Contains(settings.Appearance.Theme))
            errors.Add(new("Appearance.Theme", $"Unsupported theme '{settings.Appearance.Theme}'."));

        if (string.IsNullOrWhiteSpace(settings.Appearance.FontFamily) || settings.Appearance.FontFamily.Any(char.IsControl))
            errors.Add(new("Appearance.FontFamily", "Font family must be non-empty and contain no control characters."));

        if (settings.Appearance.FontSize is < 10.0 or > 26.0 || double.IsNaN(settings.Appearance.FontSize))
            errors.Add(new("Appearance.FontSize", "Font size must be between 10 and 26 pt."));

        if (settings.Appearance.LineSpacingMultiplier is < 1.0 or > 1.6 || double.IsNaN(settings.Appearance.LineSpacingMultiplier))
            errors.Add(new("Appearance.LineSpacingMultiplier", "Line spacing multiplier must be between 1.0 and 1.6."));

        if (!ValidCursorShapes.Contains(settings.Appearance.CursorShape))
            errors.Add(new("Appearance.CursorShape", $"Unsupported cursor shape '{settings.Appearance.CursorShape}'."));

        if (!ValidDensities.Contains(settings.Appearance.Density))
            errors.Add(new("Appearance.Density", $"Unsupported density '{settings.Appearance.Density}'."));

        if (settings.Terminal.ScrollbackCapacity is < 200 or > 20000)
            errors.Add(new("Terminal.ScrollbackCapacity", "Scrollback capacity must be between 200 and 20,000 lines."));

        if (!ValidForegroundRoutingModes.Contains(settings.Terminal.ForegroundInputRoutingMode))
            errors.Add(new("Terminal.ForegroundInputRoutingMode", $"Invalid foreground input routing mode '{settings.Terminal.ForegroundInputRoutingMode}'. Supported: Auto, TerminalPriority, WorkCtlPriority."));

        if (!ValidTaskSorts.Contains(settings.Modules.TaskManagerDefaultSort))
            errors.Add(new("Modules.TaskManagerDefaultSort", $"Invalid Task Manager sort '{settings.Modules.TaskManagerDefaultSort}'."));

        if (settings.Modules.TaskManagerResultLimit is < 20 or > 500)
            errors.Add(new("Modules.TaskManagerResultLimit", "Task Manager result limit must be between 20 and 500."));

        if (!ValidPkgFilters.Contains(settings.Modules.PackagesDefaultProviderFilter))
            errors.Add(new("Modules.PackagesDefaultProviderFilter", $"Invalid Packages provider filter '{settings.Modules.PackagesDefaultProviderFilter}'."));

        if (settings.Modules.PackagesCacheTtlSeconds is < 5 or > 600)
            errors.Add(new("Modules.PackagesCacheTtlSeconds", "Packages cache lifetime must be between 5 and 600 seconds."));

        if (settings.Modules.PackagesResultLimit is < 20 or > 1000)
            errors.Add(new("Modules.PackagesResultLimit", "Packages result limit must be between 20 and 1,000."));

        if (!ValidAssistantModes.Contains(settings.Assistant.Mode))
            errors.Add(new("Assistant.Mode", $"Invalid Assistant mode '{settings.Assistant.Mode}'."));

        if (settings.Assistant.ApiProfile is not ("Auto" or "OllamaNative" or "OpenAiCompatible"))
            errors.Add(new("Assistant.ApiProfile", $"Invalid Assistant API profile '{settings.Assistant.ApiProfile}'."));

        if (settings.Assistant.RoutingMode is not ("DeterministicFirst" or "Lightweight" or "AutoResourceAware"))
            errors.Add(new("Assistant.RoutingMode", $"Invalid Assistant routing mode '{settings.Assistant.RoutingMode}'."));

        if (!IsValidLoopbackEndpoint(settings.Assistant.LocalEndpointUrl, out string? endpointErr))
            errors.Add(new("Assistant.LocalEndpointUrl", endpointErr ?? "Endpoint must be a valid http:// loopback URL."));

        if (string.IsNullOrWhiteSpace(settings.Assistant.ModelName) || settings.Assistant.ModelName.Any(char.IsControl))
            errors.Add(new("Assistant.ModelName", "Model name must be non-empty and contain no control characters."));

        if (!string.IsNullOrWhiteSpace(settings.Assistant.DeeperModelName) && settings.Assistant.DeeperModelName.Any(char.IsControl))
            errors.Add(new("Assistant.DeeperModelName", "Deeper model name must not contain control characters."));

        if (settings.Assistant.RequestTimeoutSeconds is < 3 or > 120)
            errors.Add(new("Assistant.RequestTimeoutSeconds", "Assistant timeout must be between 3 and 120 seconds."));

        if (settings.Assistant.MaxResponseTokens is < 64 or > 1024)
            errors.Add(new("Assistant.MaxResponseTokens", "Assistant max response tokens must be between 64 and 1,024."));

        if (settings.Assistant.ContextBudgetChars is < 500 or > 8000)
            errors.Add(new("Assistant.ContextBudgetChars", "Assistant context budget must be between 500 and 8,000 characters."));

        if (settings.Assistant.NumCtx is < 512 or > 8192)
            errors.Add(new("Assistant.NumCtx", "Assistant context window (num_ctx) must be between 512 and 8,192 tokens."));

        if (settings.Assistant.KeepAliveSeconds is < 0 or > 1800)
            errors.Add(new("Assistant.KeepAliveSeconds", "Assistant keep_alive must be between 0 and 1,800 seconds."));

        if (!ValidAgentModes.Contains(settings.Agent.DefaultOutputMode))
            errors.Add(new("Agent.DefaultOutputMode", $"Invalid Agent output mode '{settings.Agent.DefaultOutputMode}'."));

        if (settings.Agent.DefaultResultLimit is < 5 or > 500)
            errors.Add(new("Agent.DefaultResultLimit", "Agent result limit must be between 5 and 500."));

        if (settings.Workspace is not null)
        {
            if (settings.Workspace.MaxIndexedFileSizeKb is < WorkspaceIntelligenceSettings.MinIndexedFileSizeKb or > WorkspaceIntelligenceSettings.MaxAllowedIndexedFileSizeKb)
                errors.Add(new("Workspace.MaxIndexedFileSizeKb", $"Workspace max indexed file size must be between {WorkspaceIntelligenceSettings.MinIndexedFileSizeKb} and {WorkspaceIntelligenceSettings.MaxAllowedIndexedFileSizeKb} KB."));
            if (settings.Workspace.WatcherDebounceMs is < WorkspaceIntelligenceSettings.MinWatcherDebounceMs or > WorkspaceIntelligenceSettings.MaxWatcherDebounceMs)
                errors.Add(new("Workspace.WatcherDebounceMs", $"Workspace watcher debounce must be between {WorkspaceIntelligenceSettings.MinWatcherDebounceMs} and {WorkspaceIntelligenceSettings.MaxWatcherDebounceMs} ms."));
            if (settings.Workspace.StaleThresholdSeconds is < WorkspaceIntelligenceSettings.MinStaleThresholdSeconds or > WorkspaceIntelligenceSettings.MaxStaleThresholdSeconds)
                errors.Add(new("Workspace.StaleThresholdSeconds", $"Workspace stale threshold must be between {WorkspaceIntelligenceSettings.MinStaleThresholdSeconds} and {WorkspaceIntelligenceSettings.MaxStaleThresholdSeconds} seconds."));
            if (settings.Workspace.MaxResultLimit is < 1 or > WorkspaceIntelligenceSettings.MaxAllowedResultLimit)
                errors.Add(new("Workspace.MaxResultLimit", $"Workspace max result limit must be between 1 and {WorkspaceIntelligenceSettings.MaxAllowedResultLimit}."));
            if (settings.Workspace.MaxPendingWatcherEvents is < WorkspaceIntelligenceSettings.MinPendingWatcherEvents or > WorkspaceIntelligenceSettings.MaxAllowedPendingWatcherEvents)
                errors.Add(new("Workspace.MaxPendingWatcherEvents", $"Workspace watcher queue capacity must be between {WorkspaceIntelligenceSettings.MinPendingWatcherEvents} and {WorkspaceIntelligenceSettings.MaxAllowedPendingWatcherEvents}."));
            if (!WorkspaceIntelligenceSettings.ValidContentPolicies.Contains(settings.Workspace.ContentIndexingPolicy))
                errors.Add(new("Workspace.ContentIndexingPolicy", $"Invalid Workspace content indexing policy '{settings.Workspace.ContentIndexingPolicy}'."));
        }

        if (settings.Observability is not null)
        {
            if (settings.Observability.ExternalTelemetryEnabled)
                errors.Add(new("Observability.ExternalTelemetryEnabled", "External telemetry upload is permanently forbidden; WorkCtl telemetry is strictly local-only."));
            if (settings.Observability.RetentionDays is < 1 or > 90)
                errors.Add(new("Observability.RetentionDays", "Telemetry log retention must be between 1 and 90 days."));
            if (settings.Observability.MaxLogFileBytes is < 65_536 or > 50 * 1024 * 1024)
                errors.Add(new("Observability.MaxLogFileBytes", "Max telemetry log file size must be between 64 KB and 50 MB."));
            if (settings.Observability.MaxTotalLogBytes is < 262_144 or > 200 * 1024 * 1024)
                errors.Add(new("Observability.MaxTotalLogBytes", "Total telemetry log storage budget must be between 256 KB and 200 MB."));
            if (!ObservabilitySettings.ValidSeverities.Contains(settings.Observability.MinSeverity))
                errors.Add(new("Observability.MinSeverity", $"Invalid telemetry minimum severity '{settings.Observability.MinSeverity}'."));
        }

        if (settings.Layout is not null)
        {
            if (settings.Layout.MaxSplitDepth is < 1 or > 6)
                errors.Add(new("Layout.MaxSplitDepth", "Workspace max split depth must be between 1 and 6."));
            if (settings.Layout.MaxPanesPerWorkspace is < 1 or > 16)
                errors.Add(new("Layout.MaxPanesPerWorkspace", "Workspace max panes per tab must be between 1 and 16."));
            if (settings.Layout.MaxTabsPerGroup is < 1 or > 12)
                errors.Add(new("Layout.MaxTabsPerGroup", "Workspace max internal tabs per pane group must be between 1 and 12."));
            if (settings.Layout.VisualPreviewMaxBytes is < 65_536 or > 20 * 1024 * 1024)
                errors.Add(new("Layout.VisualPreviewMaxBytes", "Visual preview max file size must be between 64 KB and 20 MB."));
        }

        IReadOnlyList<ShortcutConflict> shortcutConflicts = ShortcutRegistry.ValidateBindings(settings.Shortcuts);
        foreach (ShortcutConflict conflict in shortcutConflicts)
            errors.Add(new($"Shortcuts.{conflict.ActionId}", conflict.Reason));

        return new SettingsValidationResult(errors.Count == 0, errors);
    }

    public static bool IsValidLoopbackEndpoint(string? url, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(url))
        {
            error = "Local AI endpoint URL cannot be empty.";
            return false;
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri))
        {
            error = "Local AI endpoint is not a valid absolute URI.";
            return false;
        }

        if (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
        {
            error = "Local AI endpoint must use http:// on loopback (remote https:// endpoints are forbidden).";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
        {
            error = "Local AI endpoint must not contain credentials or URL fragments.";
            return false;
        }

        string host = uri.Host.Trim('[', ']');
        bool isAllowedLoopback = host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.Equals("::1", StringComparison.OrdinalIgnoreCase);

        if (!isAllowedLoopback)
        {
            error = $"Blocked non-loopback AI endpoint '{uri.Host}'. Only explicit loopback (127.0.0.1 / localhost / ::1) is permitted.";
            return false;
        }

        return true;
    }
}

public static class SettingsSearchCatalog
{
    public static IReadOnlyList<SettingsSearchEntry> Entries { get; } =
    [
        new("startup", "Startup & Profiles", "Default Shell & Profiles", "Choose PowerShell 7, Windows PowerShell 5.1, or CMD for new tabs.", "shell powershell pwsh cmd profile startup default tab", SettingApplyTiming.NewTerminalTabs),
        new("startup", "Startup & Profiles", "Starting Directory", "Inherit launch directory, use Workspace root, or specify a custom folder.", "cwd folder directory workspace path launch startup", SettingApplyTiming.NewTerminalTabs),
        new("startup", "Startup & Profiles", "Confirm Close Running Tab", "Warn before closing a terminal tab with an active command or child process.", "close tab confirm warn running session exit", SettingApplyTiming.Immediate),
        new("appearance", "Appearance & Accessibility", "App Theme (Graphite / High Contrast)", "Switch between Graphite monochrome and High Contrast (>= 4.5:1).", "theme dark black white contrast color accessibility", SettingApplyTiming.Immediate),
        new("appearance", "Appearance & Accessibility", "Category Accents", "Toggle subtle category accent strips and badges while preserving native ANSI output.", "accent color semantic badge monochrome", SettingApplyTiming.Immediate),
        new("appearance", "Appearance & Accessibility", "Font Family, Size & Line Spacing", "Adjust terminal typography, larger text, zoom base, and line spacing.", "font text size larger smaller zoom typeface line spacing cascadia consolas", SettingApplyTiming.Immediate),
        new("appearance", "Appearance & Accessibility", "Cursor Shape & Density", "Select Underline, Block, or Bar cursor and Standard or Compact chrome density.", "cursor block underline bar density compact reduced motion", SettingApplyTiming.Immediate),
        new("terminal", "Terminal I/O", "Scrollback Capacity", "Configure lines retained per terminal tab buffer (200–20,000).", "scrollback history lines buffer memory", SettingApplyTiming.NewTerminalTabs),
        new("terminal", "Terminal I/O", "Copy on Select & Multiline Paste Guard", "Configure mouse selection copy and multiline paste confirmation.", "copy select clipboard paste multiline safety guard", SettingApplyTiming.Immediate),
        new("shortcuts", "Shortcuts", "Keyboard Shortcuts", "View, search, and rebind WorkCtl shortcuts with conflict and shell-protection checks.", "hotkey keybinding shortcut ctrl key chord bind", SettingApplyTiming.Immediate),
        new("modules", "Workstation Modules", "Module Visibility & Order", "Show or hide implemented management drawers without altering providers.", "modules tasks files projects packages guide palette visibility", SettingApplyTiming.Immediate),
        new("modules", "Workstation Modules", "Task Manager Preferences", "Default sort (RAM, sampled CPU, PID, Name) and display result limit.", "task manager process cpu ram sort limit", SettingApplyTiming.NextModuleOpen),
        new("modules", "Workstation Modules", "Files Explorer Preferences", "Show hidden files and directories-first ordering.", "files explorer hidden dotfiles folders sort", SettingApplyTiming.NextModuleOpen),
        new("modules", "Workstation Modules", "Packages Preferences", "Default WinGet/Scoop filter, cache lifetime, and result limit.", "packages slow packages cache ttl winget scoop refresh", SettingApplyTiming.FutureRequests),
        new("integrations", "Integrations", "Provider Status & Connection Checks", "Inspect WSCTL, ULVO, UTAVO, WinGet, Scoop, Git, PowerShell, and CMD (read-only).", "integrations wsctl ulvo utavo winget scoop git status check", SettingApplyTiming.Immediate),
        new("assistant", "AI Assistant", "Assistant Mode", "Choose Disabled, Deterministic only (default), Hybrid explanations, or Grounded fallback.", "ai assistant disable ai llm qwen deterministic hybrid mode", SettingApplyTiming.Immediate),
        new("assistant", "AI Assistant", "Local Loopback Endpoint & Model", "Configure loopback Ollama or OpenAI-compatible endpoint, lightweight/deeper models, timeout, num_ctx, and context budget.", "endpoint ollama llama localhost 127.0.0.1 model qwen3 timeout tokens context budget num_ctx unload", SettingApplyTiming.Immediate),
        new("learning", "Learning & Completion", "Opt-In Frequency Heuristic", "Enable, disable, inspect, or clear local Guide ranking heuristic (disabled by default).", "learning heuristic history privacy clear inspect completion", SettingApplyTiming.Immediate),
        new("intelligence", "Unified Intelligence", "Command Knowledge & Contextual Ranking", "Toggle deterministic command catalog, workspace-aware completion, and contextual ranking.", "intelligence completion command knowledge contextual ranking ulvo utavo", SettingApplyTiming.Immediate),
        new("intelligence", "Unified Intelligence", "Native PowerShell 7 Integration (Opt-In)", "Opt in to session-scoped pwsh 7 argument completion and inline prediction without modifying $PROFILE.", "powershell pwsh psreadline autocomplete predictor native shell opt-in", SettingApplyTiming.NewTerminalTabs),
        new("intelligence", "Unified Intelligence", "Feedback Capture, Export & Intelligence Telemetry (Opt-In)", "Opt in to local suggestion feedback, reviewed training export, and diagnostic intelligence telemetry.", "feedback export training telemetry intelligence privacy opt-in", SettingApplyTiming.Immediate),
        new("performance", "Performance", "Resource Budgets & Live Metrics", "Inspect app memory, active tabs, cache status, and reduced background activity.", "performance memory cpu lag slow cache scrollback background", SettingApplyTiming.Immediate),
        new("security", "Security & Privacy", "Non-Configurable Safety Invariants", "Review protected processes, protected paths, prompt readiness, and privacy boundaries.", "security privacy policy invariants safety protected path process", SettingApplyTiming.Immediate),
        new("agent", "Agent Interface", "Structured Agent CLI", "Inspect read-only JSON capabilities, compact/detailed defaults, and copy agent instructions.", "agent cli json compact detailed schema mcp", SettingApplyTiming.FutureRequests),
        new("workspace", "Workspace Intelligence", "Managed Roots, Index & Privacy", "Configure managed workspace roots, automatic incremental updates, exclusions, file-size limits, and rebuild/clear derived index.", "workspace index roots watcher rag exclusions privacy rebuild clear", SettingApplyTiming.Immediate),
        new("layout", "Dynamic Workspaces", "Splits, Internal Tabs & Preview", "Configure split depth limits, optional coding workspace presets, layout metadata persistence, and bounded visual previews.", "workspace split pane tabs coding preset neovim preview layout adaptive", SettingApplyTiming.Immediate),
        new("observability", "Observability & Telemetry", "Local Diagnostics & Retention", "Configure local-only JSONL telemetry logs, retention days, storage caps, path redaction, and opt-in reviewed training data capture.", "telemetry logs diagnostics receipts retention privacy training data export clear", SettingApplyTiming.Immediate),
        new("diagnostics", "Diagnostics & About", "Diagnostics, Import/Export & About", "Open settings.json, copy redacted diagnostics, import/export validated settings, and About.", "diagnostics about version commit export import reset backup", SettingApplyTiming.Immediate)
    ];

    public static IReadOnlyList<SettingsSearchEntry> Search(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Entries;

        string[] terms = query.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return Entries.Where(e =>
        {
            string haystack = $"{e.CategoryTitle} {e.Title} {e.Description} {e.Keywords}";
            return terms.All(t => haystack.Contains(t, StringComparison.OrdinalIgnoreCase));
        }).ToList();
    }
}

public sealed class WorkspaceIntelligenceSettings
{
    public const int MinIndexedFileSizeKb = 4;
    public const int MaxAllowedIndexedFileSizeKb = 4096;
    public const int MinWatcherDebounceMs = 25;
    public const int MaxWatcherDebounceMs = 5000;
    public const int MinStaleThresholdSeconds = 10;
    public const int MaxStaleThresholdSeconds = 3600;
    public const int MaxAllowedResultLimit = 50;
    public const int MinPendingWatcherEvents = 32;
    public const int MaxAllowedPendingWatcherEvents = 2048;

    public static readonly IReadOnlySet<string> ValidContentPolicies = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "MetadataOnly",
        "ApprovedDocsAndManifests"
    };

    public bool IndexingEnabled { get; set; } = true;
    public bool AutoUpdateOnFileChanges { get; set; } = true;
    public bool BackgroundRefreshEnabled { get; set; } = true;
    public List<string> ManagedRoots { get; set; } = [@"E:\Workspace"];
    public List<string> ExcludedDirectories { get; set; } =
    [
        ".git", "node_modules", ".venv", "venv", "bin", "obj", "target", "dist", "build", ".cache", "TempBuild", "Backups"
    ];
    public string ContentIndexingPolicy { get; set; } = "ApprovedDocsAndManifests";
    public int MaxIndexedFileSizeKb { get; set; } = 256;
    public int WatcherDebounceMs { get; set; } = 150;
    public int StaleThresholdSeconds { get; set; } = 300;
    public int MaxResultLimit { get; set; } = 25;
    public int MaxPendingWatcherEvents { get; set; } = 512;

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownFields { get; set; }

    public void NormalizeInPlace(List<string>? warnings = null)
    {
        int clampedSize = Math.Clamp(MaxIndexedFileSizeKb, MinIndexedFileSizeKb, MaxAllowedIndexedFileSizeKb);
        if (clampedSize != MaxIndexedFileSizeKb)
        {
            warnings?.Add($"Clamped Workspace.MaxIndexedFileSizeKb from {MaxIndexedFileSizeKb} to {clampedSize}.");
            MaxIndexedFileSizeKb = clampedSize;
        }

        int clampedDebounce = Math.Clamp(WatcherDebounceMs, MinWatcherDebounceMs, MaxWatcherDebounceMs);
        if (clampedDebounce != WatcherDebounceMs)
        {
            warnings?.Add($"Clamped Workspace.WatcherDebounceMs from {WatcherDebounceMs} to {clampedDebounce}.");
            WatcherDebounceMs = clampedDebounce;
        }

        int clampedStale = Math.Clamp(StaleThresholdSeconds, MinStaleThresholdSeconds, MaxStaleThresholdSeconds);
        if (clampedStale != StaleThresholdSeconds)
        {
            warnings?.Add($"Clamped Workspace.StaleThresholdSeconds from {StaleThresholdSeconds} to {clampedStale}.");
            StaleThresholdSeconds = clampedStale;
        }

        int clampedLimit = Math.Clamp(MaxResultLimit, 1, MaxAllowedResultLimit);
        if (clampedLimit != MaxResultLimit)
        {
            warnings?.Add($"Clamped Workspace.MaxResultLimit from {MaxResultLimit} to {clampedLimit}.");
            MaxResultLimit = clampedLimit;
        }

        int clampedQueue = Math.Clamp(MaxPendingWatcherEvents, MinPendingWatcherEvents, MaxAllowedPendingWatcherEvents);
        if (clampedQueue != MaxPendingWatcherEvents)
        {
            warnings?.Add($"Clamped Workspace.MaxPendingWatcherEvents from {MaxPendingWatcherEvents} to {clampedQueue}.");
            MaxPendingWatcherEvents = clampedQueue;
        }

        if (string.IsNullOrWhiteSpace(ContentIndexingPolicy) || !ValidContentPolicies.Contains(ContentIndexingPolicy))
        {
            warnings?.Add($"Reset invalid Workspace.ContentIndexingPolicy '{ContentIndexingPolicy}' to 'ApprovedDocsAndManifests'.");
            ContentIndexingPolicy = "ApprovedDocsAndManifests";
        }

        ManagedRoots = (ManagedRoots ?? [])
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => r.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        ExcludedDirectories = (ExcludedDirectories ?? [])
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => d.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public string ComputeFingerprint()
    {
        string roots = string.Join("|", (ManagedRoots ?? []).OrderBy(r => r, StringComparer.OrdinalIgnoreCase));
        string excl = string.Join("|", (ExcludedDirectories ?? []).OrderBy(d => d, StringComparer.OrdinalIgnoreCase));
        string payload = $"{IndexingEnabled}|{ContentIndexingPolicy}|{MaxIndexedFileSizeKb}|{roots}||{excl}";
        byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }
}

public sealed class ObservabilitySettings
{
    public static readonly IReadOnlySet<string> ValidSeverities = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Debug", "Info", "Warning", "Error"
    };

    public bool LocalTelemetryEnabled { get; set; } = true;
    public bool ExternalTelemetryEnabled { get; set; }
    public string MinSeverity { get; set; } = "Info";
    public int RetentionDays { get; set; } = 14;
    public long MaxLogFileBytes { get; set; } = 5 * 1024 * 1024;
    public long MaxTotalLogBytes { get; set; } = 25 * 1024 * 1024;
    public bool RedactPaths { get; set; }
    public bool TrainingDataCaptureEnabled { get; set; }
    /// <summary>
    /// SC.6A.3 opt-in read-only OmenMon-Reborn named-pipe fan telemetry configuration (disabled by default).
    /// </summary>
    public OmenMonFanPipeSettings OmenMonFanPipe { get; set; } = new();

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownFields { get; set; }
}

public sealed class OmenMonFanPipeSettings
{
    public bool Enabled { get; set; }
    public string PipeName { get; set; } = "OmenMon_FanData";
    public string? TrustedServerExecutablePath { get; set; }
    public string? TrustedServerSha256 { get; set; }
    public int ConnectTimeoutMs { get; set; } = 500;
    public int ReadTimeoutMs { get; set; } = 1000;
    public double StaleThresholdSeconds { get; set; } = 30.0;

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownFields { get; set; }
}

public sealed class WorkspaceLayoutSettings
{
    public bool PersistLayoutMetadata { get; set; } = true;
    public bool RestoreLayoutOnStartup { get; set; }
    public bool RestoreWorkspaceLayoutOnStartup { get; set; }
    public string? StartupWorkspaceLayoutName { get; set; }
    public bool DefaultCodingWorkspaceEnabled { get; set; } = true;
    public int MaxSplitDepth { get; set; } = 4;
    public int MaxPanesPerWorkspace { get; set; } = 12;
    public int MaxTabsPerGroup { get; set; } = 8;
    public bool VisualPreviewEnabled { get; set; } = true;
    public long VisualPreviewMaxBytes { get; set; } = 5 * 1024 * 1024;
    public List<PersistedWorkspaceLayout> SavedWorkspaces { get; set; } = [];
    public int ActiveWorkspaceIndex { get; set; }
    public Dictionary<string, PersistedNamedLayout> NamedLayouts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownFields { get; set; }
}
