using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;

namespace WorkCtlNext.Assistant;

/// <summary>
/// Read-only host memory and GPU VRAM telemetry snapshot.
/// Explicitly distinguishes calling-process DXGI budget/usage from global GPU availability,
/// which DXGI IDXGIAdapter3::QueryVideoMemoryInfo cannot directly observe across external processes.
/// Never fabricates unavailable metrics; TelemetryReliable is false if GPU VRAM could not be observed.
/// </summary>
public sealed record HostResourceSnapshot(
    long? AvailablePhysicalRamMb,
    long? TotalPhysicalRamMb,
    long? AvailableCommitMb,
    long? GpuBudgetMb,
    long? GpuCurrentUsageMb,
    long? GpuAvailableVramMb,
    string? GpuAdapterName,
    string TelemetrySource,
    bool TelemetryReliable,
    long? DedicatedAdapterMemoryMb = null,
    string GpuTelemetryScope = "CallingProcessDxgiBudget",
    string GlobalGpuAvailabilityStatus = "UNKNOWN")
{
    public long? ProcessGpuBudgetMb => GpuBudgetMb;
    public long? ProcessGpuCurrentUsageMb => GpuCurrentUsageMb;
    public long? ProcessGpuBudgetHeadroomMb => GpuAvailableVramMb;
}

/// <summary>
/// Read-only host memory (Win32 GlobalMemoryStatusEx) and GPU VRAM (native DXGI IDXGIAdapter3::QueryVideoMemoryInfo)
/// probe with zero external runtime dependencies.
/// Returns null for unavailable OS measurements (never fabricates a RAM or VRAM figure).
/// </summary>
public static class SystemResourceProbe
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiQueryVideoMemoryInfo
    {
        public ulong Budget;
        public ulong CurrentUsage;
        public ulong AvailableForReservation;
        public ulong CurrentReservation;
    }

    [ComImport]
    [Guid("770aae78-f26f-4dba-a829-253c83d1b387")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
        int SetPrivateDataInterface(ref Guid name, IntPtr unknown);
        int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
        int GetParent(ref Guid riid, out IntPtr parent);
        int EnumAdapters(uint adapter, out IntPtr ppAdapter);
        int MakeWindowAssociation(IntPtr windowHandle, uint flags);
        int GetWindowAssociation(out IntPtr windowHandle);
        int CreateSwapChain(IntPtr device, IntPtr desc, out IntPtr swapChain);
        int CreateSoftwareAdapter(IntPtr module, out IntPtr adapter);
        [PreserveSig]
        int EnumAdapters1(uint adapter, out IntPtr ppAdapter);
        [PreserveSig]
        int IsCurrent();
    }

    [ComImport]
    [Guid("29038f61-3839-4626-91fd-086879011a05")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
        int SetPrivateDataInterface(ref Guid name, IntPtr unknown);
        int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
        int GetParent(ref Guid riid, out IntPtr parent);
        int EnumOutputs(uint output, out IntPtr ppOutput);
        int GetDesc(IntPtr pDesc);
        int CheckInterfaceSupport(ref Guid interfaceName, out long umdVersion);
        [PreserveSig]
        int GetDesc1(out DxgiAdapterDesc1 pDesc);
    }

    [ComImport]
    [Guid("645967A4-1392-4310-A798-8053CE3E93FD")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter3
    {
        int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
        int SetPrivateDataInterface(ref Guid name, IntPtr unknown);
        int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
        int GetParent(ref Guid riid, out IntPtr parent);
        int EnumOutputs(uint output, out IntPtr ppOutput);
        int GetDesc(IntPtr pDesc);
        int CheckInterfaceSupport(ref Guid interfaceName, out long umdVersion);
        int GetDesc1(out DxgiAdapterDesc1 pDesc);
        int GetDesc2(IntPtr pDesc);
        int RegisterHardwareContentProtectionTeardownStatusEvent(IntPtr hEvent, out uint cookie);
        void UnregisterHardwareContentProtectionTeardownStatus(uint cookie);
        [PreserveSig]
        int QueryVideoMemoryInfo(uint nodeIndex, uint memorySegmentGroup, out DxgiQueryVideoMemoryInfo pVideoMemoryInfo);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

    public static long? TryGetAvailablePhysicalMemoryMb()
    {
        try
        {
            var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (GlobalMemoryStatusEx(ref status) && status.ullAvailPhys > 0)
                return (long)(status.ullAvailPhys / (1024UL * 1024UL));
        }
        catch
        {
        }
        return null;
    }

    public static HostResourceSnapshot TryCaptureSnapshot()
    {
        long? availPhysMb = null;
        long? totalPhysMb = null;
        long? availCommitMb = null;
        try
        {
            var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (GlobalMemoryStatusEx(ref status))
            {
                if (status.ullAvailPhys > 0)
                    availPhysMb = (long)(status.ullAvailPhys / (1024UL * 1024UL));
                if (status.ullTotalPhys > 0)
                    totalPhysMb = (long)(status.ullTotalPhys / (1024UL * 1024UL));
                if (status.ullAvailPageFile > 0)
                    availCommitMb = (long)(status.ullAvailPageFile / (1024UL * 1024UL));
            }
        }
        catch
        {
        }

        (long? budgetMb, long? usageMb, long? availVramMb, long? dedicatedMb, string? adapterName) = TryQueryDxgiPrimaryGpuVram();
        bool gpuReliable = budgetMb.HasValue && usageMb.HasValue && availVramMb.HasValue && budgetMb.Value > 0;
        string source = gpuReliable ? "Win32GlobalMemoryStatusEx+DXGIAdapter3(CallingProcessBudget)" : "Win32GlobalMemoryStatusExOnly";

        return new HostResourceSnapshot(
            AvailablePhysicalRamMb: availPhysMb,
            TotalPhysicalRamMb: totalPhysMb,
            AvailableCommitMb: availCommitMb,
            GpuBudgetMb: budgetMb,
            GpuCurrentUsageMb: usageMb,
            GpuAvailableVramMb: availVramMb,
            GpuAdapterName: adapterName,
            TelemetrySource: source,
            TelemetryReliable: gpuReliable && availPhysMb.HasValue,
            DedicatedAdapterMemoryMb: dedicatedMb,
            GpuTelemetryScope: gpuReliable ? "CallingProcessDxgiBudget" : "Unavailable",
            GlobalGpuAvailabilityStatus: "UNKNOWN");
    }

    private static (long? BudgetMb, long? UsageMb, long? AvailMb, long? DedicatedMb, string? AdapterName) TryQueryDxgiPrimaryGpuVram()
    {
        if (!OperatingSystem.IsWindows())
            return (null, null, null, null, null);

        IntPtr factoryPtr = IntPtr.Zero;
        try
        {
            Guid factoryGuid = typeof(IDXGIFactory1).GUID;
            int hr = CreateDXGIFactory1(ref factoryGuid, out factoryPtr);
            if (hr != 0 || factoryPtr == IntPtr.Zero)
                return (null, null, null, null, null);

            var factory = (IDXGIFactory1)Marshal.GetObjectForIUnknown(factoryPtr);
            ulong bestDedicated = 0;
            long? bestBudgetMb = null;
            long? bestUsageMb = null;
            long? bestAvailMb = null;
            long? bestDedicatedMb = null;
            string? bestName = null;

            for (uint i = 0; i < 8; i++)
            {
                IntPtr adapterPtr = IntPtr.Zero;
                int enumHr = factory.EnumAdapters1(i, out adapterPtr);
                if (enumHr != 0 || adapterPtr == IntPtr.Zero)
                    break;

                try
                {
                    var adapter1 = (IDXGIAdapter1)Marshal.GetObjectForIUnknown(adapterPtr);
                    if (adapter1.GetDesc1(out DxgiAdapterDesc1 desc) != 0)
                        continue;

                    // Skip software/WARP adapters (DXGI_ADAPTER_FLAG_SOFTWARE = 2).
                    if ((desc.Flags & 2U) != 0)
                        continue;

                    ulong dedicated = desc.DedicatedVideoMemory;
                    if (dedicated == 0 || dedicated < bestDedicated)
                        continue;

                    Guid adapter3Guid = typeof(IDXGIAdapter3).GUID;
                    if (Marshal.QueryInterface(adapterPtr, in adapter3Guid, out IntPtr adapter3Ptr) == 0 && adapter3Ptr != IntPtr.Zero)
                    {
                        try
                        {
                            var adapter3 = (IDXGIAdapter3)Marshal.GetObjectForIUnknown(adapter3Ptr);
                            // Segment group 0 = DXGI_MEMORY_SEGMENT_GROUP_LOCAL (dedicated VRAM, calling-process DXGI budget)
                            if (adapter3.QueryVideoMemoryInfo(0, 0, out DxgiQueryVideoMemoryInfo memInfo) == 0 && memInfo.Budget > 0)
                            {
                                bestDedicated = dedicated;
                                bestDedicatedMb = (long)(dedicated / (1024UL * 1024UL));
                                bestBudgetMb = (long)(memInfo.Budget / (1024UL * 1024UL));
                                bestUsageMb = (long)(memInfo.CurrentUsage / (1024UL * 1024UL));
                                ulong avail = memInfo.Budget > memInfo.CurrentUsage ? memInfo.Budget - memInfo.CurrentUsage : 0UL;
                                bestAvailMb = (long)(avail / (1024UL * 1024UL));
                                bestName = desc.Description?.Trim();
                            }
                        }
                        finally
                        {
                            Marshal.Release(adapter3Ptr);
                        }
                    }
                }
                finally
                {
                    Marshal.Release(adapterPtr);
                }
            }

            return (bestBudgetMb, bestUsageMb, bestAvailMb, bestDedicatedMb, bestName);
        }
        catch
        {
            return (null, null, null, null, null);
        }
        finally
        {
            if (factoryPtr != IntPtr.Zero)
                Marshal.Release(factoryPtr);
        }
    }
}

public enum AssistantRoutingTier
{
    Deterministic = 0,
    Lightweight = 1,
    DeeperReasoning = 2
}

public sealed record AssistantRoutingDecision(
    AssistantRoutingTier Tier,
    string? SelectedModel,
    int NumCtx,
    bool EnableThinking,
    string Reason,
    string? EscalationBlockedReason = null);

public enum AssistantActionKind
{
    InsertCommand = 0,
    CopyCommand = 1,
    OpenFile = 2,
    NavigateModule = 3
}

/// <summary>
/// Safe, non-executing action proposal attached to an AssistantResponse.
/// WorkCtl never auto-executes AI-proposed commands; InsertCommand always requires context revalidation.
/// </summary>
public sealed record AssistantActionProposal(
    AssistantActionKind Kind,
    string Label,
    string Target,
    string Risk,
    bool RequiresContextRevalidation,
    string GroundingSource);

/// <summary>
/// Resource-aware routing across Deterministic, Lightweight (e.g. qwen3:1.7b / 1.5B),
/// and DeeperReasoning (e.g. qwen3:4b) tiers based on settings, query intent, host RAM, commit headroom, and GPU VRAM.
/// Fails safe to Lightweight when VRAM telemetry is unavailable or headroom is insufficient.
/// </summary>
public static class AssistantModelRouter
{
    public const long MinimumFreeRamMbForDeeperTier = 2400;
    public const long MinimumFreeVramMbForDeeperTier = 3800;
    public const long MinimumFreeCommitMbForDeeperTier = 3000;

    public const long MinimumFreeRamMbForLightweightTier = 1024;
    public const long MinimumFreeVramMbForLightweightTier = 1400;
    public const long MinimumFreeCommitMbForLightweightTier = 1200;

    private static readonly string[] DeeperReasoningSignals =
    [
        "architecture", "explain why", "debug", "troubleshoot", "root cause",
        "compare", "tradeoff", "trade-off", "refactor", "stack trace", "exception",
        "memory leak", "race condition", "deadlock", "why did this fail", "why did that fail"
    ];

    public static AssistantRoutingDecision Route(
        string query,
        AssistantResponse deterministicBaseline,
        AssistantSettings settings,
        bool useLocalLlm,
        long? availableSystemRamMb = null,
        HostResourceSnapshot? resourceSnapshot = null)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (deterministicBaseline.Refused)
        {
            return new AssistantRoutingDecision(
                AssistantRoutingTier.Deterministic,
                null,
                settings.NumCtx,
                false,
                "SafetyRefusalHandledDeterministically");
        }

        if (!useLocalLlm ||
            string.Equals(settings.Mode, "Disabled", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(settings.Mode, "DeterministicOnly", StringComparison.OrdinalIgnoreCase))
        {
            return new AssistantRoutingDecision(
                AssistantRoutingTier.Deterministic,
                null,
                settings.NumCtx,
                false,
                "DeterministicModeActive");
        }

        bool isAuthoritativeDeterministic = deterministicBaseline.AnswerSource is
            "VerifiedCommand" or "GroundedWorkspaceKnowledge" or "GroundedArchitecture";

        if (string.Equals(settings.Mode, "GroundedLocalAiFallback", StringComparison.OrdinalIgnoreCase) &&
            isAuthoritativeDeterministic)
        {
            return new AssistantRoutingDecision(
                AssistantRoutingTier.Deterministic,
                null,
                settings.NumCtx,
                false,
                "AuthoritativeDeterministicSufficientInFallbackMode");
        }

        string routingMode = settings.RoutingMode?.Trim() ?? "DeterministicFirst";
        string lightModel = string.IsNullOrWhiteSpace(settings.ModelName) ? "qwen3:1.7b" : settings.ModelName.Trim();
        string deeperModel = string.IsNullOrWhiteSpace(settings.DeeperModelName) ? "qwen3:4b" : settings.DeeperModelName.Trim();
        int baseCtx = Math.Clamp(settings.NumCtx, 512, 8192);

        long? effectiveRamMb = resourceSnapshot?.AvailablePhysicalRamMb ?? availableSystemRamMb;
        long? effectiveVramMb = resourceSnapshot?.GpuAvailableVramMb;
        long? effectiveCommitMb = resourceSnapshot?.AvailableCommitMb;

        bool wantsDeeper =
            string.Equals(routingMode, "AutoResourceAware", StringComparison.OrdinalIgnoreCase) &&
            IsComplexReasoningQuery(query);

        string? deeperBlockedCode = null;
        string? deeperBlockedReason = null;

        if (wantsDeeper && !string.Equals(lightModel, deeperModel, StringComparison.OrdinalIgnoreCase))
        {
            if (effectiveRamMb.HasValue && effectiveRamMb.Value < MinimumFreeRamMbForDeeperTier)
            {
                deeperBlockedCode = "DowngradedToLightweightUnderRamPressure";
                deeperBlockedReason = $"Free RAM ({effectiveRamMb.Value} MB) below {MinimumFreeRamMbForDeeperTier} MB threshold for deeper model '{deeperModel}'.";
            }
            else if (effectiveCommitMb.HasValue && effectiveCommitMb.Value < MinimumFreeCommitMbForDeeperTier)
            {
                deeperBlockedCode = "DowngradedToLightweightUnderCommitPressure";
                deeperBlockedReason = $"Available commit ({effectiveCommitMb.Value} MB) below {MinimumFreeCommitMbForDeeperTier} MB threshold for deeper model '{deeperModel}'.";
            }
            else if (resourceSnapshot is null)
            {
                // Fail-safe: RAM alone never bypasses GPU VRAM verification for DeeperReasoning.
                deeperBlockedCode = "DowngradedToLightweightVramUnknown";
                deeperBlockedReason = $"GPU VRAM telemetry unavailable (no HostResourceSnapshot); refusing unsafe escalation to '{deeperModel}'.";
            }
            else if (!resourceSnapshot.TelemetryReliable || !effectiveVramMb.HasValue)
            {
                deeperBlockedCode = "DowngradedToLightweightVramUnknown";
                deeperBlockedReason = $"GPU VRAM telemetry unavailable ({resourceSnapshot.TelemetrySource}); refusing unsafe escalation to '{deeperModel}'.";
            }
            else if (effectiveVramMb.Value < MinimumFreeVramMbForDeeperTier)
            {
                deeperBlockedCode = "DowngradedToLightweightUnderVramPressure";
                deeperBlockedReason = $"Calling-process GPU DXGI budget headroom ({effectiveVramMb.Value} MB on {resourceSnapshot.GpuAdapterName ?? "GPU"}) below {MinimumFreeVramMbForDeeperTier} MB threshold for deeper model '{deeperModel}'.";
            }
            else
            {
                return new AssistantRoutingDecision(
                    AssistantRoutingTier.DeeperReasoning,
                    deeperModel,
                    Math.Clamp(Math.Max(baseCtx, 2048), 512, 4096),
                    settings.EnableThinkingMode,
                    "ComplexReasoningEscalatedToDeeperTier");
            }
        }

        // Independent resource policy gate for Lightweight tier:
        // If even Lightweight cannot satisfy minimum RAM, commit, or observed GPU headroom, fall back to Deterministic.
        if (effectiveRamMb.HasValue && effectiveRamMb.Value < MinimumFreeRamMbForLightweightTier)
        {
            return new AssistantRoutingDecision(
                AssistantRoutingTier.Deterministic,
                null,
                Math.Min(baseCtx, 1024),
                false,
                "DowngradedToDeterministicUnderRamPressure",
                $"Free RAM ({effectiveRamMb.Value} MB) below {MinimumFreeRamMbForLightweightTier} MB minimum for lightweight model '{lightModel}'.");
        }

        if (effectiveCommitMb.HasValue && effectiveCommitMb.Value < MinimumFreeCommitMbForLightweightTier)
        {
            return new AssistantRoutingDecision(
                AssistantRoutingTier.Deterministic,
                null,
                Math.Min(baseCtx, 1024),
                false,
                "DowngradedToDeterministicUnderCommitPressure",
                $"Available commit ({effectiveCommitMb.Value} MB) below {MinimumFreeCommitMbForLightweightTier} MB minimum for lightweight model '{lightModel}'.");
        }

        if (resourceSnapshot is not null &&
            resourceSnapshot.TelemetryReliable &&
            effectiveVramMb.HasValue &&
            effectiveVramMb.Value < MinimumFreeVramMbForLightweightTier)
        {
            return new AssistantRoutingDecision(
                AssistantRoutingTier.Deterministic,
                null,
                Math.Min(baseCtx, 1024),
                false,
                "DowngradedToDeterministicUnderVramPressure",
                $"Calling-process GPU DXGI budget headroom ({effectiveVramMb.Value} MB on {resourceSnapshot.GpuAdapterName ?? "GPU"}) below {MinimumFreeVramMbForLightweightTier} MB minimum for lightweight model '{lightModel}'.");
        }

        if (deeperBlockedCode is not null)
        {
            return new AssistantRoutingDecision(
                AssistantRoutingTier.Lightweight,
                lightModel,
                Math.Min(baseCtx, 2048),
                false,
                deeperBlockedCode,
                deeperBlockedReason);
        }

        return new AssistantRoutingDecision(
            AssistantRoutingTier.Lightweight,
            lightModel,
            Math.Min(baseCtx, 2048),
            false,
            "LightweightLocalReasoningTier");
    }

    public static bool IsComplexReasoningQuery(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return false;
        if (query.Length >= 140)
            return true;
        string lower = query.ToLowerInvariant();
        return DeeperReasoningSignals.Any(sig => lower.Contains(sig, StringComparison.Ordinal));
    }
}

/// <summary>
/// Validates LLM-mentioned CLI subcommands against the authoritative CommandKnowledgeCatalog
/// and optional live ProviderKnowledgeDiscoveryService runtime overrides (replacing static hardcoded allowlists).
/// </summary>
public static class AuthoritativeCommandValidator
{
    private static readonly Regex ManagedToolCommandRegex = new(
        @"\b(ulvo|utavo|workctl|wsctl)\s+([A-Za-z0-9_-]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> ProseConnectorWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "command", "commands", "cli", "runtime", "runtimes", "toolchain", "toolchains",
        "tool", "tools", "assistant", "workspace", "workspaces", "binary", "binaries",
        "executable", "manifest", "manifests", "config", "configuration", "version", "versions",
        "status", "integration", "workflow", "workflows",
        "verification", "provider", "providers", "project", "projects", "next", "is", "are",
        "was", "were", "has", "have", "can", "will", "does", "uses", "reads", "blocks",
        "never", "read-only", "mode", "settings", "catalog", "guide", "vault", "plan",
        "plans", "evidence", "snapshot", "intelligence", "environment", "environments",
        "session", "sessions", "terminal", "output", "error", "failure", "safety", "policy"
    };

    private static readonly Regex NegativeProseFramingRegex = new(
        @"(?i)(?:\b(?:do\s+not|don't|never|avoid|invalid|not\s+a\s+valid|not\s+supported|unsupported|does\s+not\s+exist|doesn't\s+exist|unknown\s+(?:command|subcommand)|unrecognized|error:|failed\s+with|rejected|blocked|instead\s+of|rather\s+than)\b)\s*[^.!?\n]{0,48}$",
        RegexOptions.Compiled);

    public static bool HasInventedManagedToolSubcommand(
        string? text,
        IReadOnlyDictionary<string, CommandToolSpec>? runtimeOverrides,
        out string reason,
        bool allowNegativeExamplesInProse = false)
    {
        reason = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        foreach (Match m in ManagedToolCommandRegex.Matches(text))
        {
            string toolToken = m.Groups[1].Value;
            string sub = m.Groups[2].Value;
            if (sub.StartsWith('-'))
                continue;

            // Common universal help/version tokens and English prose connectors are not CLI subcommands.
            if (sub.Equals("help", StringComparison.OrdinalIgnoreCase) ||
                sub.Equals("version", StringComparison.OrdinalIgnoreCase) ||
                ProseConnectorWords.Contains(sub))
            {
                continue;
            }

            CommandToolSpec? spec = CommandKnowledgeCatalog.FindTool(toolToken, runtimeOverrides);
            if (spec is null)
                continue;

            bool valid = spec.Subcommands.Any(s =>
                s.Path.Count > 0 &&
                (s.Path[0].Equals(sub, StringComparison.OrdinalIgnoreCase) ||
                 s.FullPath.Equals(sub, StringComparison.OrdinalIgnoreCase)));

            if (!valid)
            {
                if (allowNegativeExamplesInProse)
                {
                    int windowStart = Math.Max(0, m.Index - 96);
                    string prefix = text[windowStart..m.Index];
                    if (NegativeProseFramingRegex.IsMatch(prefix))
                        continue;
                }

                string canonical = spec.ToolId;
                reason = $"Invented{char.ToUpperInvariant(canonical[0])}{canonical[1..]}Command:{sub}";
                return true;
            }

            if (!allowNegativeExamplesInProse &&
                runtimeOverrides is not null &&
                runtimeOverrides.TryGetValue(spec.ToolId, out CommandToolSpec? liveSpec) &&
                liveSpec.Availability == CommandAvailabilityState.Unavailable)
            {
                string canonical = spec.ToolId;
                reason = $"UnavailableProvider:{canonical}";
                return true;
            }
        }

        return false;
    }
}
