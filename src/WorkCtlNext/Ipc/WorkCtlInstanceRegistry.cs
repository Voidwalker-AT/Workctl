using System.Diagnostics;
using System.Text;
using System.Text.Json;
using WorkCtlNext.Core;

namespace WorkCtlNext.Ipc;

public sealed record WorkCtlInstanceDescriptor(
    string InstanceId,
    int Pid,
    long ProcessStartTimeUtcTicks,
    int ProtocolVersion,
    string PipeName,
    DateTimeOffset StartedUtc,
    string? SettingsDirectory = null);

public sealed record InstanceResolutionResult(
    bool Resolved,
    WorkCtlInstanceDescriptor? Selected,
    IReadOnlyList<WorkCtlInstanceDescriptor> LiveInstances,
    string? ErrorCode = null,
    string? ErrorMessage = null);

/// <summary>
/// File-backed per-user live WorkCtl instance discovery registry with PID-reuse protection
/// (CreationTimeUtcTicks verification), automatic stale descriptor pruning, and fail-closed
/// multi-instance resolution.
/// </summary>
public sealed class WorkCtlInstanceRegistry
{
    public const string IpcDirEnvVar = "WORKCTL_IPC_DIR";
    public const string InstanceIdEnvVar = "WORKCTL_INSTANCE_ID";
    public const string WindowIdEnvVar = "WORKCTL_WINDOW_ID";
    public const string WorkspaceIdEnvVar = "WORKCTL_WORKSPACE_ID";
    public const string PaneIdEnvVar = "WORKCTL_PANE_ID";
    public const string SessionIdEnvVar = "WORKCTL_SESSION_ID";

    public string RegistryDirectory { get; }

    public WorkCtlInstanceRegistry(string? explicitDirectory = null)
    {
        RegistryDirectory = ResolveRegistryDirectory(explicitDirectory);
    }

    public static string ResolveRegistryDirectory(string? explicitDirectory = null, string? settingsDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitDirectory))
            return Path.GetFullPath(explicitDirectory.Trim());

        string? envDir = Environment.GetEnvironmentVariable(IpcDirEnvVar);
        if (!string.IsNullOrWhiteSpace(envDir))
            return Path.GetFullPath(envDir.Trim());

        if (!string.IsNullOrWhiteSpace(settingsDirectory))
            return Path.Combine(Path.GetFullPath(settingsDirectory), "instances");

        string? settingsPathEnv = Environment.GetEnvironmentVariable(WorkCtlSettingsStore.SettingsPathEnvVar);
        if (!string.IsNullOrWhiteSpace(settingsPathEnv))
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(settingsPathEnv.Trim()));
            if (!string.IsNullOrWhiteSpace(dir))
                return Path.Combine(dir, "instances");
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "WorkCtl", "instances");
    }

    public static string BuildPipeName(string instanceId)
    {
        if (!IpcProtocol.IsValidIdentifier(instanceId))
            throw new ArgumentException("Invalid WorkCtl instance ID.", nameof(instanceId));
        return $"workctl-live-v1-{instanceId}";
    }

    public string GetDescriptorPath(string instanceId)
    {
        if (!IpcProtocol.IsValidIdentifier(instanceId))
            throw new ArgumentException("Invalid WorkCtl instance ID.", nameof(instanceId));
        return Path.Combine(RegistryDirectory, $"instance-{instanceId}.json");
    }

    public WorkCtlInstanceDescriptor RegisterCurrentProcess(string instanceId, string? settingsDirectory = null)
    {
        Directory.CreateDirectory(RegistryDirectory);
        int pid = Environment.ProcessId;
        long startTicks = QueryProcessCreationTicks(pid);

        var desc = new WorkCtlInstanceDescriptor(
            InstanceId: instanceId,
            Pid: pid,
            ProcessStartTimeUtcTicks: startTicks,
            ProtocolVersion: IpcProtocol.ProtocolVersion,
            PipeName: BuildPipeName(instanceId),
            StartedUtc: DateTimeOffset.UtcNow,
            SettingsDirectory: settingsDirectory);

        string targetPath = GetDescriptorPath(instanceId);
        string tempPath = Path.Combine(RegistryDirectory, $".instance-{instanceId}.{Guid.NewGuid():N}.tmp");
        string json = JsonSerializer.Serialize(desc, IpcProtocol.JsonOptions);
        File.WriteAllText(tempPath, json, new UTF8Encoding(false));
        File.Move(tempPath, targetPath, overwrite: true);
        return desc;
    }

    public void Unregister(string instanceId)
    {
        try
        {
            string path = GetDescriptorPath(instanceId);
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup on exit
        }
    }

    public IReadOnlyList<WorkCtlInstanceDescriptor> DiscoverLiveInstances(bool pruneStale = true)
    {
        var live = new List<WorkCtlInstanceDescriptor>();
        if (!Directory.Exists(RegistryDirectory))
            return live;

        foreach (string file in Directory.EnumerateFiles(RegistryDirectory, "instance-*.json"))
        {
            WorkCtlInstanceDescriptor? desc = null;
            try
            {
                string raw = File.ReadAllText(file, Encoding.UTF8);
                desc = JsonSerializer.Deserialize<WorkCtlInstanceDescriptor>(raw, IpcProtocol.JsonOptions);
            }
            catch
            {
                if (pruneStale) TryDeleteQuietly(file);
                continue;
            }

            if (desc is null ||
                !IpcProtocol.IsValidIdentifier(desc.InstanceId) ||
                desc.Pid <= 0 ||
                string.IsNullOrWhiteSpace(desc.PipeName) ||
                desc.PipeName.Contains('\\') ||
                desc.PipeName.Contains('/'))
            {
                if (pruneStale) TryDeleteQuietly(file);
                continue;
            }

            if (!IsDescriptorProcessAlive(desc))
            {
                if (pruneStale) TryDeleteQuietly(file);
                continue;
            }

            live.Add(desc);
        }

        return live.OrderBy(i => i.StartedUtc).ToList();
    }

    public InstanceResolutionResult ResolveTargetInstance(string? explicitInstanceId = null, string? envInstanceIdHint = null)
    {
        IReadOnlyList<WorkCtlInstanceDescriptor> live = DiscoverLiveInstances(pruneStale: true);

        string? requestedId = !string.IsNullOrWhiteSpace(explicitInstanceId)
            ? explicitInstanceId.Trim()
            : (!string.IsNullOrWhiteSpace(envInstanceIdHint) ? envInstanceIdHint.Trim() : null);

        if (!string.IsNullOrWhiteSpace(requestedId))
        {
            WorkCtlInstanceDescriptor? match = live.FirstOrDefault(
                i => string.Equals(i.InstanceId, requestedId, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                return new InstanceResolutionResult(
                    Resolved: false,
                    Selected: null,
                    LiveInstances: live,
                    ErrorCode: IpcErrorCodes.InstanceNotFound,
                    ErrorMessage: $"Target WorkCtl instance '{requestedId}' was not found among live instances.");
            }

            return new InstanceResolutionResult(true, match, live);
        }

        if (live.Count == 0)
        {
            return new InstanceResolutionResult(
                Resolved: false,
                Selected: null,
                LiveInstances: live,
                ErrorCode: IpcErrorCodes.InstanceNotFound,
                ErrorMessage: "No live WorkCtl terminal instance is currently running.");
        }

        if (live.Count > 1)
        {
            string summary = string.Join(", ", live.Select(i => $"{i.InstanceId} (pid={i.Pid})"));
            return new InstanceResolutionResult(
                Resolved: false,
                Selected: null,
                LiveInstances: live,
                ErrorCode: IpcErrorCodes.AmbiguousInstance,
                ErrorMessage: $"Multiple live WorkCtl instances detected ({live.Count}): {summary}. Specify --instance <id> or run inside a WorkCtl terminal session.");
        }

        return new InstanceResolutionResult(true, live[0], live);
    }

    public static bool IsDescriptorProcessAlive(WorkCtlInstanceDescriptor desc)
    {
        if (desc.Pid <= 0)
            return false;

        if (OperatingSystem.IsWindows())
        {
            if (!Win32ProcessInterop.TryQueryProcessMetadata(
                    desc.Pid,
                    includeOwner: false,
                    out long actualCreationTicks,
                    out _,
                    out _,
                    out _))
            {
                return false;
            }

            if (desc.ProcessStartTimeUtcTicks > 0 &&
                actualCreationTicks > 0 &&
                actualCreationTicks != desc.ProcessStartTimeUtcTicks)
            {
                // PID was reused by a different process.
                return false;
            }

            return true;
        }

        try
        {
            using Process p = Process.GetProcessById(desc.Pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }

    public static long QueryProcessCreationTicks(int pid)
    {
        if (OperatingSystem.IsWindows() &&
            Win32ProcessInterop.TryQueryProcessMetadata(pid, includeOwner: false, out long ticks, out _, out _, out _) &&
            ticks > 0)
        {
            return ticks;
        }

        try
        {
            using Process p = Process.GetProcessById(pid);
            return p.StartTime.ToUniversalTime().Ticks;
        }
        catch
        {
            return 0;
        }
    }

    private static void TryDeleteQuietly(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
