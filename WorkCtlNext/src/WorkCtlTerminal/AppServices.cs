using System.IO;
using WorkCtlNext.Assistant;
using WorkCtlNext.Core;
using WorkCtlNext.Observability;
using WorkCtlNext.Providers;
using WorkCtlNext.Workspace;

namespace WorkCtlTerminal;

/// <summary>
/// Application-scoped shared services owned by App for the lifetime of the process
/// (ShutdownMode.OnLastWindowClose). Closing one window never disposes shared services
/// still required by other open windows, and never shares mutable per-window/workspace
/// project selection globally.
/// </summary>
public sealed class AppServices : IDisposable
{
    private int _disposed;
    private int _windowSequence;
    private readonly string _processInstanceId = Guid.NewGuid().ToString("N")[..8];

    public string? ExplicitSettingsPath { get; }
    public WorkCtlSettingsStore SettingsStore { get; }
    public WorkctlPathsConfig Config { get; }
    public ProcessRunner Runner { get; }
    public WindowsTelemetryProvider TelemetryProvider { get; }
    public ProcessTerminationService TerminationService { get; }
    public WsctlProvider WsctlProvider { get; }
    public UlvoProvider UlvoProvider { get; }
    public UtavoProvider UtavoProvider { get; }
    public PackageProvider PackageProvider { get; }
    public FileSystemService FileSystemService { get; }
    public WorkCtlAssistantService AssistantService { get; }
    public WorkCtlTelemetryLogger TelemetryLogger { get; }
    public WorkspaceKnowledgeService WorkspaceKnowledgeService { get; }
    public GitProvider GitProvider { get; }
    public SharedWorkspaceContextService SharedWorkspaceContext { get; }
    public LocalLearningStore LearningStore { get; }

    public AppServices(string? explicitSettingsPath = null)
    {
        ExplicitSettingsPath = explicitSettingsPath;
        SettingsStore = new WorkCtlSettingsStore(explicitSettingsPath);
        Config = WorkctlPathsConfig.FromEnvironment();
        Runner = new ProcessRunner();
        TelemetryProvider = new WindowsTelemetryProvider(Config);
        TerminationService = new ProcessTerminationService(TelemetryProvider);
        WsctlProvider = new WsctlProvider(Runner, Config);
        UlvoProvider = new UlvoProvider(Runner, Config);
        UtavoProvider = new UtavoProvider(Runner);
        PackageProvider = new PackageProvider(Runner, Config);
        FileSystemService = new FileSystemService(Config);
        AssistantService = new WorkCtlAssistantService(new LocalOpenAiCompatibleLlmClient());

        string? isolatedRoot = !string.IsNullOrWhiteSpace(explicitSettingsPath)
            ? Path.GetDirectoryName(Path.GetFullPath(explicitSettingsPath))
            : null;
        string? explicitLogDir = !string.IsNullOrWhiteSpace(isolatedRoot) ? Path.Combine(isolatedRoot, "logs") : null;
        string? explicitIndexPath = !string.IsNullOrWhiteSpace(isolatedRoot) ? Path.Combine(isolatedRoot, "workspace_index.json") : null;
        string? explicitLearningPath = !string.IsNullOrWhiteSpace(isolatedRoot) ? Path.Combine(isolatedRoot, "local_learning_events.json") : null;

        TelemetryLogger = new WorkCtlTelemetryLogger(explicitLogDirectory: explicitLogDir);
        WorkspaceKnowledgeService = new WorkspaceKnowledgeService(new WorkspaceKnowledgeIndexStore(explicitIndexPath), TelemetryLogger);
        GitProvider = new GitProvider(Config, Runner);
        SharedWorkspaceContext = new SharedWorkspaceContextService(
            WorkspaceKnowledgeService,
            WsctlProvider,
            UlvoProvider,
            UtavoProvider,
            GitProvider,
            TelemetryLogger);
        LearningStore = new LocalLearningStore(enabled: false, storagePath: explicitLearningPath);
    }

    public string NextWindowId() => $"win-{Environment.ProcessId}-{_processInstanceId}-{Interlocked.Increment(ref _windowSequence)}";

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        SharedWorkspaceContext.Dispose();
        TelemetryLogger.Dispose();
    }
}
