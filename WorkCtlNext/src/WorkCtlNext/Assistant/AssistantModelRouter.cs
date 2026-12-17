using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;

namespace WorkCtlNext.Assistant;

/// <summary>
/// Read-only host memory probe using Win32 GlobalMemoryStatusEx.
/// Returns null if the OS measurement is unavailable (never fabricates a RAM figure).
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

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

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
/// and DeeperReasoning (e.g. qwen3:4b) tiers based on settings, query intent, and available RAM.
/// </summary>
public static class AssistantModelRouter
{
    public const long MinimumFreeRamMbForDeeperTier = 2400;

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
        long? availableSystemRamMb = null)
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

        bool wantsDeeper =
            string.Equals(routingMode, "AutoResourceAware", StringComparison.OrdinalIgnoreCase) &&
            IsComplexReasoningQuery(query);

        if (wantsDeeper && !string.Equals(lightModel, deeperModel, StringComparison.OrdinalIgnoreCase))
        {
            if (availableSystemRamMb.HasValue && availableSystemRamMb.Value < MinimumFreeRamMbForDeeperTier)
            {
                return new AssistantRoutingDecision(
                    AssistantRoutingTier.Lightweight,
                    lightModel,
                    Math.Min(baseCtx, 2048),
                    false,
                    "DowngradedToLightweightUnderRamPressure",
                    $"Free RAM ({availableSystemRamMb.Value} MB) below {MinimumFreeRamMbForDeeperTier} MB threshold for deeper model '{deeperModel}'.");
            }

            return new AssistantRoutingDecision(
                AssistantRoutingTier.DeeperReasoning,
                deeperModel,
                Math.Clamp(Math.Max(baseCtx, 2048), 512, 4096),
                settings.EnableThinkingMode,
                "ComplexReasoningEscalatedToDeeperTier");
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
