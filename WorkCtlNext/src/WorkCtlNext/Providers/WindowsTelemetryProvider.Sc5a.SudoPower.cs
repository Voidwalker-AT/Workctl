using System.Globalization;

namespace WorkCtlNext.Providers;

public sealed partial class WindowsTelemetryProvider
{
    private const int MinWindowsSudoBuild = 26100;

    internal Sc5a6aProbeAdapters Sc5a6aAdapters { get; set; } = new();

    public async Task<SystemObservationEnvelope<WindowsSudoStatusObservation>> GetSudoStatusAsync(CancellationToken ct = default)
    {
        var adapters = Sc5a6aAdapters;
        DateTimeOffset now = adapters.GetUtcNow();
        string actualPriv = CurrentPrivilege();
        var degraded = new List<string>();

        int osBuild = adapters.GetOsBuild();
        bool buildEligible = osBuild >= MinWindowsSudoBuild;
        var snap = adapters.ReadSudoSnapshot();
        int? regVal = adapters.ReadSudoRegistryValue();
        int? policyVal = adapters.ReadSudoPolicyValue();

        string? version = null;
        if (snap.ExecutableAvailable && !string.IsNullOrWhiteSpace(snap.ExecutablePath))
        {
            var (rc, stdout, _, err) = await adapters.RunSudoVersionAsync(snap.ExecutablePath!, ct).ConfigureAwait(false);
            if (err == "cancelled")
            {
                degraded.Add("provider_cancelled");
                return BuildCancelledEnvelope("sudo.status", now, actualPriv, degraded,
                    new WindowsSudoStatusObservation(snap.ExecutableAvailable, snap.ExecutablePath, null, osBuild, buildEligible, MinWindowsSudoBuild, regVal, policyVal, "CANCELLED", "Unknown", HardwareCapabilityStatus.Unknown,
                        "Windows Sudo inspection cancelled before completion."));
            }
            if (err == "timeout") degraded.Add("sudo_version_timeout");
            else if (err is not null) degraded.Add(err);
            else if (rc == 0 && !string.IsNullOrWhiteSpace(stdout))
            {
                string trimmed = stdout.Trim();
                if (trimmed.Contains("sudo", StringComparison.OrdinalIgnoreCase) && trimmed.Length <= 80) version = trimmed;
                else degraded.Add("sudo_version_malformed_output");
            }
        }

        int? effectiveCode = policyVal ?? regVal;
        string effectiveState, effectiveMode, capStatus;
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
        else
        {
            (effectiveState, effectiveMode) = effectiveCode switch
            {
                1 => ("FORCE_NEW_WINDOW", "ForceNewWindow"),
                2 => ("DISABLE_INPUT", "DisableInput"),
                3 => ("INLINE", "NormalInline"),
                0 or null => ("DISABLED", "Disabled"),
                _ => ("UNKNOWN", $"Unknown({effectiveCode})")
            };
            capStatus = effectiveState is "FORCE_NEW_WINDOW" or "DISABLE_INPUT" or "INLINE"
                ? HardwareCapabilityStatus.SupportedAndVerified
                : HardwareCapabilityStatus.SupportedButUnavailable;
            if (effectiveState == "DISABLED") degraded.Add("windows_sudo_disabled_by_default");
        }

        string note = "Read-only inspection only (never enables Windows Sudo or triggers UAC). Windows Sudo elevates via UAC without Linux sudoers policy; SC.4 scoped elevation broker remains WorkCtl's primary structured elevation boundary.";
        var data = new WindowsSudoStatusObservation(snap.ExecutableAvailable, snap.ExecutablePath, version, osBuild, buildEligible, MinWindowsSudoBuild, regVal, policyVal, effectiveState, effectiveMode, capStatus, note);

        string prov = degraded.Any(d => d.Contains("timeout", StringComparison.OrdinalIgnoreCase)) ? SystemObservationProvenance.Timeout
            : (degraded.Count == 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Partial);
        string avail = capStatus == HardwareCapabilityStatus.SupportedAndVerified ? "AVAILABLE"
            : capStatus == HardwareCapabilityStatus.HardwareUnsupported ? "UNSUPPORTED"
            : capStatus == HardwareCapabilityStatus.ProviderUnavailable ? "UNAVAILABLE" : "PARTIAL";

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
            new("sudo.registry_state", "configuration", s.EffectiveState is "FORCE_NEW_WINDOW" or "DISABLE_INPUT" or "INLINE" ? "PASS" : "WARN",
                $"Effective Sudo state: {s.EffectiveState} (mode: {s.EffectiveMode}).",
                $"Registry Enabled={s.RegistryEnabledValue?.ToString(CultureInfo.InvariantCulture) ?? "absent"}, Policy Enabled={s.PolicyEnabledValue?.ToString(CultureInfo.InvariantCulture) ?? "absent"}."),
            new("sudo.safety_boundary", "governance", "INFO",
                "SC.5A is strictly read-only; no UAC or Sudo enablement is performed.",
                "Windows Sudo requires explicit user opt-in via Settings > System > For developers and always prompts UAC.")
        };

        string readiness = !s.OsBuildEligible ? "UNSUPPORTED_OS_BUILD"
            : !s.ExecutableExists ? "NOT_INSTALLED"
            : s.EffectiveState == "DISABLED" ? "DISABLED_BY_DEFAULT"
            : s.EffectiveState == "CANCELLED" ? "CANCELLED" : "READY_READ_ONLY";

        var data = new WindowsSudoDoctorObservation(s, readiness, MutatingActionsSupported: false, checks);
        return new SystemObservationEnvelope<WindowsSudoDoctorObservation>(
            "1.0", "sudo.doctor", statusEnv.ObservedAtUtc, "WindowsTelemetryProvider",
            statusEnv.Provenance, statusEnv.Availability, statusEnv.PrivilegeLevel, statusEnv.DegradedReasons, data,
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: statusEnv.ActualExecutionPrivilege);
    }

    public async Task<SystemObservationEnvelope<PowerInspectObservation>> GetPowerInspectAsync(string? query, CancellationToken ct = default)
    {
        var adapters = Sc5a6aAdapters;
        DateTimeOffset now = adapters.GetUtcNow();
        string actualPriv = CurrentPrivilege();
        var degraded = new List<string>();

        var (plans, _, planErr) = adapters.EnumeratePowerPlans();
        if (planErr is not null) degraded.Add(planErr);

        if (plans.Count == 0)
        {
            degraded.Add("power_provider_unavailable");
            return new SystemObservationEnvelope<PowerInspectObservation>(
                "1.0", "power.inspect", now, "WindowsTelemetryProvider", SystemObservationProvenance.Unavailable, "UNAVAILABLE", actualPriv, degraded,
                new PowerInspectObservation(query, null, null, false, "UNKNOWN", [], [], 0, [], HardwareCapabilityStatus.ProviderUnavailable, "Win32PowrProf+powercfg"),
                RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
        }

        Win32HardwareObservabilityInterop.RawPowerPlan? target = string.IsNullOrWhiteSpace(query)
            ? plans.FirstOrDefault(p => p.IsActive) ?? plans[0]
            : plans.FirstOrDefault(p => p.PlanGuid.ToString("D").Equals(query.Trim(), StringComparison.OrdinalIgnoreCase))
              ?? plans.FirstOrDefault(p => p.DisplayName.Equals(query.Trim(), StringComparison.OrdinalIgnoreCase))
              ?? plans.FirstOrDefault(p => p.DisplayName.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase));

        if (target is null)
        {
            degraded.Add("power_scheme_not_found");
            return new SystemObservationEnvelope<PowerInspectObservation>(
                "1.0", "power.inspect", now, "WindowsTelemetryProvider", SystemObservationProvenance.Unavailable, "NOT_FOUND", actualPriv, degraded,
                new PowerInspectObservation(query, null, null, false, "UNKNOWN", [], [], 0, [], HardwareCapabilityStatus.SupportedButUnavailable, "Win32PowrProf+powercfg"),
                RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
        }

        var (aRc, aOut, _, aErr) = await adapters.RunPowerCfgAvailableSleepStatesAsync(ct).ConfigureAwait(false);
        if (aErr == "cancelled")
        {
            degraded.Add("provider_cancelled");
            return BuildCancelledEnvelope("power.inspect", now, actualPriv, degraded,
                new PowerInspectObservation(query, target.PlanGuid.ToString("D"), target.DisplayName, target.IsActive, "UNKNOWN", [], [], 0, [], HardwareCapabilityStatus.Unknown, "Win32PowrProf+powercfg"));
        }
        if (aErr is not null) degraded.Add($"powercfg_a_{aErr}");
        var (availStates, unavailStates, standbyModel) = ParsePowerCfgSleepStates(aRc == 0 ? aOut : string.Empty);

        var (qRc, qOut, _, qErr) = await adapters.RunPowerCfgQuerySchemeAsync(target.PlanGuid, ct).ConfigureAwait(false);
        if (qErr == "cancelled")
        {
            degraded.Add("provider_cancelled");
            return BuildCancelledEnvelope("power.inspect", now, actualPriv, degraded,
                new PowerInspectObservation(query, target.PlanGuid.ToString("D"), target.DisplayName, target.IsActive, standbyModel, availStates, unavailStates, 0, [], HardwareCapabilityStatus.Unknown, "Win32PowrProf+powercfg"));
        }
        if (qErr is not null) degraded.Add($"powercfg_query_{qErr}");
        var settings = ParsePowerCfgQuerySettings(qRc == 0 ? qOut : string.Empty);
        if (qRc == 0 && !string.IsNullOrWhiteSpace(qOut) && settings.Count == 0)
            degraded.Add("powercfg_query_malformed_output");

        string capStatus = settings.Count > 0 ? HardwareCapabilityStatus.SupportedAndVerified
            : (degraded.Count > 0 ? HardwareCapabilityStatus.SupportedButUnavailable : HardwareCapabilityStatus.Unknown);
        string prov = degraded.Any(d => d.Contains("timeout", StringComparison.OrdinalIgnoreCase)) ? SystemObservationProvenance.Timeout
            : (degraded.Count == 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Partial);
        string avail = settings.Count > 0 && degraded.Count == 0 ? "AVAILABLE" : "PARTIAL";

        return new SystemObservationEnvelope<PowerInspectObservation>(
            "1.0", "power.inspect", now, "WindowsTelemetryProvider", prov, avail, actualPriv, degraded,
            new PowerInspectObservation(query, target.PlanGuid.ToString("D"), target.DisplayName, target.IsActive, standbyModel, availStates, unavailStates, settings.Count, settings, capStatus, "Win32PowrProf+powercfg"),
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    public async Task<SystemObservationEnvelope<PowerCapabilitiesObservation>> GetPowerCapabilitiesAsync(CancellationToken ct = default)
    {
        var adapters = Sc5a6aAdapters;
        DateTimeOffset now = adapters.GetUtcNow();
        string actualPriv = CurrentPrivilege();
        var degraded = new List<string>();

        var (plans, activeGuid, planErr) = adapters.EnumeratePowerPlans();
        if (planErr is not null) degraded.Add(planErr);

        var (aRc, aOut, _, aErr) = await adapters.RunPowerCfgAvailableSleepStatesAsync(ct).ConfigureAwait(false);
        if (aErr == "cancelled")
        {
            degraded.Add("provider_cancelled");
            return BuildCancelledEnvelope("power.capabilities", now, actualPriv, degraded,
                new PowerCapabilitiesObservation(activeGuid?.ToString("D"), null, plans.Count, false, false, "UNKNOWN", [], [], []));
        }
        if (aErr is not null) degraded.Add($"powercfg_a_{aErr}");
        var (availStates, unavailStates, standbyModel) = ParsePowerCfgSleepStates(aRc == 0 ? aOut : string.Empty);

        bool modernStandby = standbyModel == "MODERN_STANDBY_S0_LOW_POWER_IDLE";
        bool oemRestriction = modernStandby && plans.Count <= 1;
        string? activeName = plans.FirstOrDefault(p => p.IsActive)?.DisplayName;

        var caps = new List<PowerCapabilityEntry>
        {
            new("power.status", "observation", plans.Count > 0 ? HardwareCapabilityStatus.SupportedAndVerified : HardwareCapabilityStatus.ProviderUnavailable, "standard_user", "Win32GetSystemPowerStatus+PowrProf", "Read-only AC/battery/active scheme observation."),
            new("power.plans", "observation", plans.Count > 0 ? HardwareCapabilityStatus.SupportedAndVerified : HardwareCapabilityStatus.ProviderUnavailable, "standard_user", "Win32PowrProfPowerEnumerate", $"Enumerated {plans.Count} Windows power scheme(s)."),
            new("power.inspect", "observation", plans.Count > 0 ? HardwareCapabilityStatus.SupportedAndVerified : HardwareCapabilityStatus.ProviderUnavailable, "standard_user", "Win32PowrProf+powercfg", "Read-only scheme setting inspection via powercfg /query."),
            new("power.sleep_states", "observation", availStates.Count > 0 ? HardwareCapabilityStatus.SupportedAndVerified : HardwareCapabilityStatus.SupportedButUnavailable, "standard_user", "powercfg /a", $"Standby model: {standbyModel}."),
            new("power.scheme_switch", "future_sc5b_mutation", oemRestriction ? HardwareCapabilityStatus.SupportedButUnavailable : HardwareCapabilityStatus.HardwareUnsupported, "elevated_or_broker", "SC.5B_DESIGN_ONLY", oemRestriction ? "Only one power scheme enumerated on Modern Standby host; SC.5A is strictly read-only." : "Mutation deferred to SC.5B design contract."),
            new("power.legacy_s3_sleep", "hardware_state", modernStandby ? HardwareCapabilityStatus.HardwareUnsupported : HardwareCapabilityStatus.SupportedButUnavailable, "standard_user", "FirmwareACPI", modernStandby ? "Firmware exposes S0 Low Power Idle (Modern Standby); S1/S2/S3 unavailable." : "Legacy sleep state availability depends on firmware.")
        };

        string prov = degraded.Any(d => d.Contains("timeout", StringComparison.OrdinalIgnoreCase)) ? SystemObservationProvenance.Timeout
            : (degraded.Count == 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Partial);
        string avail = plans.Count == 0 ? "UNAVAILABLE" : (degraded.Count == 0 ? "AVAILABLE" : "PARTIAL");

        return new SystemObservationEnvelope<PowerCapabilitiesObservation>(
            "1.0", "power.capabilities", now, "WindowsTelemetryProvider", prov, avail, actualPriv, degraded,
            new PowerCapabilitiesObservation(activeGuid?.ToString("D"), activeName, plans.Count, modernStandby, oemRestriction, standbyModel, availStates, unavailStates, caps),
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }
}
