using System.Collections.Concurrent;
﻿using System.Runtime.InteropServices;

namespace WorkCtlNext.Providers;

public static partial class Win32HardwareObservabilityInterop
{
    public static readonly Guid PowerModeBestEfficiencyGuid = new("961cc777-2547-4f9d-8174-7d86181b8a7a");
    public static readonly Guid PowerModeBalancedGuid = Guid.Empty; // GUID_POWER_MODE_NONE = 00000000-0000-0000-0000-000000000000
    public static readonly Guid PowerModeBestPerformanceGuid = new("ded574b5-45a0-4f42-8737-46345c09c238");

    public const uint AccessAcPowerSettingIndex = 0x0;
    public const uint AccessDcPowerSettingIndex = 0x1;
    public const uint AccessScheme = 0x10;
    public const uint AccessActiveScheme = 0x13;
    public const uint AccessCreateScheme = 0x14;
    public const uint ErrorAccessDisabledByPolicy = 1260;

    public sealed record RawPowerModeSnapshot(
        bool GetAcExportAvailable,
        bool GetDcExportAvailable,
        bool SetAcExportAvailable,
        bool SetDcExportAvailable,
        bool EffectiveNotificationExportAvailable,
        uint AcReturnCode,
        Guid? AcModeGuid,
        uint DcReturnCode,
        Guid? DcModeGuid,
        int EffectiveModeHResult,
        int? EffectiveModeValue,
        string? EffectiveModeName,
        uint AccessActiveSchemeCode,
        uint AccessCreateSchemeCode,
        uint? AccessSchemeCode,
        int EffectiveModeUnregisterHResult = 0);

    public static bool IsSupportedRestorableModeGuid(Guid? guid) =>
        guid.HasValue && (guid.Value == PowerModeBestEfficiencyGuid
                       || guid.Value == PowerModeBalancedGuid
                       || guid.Value == PowerModeBestPerformanceGuid);

    private static readonly ConcurrentBag<object> LeakedEffectiveCallbackPins = new();
    internal static int LeakedEffectiveCallbackPinCount => LeakedEffectiveCallbackPins.Count;
    private sealed class EffectiveModeCallbackState
    {
        public readonly ManualResetEventSlim Signal = new(false);
        public int Captured = -1;
        public int Closed;
    }

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerGetUserConfiguredACPowerMode(out Guid powerModeGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerGetUserConfiguredDCPowerMode(out Guid powerModeGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerSetUserConfiguredACPowerMode(ref Guid powerModeGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerSetUserConfiguredDCPowerMode(ref Guid powerModeGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerSettingAccessCheck(uint accessFlags, IntPtr powerGuid);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void EffectivePowerModeCallback(int mode, IntPtr context);

    [DllImport("powrprof.dll")]
    private static extern int PowerRegisterForEffectivePowerModeNotifications(
        uint version,
        EffectivePowerModeCallback callback,
        IntPtr context,
        out IntPtr registrationHandle);

    [DllImport("powrprof.dll")]
    private static extern int PowerUnregisterFromEffectivePowerModeNotifications(IntPtr registrationHandle);

    public static string MapPowerModeGuidToKey(Guid? guid) => guid switch
    {
        null => "unknown",
        Guid g when g == PowerModeBestEfficiencyGuid => "best-efficiency",
        Guid g when g == PowerModeBalancedGuid => "balanced",
        Guid g when g == PowerModeBestPerformanceGuid => "best-performance",
        _ => "unknown"
    };

    public static string MapPowerModeGuidToDisplayName(Guid? guid) => guid switch
    {
        null => "Unknown",
        Guid g when g == PowerModeBestEfficiencyGuid => "Best Power Efficiency",
        Guid g when g == PowerModeBalancedGuid => "Balanced",
        Guid g when g == PowerModeBestPerformanceGuid => "Best Performance",
        Guid g => $"Unknown ({g:D})"
    };

    public static string MapEffectivePowerModeValue(int? value) => value switch
    {
        0 => "BatterySaver",
        1 => "BetterBattery",
        2 => "Balanced",
        3 => "HighPerformance",
        4 => "MaxPerformance",
        5 => "GameMode",
        6 => "MixedReality",
        null => "Unknown",
        int v => $"Unknown({v})"
    };

    public static bool TryParsePowerModeKey(string? input, out Guid guid, out string canonicalKey, out string displayName)
    {
        guid = Guid.Empty;
        canonicalKey = string.Empty;
        displayName = string.Empty;
        if (string.IsNullOrWhiteSpace(input)) return false;

        string normalized = input.Trim().ToLowerInvariant().Replace('_', '-').Replace(' ', '-');
        switch (normalized)
        {
            case "best-efficiency":
            case "best-power-efficiency":
            case "efficiency":
            case "961cc777-2547-4f9d-8174-7d86181b8a7a":
                guid = PowerModeBestEfficiencyGuid;
                canonicalKey = "best-efficiency";
                displayName = "Best Power Efficiency";
                return true;
            case "balanced":
            case "none":
            case "00000000-0000-0000-0000-000000000000":
                guid = PowerModeBalancedGuid;
                canonicalKey = "balanced";
                displayName = "Balanced";
                return true;
            case "best-performance":
            case "performance":
            case "ded574b5-45a0-4f42-8737-46345c09c238":
                guid = PowerModeBestPerformanceGuid;
                canonicalKey = "best-performance";
                displayName = "Best Performance";
                return true;
            default:
                return false;
        }
    }

    public static RawPowerModeSnapshot ReadWindowsPowerModesReadOnly(Guid? activeSchemeGuid = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new RawPowerModeSnapshot(false, false, false, false, false, 50, null, 50, null, unchecked((int)0x80004001), null, null, 50, 50, null);
        }

        bool hasGetAc = false, hasGetDc = false, hasSetAc = false, hasSetDc = false, hasEff = false;
        if (NativeLibrary.TryLoad("powrprof.dll", out IntPtr lib))
        {
            try
            {
                hasGetAc = NativeLibrary.TryGetExport(lib, nameof(PowerGetUserConfiguredACPowerMode), out _);
                hasGetDc = NativeLibrary.TryGetExport(lib, nameof(PowerGetUserConfiguredDCPowerMode), out _);
                hasSetAc = NativeLibrary.TryGetExport(lib, nameof(PowerSetUserConfiguredACPowerMode), out _);
                hasSetDc = NativeLibrary.TryGetExport(lib, nameof(PowerSetUserConfiguredDCPowerMode), out _);
                hasEff = NativeLibrary.TryGetExport(lib, nameof(PowerRegisterForEffectivePowerModeNotifications), out _) &&
                         NativeLibrary.TryGetExport(lib, nameof(PowerUnregisterFromEffectivePowerModeNotifications), out _);
            }
            finally
            {
                NativeLibrary.Free(lib);
            }
        }

        uint acRc = 127;
        Guid? acGuid = null;
        if (hasGetAc)
        {
            try
            {
                acRc = PowerGetUserConfiguredACPowerMode(out Guid g);
                if (acRc == 0) acGuid = g;
            }
            catch { acRc = 127; }
        }

        uint dcRc = 127;
        Guid? dcGuid = null;
        if (hasGetDc)
        {
            try
            {
                dcRc = PowerGetUserConfiguredDCPowerMode(out Guid g);
                if (dcRc == 0) dcGuid = g;
            }
            catch { dcRc = 127; }
        }

        int effHr = unchecked((int)0x80004001);
        int effUnregHr = 0;
        int? effVal = null;
        string? effName = null;
        if (hasEff)
        {
            var cbState = new EffectiveModeCallbackState();
            IntPtr handle = IntPtr.Zero;
            bool unregisteredCleanly = false;
            EffectivePowerModeCallback? cb = null;
            try
            {
                cb = (mode, _) =>
                {
                    if (Volatile.Read(ref cbState.Closed) != 0) return;
                    Volatile.Write(ref cbState.Captured, mode);
                    try { cbState.Signal.Set(); } catch (ObjectDisposedException) { }
                };
                effHr = PowerRegisterForEffectivePowerModeNotifications(2, cb, IntPtr.Zero, out handle);
                if (effHr == 0)
                {
                    cbState.Signal.Wait(500);
                    if (handle != IntPtr.Zero)
                    {
                        try
                        {
                            effUnregHr = PowerUnregisterFromEffectivePowerModeNotifications(handle);
                            unregisteredCleanly = effUnregHr == 0;
                        }
                        catch
                        {
                            effUnregHr = unchecked((int)0x80004005);
                            unregisteredCleanly = false;
                        }
                    }
                    else
                    {
                        unregisteredCleanly = true;
                    }
                    Interlocked.Exchange(ref cbState.Closed, 1);
                    int cap = Volatile.Read(ref cbState.Captured);
                    if (cap >= 0)
                    {
                        effVal = cap;
                        effName = MapEffectivePowerModeValue(cap);
                    }
                }
                else
                {
                    Interlocked.Exchange(ref cbState.Closed, 1);
                    unregisteredCleanly = true;
                }
                GC.KeepAlive(cb);
            }
            catch
            {
                Interlocked.Exchange(ref cbState.Closed, 1);
                effHr = unchecked((int)0x80004005);
            }
            finally
            {
                if (unregisteredCleanly)
                {
                    try { cbState.Signal.Dispose(); } catch { }
                }
                else
                {
                    if (cb is not null) LeakedEffectiveCallbackPins.Add((cb, cbState));
                }
            }
        }

        uint activeAccess = 0, createAccess = 0;
        uint? schemeAccess = null;
        try { activeAccess = PowerSettingAccessCheck(AccessActiveScheme, IntPtr.Zero); } catch { activeAccess = 50; }
        try { createAccess = PowerSettingAccessCheck(AccessCreateScheme, IntPtr.Zero); } catch { createAccess = 50; }
        if (activeSchemeGuid.HasValue)
        {
            IntPtr pGuid = Marshal.AllocHGlobal(16);
            try
            {
                Marshal.StructureToPtr(activeSchemeGuid.Value, pGuid, false);
                schemeAccess = PowerSettingAccessCheck(AccessScheme, pGuid);
            }
            catch { schemeAccess = 50; }
            finally { Marshal.FreeHGlobal(pGuid); }
        }

        return new RawPowerModeSnapshot(
            hasGetAc, hasGetDc, hasSetAc, hasSetDc, hasEff,
            acRc, acGuid, dcRc, dcGuid,
            effHr, effVal, effName,
            activeAccess, createAccess, schemeAccess, effUnregHr);
    }

    /// <summary>
    /// Documented Win32 power-mode setter. Must ONLY be invoked through PowerModeMutationService
    /// when operator-authorized live execution is explicitly enabled.
    /// </summary>
    internal static uint SetUserConfiguredAcPowerModeNative(Guid powerModeGuid)
        => OperatingSystem.IsWindows() ? PowerSetUserConfiguredACPowerMode(ref powerModeGuid) : 50u;

    internal static uint SetUserConfiguredDcPowerModeNative(Guid powerModeGuid)
        => OperatingSystem.IsWindows() ? PowerSetUserConfiguredDCPowerMode(ref powerModeGuid) : 50u;
}
