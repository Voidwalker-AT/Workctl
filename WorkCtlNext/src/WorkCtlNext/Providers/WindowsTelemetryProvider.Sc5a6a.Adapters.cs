using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace WorkCtlNext.Providers;

/// <summary>
/// Injectable read-only probe adapters for deterministic SC.5A / SC.6A unit and negative-control testing.
/// Production defaults execute strictly read-only Win32/registry/bounded-CLI queries and NEVER mutate host state.
/// </summary>
internal sealed record Sc5a6aProbeAdapters
{
    public Func<int> GetOsBuild { get; init; } = static () => OperatingSystem.IsWindows() ? Environment.OSVersion.Version.Build : 0;
    public Func<Win32ElevationAndServiceInterop.WindowsSudoSnapshot> ReadSudoSnapshot { get; init; } = Win32ElevationAndServiceInterop.InspectWindowsSudoReadOnly;
    public Func<int?> ReadSudoRegistryValue { get; init; } = ReadSudoRegistryEnabledDefault;
    public Func<int?> ReadSudoPolicyValue { get; init; } = ReadSudoPolicyEnabledDefault;
    public Func<string, CancellationToken, Task<(int ExitCode, string Stdout, string Stderr, string? Error)>> RunSudoVersionAsync { get; init; } = RunSudoVersionDefaultAsync;
    public Func<CancellationToken, Task<(int ExitCode, string Stdout, string Stderr, string? Error)>> RunPowerCfgAvailableSleepStatesAsync { get; init; } = RunPowerCfgAvailableDefaultAsync;
    public Func<Guid, CancellationToken, Task<(int ExitCode, string Stdout, string Stderr, string? Error)>> RunPowerCfgQuerySchemeAsync { get; init; } = RunPowerCfgQueryDefaultAsync;
    public Func<(IReadOnlyList<Win32HardwareObservabilityInterop.RawPowerPlan> Plans, Guid? ActiveGuid, string? Error)> EnumeratePowerPlans { get; init; } = Win32HardwareObservabilityInterop.EnumeratePowerPlans;
    public Func<string?> FindNvidiaSmiPath { get; init; } = FindNvidiaSmiPathDefault;
    public Func<(string? Manufacturer, string? Model, string? BaseBoard, string? BiosVersion)> ReadSystemIdentity { get; init; } = ReadSystemIdentityDefault;
    public Func<string, (bool Exists, string? State, string? StartType, string? Error)> InspectServiceState { get; init; } = InspectServiceStateDefault;
    public Func<(bool Exists, string? Path, string? FileVersion)> InspectLocalOmenMonBinaryReadOnly { get; init; } = InspectLocalOmenMonReadOnlyDefault;
    public Func<bool> DetectHpWmiBiosNamespace { get; init; } = DetectHpWmiBiosDefault;
    public Func<IReadOnlyList<FanSensorObservation>> ReadFanSensors { get; init; } = ReadFanSensorsDefault;
    public Func<SystemObservationEnvelope<GpuStatusObservationResult>>? GetGpuStatusOverride { get; init; }
    public Func<SystemObservationEnvelope<ThermalStatusObservationResult>>? GetThermalStatusOverride { get; init; }
    public Func<DateTimeOffset> GetUtcNow { get; init; } = static () => DateTimeOffset.UtcNow;
    public Func<DateTimeOffset?>? GetSnapshotTimestampOverride { get; init; }
    public double StaleThresholdSeconds { get; init; } = 300.0;

    internal static int? ReadSudoRegistryEnabledDefault()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Sudo", writable: false);
            return key?.GetValue("Enabled") is int i ? i : null;
        }
        catch { return null; }
    }

    internal static int? ReadSudoPolicyEnabledDefault()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows\Sudo", writable: false);
            return key?.GetValue("Enabled") is int i ? i : null;
        }
        catch { return null; }
    }

    internal static Task<(int ExitCode, string Stdout, string Stderr, string? Error)> RunSudoVersionDefaultAsync(string sudoPath, CancellationToken ct) =>
        RunBoundedReadOnlyProcessAsync(sudoPath, ["--version"], 2000, ct);

    internal static Task<(int ExitCode, string Stdout, string Stderr, string? Error)> RunPowerCfgAvailableDefaultAsync(CancellationToken ct) =>
        RunBoundedReadOnlyProcessAsync(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "powercfg.exe"), ["/a"], 2500, ct);

    internal static Task<(int ExitCode, string Stdout, string Stderr, string? Error)> RunPowerCfgQueryDefaultAsync(Guid schemeGuid, CancellationToken ct) =>
        RunBoundedReadOnlyProcessAsync(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "powercfg.exe"), ["/query", schemeGuid.ToString("D")], 3000, ct);

    internal static async Task<(int ExitCode, string Stdout, string Stderr, string? Error)> RunBoundedReadOnlyProcessAsync(
        string exePath, IReadOnlyList<string> args, int timeoutMs, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return (-1, string.Empty, string.Empty, "cancelled");
        if (!File.Exists(exePath)) return (-1, string.Empty, string.Empty, "executable_not_found");

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (string a in args) psi.ArgumentList.Add(a);

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return (-1, string.Empty, string.Empty, "process_start_failed");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);

            Task<string> outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            Task<string> errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            return (proc.ExitCode, await outTask.ConfigureAwait(false), await errTask.ConfigureAwait(false), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return (-1, string.Empty, string.Empty, "cancelled"); }
        catch (OperationCanceledException) { return (-1, string.Empty, string.Empty, "timeout"); }
        catch (Exception ex) { return (-1, string.Empty, string.Empty, $"process_error:{ex.GetType().Name}"); }
    }

    internal static string? FindNvidiaSmiPathDefault()
    {
        if (!OperatingSystem.IsWindows()) return null;
        string sys32 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvidia-smi.exe");
        if (File.Exists(sys32)) return sys32;
        string pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe");
        return File.Exists(pf) ? pf : null;
    }

    internal static (string? Manufacturer, string? Model, string? BaseBoard, string? BiosVersion) ReadSystemIdentityDefault()
    {
        if (!OperatingSystem.IsWindows()) return (null, null, null, null);
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS", writable: false);
            return key is null ? (null, null, null, null) : (
                key.GetValue("SystemManufacturer") as string,
                key.GetValue("SystemProductName") as string,
                key.GetValue("BaseBoardProduct") as string,
                key.GetValue("BIOSVersion") as string);
        }
        catch { return (null, null, null, null); }
    }

    internal static (bool Exists, string? State, string? StartType, string? Error) InspectServiceStateDefault(string serviceName)
    {
        var (svc, notFound, accessDenied, err) = Win32HardwareObservabilityInterop.InspectServiceReadOnly(serviceName);
        if (notFound) return (false, null, null, null);
        if (accessDenied) return (true, "ACCESS_DENIED", null, "access_denied");
        return svc is null ? (false, null, null, err) : (true, Win32HardwareObservabilityInterop.MapServiceState(svc.CurrentState), svc.StartType, err);
    }

    internal static (bool Exists, string? Path, string? FileVersion) InspectLocalOmenMonReadOnlyDefault()
    {
        if (!OperatingSystem.IsWindows()) return (false, null, null);
        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OmenMon", "OmenMon.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "OmenMon-0.61.1-Release", "OmenMon.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OmenMon", "OmenMon.exe")
        ];
        foreach (string c in candidates)
        {
            try
            {
                if (File.Exists(c))
                {
                    var fvi = FileVersionInfo.GetVersionInfo(c);
                    return (true, c, fvi.FileVersion ?? fvi.ProductVersion);
                }
            }
            catch { }
        }
        return (false, null, null);
    }

    internal static bool DetectHpWmiBiosDefault()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS", writable: false);
            string? mfg = key?.GetValue("SystemManufacturer") as string;
            if (string.IsNullOrWhiteSpace(mfg) || !mfg.Contains("HP", StringComparison.OrdinalIgnoreCase)) return false;
            using RegistryKey? acpiKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\ACPI", writable: false);
            return acpiKey is not null && acpiKey.GetSubKeyNames().Any(s => s.StartsWith("HPQ", StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    internal static IReadOnlyList<FanSensorObservation> ReadFanSensorsDefault() => [];
}

public sealed partial class WindowsTelemetryProvider
{
    private static readonly Regex SubgroupRx = new(@"Subgroup GUID:\s*([0-9a-fA-F\-]{36})\s*\(([^)]+)\)", RegexOptions.Compiled);
    private static readonly Regex SettingRx = new(@"Power Setting GUID:\s*([0-9a-fA-F\-]{36})\s*\(([^)]+)\)", RegexOptions.Compiled);
    private static readonly Regex AcRx = new(@"Current AC Power Setting Index:\s*(0x[0-9a-fA-F]+)", RegexOptions.Compiled);
    private static readonly Regex DcRx = new(@"Current DC Power Setting Index:\s*(0x[0-9a-fA-F]+)", RegexOptions.Compiled);
    private static readonly Regex UnitsRx = new(@"Possible Settings units:\s*(.+)$", RegexOptions.Compiled);

    internal static (IReadOnlyList<string> Available, IReadOnlyList<string> Unavailable, string StandbyModel) ParsePowerCfgSleepStates(string output)
    {
        var available = new List<string>();
        var unavailable = new List<string>();
        if (string.IsNullOrWhiteSpace(output)) return (available, unavailable, "UNKNOWN");

        int section = 0;
        foreach (string raw in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = raw.Trim();
            if (line.Contains("following sleep states are available", StringComparison.OrdinalIgnoreCase)) { section = 1; continue; }
            if (line.Contains("following sleep states are not available", StringComparison.OrdinalIgnoreCase)) { section = 2; continue; }
            if (section == 1 && !line.EndsWith(':')) available.Add(line);
            else if (section == 2 && !line.StartsWith("The ", StringComparison.OrdinalIgnoreCase) && !line.StartsWith("An ", StringComparison.OrdinalIgnoreCase) && !line.EndsWith('.'))
                unavailable.Add(line);
        }

        string model = available.Any(s => s.Contains("S0 Low Power Idle", StringComparison.OrdinalIgnoreCase)) ? "MODERN_STANDBY_S0_LOW_POWER_IDLE"
            : available.Any(s => s.Contains("( S3 )", StringComparison.OrdinalIgnoreCase) || s.Contains("(S3)", StringComparison.OrdinalIgnoreCase)) ? "LEGACY_S3"
            : "UNKNOWN";
        return (available, unavailable, model);
    }

    internal static IReadOnlyList<PowerSettingObservation> ParsePowerCfgQuerySettings(string output, int maxSettings = 40)
    {
        var results = new List<PowerSettingObservation>();
        if (string.IsNullOrWhiteSpace(output)) return results;
        string? curSubGuid = null, curSubName = null, curSetGuid = null, curSetName = null, curAc = null, curDc = null, curUnits = null;

        void Flush()
        {
            if (curSetGuid is not null && results.Count < maxSettings)
                results.Add(new PowerSettingObservation(curSubGuid ?? "unknown", curSubName ?? "Unknown Subgroup", curSetGuid, curSetName ?? "Unknown Setting", curAc, curDc, curUnits, (curAc is not null || curDc is not null) ? "AVAILABLE" : "PARTIAL"));
            curSetGuid = null; curSetName = null; curAc = null; curDc = null; curUnits = null;
        }

        foreach (string raw in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = raw.Trim();
            var mSub = SubgroupRx.Match(line);
            if (mSub.Success) { Flush(); curSubGuid = mSub.Groups[1].Value; curSubName = mSub.Groups[2].Value.Trim(); continue; }
            var mSet = SettingRx.Match(line);
            if (mSet.Success) { Flush(); curSetGuid = mSet.Groups[1].Value; curSetName = mSet.Groups[2].Value.Trim(); continue; }
            var mUnits = UnitsRx.Match(line);
            if (mUnits.Success) { curUnits = mUnits.Groups[1].Value.Trim(); continue; }
            var mAc = AcRx.Match(line);
            if (mAc.Success) { curAc = mAc.Groups[1].Value; continue; }
            var mDc = DcRx.Match(line);
            if (mDc.Success) { curDc = mDc.Groups[1].Value; continue; }
        }
        Flush();
        return results;
    }

    private static SystemObservationEnvelope<T> BuildCancelledEnvelope<T>(string capability, DateTimeOffset now, string actualPriv, List<string> degraded, T data) =>
        new("1.0", capability, now, "WindowsTelemetryProvider", SystemObservationProvenance.Cancelled, "CANCELLED", actualPriv, degraded, data, RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
}
