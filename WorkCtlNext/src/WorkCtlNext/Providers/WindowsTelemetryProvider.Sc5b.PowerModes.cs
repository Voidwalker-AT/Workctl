namespace WorkCtlNext.Providers;

public sealed partial class WindowsTelemetryProvider
{
    public async Task<SystemObservationEnvelope<PowerInspectObservation>> GetPowerInspectAsync(string? query, CancellationToken ct = default)
    {
        var adapters = Sc5a6aAdapters;
        DateTimeOffset now = adapters.GetUtcNow();
        string actualPriv = CurrentPrivilege();
        var degraded = new List<string>();

        var (plans, activeGuid, planErr) = adapters.EnumeratePowerPlans();
        if (planErr is not null) degraded.Add(planErr);

        if (plans.Count == 0)
        {
            degraded.Add("power_provider_unavailable");
            return new SystemObservationEnvelope<PowerInspectObservation>(
                "1.0", "power.inspect", now, "WindowsTelemetryProvider", SystemObservationProvenance.Unavailable, "UNAVAILABLE", actualPriv, degraded,
                new PowerInspectObservation(query, null, null, false, "UNKNOWN", [], [], 0, [], HardwareCapabilityStatus.ProviderUnavailable, "Win32PowrProf+powercfg"),
                RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            string trimmedQuery = query.Trim();
            bool looksLikeMalformedGuid = (trimmedQuery.Contains('-') && trimmedQuery.Length >= 30 && !Guid.TryParse(trimmedQuery, out _))
                || (GuidLikeRx.IsMatch(trimmedQuery) && !Guid.TryParse(trimmedQuery, out _)) || ((trimmedQuery.StartsWith('{') || trimmedQuery.EndsWith('}')) && !Guid.TryParse(trimmedQuery, out _));
            if (looksLikeMalformedGuid)
            {
                degraded.Add("power_scheme_malformed_guid");
                return new SystemObservationEnvelope<PowerInspectObservation>(
                    "1.0", "power.inspect", now, "WindowsTelemetryProvider", SystemObservationProvenance.Unavailable, "INVALID_QUERY", actualPriv, degraded,
                    new PowerInspectObservation(query, null, null, false, "UNKNOWN", [], [], 0, [], HardwareCapabilityStatus.SupportedButUnavailable, "Win32PowrProf+powercfg", ParserFailureReason: "malformed_guid"),
                    RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
            }
        }

        Win32HardwareObservabilityInterop.RawPowerPlan? target = null;
        if (string.IsNullOrWhiteSpace(query))
        {
            target = plans.FirstOrDefault(p => p.IsActive || (activeGuid.HasValue && p.PlanGuid == activeGuid.Value));
            if (target is null)
            {
                degraded.Add("active_power_scheme_unknown");
                return new SystemObservationEnvelope<PowerInspectObservation>(
                    "1.0", "power.inspect", now, "WindowsTelemetryProvider", SystemObservationProvenance.Unavailable, "UNAVAILABLE", actualPriv, degraded,
                    new PowerInspectObservation(query, null, null, false, "UNKNOWN", [], [], 0, [], HardwareCapabilityStatus.Unknown, "Win32PowrProf+powercfg", ParserFailureReason: "active_scheme_identity_unknown"),
                    RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
            }
        }
        else
        {
            string q = query.Trim();
            target = plans.FirstOrDefault(p => p.PlanGuid.ToString("D").Equals(q, StringComparison.OrdinalIgnoreCase))
                  ?? plans.FirstOrDefault(p => p.DisplayName.Equals(q, StringComparison.OrdinalIgnoreCase));
            if (target is null)
            {
                var substringMatches = plans.Where(p => p.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
                if (substringMatches.Count == 1)
                {
                    target = substringMatches[0];
                }
                else if (substringMatches.Count > 1)
                {
                    degraded.Add("power_scheme_ambiguous_match");
                    var candidates = substringMatches.Select(p => $"{p.DisplayName} ({p.PlanGuid:D})").ToList();
                    return new SystemObservationEnvelope<PowerInspectObservation>(
                        "1.0", "power.inspect", now, "WindowsTelemetryProvider", SystemObservationProvenance.Partial, "AMBIGUOUS", actualPriv, degraded,
                        new PowerInspectObservation(query, null, null, false, "UNKNOWN", [], [], 0, [], HardwareCapabilityStatus.SupportedButUnavailable, "Win32PowrProf+powercfg",
                            ParserFailureReason: "ambiguous_substring_match", AmbiguousCandidates: candidates),
                        RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
                }
            }
        }

        if (target is null)
        {
            degraded.Add("power_scheme_not_found");
            return new SystemObservationEnvelope<PowerInspectObservation>(
                "1.0", "power.inspect", now, "WindowsTelemetryProvider", SystemObservationProvenance.Unavailable, "NOT_FOUND", actualPriv, degraded,
                new PowerInspectObservation(query, null, null, false, "UNKNOWN", [], [], 0, [], HardwareCapabilityStatus.SupportedButUnavailable, "Win32PowrProf+powercfg"),
                RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
        }

        var aRes = await adapters.RunPowerCfgAvailableSleepStatesAsync(ct).ConfigureAwait(false);
        if (aRes.Cancelled || aRes.Error == "cancelled")
        {
            degraded.Add("provider_cancelled");
            return BuildCancelledEnvelope("power.inspect", now, actualPriv, degraded,
                new PowerInspectObservation(query, target.PlanGuid.ToString("D"), target.DisplayName, target.IsActive, "UNKNOWN", [], [], 0, [], HardwareCapabilityStatus.Unknown, "Win32PowrProf+powercfg"));
        }
        if (aRes.Error is not null) degraded.Add($"powercfg_a_{aRes.Error}");
        if (aRes.ExitCode != 0 && aRes.Error is null) degraded.Add($"powercfg_a_exit_{aRes.ExitCode}");
        if (aRes.OutputTruncated) degraded.Add("powercfg_a_output_truncated");
        var (availStates, unavailStates, standbyModel, sleepNote) = ParsePowerCfgSleepStates(aRes.ExitCode == 0 ? aRes.Stdout : string.Empty);
        if (aRes.ExitCode == 0 && sleepNote is not null) degraded.Add(sleepNote);

        var qRes = await adapters.RunPowerCfgQuerySchemeAsync(target.PlanGuid, ct).ConfigureAwait(false);
        if (qRes.Cancelled || qRes.Error == "cancelled")
        {
            degraded.Add("provider_cancelled");
            return BuildCancelledEnvelope("power.inspect", now, actualPriv, degraded,
                new PowerInspectObservation(query, target.PlanGuid.ToString("D"), target.DisplayName, target.IsActive, standbyModel, availStates, unavailStates, 0, [], HardwareCapabilityStatus.Unknown, "Win32PowrProf+powercfg"));
        }
        if (qRes.Error is not null) degraded.Add($"powercfg_query_{qRes.Error}");
        if (qRes.ExitCode != 0 && qRes.Error is null) degraded.Add($"powercfg_query_exit_{qRes.ExitCode}");
        if (qRes.OutputTruncated) degraded.Add("powercfg_query_output_truncated");

        var (settings, totalObserved, isTruncated, parserFailureReason) = ParsePowerCfgQuerySettings(qRes.ExitCode == 0 ? qRes.Stdout : string.Empty);
        if (qRes.ExitCode == 0 && parserFailureReason is not null) degraded.Add(parserFailureReason);
        if (isTruncated) degraded.Add($"powercfg_settings_truncated:{settings.Count}_of_{totalObserved}");

        string capStatus = settings.Count > 0 ? HardwareCapabilityStatus.SupportedAndVerified
            : (degraded.Count > 0 ? HardwareCapabilityStatus.SupportedButUnavailable : HardwareCapabilityStatus.Unknown);
        string prov = degraded.Any(d => d.Contains("timeout", StringComparison.OrdinalIgnoreCase)) ? SystemObservationProvenance.Timeout
            : (degraded.Count == 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Partial);
        string avail = settings.Count > 0 && degraded.Count == 0 ? "AVAILABLE" : "PARTIAL";

        return new SystemObservationEnvelope<PowerInspectObservation>(
            "1.0", "power.inspect", now, "WindowsTelemetryProvider", prov, avail, actualPriv, degraded,
            new PowerInspectObservation(query, target.PlanGuid.ToString("D"), target.DisplayName, target.IsActive, standbyModel, availStates, unavailStates,
                settings.Count, settings, capStatus, "Win32PowrProf+powercfg",
                totalObserved, isTruncated, qRes.OutputTruncated || aRes.OutputTruncated, qRes.ExitCode, parserFailureReason),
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

        var modeSnap = adapters.ReadPowerModes(activeGuid);
        bool modeApiAvail = modeSnap.GetAcExportAvailable && modeSnap.GetDcExportAvailable;
        bool policyRestricted = modeSnap.AccessActiveSchemeCode == Win32HardwareObservabilityInterop.ErrorAccessDisabledByPolicy
                             || modeSnap.AccessSchemeCode == Win32HardwareObservabilityInterop.ErrorAccessDisabledByPolicy;
        if (policyRestricted) degraded.Add("power_policy_override_detected");

        var aRes = await adapters.RunPowerCfgAvailableSleepStatesAsync(ct).ConfigureAwait(false);
        if (aRes.Cancelled || aRes.Error == "cancelled")
        {
            degraded.Add("provider_cancelled");
            return BuildCancelledEnvelope("power.capabilities", now, actualPriv, degraded,
                new PowerCapabilitiesObservation(activeGuid?.ToString("D"), null, plans.Count, false, false, "UNKNOWN", [], [], []));
        }
        if (aRes.Error is not null) degraded.Add($"powercfg_a_{aRes.Error}");
        var (availStates, unavailStates, standbyModel, sleepNote) = ParsePowerCfgSleepStates(aRes.ExitCode == 0 ? aRes.Stdout : string.Empty);
        if (aRes.ExitCode == 0 && sleepNote is not null) degraded.Add(sleepNote);

        bool modernStandby = standbyModel == "MODERN_STANDBY_S0_LOW_POWER_IDLE";
        bool oemRestriction = false;
        string? activeName = plans.FirstOrDefault(p => p.IsActive)?.DisplayName;

        string acModeKey = Win32HardwareObservabilityInterop.MapPowerModeGuidToKey(modeSnap.AcModeGuid);
        string dcModeKey = Win32HardwareObservabilityInterop.MapPowerModeGuidToKey(modeSnap.DcModeGuid);
        string effMode = modeSnap.EffectiveModeName ?? "Unknown";

        var caps = new List<PowerCapabilityEntry>
        {
            new("power.status", "observation", plans.Count > 0 ? HardwareCapabilityStatus.SupportedAndVerified : HardwareCapabilityStatus.ProviderUnavailable, "standard_user", "Win32GetSystemPowerStatus+PowrProf", "Read-only AC/battery/active scheme observation."),
            new("power.plans", "observation", plans.Count > 0 ? HardwareCapabilityStatus.SupportedAndVerified : HardwareCapabilityStatus.ProviderUnavailable, "standard_user", "Win32PowrProfPowerEnumerate", $"Enumerated {plans.Count} Windows power scheme(s)."),
            new("power.mode", "observation", modeApiAvail && modeSnap.AcReturnCode == 0 && modeSnap.DcReturnCode == 0 ? HardwareCapabilityStatus.SupportedAndVerified : HardwareCapabilityStatus.ProviderUnavailable, "standard_user", "Win32PowrProfPowerModes", $"Documented Windows 11 Power Modes (AC={acModeKey}, DC={dcModeKey}, Effective={effMode}). Single Balanced scheme on S0 does not prevent power-mode control."),
            new("power.inspect", "observation", plans.Count > 0 ? HardwareCapabilityStatus.SupportedAndVerified : HardwareCapabilityStatus.ProviderUnavailable, "standard_user", "Win32PowrProf+powercfg", "Read-only scheme setting inspection via bounded powercfg /query."),
            new("power.sleep_states", "observation", availStates.Count > 0 ? HardwareCapabilityStatus.SupportedAndVerified : HardwareCapabilityStatus.SupportedButUnavailable, "standard_user", "powercfg /a", $"Firmware sleep model: {standbyModel}."),
            new("power.mode_mutation", "sc5b_controlled_contract", modeSnap.SetAcExportAvailable && modeSnap.SetDcExportAvailable ? HardwareCapabilityStatus.SupportedButUnavailable : HardwareCapabilityStatus.ProviderUnavailable, "standard_user_subject_to_policy", "PowerModeMutationService", "Controlled reversible mutation contract implemented & unit-qualified; production live mutation gated until operator qualification."),
            new("power.legacy_s3_sleep", "hardware_state", modernStandby ? HardwareCapabilityStatus.HardwareUnsupported : HardwareCapabilityStatus.SupportedButUnavailable, "standard_user", "FirmwareACPI", modernStandby ? "Firmware exposes S0 Low Power Idle (Modern Standby); S1/S2/S3 unavailable." : "Legacy sleep state availability depends on firmware.")
        };

        string prov = degraded.Any(d => d.Contains("timeout", StringComparison.OrdinalIgnoreCase)) ? SystemObservationProvenance.Timeout
            : (degraded.Count == 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Partial);
        string avail = plans.Count == 0 ? "UNAVAILABLE" : (degraded.Count == 0 ? "AVAILABLE" : "PARTIAL");

        return new SystemObservationEnvelope<PowerCapabilitiesObservation>(
            "1.0", "power.capabilities", now, "WindowsTelemetryProvider", prov, avail, actualPriv, degraded,
            new PowerCapabilitiesObservation(activeGuid?.ToString("D"), activeName, plans.Count, modernStandby, oemRestriction, standbyModel, availStates, unavailStates, caps,
                acModeKey, dcModeKey, effMode, modeApiAvail, policyRestricted),
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    public SystemObservationEnvelope<PowerModeStatusObservation> GetPowerModeStatus()
    {
        var adapters = Sc5a6aAdapters;
        DateTimeOffset now = adapters.GetUtcNow();
        string actualPriv = CurrentPrivilege();
        var degraded = new List<string>();

        var (plans, activeGuid, planErr) = adapters.EnumeratePowerPlans();
        if (planErr is not null) degraded.Add(planErr);
        string? activeName = plans.FirstOrDefault(p => p.IsActive || (activeGuid.HasValue && p.PlanGuid == activeGuid.Value))?.DisplayName;

        var (pwrStatus, pwrErr) = adapters.ReadSystemPowerStatus();
        if (pwrErr is not null) degraded.Add(pwrErr);
        string supplyState = pwrStatus?.AcLineStatus switch { 1 => "AC", 0 => "DC", _ => "Unknown" };

        var snap = adapters.ReadPowerModes(activeGuid);
        bool getAvail = snap.GetAcExportAvailable && snap.GetDcExportAvailable;
        bool setAvail = snap.SetAcExportAvailable && snap.SetDcExportAvailable;
        if (!getAvail) degraded.Add("power_mode_get_api_unavailable");
        if (getAvail && snap.AcReturnCode != 0) degraded.Add($"power_mode_ac_read_failed:{snap.AcReturnCode}");
        if (getAvail && snap.DcReturnCode != 0) degraded.Add($"power_mode_dc_read_failed:{snap.DcReturnCode}");
        if (!snap.EffectiveNotificationExportAvailable) degraded.Add("effective_power_mode_api_unavailable");
        else if (snap.EffectiveModeHResult != 0 || snap.EffectiveModeValue is null) degraded.Add($"effective_power_mode_read_failed:0x{snap.EffectiveModeHResult:X8}");

        bool policyRestricted = snap.AccessActiveSchemeCode == Win32HardwareObservabilityInterop.ErrorAccessDisabledByPolicy
                             || snap.AccessSchemeCode == Win32HardwareObservabilityInterop.ErrorAccessDisabledByPolicy;
        if (policyRestricted) degraded.Add("power_policy_override_detected");

        string acKey = Win32HardwareObservabilityInterop.MapPowerModeGuidToKey(snap.AcModeGuid);
        string acName = Win32HardwareObservabilityInterop.MapPowerModeGuidToDisplayName(snap.AcModeGuid);
        string dcKey = Win32HardwareObservabilityInterop.MapPowerModeGuidToKey(snap.DcModeGuid);
        string dcName = Win32HardwareObservabilityInterop.MapPowerModeGuidToDisplayName(snap.DcModeGuid);

        string capStatus = getAvail && snap.AcReturnCode == 0 && snap.DcReturnCode == 0
            ? HardwareCapabilityStatus.SupportedAndVerified
            : (getAvail ? HardwareCapabilityStatus.SupportedButUnavailable : HardwareCapabilityStatus.ProviderUnavailable);

        string permNote = policyRestricted
            ? "Group Policy override detected via PowerSettingAccessCheck (ERROR_ACCESS_DISABLED_BY_POLICY)."
            : "PowerGetUserConfiguredAC/DCPowerMode and PowerRegisterForEffectivePowerModeNotifications run as standard_user; PowerSetUserConfiguredAC/DCPowerMode are per-user vote APIs subject to OS policy/ACL checks.";

        var data = new PowerModeStatusObservation(
            acKey, acName, snap.AcModeGuid?.ToString("D"),
            dcKey, dcName, snap.DcModeGuid?.ToString("D"),
            snap.EffectiveModeName, snap.EffectiveModeValue,
            supplyState, activeGuid?.ToString("D"), activeName,
            getAvail, setAvail, snap.EffectiveNotificationExportAvailable,
            policyRestricted, permNote,
            ["best-efficiency", "balanced", "best-performance"],
            capStatus, "Win32PowrProfPowerModes");

        string prov = !getAvail ? SystemObservationProvenance.Unavailable : (degraded.Count == 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Partial);
        string avail = !getAvail ? "UNAVAILABLE" : (degraded.Count == 0 ? "AVAILABLE" : "PARTIAL");

        return new SystemObservationEnvelope<PowerModeStatusObservation>(
            "1.0", "power.mode", now, "WindowsTelemetryProvider", prov, avail, actualPriv, degraded, data,
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    internal static IReadOnlyList<PowerModeDefinition> BuildDocumentedPowerModeCatalog(PowerModeStatusObservation s) =>
        [
            new("best-efficiency", "Best Power Efficiency", Win32HardwareObservabilityInterop.PowerModeBestEfficiencyGuid.ToString("D"),
                s.ConfiguredAcModeKey == "best-efficiency", s.ConfiguredDcModeKey == "best-efficiency",
                "Documented Windows power mode biasing toward energy efficiency (GUID_POWER_MODE_BEST_EFFICIENCY); writable capability requires operator qualification."),
            new("balanced", "Balanced", Win32HardwareObservabilityInterop.PowerModeBalancedGuid.ToString("D"),
                s.ConfiguredAcModeKey == "balanced", s.ConfiguredDcModeKey == "balanced",
                "Documented Windows power mode balancing performance and efficiency (GUID_POWER_MODE_NONE); writable capability requires operator qualification."),
            new("best-performance", "Best Performance", Win32HardwareObservabilityInterop.PowerModeBestPerformanceGuid.ToString("D"),
                s.ConfiguredAcModeKey == "best-performance", s.ConfiguredDcModeKey == "best-performance",
                "Documented Windows power mode biasing toward performance (GUID_POWER_MODE_BEST_PERFORMANCE); writable capability requires operator qualification.")
        ];

    public SystemObservationEnvelope<PowerModeListObservation> GetPowerModeList()
    {
        var statusEnv = GetPowerModeStatus();
        var s = statusEnv.Data;
        var modes = BuildDocumentedPowerModeCatalog(s);

        var data = new PowerModeListObservation(modes.Count, s.ConfiguredAcModeKey, s.ConfiguredDcModeKey, s.EffectivePowerMode, s.SupplyState, s.GetApiAvailable, modes);
        return new SystemObservationEnvelope<PowerModeListObservation>(
            "1.0", "power.mode.list", statusEnv.ObservedAtUtc, "WindowsTelemetryProvider",
            statusEnv.Provenance, statusEnv.Availability, statusEnv.PrivilegeLevel, statusEnv.DegradedReasons, data,
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: statusEnv.ActualExecutionPrivilege);
    }

    public SystemObservationEnvelope<PowerModeInspectObservation> GetPowerModeInspect(string? requestedMode)
    {
        var statusEnv = GetPowerModeStatus();
        var modes = BuildDocumentedPowerModeCatalog(statusEnv.Data);
        var listEnv = new SystemObservationEnvelope<PowerModeListObservation>(
            "1.0", "power.mode.list", statusEnv.ObservedAtUtc, "WindowsTelemetryProvider",
            statusEnv.Provenance, statusEnv.Availability, statusEnv.PrivilegeLevel, statusEnv.DegradedReasons,
            new PowerModeListObservation(modes.Count, statusEnv.Data.ConfiguredAcModeKey, statusEnv.Data.ConfiguredDcModeKey,
                statusEnv.Data.EffectivePowerMode, statusEnv.Data.SupplyState, statusEnv.Data.GetApiAvailable, modes),
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: statusEnv.ActualExecutionPrivilege);
        var degraded = new List<string>(statusEnv.DegradedReasons);

        PowerModeDefinition? target = null;
        if (string.IsNullOrWhiteSpace(requestedMode))
        {
            string activeKey = statusEnv.Data.SupplyState == "DC"
                ? (statusEnv.Data.ConfiguredDcModeKey ?? "balanced")
                : (statusEnv.Data.ConfiguredAcModeKey ?? "balanced");
            target = listEnv.Data.Modes.FirstOrDefault(m => m.ModeKey == activeKey);
        }
        else if (Win32HardwareObservabilityInterop.TryParsePowerModeKey(requestedMode, out _, out string canonicalKey, out _))
        {
            target = listEnv.Data.Modes.FirstOrDefault(m => m.ModeKey == canonicalKey);
        }
        else
        {
            degraded.Add("unsupported_power_mode_identifier");
        }

        string avail = target is null ? "NOT_FOUND" : statusEnv.Availability;
        string prov = target is null ? SystemObservationProvenance.Unavailable : statusEnv.Provenance;

        var data = new PowerModeInspectObservation(
            requestedMode, target, statusEnv.Data,
            RequiredPrivilege: "standard_user_subject_to_policy",
            ProductionMutationEnabled: false,
            MutationGateNote: "SC.5B read-only inspection; production power-mode mutation remains disabled until separate operator qualification is authorized.");

        return new SystemObservationEnvelope<PowerModeInspectObservation>(
            "1.0", "power.mode.inspect", statusEnv.ObservedAtUtc, "WindowsTelemetryProvider",
            prov, avail, statusEnv.PrivilegeLevel, degraded, data,
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: statusEnv.ActualExecutionPrivilege);
    }
}
