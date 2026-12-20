using System.Text.Json.Serialization;

namespace WorkCtlNext.Workspaces;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum WorkspacePaneType
{
    Terminal,
    Editor,
    Files,
    Projects,
    Assistant,
    Guide,
    Output,
    Verification,
    VisualPreview,
    Diagnostics,
    DevelopmentServices
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum WorkspacePresetKind
{
    DefaultTerminal,
    Development,
    DualTerminal,
    ProjectWorkspace,
    Coding,
    FullStack
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SplitOrientation
{
    Horizontal,
    Vertical
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum WorkspaceAdaptiveMode
{
    Wide,
    Laptop,
    Compact
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PaneContextSyncMode
{
    FollowWorkspace,
    Independent
}

public static class WorkspaceLayoutLimits
{
    public const int MaxSplitDepth = 4;
    public const int MaxPanesPerWorkspace = 12;
    public const int MaxTabsPerGroup = 8;
    public const double MinSplitRatio = 0.15;
    public const double MaxSplitRatio = 0.85;
    public const double MinPaneWidthPx = 220.0;
    public const double MinPaneHeightPx = 140.0;
    public const double CompactWidthThresholdPx = 920.0;
    public const double LaptopWidthThresholdPx = 1220.0;
    public const double CompactHeightThresholdPx = 360.0;
    public const double CompactHysteresisPx = 32.0;
    public const int MaxNamedLayouts = 32;
    public const int MaxLayoutNameLength = 64;
    public const int MaxCustomTitleLength = 48;
}

public sealed record WorkspacePaneDescriptor(
    string PaneId,
    WorkspacePaneType PaneType,
    string Title,
    string? ProjectId = null,
    string? WorkingDirectory = null,
    string? SessionId = null,
    bool IsSessionSpawned = false,
    DateTimeOffset? CreatedUtc = null,
    string? ShellProfileId = null,
    string? ShellExecutable = null,
    string? TargetFilePath = null,
    PaneContextSyncMode ContextSyncMode = PaneContextSyncMode.FollowWorkspace,
    string? PreviewRunId = null,
    string? PreviewProjectRoot = null,
    string? PreviewL4RunId = null,
    long PreviewContextGeneration = 0,
    bool IsPinned = false,
    string? CustomTitle = null)
{
    [JsonIgnore]
    public string DisplayTitle => !string.IsNullOrWhiteSpace(CustomTitle) ? CustomTitle : Title;
}

/// <summary>
/// Single-level internal tab group inside a layout leaf. Arbitrary recursive tab nesting is disallowed.
/// </summary>
public sealed class PaneTabGroup
{
    public string GroupId { get; init; } = $"grp-{Guid.NewGuid():N}"[..12];
    public List<WorkspacePaneDescriptor> Tabs { get; init; } = [];
    public string? ActivePaneId { get; set; }

    public WorkspacePaneDescriptor? ActivePane =>
        Tabs.FirstOrDefault(t => string.Equals(t.PaneId, ActivePaneId, StringComparison.OrdinalIgnoreCase))
        ?? Tabs.FirstOrDefault();
}

/// <summary>
/// Composable binary layout tree: either a SplitNode (Horizontal or Vertical) or a LeafGroupNode.
/// </summary>
public sealed class WorkspaceLayoutNode
{
    public string NodeId { get; init; } = $"node-{Guid.NewGuid():N}"[..13];
    public bool IsSplit { get; init; }
    public SplitOrientation Orientation { get; set; } = SplitOrientation.Vertical;
    public double Ratio { get; set; } = 0.5;
    public WorkspaceLayoutNode? First { get; set; }
    public WorkspaceLayoutNode? Second { get; set; }
    public PaneTabGroup? TabGroup { get; set; }

    public static WorkspaceLayoutNode CreateLeaf(PaneTabGroup group) => new()
    {
        IsSplit = false,
        TabGroup = group
    };

    public static WorkspaceLayoutNode CreateSplit(SplitOrientation orientation, WorkspaceLayoutNode first, WorkspaceLayoutNode second, double ratio = 0.5) => new()
    {
        IsSplit = true,
        Orientation = Enum.IsDefined(orientation) ? orientation : SplitOrientation.Vertical,
        Ratio = double.IsFinite(ratio) ? Math.Clamp(ratio, WorkspaceLayoutLimits.MinSplitRatio, WorkspaceLayoutLimits.MaxSplitRatio) : 0.5,
        First = first,
        Second = second
    };
}

public sealed class WorkspaceTabState
{
    public string WorkspaceId { get; init; } = $"ws-{Guid.NewGuid():N}"[..11];
    public string Name { get; set; } = "Terminal";
    public string? CustomName { get; set; }
    public bool IsPinned { get; set; }
    public string? ProjectId { get; set; }
    public string? ProjectRootPath { get; set; }
    public long ContextGeneration { get; set; } = 1;
    public string? PresetName { get; set; }
    public WorkspaceLayoutNode Root { get; set; } = null!;
    public string ActiveGroupId { get; set; } = string.Empty;
    public string? MaximizedPaneId { get; set; }
    public WorkspaceAdaptiveMode AdaptiveMode { get; set; } = WorkspaceAdaptiveMode.Wide;

    [JsonIgnore]
    public string DisplayName => !string.IsNullOrWhiteSpace(CustomName) ? CustomName : Name;
}

/// <summary>
/// Persisted workspace layout metadata ONLY (never replays commands or claims to restore live shell state).
/// </summary>
public sealed class PersistedWorkspaceLayout
{
    public string WorkspaceName { get; set; } = "Default";
    public string? CustomName { get; set; }
    public bool IsPinned { get; set; }
    public string? ProjectId { get; set; }
    public string? ProjectRootPath { get; set; }
    public string? PresetName { get; set; }
    public WorkspaceLayoutNode? Root { get; set; }
    public string? ActiveGroupId { get; set; }
}

/// <summary>
/// Named workspace layout collection persisted independently per layout name to prevent
/// multi-window saves from clobbering each other.
/// </summary>
public sealed class PersistedNamedLayout
{
    public string Name { get; set; } = "Default";
    public long Revision { get; set; }
    public List<PersistedWorkspaceLayout> Workspaces { get; set; } = [];
    public int ActiveWorkspaceIndex { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public string? SourceWindowId { get; set; }
}

/// <summary>
/// Explicit, immutable target identity for Files and Projects workspace actions
/// (CD in Shell, Open Terminal Here) so actions never silently target an unrelated pane.
/// </summary>
public sealed record WorkspaceActionTarget(
    string WindowId,
    string WorkspaceId,
    string? SourcePaneId,
    string? ProjectId,
    string? SelectedPath,
    string DestinationDirectory,
    string? TargetPaneId = null,
    string? TargetSessionId = null);
