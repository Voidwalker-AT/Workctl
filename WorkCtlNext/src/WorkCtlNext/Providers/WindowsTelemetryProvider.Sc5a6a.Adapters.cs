using System.Diagnostics;
using System.Security;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using WorkCtlNext.Core;

namespace WorkCtlNext.Providers;

internal sealed record Sc5a6aBoundedProcessResult(
    int ExitCode,
    string Stdout,
    string Stderr,
    string? Error,
    bool TimedOut = false,
    bool Cancelled = false,
    bool OutputTruncated = false,
    int? ProcessId = null,
    DateTimeOffset? ProcessStartTimeUtc = null,
    bool TerminationAttempted = false,
    bool TerminationConfirmed = false);

internal sealed record Sc5a6aRegistryReadResult(
    int? Value,
    string Status,
    string? Error = null);

internal sealed record Sc5a6aServiceQueryResult(
    bool Exists,
    string? State,
    string? StartType,
    string QueryStatus,
    string? Error = null);

internal sealed record Sc5a6aFanProbeResult(
    IReadOnlyList<FanSensorObservation> Sensors,
    string ProbeStatus,
    string? ErrorDetail = null,
    string? ProviderProvenance = null,
    bool ProviderIdentityVerified = false,
    string? ProviderIdentityStatus = null,
    string? HardwareCompatibilityStatus = null,
    string? CompatibilityStage = null,
    DateTimeOffset? ProviderObservationUtc = null,
    DateTimeOffset? LocalReceiptUtc = null,
    string? ObservationFreshness = null,
    bool IsControlledFixture = false,
    bool LiveTelemetryVerified = false);

/// <summary>
/// Injectable read-only probe adapters for deterministic SC.5A / SC.5B / SC.6A / SC.6A.1 testing.
/// Production defaults reuse WorkCtl ProcessRunner.RunBoundedAsync and strictly read-only Win32/registry queries.
/// </summary>
internal sealed record Sc5a6aProbeAdapters
{
    private static readonly ProcessRunner SharedBoundedRunner = new();

    public Func<int> GetOsBuild { get; init; } = static () => OperatingSystem.IsWindows() ? Environment.OSVersion.Version.Build : 0;
    public Func<Win32ElevationAndServiceInterop.WindowsSudoSnapshot> ReadSudoSnapshot { get; init; } = Win32ElevationAndServiceInterop.InspectWindowsSudoReadOnly;
    public Func<Sc5a6aRegistryReadResult> ReadSudoRegistryState { get; init; } = ReadSudoRegistryEnabledDefault;
    public Func<Sc5a6aRegistryReadResult> ReadSudoPolicyState { get; init; } = ReadSudoPolicyEnableSudoDefault;
    public Func<string, CancellationToken, Task<Sc5a6aBoundedProcessResult>> RunSudoVersionAsync { get; init; } = RunSudoVersionDefaultAsync;
    public Func<CancellationToken, Task<Sc5a6aBoundedProcessResult>> RunPowerCfgAvailableSleepStatesAsync { get; init; } = RunPowerCfgAvailableDefaultAsync;
    public Func<Guid, CancellationToken, Task<Sc5a6aBoundedProcessResult>> RunPowerCfgQuerySchemeAsync { get; init; } = RunPowerCfgQueryDefaultAsync;
    public Func<(IReadOnlyList<Win32HardwareObservabilityInterop.RawPowerPlan> Plans, Guid? ActiveGuid, string? Error)> EnumeratePowerPlans { get; init; } = Win32HardwareObservabilityInterop.EnumeratePowerPlans;
    public Func<Guid?, Win32HardwareObservabilityInterop.RawPowerModeSnapshot> ReadPowerModes { get; init; } = Win32HardwareObservabilityInterop.ReadWindowsPowerModesReadOnly;
    public Func<(Win32HardwareObservabilityInterop.RawPowerStatus? Status, string? Error)> ReadSystemPowerStatus { get; init; } = Win32HardwareObservabilityInterop.ReadSystemPowerStatus;
    public Func<string?> FindNvidiaSmiPath { get; init; } = FindNvidiaSmiPathDefault;
    public Func<string?> FindNvmlInterfacePath { get; init; } = FindNvmlInterfacePathDefault;
    public Func<(string? Manufacturer, string? Model, string? BaseBoard, string? BiosVersion)> ReadSystemIdentity { get; init; } = ReadSystemIdentityDefault;
    public Func<string, Sc5a6aServiceQueryResult> InspectServiceState { get; init; } = InspectServiceStateDefault;
    public Func<(bool Exists, string? Path, string? FileVersion)> InspectLocalOmenMonBinaryReadOnly { get; init; } = InspectLocalOmenMonReadOnlyDefault;
    public Func<bool> DetectHpAcpiRegistryHint { get; init; } = DetectHpAcpiRegistryHintDefault;
    public Func<Sc5a6aFanProbeResult> ProbeFanSensors { get; init; } = ProbeFanSensorsDefault;
    public Func<OmenMonPipeAdapterOptions?>? ResolveOmenMonPipeOptions { get; init; }
    public Func<SystemObservationEnvelope<GpuStatusObservationResult>>? GetGpuStatusOverride { get; init; }
    public Func<SystemObservationEnvelope<ThermalStatusObservationResult>>? GetThermalStatusOverride { get; init; }
    public Func<DateTimeOffset> GetUtcNow { get; init; } = static () => DateTimeOffset.UtcNow;
    public Func<DateTimeOffset?>? GetSnapshotTimestampOverride { get; init; }
    public double StaleThresholdSeconds { get; init; } = 300.0;
    public string? ExplicitOmenMonPath { get; init; }

    internal static Sc5a6aRegistryReadResult ReadSudoRegistryEnabledDefault() =>
        ReadRegistryDword(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Sudo", "Enabled");

    /// <summary>
    /// Per Microsoft Sudo Policy CSP (https://learn.microsoft.com/en-us/windows/client-management/mdm/policy-csp-sudo)
    /// and Sudo.admx, the Group Policy registry value name is 'EnableSudo' (0=Disabled, 1=ForceNewWindow, 2=DisableInput, 3=Inline).
    /// </summary>
    internal static Sc5a6aRegistryReadResult ReadSudoPolicyEnableSudoDefault() =>
        ReadRegistryDword(@"SOFTWARE\Policies\Microsoft\Windows\Sudo", "EnableSudo");

    internal static Sc5a6aRegistryReadResult ReadRegistryDword(string subKeyPath, string valueName)
    {
        if (!OperatingSystem.IsWindows())
            return new Sc5a6aRegistryReadResult(null, "ABSENT", "non_windows");
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(subKeyPath, writable: false);
            if (key is null)
                return new Sc5a6aRegistryReadResult(null, "ABSENT");

            object? raw = key.GetValue(valueName);
            if (raw is null)
                return new Sc5a6aRegistryReadResult(null, "ABSENT");

            if (raw is int i)
                return new Sc5a6aRegistryReadResult(i, "PRESENT");

            return new Sc5a6aRegistryReadResult(null, "INVALID_VALUE", $"unexpected_registry_type:{raw.GetType().Name}");
        }
        catch (SecurityException ex)
        {
            return new Sc5a6aRegistryReadResult(null, "ACCESS_DENIED", ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return new Sc5a6aRegistryReadResult(null, "ACCESS_DENIED", ex.Message);
        }
        catch (Exception ex)
        {
            return new Sc5a6aRegistryReadResult(null, "QUERY_FAILED", $"registry_error:{ex.GetType().Name}");
        }
    }

    internal static Task<Sc5a6aBoundedProcessResult> RunSudoVersionDefaultAsync(string sudoPath, CancellationToken ct) =>
        RunBoundedReadOnlyProcessAsync(sudoPath, ["--version"], 2000, 65536, ct);

    internal static Task<Sc5a6aBoundedProcessResult> RunPowerCfgAvailableDefaultAsync(CancellationToken ct) =>
        RunBoundedReadOnlyProcessAsync(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "powercfg.exe"), ["/a"], 2500, 65536, ct);

    internal static Task<Sc5a6aBoundedProcessResult> RunPowerCfgQueryDefaultAsync(Guid schemeGuid, CancellationToken ct) =>
        RunBoundedReadOnlyProcessAsync(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "powercfg.exe"), ["/query", schemeGuid.ToString("D")], 3000, 262144, ct);

    /// <summary>
    /// PH-01 closure: delegates directly to WorkCtl's established ProcessRunner.RunBoundedAsync
    /// (exact executable path, typed ArgumentList, CreateNoWindow, Job Object isolation, bounded stdout/stderr,
    /// deterministic process-tree termination and verified process exit).
    /// </summary>
    internal static async Task<Sc5a6aBoundedProcessResult> RunBoundedReadOnlyProcessAsync(
        string exePath, IReadOnlyList<string> args, int timeoutMs, int maxOutputBytes, CancellationToken ct, IProcessRunner? runnerOverride = null)
    {
        if (ct.IsCancellationRequested)
            return new Sc5a6aBoundedProcessResult(-1, string.Empty, string.Empty, "cancelled", Cancelled: true);
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return new Sc5a6aBoundedProcessResult(-1, string.Empty, string.Empty, "executable_not_found");

        IProcessRunner runner = runnerOverride ?? SharedBoundedRunner;
        SubprocessResult res = await runner.RunBoundedAsync(
            exePath,
            args,
            workingDirectory: null,
            timeout: TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 50, 30000)),
            environmentOverrides: null,
            maxOutputBytes: Math.Clamp(maxOutputBytes, 1024, 1048576),
            cancellationToken: ct).ConfigureAwait(false);

        string? error = res.Cancelled ? "cancelled"
            : res.TimedOut ? "timeout"
            : res.StartFailed ? (res.StartError ?? "process_start_failed")
            : null;

        return new Sc5a6aBoundedProcessResult(
            res.ExitCode,
            res.Stdout,
            res.Stderr,
            error,
            res.TimedOut,
            res.Cancelled,
            res.OutputTruncated,
            res.ProcessId,
            res.ProcessStartTimeUtc,
            res.TerminationAttempted,
            res.TerminationConfirmed);
    }

    internal static string? FindNvidiaSmiPathDefault()
    {
        if (!OperatingSystem.IsWindows()) return null;
        string sys32 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvidia-smi.exe");
        if (File.Exists(sys32)) return sys32;
        string pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe");
        return File.Exists(pf) ? pf : null;
    }

    internal static string? FindNvmlInterfacePathDefault()
    {
        if (!OperatingSystem.IsWindows()) return null;
        string sys32 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvml.dll");
        if (File.Exists(sys32)) return sys32;
        string pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvml.dll");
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

    internal static Sc5a6aServiceQueryResult InspectServiceStateDefault(string serviceName)
    {
        var (svc, notFound, accessDenied, err) = Win32HardwareObservabilityInterop.InspectServiceReadOnly(serviceName);
        if (notFound)
            return new Sc5a6aServiceQueryResult(false, null, null, "NOT_FOUND");
        if (accessDenied)
            return new Sc5a6aServiceQueryResult(true, "ACCESS_DENIED", null, "ACCESS_DENIED", "access_denied");
        if (svc is null)
            return new Sc5a6aServiceQueryResult(false, null, null, "QUERY_FAILED", err ?? "service_query_failed");
        return new Sc5a6aServiceQueryResult(true, Win32HardwareObservabilityInterop.MapServiceState(svc.CurrentState), svc.StartType, "OK", err);
    }

    /// <summary>
    /// PH-06 closure: bounded discovery (explicit configured path, standard install dirs, and top-level
    /// Downloads\OmenMon*\OmenMon.exe depth-1 only). Never recursively scans user profile or executes binaries.
    /// </summary>
    internal static (bool Exists, string? Path, string? FileVersion) InspectLocalOmenMonReadOnlyDefault() =>
        InspectLocalOmenMonReadOnlyBounded(Environment.GetEnvironmentVariable("WORKCTL_OMENMON_PATH"));

    internal static (bool Exists, string? Path, string? FileVersion) InspectLocalOmenMonReadOnlyBounded(string? explicitPath)
    {
        if (!OperatingSystem.IsWindows()) return (false, null, null);
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(explicitPath))
            candidates.Add(explicitPath.Trim());

        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OmenMon", "OmenMon.exe"));
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OmenMon", "OmenMon.exe"));

        // Bounded depth-1 check under Downloads\OmenMon* (never recursive)
        try
        {
            string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            if (Directory.Exists(downloads))
            {
                foreach (string dir in Directory.EnumerateDirectories(downloads, "OmenMon*", SearchOption.TopDirectoryOnly).Take(8))
                {
                    candidates.Add(Path.Combine(dir, "OmenMon.exe"));
                }
            }
        }
        catch { }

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

    /// <summary>
    /// PH-06 closure: explicitly represents an ACPI registry hint (HPQ* under Enum\ACPI) only,
    /// NOT proof of a callable root\wmi:hpqBIntM namespace.
    /// </summary>
    internal static bool DetectHpAcpiRegistryHintDefault()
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

    /// <summary>
    /// PH-02 closure: honestly reports NOT_IMPLEMENTED instead of fabricating PERMISSION_REQUIRED from an empty stub.
    /// </summary>
    internal static Sc5a6aFanProbeResult ProbeFanSensorsDefault() =>
        new([], HardwareCapabilityStatus.NotImplemented, "no_native_standard_user_fan_tachometer_provider_implemented");

    internal static OmenMonPipeAdapterOptions? LoadOmenMonPipeOptionsFromSettings(string? observedBoardId)
    {
        try
        {
            var settings = new WorkCtlNext.Core.WorkCtlSettingsStore().Load().Settings;
            var cfg = settings.Observability?.OmenMonFanPipe;
            if (cfg is null || !cfg.Enabled) return null;
            return new OmenMonPipeAdapterOptions(
                Enabled: true,
                PipeName: string.IsNullOrWhiteSpace(cfg.PipeName) ? "OmenMon_FanData" : cfg.PipeName.Trim(),
                ConnectTimeoutMs: cfg.ConnectTimeoutMs,
                ReadTimeoutMs: cfg.ReadTimeoutMs,
                StaleThresholdSeconds: cfg.StaleThresholdSeconds,
                ObservedBoardId: observedBoardId,
                IsControlledFixture: false,
                TrustedServerExecutablePath: cfg.TrustedServerExecutablePath,
                TrustedServerSha256: cfg.TrustedServerSha256,
                RequireVerifiedServerIdentity: true);
        }
        catch { return null; }
    }

    internal static Sc5a6aFanProbeResult ProbeOmenMonPipeSync(OmenMonPipeAdapterOptions opts, CancellationToken ct = default)
        => ProbeOmenMonPipeAsync(opts, ct).GetAwaiter().GetResult();

    internal static async Task<Sc5a6aFanProbeResult> ProbeOmenMonPipeAsync(OmenMonPipeAdapterOptions opts, CancellationToken ct = default)
    {
        OmenMonPipeTelemetryResult res = await OmenMonFanPipeTelemetryAdapter.ReadSingleSampleAsync(opts, ct: ct).ConfigureAwait(false);
        string identityStatus = res.ServerIdentity?.TrustStatus ?? (res.ProviderIdentityVerified ? "SERVER_IDENTITY_VERIFIED" : res.Status);
        if (res.Succeeded && res.TelemetryAvailable && res.FanSensors.Count > 0)
        {
            string status = opts.IsControlledFixture ? "CONTROLLED_FIXTURE_VERIFIED" : HardwareCapabilityStatus.SupportedAndVerified;
            return new Sc5a6aFanProbeResult(
                res.FanSensors, status,
                $"{res.ProvenanceTag}; freshness={res.FreshnessStatus}; compat={res.CompatibilityStage}; server_pid_verified={res.ProviderIdentityVerified}",
                ProviderProvenance: res.ProvenanceTag,
                ProviderIdentityVerified: res.ProviderIdentityVerified,
                ProviderIdentityStatus: identityStatus,
                HardwareCompatibilityStatus: res.HardwareCompatibilityStatus,
                CompatibilityStage: res.CompatibilityStage,
                ProviderObservationUtc: res.SampleTimestampUtc,
                LocalReceiptUtc: res.LocalReceiptUtc,
                ObservationFreshness: res.FreshnessStatus,
                IsControlledFixture: opts.IsControlledFixture,
                LiveTelemetryVerified: res.LiveTelemetryVerified);
        }
        string capStatus = res.Status switch
        {
            "PROVIDER_NOT_CONFIGURED" => HardwareCapabilityStatus.NotImplemented,
            "UNKNOWN_BOARD_REJECTED" or "UNSUPPORTED_BOARD_REJECTED" => HardwareCapabilityStatus.HardwareUnsupported,
            _ => HardwareCapabilityStatus.ProviderUnavailable
        };
        return new Sc5a6aFanProbeResult(
            [], capStatus, $"{res.Status}:{res.Error ?? res.ProvenanceTag}",
            ProviderProvenance: res.ProvenanceTag,
            ProviderIdentityVerified: res.ProviderIdentityVerified,
            ProviderIdentityStatus: identityStatus,
            HardwareCompatibilityStatus: res.HardwareCompatibilityStatus,
            CompatibilityStage: res.CompatibilityStage,
            ProviderObservationUtc: res.SampleTimestampUtc,
            LocalReceiptUtc: res.LocalReceiptUtc,
            ObservationFreshness: res.FreshnessStatus,
            IsControlledFixture: opts.IsControlledFixture,
            LiveTelemetryVerified: false);
    }
}

public sealed partial class WindowsTelemetryProvider
{
    private static readonly Regex SubgroupRx = new(@"Subgroup GUID:\s*([0-9a-fA-F\-]{36})\s*\(([^)]+)\)", RegexOptions.Compiled);
    private static readonly Regex SettingRx = new(@"Power Setting GUID:\s*([0-9a-fA-F\-]{36})\s*\(([^)]+)\)", RegexOptions.Compiled);
    private static readonly Regex AcRx = new(@"Current AC Power Setting Index:\s*(0x[0-9a-fA-F]+)", RegexOptions.Compiled);
    private static readonly Regex DcRx = new(@"Current DC Power Setting Index:\s*(0x[0-9a-fA-F]+)", RegexOptions.Compiled);
    private static readonly Regex UnitsRx = new(@"Possible Settings units:\s*(.+)$", RegexOptions.Compiled);
    private static readonly Regex AnyGuidRx = new(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b", RegexOptions.Compiled);
    private static readonly Regex AnyHexRx = new(@"\b0x[0-9a-fA-F]{1,8}\b", RegexOptions.Compiled);

    internal static (IReadOnlyList<string> Available, IReadOnlyList<string> Unavailable, string StandbyModel, string? ParserNote) ParsePowerCfgSleepStates(string output)
    {
        var available = new List<string>();
        var unavailable = new List<string>();
        if (string.IsNullOrWhiteSpace(output)) return (available, unavailable, "UNKNOWN", "empty_output");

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

        string? note = section == 0 ? "localized_or_unrecognized_powercfg_a_output" : null;
        string model = available.Any(s => s.Contains("S0 Low Power Idle", StringComparison.OrdinalIgnoreCase) || s.Contains("S0", StringComparison.OrdinalIgnoreCase)) ? "MODERN_STANDBY_S0_LOW_POWER_IDLE"
            : available.Any(s => s.Contains("( S3 )", StringComparison.OrdinalIgnoreCase) || s.Contains("(S3)", StringComparison.OrdinalIgnoreCase)) ? "LEGACY_S3"
            : "UNKNOWN";
        return (available, unavailable, model, note);
    }

    internal static (IReadOnlyList<PowerSettingObservation> Settings, int TotalObserved, bool IsTruncated, string? ParserFailureReason) ParsePowerCfgQuerySettings(string output, int maxSettings = 200)
    {
        var results = new List<PowerSettingObservation>();
        if (string.IsNullOrWhiteSpace(output)) return (results, 0, false, "empty_output");
        int totalObserved = 0;
        string? curSubGuid = null, curSubName = null, curSetGuid = null, curSetName = null, curAc = null, curDc = null, curUnits = null;

        void Flush()
        {
            if (curSetGuid is not null)
            {
                totalObserved++;
                if (results.Count < maxSettings)
                    results.Add(new PowerSettingObservation(curSubGuid ?? "unknown", curSubName ?? "Unknown Subgroup", curSetGuid, curSetName ?? "Unknown Setting", curAc, curDc, curUnits, (curAc is not null || curDc is not null) ? "AVAILABLE" : "PARTIAL"));
            }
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

        if (totalObserved == 0)
        {
            bool hasGuidsAndHex = AnyGuidRx.IsMatch(output) && AnyHexRx.IsMatch(output);
            string reason = hasGuidsAndHex ? "powercfg_query_localized_output_unparsed" : "powercfg_query_malformed_output";
            return (results, 0, false, reason);
        }

        return (results, totalObserved, totalObserved > results.Count, null);
    }

    private static SystemObservationEnvelope<T> BuildCancelledEnvelope<T>(string capability, DateTimeOffset now, string actualPriv, List<string> degraded, T data) =>
        new("1.0", capability, now, "WindowsTelemetryProvider", SystemObservationProvenance.Cancelled, "CANCELLED", actualPriv, degraded, data, RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
}
