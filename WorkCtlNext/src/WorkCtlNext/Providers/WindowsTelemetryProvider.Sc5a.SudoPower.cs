using System.Globalization;
using System.Text.RegularExpressions;

namespace WorkCtlNext.Providers;

public sealed partial class WindowsTelemetryProvider
{
    private const int MinWindowsSudoBuild = 26100;
    private static readonly Regex GuidLikeRx = new(@"^[0-9a-fA-F\-]{30,40}$", RegexOptions.Compiled);

    internal Sc5a6aProbeAdapters Sc5a6aAdapters { get; set; } = new();

    private static string MapSudoCodeToMode(int? code) => code switch
    {
        0 or null => "Disabled",
        1 => "ForceNewWindow",
        2 => "DisableInput",
        3 => "NormalInline",
        int v => $"Invalid({v})"
    };

    private static string MapSudoCodeToState(int? code) => code switch
    {
        0 or null => "DISABLED",
        1 => "FORCE_NEW_WINDOW",
        2 => "DISABLE_INPUT",
        3 => "INLINE",
        _ => "UNKNOWN"
    };

    public async Task<SystemObservationEnvelope<WindowsSudoStatusObservation>> GetSudoStatusAsync(CancellationToken ct = default)
    {
        var adapters = Sc5a6aAdapters;
        DateTimeOffset now = adapters.GetUtcNow();
        string actualPriv = CurrentPrivilege();
        var degraded = new List<string>();

        int osBuild = adapters.GetOsBuild();
        bool buildEligible = osBuild >= MinWindowsSudoBuild;
        var snap = adapters.ReadSudoSnapshot();
        Sc5a6aRegistryReadResult localReg = adapters.ReadSudoRegistryState();
        Sc5a6aRegistryReadResult policyReg = adapters.ReadSudoPolicyState();

        if (localReg.Status is "ACCESS_DENIED" or "QUERY_FAILED" or "INVALID_VALUE")
            degraded.Add($"sudo_local_registry_{localReg.Status.ToLowerInvariant()}");
        if (policyReg.Status is "ACCESS_DENIED" or "QUERY_FAILED" or "INVALID_VALUE")
            degraded.Add($"sudo_policy_registry_{policyReg.Status.ToLowerInvariant()}");

        string? version = null;
        if (snap.ExecutableAvailable && !string.IsNullOrWhiteSpace(snap.ExecutablePath))
        {
            Sc5a6aBoundedProcessResult procRes = await adapters.RunSudoVersionAsync(snap.ExecutablePath!, ct).ConfigureAwait(false);
            if (procRes.Cancelled || procRes.Error == "cancelled")
            {
                degraded.Add("provider_cancelled");
                return BuildCancelledEnvelope("sudo.status", now, actualPriv, degraded,
                    new WindowsSudoStatusObservation(snap.ExecutableAvailable, snap.ExecutablePath, null, osBuild, buildEligible, MinWindowsSudoBuild,
                        localReg.Value, policyReg.Value, "CANCELLED", "Unknown", HardwareCapabilityStatus.Unknown,
                        "Windows Sudo inspection cancelled before completion.",
                        localReg.Status, policyReg.Status, MapSudoCodeToMode(localReg.Value), MapSudoCodeToMode(policyReg.Value ?? 3), false, false));
            }
            if (procRes.TimedOut || procRes.Error == "timeout") degraded.Add("sudo_version_timeout");
            else if (procRes.Error is not null) degraded.Add(procRes.Error);
            else if (procRes.ExitCode == 0 && !string.IsNullOrWhiteSpace(procRes.Stdout))
            {
                string trimmed = procRes.Stdout.Trim();
                if (trimmed.Contains("sudo", StringComparison.OrdinalIgnoreCase) && trimmed.Length <= 80) version = trimmed;
                else degraded.Add("sudo_version_malformed_output");
            }
        }

        bool localValid = localReg.Status == "ABSENT" || (localReg.Status == "PRESENT" && localReg.Value is >= 0 and <= 3);
        bool policyValid = policyReg.Status == "ABSENT" || (policyReg.Status == "PRESENT" && policyReg.Value is >= 0 and <= 3);
        int localModeCode = localReg.Status == "PRESENT" && localReg.Value is >= 0 and <= 3 ? localReg.Value.Value : 0;
        int policyMaxCode = policyReg.Status == "PRESENT" && policyReg.Value is >= 0 and <= 3 ? policyReg.Value.Value : 3;
        bool policyProhibited = policyReg.Status == "PRESENT" && policyReg.Value == 0;

        string configuredLocalMode = localReg.Status == "PRESENT" ? MapSudoCodeToMode(localReg.Value) : (localReg.Status == "ABSENT" ? "Disabled" : localReg.Status);
        string maxPolicyPermittedMode = policyReg.Status == "PRESENT" ? MapSudoCodeToMode(policyReg.Value) : (policyReg.Status == "ABSENT" ? "NormalInline" : policyReg.Status);

        string effectiveState, effectiveMode, capStatus;
        bool effectiveAvailable = false;

        if (!buildEligible)
        {
            effectiveState = "UNSUPPORTED_OS_BUILD"; effectiveMode = "Unsupported";
            capStatus = HardwareCapabilityStatus.HardwareUnsupported;
            degraded.Add($"windows_sudo_requires_build_{MinWindowsSudoBuild}_or_newer");
        }
        else if (!snap.ExecutableAvailable)
        {
            effectiveState = "NOT_INSTALLED"; effectiveMode = "NotInstalled";
            capStatus = HardwareCapabilityStatus.ProviderUnavailable;
            degraded.Add("sudo_executable_missing");
        }
        else if (localReg.Status == "ACCESS_DENIED" || policyReg.Status == "ACCESS_DENIED")
        {
            effectiveState = "UNKNOWN_ACCESS_DENIED"; effectiveMode = "Unknown";
            capStatus = HardwareCapabilityStatus.PermissionDenied;
        }
        else if (!localValid || !policyValid)
        {
            effectiveState = "UNKNOWN_REGISTRY_STATE"; effectiveMode = "Unknown";
            capStatus = HardwareCapabilityStatus.Unknown;
        }
        else if (policyProhibited)
        {
            effectiveState = "POLICY_PROHIBITED"; effectiveMode = "Disabled";
            capStatus = HardwareCapabilityStatus.SupportedButUnavailable;
            degraded.Add("windows_sudo_disabled_by_policy");
        }
        else if (localModeCode == 0)
        {
            effectiveState = "DISABLED"; effectiveMode = "Disabled";
            capStatus = HardwareCapabilityStatus.SupportedButUnavailable;
            degraded.Add("windows_sudo_disabled_locally");
        }
        else
        {
            int effectiveCode = Math.Min(localModeCode, policyMaxCode);
            effectiveState = effectiveCode < localModeCode ? $"POLICY_CONSTRAINED_{MapSudoCodeToState(effectiveCode)}" : MapSudoCodeToState(effectiveCode);
            effectiveMode = MapSudoCodeToMode(effectiveCode);
            effectiveAvailable = true;
            capStatus = HardwareCapabilityStatus.SupportedAndVerified;
            if (effectiveCode < localModeCode) degraded.Add("windows_sudo_mode_capped_by_policy");
        }

        string note = "Read-only inspection only (never enables Windows Sudo or triggers UAC). Policy EnableSudo caps maximum allowed mode (0..3) and cannot enable Sudo without local Enabled > 0; SC.4 scoped elevation broker remains WorkCtl's structured elevation boundary.";
        var data = new WindowsSudoStatusObservation(
            snap.ExecutableAvailable, snap.ExecutablePath, version, osBuild, buildEligible, MinWindowsSudoBuild,
            localReg.Value, policyReg.Value, effectiveState, effectiveMode, capStatus, note,
            localReg.Status, policyReg.Status, configuredLocalMode, maxPolicyPermittedMode, policyProhibited, effectiveAvailable);

        string prov = degraded.Any(d => d.Contains("timeout", StringComparison.OrdinalIgnoreCase)) ? SystemObservationProvenance.Timeout
            : (degraded.Count == 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Partial);
        string avail = capStatus == HardwareCapabilityStatus.SupportedAndVerified ? "AVAILABLE"
            : capStatus == HardwareCapabilityStatus.HardwareUnsupported ? "UNSUPPORTED"
            : capStatus is HardwareCapabilityStatus.ProviderUnavailable or HardwareCapabilityStatus.PermissionDenied ? "UNAVAILABLE" : "PARTIAL";

        return new SystemObservationEnvelope<WindowsSudoStatusObservation>(
            "1.0", "sudo.status", now, "WindowsTelemetryProvider", prov, avail, actualPriv, degraded, data,
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    public async Task<SystemObservationEnvelope<WindowsSudoDoctorObservation>> GetSudoDoctorAsync(CancellationToken ct = default)
    {
        var statusEnv = await GetSudoStatusAsync(ct).ConfigureAwait(false);
        var s = statusEnv.Data;
        var checks = new List<Sc5a6aDiagnosticCheck>
        {
            new("sudo.os_build", "os_compatibility", s.OsBuildEligible ? "PASS" : "FAIL",
                s.OsBuildEligible ? $"Windows build {s.OsBuild} meets minimum build {s.MinimumEligibleBuild}." : $"Windows build {s.OsBuild} is below minimum build {s.MinimumEligibleBuild}.",
                "Sudo for Windows requires Windows 11 24H2 (build 26100) or later."),
            new("sudo.binary", "executable", s.ExecutableExists ? "PASS" : "FAIL",
                s.ExecutableExists ? $"sudo.exe found at {s.ExecutablePath}" : "sudo.exe not found in System32.",
                s.Version is not null ? $"Reported version: {s.Version}" : "Version not available."),
            new("sudo.registry_state", "configuration", s.EffectiveExecutionAvailable ? "PASS" : "WARN",
                $"Effective Sudo state: {s.EffectiveState} (mode: {s.EffectiveMode}, executableAvailable={s.EffectiveExecutionAvailable}).",
                $"Local Enabled={s.RegistryEnabledValue?.ToString(CultureInfo.InvariantCulture) ?? s.LocalRegistryStatus} ({s.ConfiguredLocalMode}); Policy EnableSudo={s.PolicyEnabledValue?.ToString(CultureInfo.InvariantCulture) ?? s.PolicyRegistryStatus} (max={s.MaxPolicyPermittedMode}, prohibited={s.PolicyProhibited})."),
            new("sudo.safety_boundary", "governance", "INFO",
                "Strictly read-only; no UAC or Sudo enablement is performed.",
                "Windows Sudo requires explicit user opt-in via Settings > System > For developers and always prompts UAC.")
        };

        string readiness = !s.OsBuildEligible ? "UNSUPPORTED_OS_BUILD"
            : !s.ExecutableExists ? "NOT_INSTALLED"
            : s.EffectiveState == "CANCELLED" ? "CANCELLED"
            : s.PolicyProhibited ? "PROHIBITED_BY_POLICY"
            : s.EffectiveExecutionAvailable ? "READY_READ_ONLY"
            : s.EffectiveState.StartsWith("UNKNOWN", StringComparison.Ordinal) ? "UNKNOWN_REGISTRY_STATE"
            : "DISABLED_BY_DEFAULT";

        var data = new WindowsSudoDoctorObservation(s, readiness, MutatingActionsSupported: false, checks);
        return new SystemObservationEnvelope<WindowsSudoDoctorObservation>(
            "1.0", "sudo.doctor", statusEnv.ObservedAtUtc, "WindowsTelemetryProvider",
            statusEnv.Provenance, statusEnv.Availability, statusEnv.PrivilegeLevel, statusEnv.DegradedReasons, data,
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: statusEnv.ActualExecutionPrivilege);
    }
}
