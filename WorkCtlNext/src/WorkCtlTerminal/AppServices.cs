using System.IO;
using WorkCtlNext.Assistant;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Ipc;
using WorkCtlNext.Observability;
using WorkCtlNext.Providers;
using WorkCtlNext.TerminalEngine;
using WorkCtlNext.Workspace;
using WorkCtlTerminal.Ipc;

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
    private readonly object _windowsLock = new();
    private readonly List<MainWindow> _openWindows = [];
    private readonly object _ipcLock = new();
    private WorkCtlIpcServer? _ipcServer;
    private TerminalIpcActionHost? _ipcHost;
    private Func<TerminalShellProfile, string?, bool, MainWindow>? _openNewWindowFunc;

    public string InstanceId => $"wc-{Environment.ProcessId}-{_processInstanceId}";
    public string? ExplicitSettingsPath { get; }
    public WorkCtlSettingsStore SettingsStore { get; }
    public WorkCtlInstanceRegistry InstanceRegistry { get; }
    public WorkctlPathsConfig Config { get; }
    public ProcessRunner Runner { get; }
    public WindowsTelemetryProvider TelemetryProvider { get; }
    public ProcessTerminationService TerminationService { get; }
    public WsctlProvider WsctlProvider { get; }
    public UlvoProvider UlvoProvider { get; }
    public UtavoProvider UtavoProvider { get; }
    public PackageProvider PackageProvider { get; }
    public FileSystemService FileSystemService { get; }
    public LocalAiRuntimeClient LocalAiClient { get; }
    public WorkCtlAssistantService AssistantService { get; }
    public WorkCtlTelemetryLogger TelemetryLogger { get; }
    public WorkspaceKnowledgeService WorkspaceKnowledgeService { get; }
    public GitProvider GitProvider { get; }
    public SharedWorkspaceContextService SharedWorkspaceContext { get; }
    public LocalLearningStore LearningStore { get; }
    public ProviderKnowledgeDiscoveryService ProviderDiscovery { get; }
    public SessionIntelligenceRegistry SessionIntelligence { get; }
    public StructuredCompletionService StructuredCompletion { get; }
    public SharedIntelligenceService SharedIntelligence { get; }
    public DevelopmentServiceObservationService DevelopmentServiceObserver { get; }
    public IntelligenceIpcHandler IntelligenceIpcHandler { get; }
    private volatile IntelligenceSettings _activeIntelligenceSettings = new();

    public IntelligenceSettings ActiveIntelligenceSettings => _activeIntelligenceSettings;

    public void UpdateActiveIntelligenceSettings(IntelligenceSettings settings)
    {
        _activeIntelligenceSettings = settings ?? new IntelligenceSettings();
    }

    public bool IsLiveControlRunning
    {
        get { lock (_ipcLock) return _ipcServer?.IsRunning ?? false; }
    }

    public string? ActivePipeName
    {
        get { lock (_ipcLock) return _ipcServer?.PipeName; }
    }

    public AppServices(string? explicitSettingsPath = null)
    {
        ExplicitSettingsPath = explicitSettingsPath;
        SettingsStore = new WorkCtlSettingsStore(explicitSettingsPath);
        string ipcDir = WorkCtlInstanceRegistry.ResolveRegistryDirectory(settingsDirectory: SettingsStore.SettingsDirectory);
        InstanceRegistry = new WorkCtlInstanceRegistry(ipcDir);
        Config = WorkctlPathsConfig.FromEnvironment();
        Runner = new ProcessRunner();
        TelemetryProvider = new WindowsTelemetryProvider(Config);
        TerminationService = new ProcessTerminationService(TelemetryProvider);
        WsctlProvider = new WsctlProvider(Runner, Config);
        UlvoProvider = new UlvoProvider(Runner, Config);
        UtavoProvider = new UtavoProvider(Runner);
        PackageProvider = new PackageProvider(Runner, Config);
        FileSystemService = new FileSystemService(Config);
        LocalAiClient = new LocalAiRuntimeClient();
        AssistantService = new WorkCtlAssistantService(LocalAiClient);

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
        ProviderDiscovery = new ProviderKnowledgeDiscoveryService(Runner);
        SessionIntelligence = new SessionIntelligenceRegistry();
        SharedWorkspaceContext.ChangedPathsObserved += changedPaths =>
        {
            foreach (string changedPath in changedPaths)
            {
                ProviderDiscovery.InvalidateForPathChange(changedPath);
                SessionIntelligence.InvalidateManifestForPathChange(changedPath, ProviderDiscovery);
            }
        };
        StructuredCompletion = new StructuredCompletionService(
            LearningStore,
            isLearningEnabled: () => LearningStore.Enabled,
            workspaceFactsCache: SessionIntelligence.FactsCache,
            pidHintsProvider: () => TelemetryProvider.GetCachedPidHints(),
            portHintsProvider: () => TelemetryProvider.GetCachedPortHints(),
            serviceHintsProvider: () => TelemetryProvider.GetCachedServiceHints(),
            gpuHintsProvider: () => TelemetryProvider.GetCachedGpuAdapterHints(),
            netInterfaceHintsProvider: () => TelemetryProvider.GetCachedNetworkInterfaceHints(),
            powerPlanHintsProvider: () => TelemetryProvider.GetCachedPowerPlanHints());
        SharedIntelligence = new SharedIntelligenceService(StructuredCompletion);
        DevelopmentServiceObserver = new DevelopmentServiceObservationService();
        IntelligenceIpcHandler = new IntelligenceIpcHandler(
            instanceId: InstanceId,
            registry: SessionIntelligence,
            completion: StructuredCompletion,
            discovery: ProviderDiscovery,
            learningStore: LearningStore,
            getSettings: () => _activeIntelligenceSettings);
    }

    public void ConfigureLiveControlHost(
        Func<TerminalShellProfile, string?, bool, MainWindow> openNewWindowFunc,
        bool enabled,
        bool allowMutations = false)
    {
        _openNewWindowFunc = openNewWindowFunc;
        ApplyLiveControlEnabled(enabled, allowMutations);
    }

    public bool IsLiveControlMutationsEnabled => _ipcHost?.MutationsEnabled ?? false;
    public long CurrentLiveStateRevision => _ipcHost?.CurrentStateRevision ?? 0;

    public void NotifyLiveStateChanged() => _ipcHost?.BumpStateRevision();

    public void ApplyLiveControlEnabled(bool enabled, bool allowMutations = false)
    {
        if (!OperatingSystem.IsWindows())
            return;

        lock (_ipcLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            if (enabled)
            {
                _ipcHost ??= new TerminalIpcActionHost(
                    this,
                    _openNewWindowFunc ?? ((_, _, _) => throw new InvalidOperationException("Window factory not configured.")),
                    mutationsEnabled: allowMutations);
                _ipcHost.MutationsEnabled = allowMutations;

                if (_ipcServer is { IsRunning: true })
                    return;

                _ipcServer = new WorkCtlIpcServer(_ipcHost, InstanceRegistry, SettingsStore.SettingsDirectory);
                _ipcServer.Start();
            }
            else
            {
                if (_ipcHost is not null)
                    _ipcHost.MutationsEnabled = false;
                if (_ipcServer is not null)
                {
                    _ipcServer.Dispose();
                    _ipcServer = null;
                }
            }
        }
    }

    public void RegisterWindow(MainWindow window)
    {
        lock (_windowsLock)
        {
            if (!_openWindows.Contains(window))
                _openWindows.Add(window);
        }
        _ipcHost?.BumpStateRevision();
    }

    public void UnregisterWindow(MainWindow window)
    {
        SessionIntelligence.UnregisterWindow(window.WindowId);
        lock (_windowsLock)
        {
            _openWindows.Remove(window);
        }
        _ipcHost?.BumpStateRevision();
    }

    public IReadOnlyList<MainWindow> GetOpenWindowsSnapshot()
    {
        lock (_windowsLock)
        {
            return _openWindows.Where(w => !w.IsWindowClosed).ToList();
        }
    }

    public string NextWindowId() => $"win-{Environment.ProcessId}-{_processInstanceId}-{Interlocked.Increment(ref _windowSequence)}";

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        SessionIntelligence.UnregisterAll();
        lock (_ipcLock)
        {
            _ipcServer?.Dispose();
            _ipcServer = null;
        }
        SharedWorkspaceContext.Dispose();
        LocalAiClient.Dispose();
        Runner.TerminateActiveSubprocesses();
        TelemetryLogger.Dispose();
    }
}
