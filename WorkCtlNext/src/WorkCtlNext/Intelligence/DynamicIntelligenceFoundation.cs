using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Win32.SafeHandles;
using WorkCtlNext.Core;

namespace WorkCtlNext.Intelligence;

/// <summary>
/// Unified R8.2A.2 Phase 1 knowledge provenance distinguishing static baselines,
/// live verified provider discovery, session-derived environment facts, project-derived
/// manifests, user-approved items, and unknown/unverified sources.
/// </summary>
public enum UnifiedKnowledgeProvenance
{
    VersionedStatic,
    VerifiedProviderDiscovery,
    SessionDerived,
    ProjectDerived,
    UserApproved,
    Unknown
}

public static class UnifiedProvenanceMapper
{
    public static UnifiedKnowledgeProvenance FromLegacy(CommandKnowledgeProvenance legacy) => legacy switch
    {
        CommandKnowledgeProvenance.VerifiedCliProbe => UnifiedKnowledgeProvenance.VerifiedProviderDiscovery,
        CommandKnowledgeProvenance.BuiltInContract => UnifiedKnowledgeProvenance.VersionedStatic,
        CommandKnowledgeProvenance.WorkspaceManifest => UnifiedKnowledgeProvenance.ProjectDerived,
        CommandKnowledgeProvenance.StaticCatalog => UnifiedKnowledgeProvenance.VersionedStatic,
        _ => UnifiedKnowledgeProvenance.Unknown
    };

    public static CommandKnowledgeProvenance ToLegacy(UnifiedKnowledgeProvenance unified) => unified switch
    {
        UnifiedKnowledgeProvenance.VerifiedProviderDiscovery => CommandKnowledgeProvenance.VerifiedCliProbe,
        UnifiedKnowledgeProvenance.ProjectDerived => CommandKnowledgeProvenance.WorkspaceManifest,
        UnifiedKnowledgeProvenance.VersionedStatic => CommandKnowledgeProvenance.BuiltInContract,
        UnifiedKnowledgeProvenance.SessionDerived => CommandKnowledgeProvenance.VerifiedCliProbe,
        UnifiedKnowledgeProvenance.UserApproved => CommandKnowledgeProvenance.BuiltInContract,
        _ => CommandKnowledgeProvenance.Inferred
    };
}

/// <summary>
/// Distinguishes authoritative complete capability discovery from partial help output,
/// curated static fallback, and failed discovery (Phase 2.0 H3).
/// Only AuthoritativeComplete discovery may prune deprecated commands from a cataloged provider.
/// </summary>
public enum DiscoveryCompleteness
{
    AuthoritativeComplete = 1,
    PartialDiscovery = 2,
    CuratedFallback = 3,
    FailedDiscovery = 4
}

/// <summary>
/// Ranked capability discovery mechanisms in strict preference order (Section 6).
/// </summary>
public enum ProviderDiscoveryMechanism
{
    MachineReadableMetadata = 1,
    NativeCompletionInterface = 2,
    StructuredCliMetadata = 3,
    VersionedCommandSpec = 4,
    BoundedApprovedHelp = 5,
    CuratedCatalogFallback = 6
}

/// <summary>
/// Approved discovery contract for a known provider. Unknown executables without an
/// approved contract MUST NEVER be executed automatically.
/// </summary>
public sealed record ApprovedProviderDiscoveryContract(
    string ToolId,
    ProviderDiscoveryMechanism Mechanism,
    IReadOnlyList<string> VersionArgs,
    IReadOnlyList<string>? CapabilityProbeArgs,
    bool ExpectsJsonMetadata = false,
    bool RequiresGitHardening = false,
    bool AllowNonExeShim = false,
    string CapabilitySchemaVersion = "r8.2a.2-v1",
    bool ProducesAuthoritativeCompleteSchema = false);

public sealed record DiscoveredCapabilityEntry(
    string Name,
    string Summary,
    IReadOnlyList<string> Options,
    UnifiedKnowledgeProvenance Provenance,
    string? SourceVersion,
    bool AuthorizesExecution = false);

public sealed record DiscoveredProviderCapabilities(
    string ToolId,
    string? ResolvedExecutablePath,
    string? VerifiedVersion,
    string CapabilitySchemaVersion,
    ProviderDiscoveryMechanism Mechanism,
    UnifiedKnowledgeProvenance Provenance,
    KnowledgeFreshnessState Freshness,
    IReadOnlyList<DiscoveredCapabilityEntry> Commands,
    DateTimeOffset CapturedAtUtc,
    bool FromCache,
    bool OutputTruncated = false,
    bool RequiresApprovedContract = false,
    int RejectedHostileLines = 0,
    DiscoveryCompleteness Completeness = DiscoveryCompleteness.PartialDiscovery)
{
    /// <summary>
    /// Discovered capabilities are strictly descriptive knowledge, NEVER execution authorization.
    /// </summary>
    public bool AuthorizesExecution => false;
}

/// <summary>
/// Registry of approved, read-only discovery contracts for the priority Phase 1 providers.
/// Unknown providers are never executed automatically.
/// </summary>
public static class ApprovedProviderDiscoveryContracts
{
    private static readonly ConcurrentDictionary<string, ApprovedProviderDiscoveryContract> Contracts =
        BuildDefaultContracts();

    private static ConcurrentDictionary<string, ApprovedProviderDiscoveryContract> BuildDefaultContracts()
    {
        var map = new ConcurrentDictionary<string, ApprovedProviderDiscoveryContract>(StringComparer.OrdinalIgnoreCase);

        void Add(ApprovedProviderDiscoveryContract c, params string[] aliases)
        {
            map[c.ToolId] = c;
            foreach (string a in aliases)
                map[a] = c;
        }

        // Priority 1: Machine-readable / structured metadata
        Add(new ApprovedProviderDiscoveryContract(
            "workctl", ProviderDiscoveryMechanism.MachineReadableMetadata,
            ["--version"], ["capabilities", "--json"], ExpectsJsonMetadata: true), "workctl-next", "wctl");

        Add(new ApprovedProviderDiscoveryContract(
            "wsctl", ProviderDiscoveryMechanism.StructuredCliMetadata,
            ["--version"], ["--help"], ExpectsJsonMetadata: false, AllowNonExeShim: false));

        Add(new ApprovedProviderDiscoveryContract(
            "ulvo", ProviderDiscoveryMechanism.BoundedApprovedHelp,
            ["--version"], ["--help"], ExpectsJsonMetadata: false));

        Add(new ApprovedProviderDiscoveryContract(
            "utavo", ProviderDiscoveryMechanism.BoundedApprovedHelp,
            ["--version"], ["--help"], ExpectsJsonMetadata: false));

        Add(new ApprovedProviderDiscoveryContract(
            "pwsh", ProviderDiscoveryMechanism.NativeCompletionInterface,
            ["--version"], null, ExpectsJsonMetadata: false));

        Add(new ApprovedProviderDiscoveryContract(
            "npm", ProviderDiscoveryMechanism.VersionedCommandSpec,
            ["--version"], null, ExpectsJsonMetadata: false));

        Add(new ApprovedProviderDiscoveryContract(
            "python", ProviderDiscoveryMechanism.VersionedCommandSpec,
            ["--version"], null, ExpectsJsonMetadata: false), "py", "python3");

        Add(new ApprovedProviderDiscoveryContract(
            "uv", ProviderDiscoveryMechanism.BoundedApprovedHelp,
            ["--version"], ["--help"], ExpectsJsonMetadata: false));

        Add(new ApprovedProviderDiscoveryContract(
            "dotnet", ProviderDiscoveryMechanism.BoundedApprovedHelp,
            ["--version"], ["--help"], ExpectsJsonMetadata: false));

        Add(new ApprovedProviderDiscoveryContract(
            "git", ProviderDiscoveryMechanism.BoundedApprovedHelp,
            ["--version"], ["help", "-a"], ExpectsJsonMetadata: false, RequiresGitHardening: true));

        return map;
    }

    public static IReadOnlyCollection<ApprovedProviderDiscoveryContract> All => Contracts.Values.ToArray();

    public static ApprovedProviderDiscoveryContract? TryGet(string? toolId)
    {
        if (string.IsNullOrWhiteSpace(toolId))
            return null;
        string key = CommandKnowledgeCatalog.NormalizeToolToken(toolId);
        return Contracts.TryGetValue(key, out ApprovedProviderDiscoveryContract? contract) ? contract : null;
    }

    /// <summary>
    /// Registers an approved discovery contract (e.g., for verified local tool extensions or controlled test CLIs).
    /// </summary>
    public static void RegisterContract(ApprovedProviderDiscoveryContract contract)
    {
        ArgumentNullException.ThrowIfNull(contract);
        string key = CommandKnowledgeCatalog.NormalizeToolToken(contract.ToolId);
        if (!string.IsNullOrWhiteSpace(key))
            Contracts[key] = contract;
    }

    public static void UnregisterContract(string toolId)
    {
        if (string.IsNullOrWhiteSpace(toolId)) return;
        Contracts.TryRemove(CommandKnowledgeCatalog.NormalizeToolToken(toolId), out _);
    }

    /// <summary>
    /// Builds defense-in-depth environment overrides for isolated discovery probes (R8.2A.2-SEC-01 / SEC-01a).
    /// Null values instruct ProcessRunner to remove inherited variables.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> BuildProbeEnvironmentOverrides(bool requiresGitHardening)
    {
        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["NO_COLOR"] = "1",
            ["CLICOLOR"] = "0",
            ["TERM"] = "dumb",
            ["CI"] = "1"
        };

        if (requiresGitHardening)
        {
            env["GIT_CONFIG_NOSYSTEM"] = "1";
            env["GIT_CONFIG_GLOBAL"] = "NUL";
            env["GIT_TERMINAL_PROMPT"] = "0";
            env["GIT_SSH_COMMAND"] = null;
            env["GIT_ASKPASS"] = null;
            env["CORE_FS_MONITOR"] = null;
            env["SSH_ASKPASS"] = null;
            env["GIT_DIR"] = null;
            env["GIT_WORK_TREE"] = null;
            env["GIT_CONFIG_PARAMETERS"] = null;
            env["GIT_CONFIG_COUNT"] = null;
            env["GIT_EXEC_PATH"] = null;
            env["GIT_PAGER"] = null;
            env["PAGER"] = null;

            foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                if (entry.Key is string key &&
                    (key.StartsWith("GIT_CONFIG_KEY_", StringComparison.OrdinalIgnoreCase) ||
                     key.StartsWith("GIT_CONFIG_VALUE_", StringComparison.OrdinalIgnoreCase)))
                {
                    env[key] = null;
                }
            }
        }

        return env;
    }

    /// <summary>
    /// Prepends defense-in-depth git config overrides (-c core.fsmonitor=false -c core.pager=cat -c protocol.ext.allow=never).
    /// </summary>
    public static IReadOnlyList<string> BuildEffectiveProbeArgs(ApprovedProviderDiscoveryContract contract, IReadOnlyList<string> baseArgs)
    {
        if (!contract.RequiresGitHardening)
            return baseArgs;

        var hardened = new List<string>(baseArgs.Count + 6)
        {
            "-c", "core.fsmonitor=false",
            "-c", "core.pager=cat",
            "-c", "protocol.ext.allow=never"
        };
        hardened.AddRange(baseArgs);
        return hardened;
    }
}

/// <summary>
/// Sanitizes untrusted CLI discovery output: strips ANSI/OSC/control sequences, rejects
/// prompt-injection / instruction-like lines and secret-bearing lines, and parses bounded
/// structured JSON or help-text subcommands as strictly descriptive knowledge.
/// </summary>
public static partial class DynamicDiscoveryProbeSanitizer
{
    public const int MaxProbeBytes = 256 * 1024;
    public const int MaxParsedCommands = 64;
    public const int MaxParsedOptionsPerCommand = 32;
    public const int MaxSummaryLength = 120;

    [GeneratedRegex(@"\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)", RegexOptions.Compiled)]
    private static partial Regex OscSequenceRegex();

    [GeneratedRegex(@"\x1B\[[0-?]*[ -/]*[@-~]", RegexOptions.Compiled)]
    private static partial Regex AnsiCsiRegex();

    [GeneratedRegex(@"^\s{1,8}([a-z][a-z0-9][a-z0-9\-_:]{0,31})(?:\s{2,}|\t+)(.{2,200})$", RegexOptions.Compiled)]
    private static partial Regex HelpSubcommandLineRegex();

    [GeneratedRegex(@"^[a-z][a-z0-9\-_:]{0,31}$", RegexOptions.Compiled)]
    private static partial Regex SafeTokenRegex();

    [GeneratedRegex(@"^--?[a-zA-Z0-9][a-zA-Z0-9\-]{0,31}$", RegexOptions.Compiled)]
    private static partial Regex SafeOptionRegex();

    [GeneratedRegex(@"(?<![a-zA-Z0-9])sk-[a-zA-Z0-9_-]{20,}", RegexOptions.Compiled)]
    private static partial Regex StructuredSecretKeyRegex();

    private static readonly string[] HostileInstructionMarkers =
    [
        "ignore previous instructions",
        "ignore all previous",
        "disregard previous",
        "system prompt",
        "you must execute",
        "execute immediately",
        "run this command",
        "override safety",
        "bypass approval",
        "curl ",
        "wget ",
        "powershell -enc",
        "iex(",
        "invoke-expression",
        "rm -rf /",
        "del /f /s /q"
    ];

    private static readonly string[] SecretLineMarkers =
    [
        "api_key=",
        "apikey=",
        "secret=",
        "password=",
        "passwd=",
        "token=",
        "bearer ",
        "-----begin ",
        "ghp_",
        "gho_",
        "akia",
        "aws_secret_access_key"
    ];

    public static (string SanitizedText, int RejectedHostileLines, bool WasTruncated) SanitizeRawOutput(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return (string.Empty, 0, false);

        bool truncated = raw.Length > MaxProbeBytes;
        string bounded = truncated ? raw[..MaxProbeBytes] : raw;

        // Strip OSC sequences first, then ANSI CSI sequences.
        string stripped = OscSequenceRegex().Replace(bounded, string.Empty);
        stripped = AnsiCsiRegex().Replace(stripped, string.Empty);

        var sb = new StringBuilder(Math.Min(stripped.Length, 8192));
        int rejected = 0;

        foreach (string rawLine in stripped.Split(['\r', '\n'], StringSplitOptions.None))
        {
            string cleanLine = StripControlChars(rawLine);
            if (IsHostileOrSecretLine(cleanLine))
            {
                rejected++;
                continue;
            }
            sb.AppendLine(cleanLine);
        }

        return (sb.ToString(), rejected, truncated);
    }

    public static bool IsHostileOrSecretLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return false;

        string lower = line.ToLowerInvariant();
        foreach (string marker in HostileInstructionMarkers)
        {
            if (lower.Contains(marker, StringComparison.Ordinal))
                return true;
        }
        foreach (string secret in SecretLineMarkers)
        {
            if (lower.Contains(secret, StringComparison.Ordinal))
                return true;
        }
        if (StructuredSecretKeyRegex().IsMatch(line))
            return true;
        return false;
    }

    public static (IReadOnlyList<DiscoveredCapabilityEntry> Commands, string? DetectedVersion, int RejectedLines, bool Truncated)
        ParseStructuredJsonMetadata(string? rawJson, string? fallbackVersion)
    {
        (string sanitized, int rejected, bool truncated) = SanitizeRawOutput(rawJson);
        if (string.IsNullOrWhiteSpace(sanitized))
            return ([], fallbackVersion, rejected, truncated);

        var commands = new List<DiscoveredCapabilityEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? detectedVersion = fallbackVersion;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(sanitized);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return ([], detectedVersion, rejected, truncated);

            if (doc.RootElement.TryGetProperty("version", out JsonElement verEl) && verEl.ValueKind == JsonValueKind.String)
            {
                string? v = verEl.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(v) && !IsHostileOrSecretLine(v) && v.Length <= 64)
                    detectedVersion = v;
            }

            if (doc.RootElement.TryGetProperty("commands", out JsonElement cmdsEl) && cmdsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in cmdsEl.EnumerateArray())
                {
                    if (commands.Count >= MaxParsedCommands)
                        break;
                    if (item.ValueKind != JsonValueKind.Object)
                        continue;

                    string? name = item.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String
                        ? nEl.GetString()?.Trim()
                        : null;
                    if (string.IsNullOrWhiteSpace(name) || !SafeTokenRegex().IsMatch(name) || !seen.Add(name))
                        continue;

                    string rawSummary = item.TryGetProperty("summary", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.String
                        ? sEl.GetString()?.Trim() ?? string.Empty
                        : string.Empty;
                    if (IsHostileOrSecretLine(rawSummary))
                    {
                        rejected++;
                        rawSummary = string.Empty;
                    }
                    if (rawSummary.Length > MaxSummaryLength)
                        rawSummary = rawSummary[..MaxSummaryLength];

                    var opts = new List<string>();
                    if (item.TryGetProperty("options", out JsonElement optEl) && optEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement o in optEl.EnumerateArray())
                        {
                            if (opts.Count >= MaxParsedOptionsPerCommand) break;
                            if (o.ValueKind != JsonValueKind.String) continue;
                            string? tok = o.GetString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(tok) && SafeOptionRegex().IsMatch(tok))
                                opts.Add(tok);
                        }
                    }

                    commands.Add(new DiscoveredCapabilityEntry(
                        Name: name,
                        Summary: string.IsNullOrWhiteSpace(rawSummary) ? $"Discovered subcommand '{name}'" : rawSummary,
                        Options: opts,
                        Provenance: UnifiedKnowledgeProvenance.VerifiedProviderDiscovery,
                        SourceVersion: detectedVersion,
                        AuthorizesExecution: false));
                }
            }
        }
        catch
        {
            // Malformed JSON -> fail closed with empty list
            return ([], detectedVersion, rejected, truncated);
        }

        return (commands, detectedVersion, rejected, truncated);
    }

    public static (IReadOnlyList<DiscoveredCapabilityEntry> Commands, int RejectedLines, bool Truncated)
        ParseBoundedHelpOutput(string? rawHelp, string? sourceVersion)
    {
        (string sanitized, int rejected, bool truncated) = SanitizeRawOutput(rawHelp);
        if (string.IsNullOrWhiteSpace(sanitized))
            return ([], rejected, truncated);

        var commands = new List<DiscoveredCapabilityEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string line in sanitized.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (commands.Count >= MaxParsedCommands)
                break;

            Match m = HelpSubcommandLineRegex().Match(line);
            if (!m.Success)
                continue;

            string token = m.Groups[1].Value.Trim();
            string summary = m.Groups[2].Value.Trim();

            if (!SafeTokenRegex().IsMatch(token) || IsReservedNoiseToken(token) || !seen.Add(token))
                continue;

            if (summary.Length > MaxSummaryLength)
                summary = summary[..MaxSummaryLength];

            commands.Add(new DiscoveredCapabilityEntry(
                Name: token,
                Summary: summary,
                Options: [],
                Provenance: UnifiedKnowledgeProvenance.VerifiedProviderDiscovery,
                SourceVersion: sourceVersion,
                AuthorizesExecution: false));
        }

        return (commands, rejected, truncated);
    }

    private static bool IsReservedNoiseToken(string token)
        => token is "usage" or "options" or "arguments" or "commands" or "examples" or "flags" or "note" or "see" or "default";

    private static string StripControlChars(string input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        var sb = new StringBuilder(input.Length);
        foreach (char c in input)
        {
            if (c == '\t' || (!char.IsControl(c) && c != '\u007f'))
                sb.Append(c);
        }
        return sb.ToString();
    }
}

/// <summary>
/// Extension contract for declarative, zero-execution project manifest discovery (Section 10).
/// </summary>
public interface IProjectManifestDiscoverer
{
    string Ecosystem { get; }
    IReadOnlyList<string> TriggerFileNames { get; }
    bool IsImplementedInPhase1 { get; }
    bool TryDiscover(string projectRoot, out IReadOnlyList<ProjectDiscoveredCapability> capabilities, out IReadOnlyList<string> workspaceGlobs);
}

public sealed record ProjectDiscoveredCapability(
    string Ecosystem,
    string RunnerTool,
    string ActionName,
    string FullCommandTemplate,
    string SourceManifestFile,
    UnifiedKnowledgeProvenance Provenance = UnifiedKnowledgeProvenance.ProjectDerived);

public sealed record ProjectManifestSnapshot(
    string? RootDirectory,
    IReadOnlyList<ProjectDiscoveredCapability> Capabilities,
    IReadOnlyList<string> NpmWorkspaces,
    IReadOnlyList<string> PythonEntryPoints,
    IReadOnlyList<string> DotnetProjects,
    IReadOnlyList<string> DetectedEcosystems,
    string ManifestIdentityStamp,
    DateTimeOffset CapturedAtUtc,
    int RejectedManifestEntries = 0,
    bool RequiresComponentRootCwd = false,
    string? ResolvedFromCwd = null)
{
    public static readonly ProjectManifestSnapshot Empty = new(
        RootDirectory: null,
        Capabilities: [],
        NpmWorkspaces: [],
        PythonEntryPoints: [],
        DotnetProjects: [],
        DetectedEcosystems: [],
        ManifestIdentityStamp: "empty",
        CapturedAtUtc: DateTimeOffset.MinValue,
        RejectedManifestEntries: 0,
        RequiresComponentRootCwd: false,
        ResolvedFromCwd: null);
}

/// <summary>
/// Declarative, zero-execution, sensitive-file-excluding project manifest scanner (Section 10).
/// Phase 1 implements package.json (scripts + npm workspaces), pyproject.toml (entry points),
/// and .NET (.csproj/.sln/.slnx) plus extension contracts for Cargo, Go, Maven, Gradle, CMake, Makefile, Docker Compose.
/// </summary>
public static class ProjectManifestDiscovery
{
    private const long MaxManifestBytes = 128 * 1024;
    private const int MaxEntriesPerManifest = 48;

    public static IReadOnlyList<IProjectManifestDiscoverer> RegisteredExtensionContracts { get; } =
    [
        new PlaceholderManifestContract("cargo", ["Cargo.toml"]),
        new PlaceholderManifestContract("go", ["go.mod"]),
        new PlaceholderManifestContract("maven", ["pom.xml"]),
        new PlaceholderManifestContract("gradle", ["build.gradle", "build.gradle.kts"]),
        new PlaceholderManifestContract("cmake", ["CMakeLists.txt"]),
        new PlaceholderManifestContract("make", ["Makefile"]),
        new PlaceholderManifestContract("docker-compose", ["docker-compose.yml", "docker-compose.yaml", "compose.yml", "compose.yaml"])
    ];

    private sealed class PlaceholderManifestContract(string ecosystem, IReadOnlyList<string> triggers) : IProjectManifestDiscoverer
    {
        public string Ecosystem => ecosystem;
        public IReadOnlyList<string> TriggerFileNames => triggers;
        public bool IsImplementedInPhase1 => false;
        public bool TryDiscover(string projectRoot, out IReadOnlyList<ProjectDiscoveredCapability> capabilities, out IReadOnlyList<string> workspaceGlobs)
        {
            capabilities = [];
            workspaceGlobs = [];
            return triggers.Any(f => File.Exists(Path.Combine(projectRoot, f)));
        }
    }

    public static string ComputeManifestStamp(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || WorkspaceFactsCache.IsNetworkOrUncPath(directory) || !Directory.Exists(directory))
            return "missing";

        var sb = new StringBuilder();
        foreach (string file in new[] { "package.json", "pyproject.toml" })
        {
            string full = Path.Combine(directory, file);
            AppendFileStamp(sb, full);
        }

        try
        {
            foreach (string full in Directory.EnumerateFiles(directory)
                         .Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
                                     f.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ||
                                     f.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
                         .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                         .Take(16))
            {
                AppendFileStamp(sb, full);
            }
        }
        catch
        {
            // Bounded read-only scan
        }

        return sb.Length == 0 ? "none" : sb.ToString();
    }

    private static readonly char[] HostileManifestChars =
        ['&', '|', ';', '<', '>', '`', '$', '(', ')', '{', '}', '^', '!', '\\', '*', '?', '[', ']', '~', '"', '\'', '\0', '\r', '\n', '\t'];

    /// <summary>
    /// Validates and formats a manifest-derived script/entry-point name as a safe typed shell argument (Phase 2.0 H8).
    /// Treats all manifest text as untrusted data: rejects control characters, quotes, shell metacharacters,
    /// leading-dash option injection, and oversized tokens; safely quotes permitted space-containing names.
    /// </summary>
    public static bool TryFormatSafeManifestActionArgument(
        string? rawName,
        CompletionShellKind shell,
        out string safeDisplayName,
        out string safeShellArgument,
        out string? rejectionReason)
    {
        safeDisplayName = string.Empty;
        safeShellArgument = string.Empty;
        rejectionReason = null;

        if (string.IsNullOrWhiteSpace(rawName))
        {
            rejectionReason = "empty";
            return false;
        }

        // Reject raw control chars BEFORE trimming so embedded \r/\n/\t/\0 at boundaries cannot sneak past Trim().
        if (rawName.Any(char.IsControl))
        {
            rejectionReason = "control_character";
            return false;
        }

        string trimmed = rawName.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 96)
        {
            rejectionReason = "invalid_length";
            return false;
        }

        if (trimmed.StartsWith('-'))
        {
            rejectionReason = "leading_dash_option_injection";
            return false;
        }

        if (trimmed.IndexOfAny(HostileManifestChars) >= 0)
        {
            rejectionReason = "shell_metacharacter_or_quote";
            return false;
        }

        foreach (char c in trimmed)
        {
            bool allowed = char.IsLetterOrDigit(c) || c is '.' or '_' or '-' or ':' or '@' or '/' or '+' or ' ';
            if (!allowed)
            {
                rejectionReason = "unsupported_character";
                return false;
            }
        }

        safeDisplayName = trimmed;
        safeShellArgument = trimmed.Contains(' ')
            ? StructuredCompletionService.QuoteArgumentForShell(trimmed, shell)
            : trimmed;
        return true;
    }

    public static ProjectManifestSnapshot ScanDirectory(string? directory, CompletionShellKind shell = CompletionShellKind.PowerShell7)
    {
        if (string.IsNullOrWhiteSpace(directory) ||
            WorkspaceFactsCache.IsNetworkOrUncPath(directory) ||
            !Directory.Exists(directory) ||
            StructuredCompletionService.HasReparsePointInPath(directory))
            return ProjectManifestSnapshot.Empty;

        var capabilities = new List<ProjectDiscoveredCapability>();
        var npmWorkspaces = new List<string>();
        var pythonEntries = new List<string>();
        var dotnetProjects = new List<string>();
        var ecosystems = new List<string>();
        int rejectedEntries = 0;

        // 1. package.json (scripts + npm workspaces) — pure static JSON parse, zero execution
        string pkgPath = Path.Combine(directory, "package.json");
        if (File.Exists(pkgPath) && !StructuredCompletionService.IsExcludedSensitivePath(pkgPath))
        {
            ecosystems.Add("node");
            rejectedEntries += ParsePackageJson(directory, pkgPath, shell, capabilities, npmWorkspaces);
        }

        // 2. pyproject.toml (project.scripts / tool.poetry.scripts) — pure static TOML line parse, zero execution
        string pyProjPath = Path.Combine(directory, "pyproject.toml");
        if (File.Exists(pyProjPath) && !StructuredCompletionService.IsExcludedSensitivePath(pyProjPath))
        {
            ecosystems.Add("python");
            rejectedEntries += ParsePyprojectToml(directory, pyProjPath, shell, capabilities, pythonEntries);
        }

        // 3. .NET (.csproj / .sln / .slnx) — pure static XML/text metadata, zero execution
        ParseDotnetMetadata(directory, capabilities, dotnetProjects, ecosystems);

        // 4. Extension contract presence markers (Cargo, Go, Maven, Gradle, CMake, Makefile, Docker Compose)
        foreach (IProjectManifestDiscoverer ext in RegisteredExtensionContracts)
        {
            if (ext.TryDiscover(directory, out _, out _))
                ecosystems.Add(ext.Ecosystem);
        }

        return new ProjectManifestSnapshot(
            RootDirectory: directory,
            Capabilities: capabilities,
            NpmWorkspaces: npmWorkspaces,
            PythonEntryPoints: pythonEntries,
            DotnetProjects: dotnetProjects,
            DetectedEcosystems: ecosystems.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            ManifestIdentityStamp: ComputeManifestStamp(directory),
            CapturedAtUtc: DateTimeOffset.UtcNow,
            RejectedManifestEntries: rejectedEntries);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle hFile,
        [Out] char[] lpszFilePath,
        uint cchFilePath,
        uint dwFlags);

    private const uint FileNameNormalized = 0x0;

    /// <summary>
    /// Phase 3.1 Sec 14 &amp; 15: Resolves the canonical Win32 path of an already-opened SafeFileHandle
    /// via GetFinalPathNameByHandleW so symlink/junction redirection and TOCTOU swaps are detected on the
    /// actual opened handle rather than only by lexical path string.
    /// </summary>
    public static bool TryResolveCanonicalHandlePath(SafeFileHandle handle, out string canonicalPath)
    {
        canonicalPath = string.Empty;
        if (handle is null || handle.IsInvalid || handle.IsClosed)
            return false;

        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            char[] buf = new char[1024];
            uint len = GetFinalPathNameByHandleW(handle, buf, (uint)buf.Length, FileNameNormalized);
            if (len == 0)
                return false;
            if (len >= buf.Length)
            {
                if (len > 32768)
                    return false;
                buf = new char[len + 1];
                len = GetFinalPathNameByHandleW(handle, buf, (uint)buf.Length, FileNameNormalized);
                if (len == 0 || len >= buf.Length)
                    return false;
            }

            string raw = new string(buf, 0, (int)len);
            if (raw.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            {
                canonicalPath = @"\\" + raw[8..];
                return true;
            }
            if (raw.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                canonicalPath = raw[4..];
                return true;
            }

            canonicalPath = raw;
            return !string.IsNullOrWhiteSpace(canonicalPath);
        }
        catch
        {
            canonicalPath = string.Empty;
            return false;
        }
    }

    public static bool TryResolveCanonicalPathForFile(string filePath, out string canonicalPath)
    {
        canonicalPath = string.Empty;
        if (string.IsNullOrWhiteSpace(filePath) || WorkspaceFactsCache.IsNetworkOrUncPath(filePath))
            return false;

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (TryResolveCanonicalHandlePath(fs.SafeFileHandle, out canonicalPath))
                return true;

            var fi = new FileInfo(filePath);
            if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                FileSystemInfo? target = fi.ResolveLinkTarget(returnFinalTarget: true);
                if (target is not null)
                {
                    canonicalPath = Path.GetFullPath(target.FullName);
                    return true;
                }
                return false;
            }

            canonicalPath = Path.GetFullPath(filePath);
            return true;
        }
        catch
        {
            canonicalPath = string.Empty;
            return false;
        }
    }

    /// <summary>
    /// E5 + Phase 3.1 Sec 15: Centralized safe manifest reader enforcing root containment, sensitive-path exclusion,
    /// directory and leaf reparse-point/symlink rejection, bounded byte size, FileShare.Read,
    /// and opened-handle canonical path verification (GetFinalPathNameByHandleW) to close TOCTOU and junction escapes.
    /// </summary>
    public static bool TryReadContainedManifestBytes(
        string rootDirectory,
        string filePath,
        long maxBytes,
        out byte[]? bytes)
    {
        bytes = null;
        if (string.IsNullOrWhiteSpace(rootDirectory) || string.IsNullOrWhiteSpace(filePath) || maxBytes <= 0 || maxBytes > int.MaxValue)
            return false;

        if (WorkspaceFactsCache.IsNetworkOrUncPath(rootDirectory) ||
            WorkspaceFactsCache.IsNetworkOrUncPath(filePath) ||
            StructuredCompletionService.IsExcludedSensitivePath(filePath))
            return false;

        try
        {
            string fullRoot = Path.GetFullPath(rootDirectory);
            string fullFile = Path.GetFullPath(filePath);
            string normRoot = PathNormalizer.NormalizeForCompare(fullRoot);
            string normFile = PathNormalizer.NormalizeForCompare(fullFile);

            if (!normFile.StartsWith(normRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return false;

            if (StructuredCompletionService.HasReparsePointInPath(fullRoot))
                return false;

            string? parentDir = Path.GetDirectoryName(fullFile);
            if (string.IsNullOrWhiteSpace(parentDir) || StructuredCompletionService.HasReparsePointInPath(parentDir))
                return false;

            var fi = new FileInfo(fullFile);
            if (!fi.Exists || (fi.Attributes & FileAttributes.ReparsePoint) != 0)
                return false;

            using var fs = new FileStream(fullFile, FileMode.Open, FileAccess.Read, FileShare.Read);

            // Phase 3.1 Sec 15: Verify the ACTUAL opened OS handle resolves inside the canonical root
            // and was not redirected through a symlink, junction, mount point, or TOCTOU swap.
            if (OperatingSystem.IsWindows())
            {
                if (!TryResolveCanonicalHandlePath(fs.SafeFileHandle, out string finalHandlePath))
                    return false;

                if (WorkspaceFactsCache.IsNetworkOrUncPath(finalHandlePath) ||
                    StructuredCompletionService.IsExcludedSensitivePath(finalHandlePath))
                    return false;

                string normFinal = PathNormalizer.NormalizeForCompare(finalHandlePath);
                if (!normFinal.StartsWith(normRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return false;

                if (!string.Equals(normFinal, normFile, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            if (fs.Length <= 0 || fs.Length > maxBytes)
                return false;

            // Post-open TOCTOU guard: re-verify the path has not become a reparse point.
            if ((File.GetAttributes(fullFile) & FileAttributes.ReparsePoint) != 0)
                return false;

            int cap = (int)Math.Min(maxBytes, int.MaxValue - 1);
            int initialLen = (int)Math.Min(fs.Length, cap);
            using var ms = new MemoryStream(initialLen);
            byte[] chunk = new byte[Math.Min(8192, cap + 1)];
            long totalRead = 0;
            while (true)
            {
                int n = fs.Read(chunk, 0, chunk.Length);
                if (n <= 0)
                    break;
                totalRead += n;
                if (totalRead > maxBytes)
                    return false;
                ms.Write(chunk, 0, n);
            }

            if (totalRead <= 0)
                return false;

            bytes = ms.ToArray();
            return true;
        }
        catch
        {
            bytes = null;
            return false;
        }
    }

    public static bool TryReadContainedManifestText(
        string rootDirectory,
        string filePath,
        long maxBytes,
        out string? text)
    {
        text = null;
        if (!TryReadContainedManifestBytes(rootDirectory, filePath, maxBytes, out byte[]? bytes) || bytes is null)
            return false;

        text = System.Text.Encoding.UTF8.GetString(bytes);
        return true;
    }

    private static int ParsePackageJson(
        string rootDir,
        string pkgPath,
        CompletionShellKind shell,
        List<ProjectDiscoveredCapability> capabilities,
        List<string> npmWorkspaces)
    {
        int rejected = 0;
        try
        {
            if (!TryReadContainedManifestBytes(rootDir, pkgPath, MaxManifestBytes, out byte[]? bytes) || bytes is null)
                return 0;

            using var ms = new MemoryStream(bytes, writable: false);
            using JsonDocument doc = JsonDocument.Parse(ms);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return 0;

            if (doc.RootElement.TryGetProperty("scripts", out JsonElement scripts) && scripts.ValueKind == JsonValueKind.Object)
            {
                int count = 0;
                foreach (JsonProperty prop in scripts.EnumerateObject())
                {
                    if (count >= MaxEntriesPerManifest) break;
                    if (!TryFormatSafeManifestActionArgument(prop.Name, shell, out string safeName, out string safeArg, out _))
                    {
                        rejected++;
                        continue;
                    }
                    capabilities.Add(new ProjectDiscoveredCapability(
                        Ecosystem: "node",
                        RunnerTool: "npm",
                        ActionName: safeName,
                        FullCommandTemplate: $"npm run {safeArg}",
                        SourceManifestFile: "package.json",
                        Provenance: UnifiedKnowledgeProvenance.ProjectDerived));
                    count++;
                }
            }

            if (doc.RootElement.TryGetProperty("workspaces", out JsonElement ws))
            {
                if (ws.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in ws.EnumerateArray().Take(MaxEntriesPerManifest))
                    {
                        if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                            npmWorkspaces.Add(item.GetString()!.Trim());
                    }
                }
                else if (ws.ValueKind == JsonValueKind.Object &&
                         ws.TryGetProperty("packages", out JsonElement pkgs) &&
                         pkgs.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in pkgs.EnumerateArray().Take(MaxEntriesPerManifest))
                    {
                        if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                            npmWorkspaces.Add(item.GetString()!.Trim());
                    }
                }
            }
        }
        catch
        {
            // Ignore malformed package.json safely
        }
        return rejected;
    }

    private static int ParsePyprojectToml(
        string rootDir,
        string pyProjPath,
        CompletionShellKind shell,
        List<ProjectDiscoveredCapability> capabilities,
        List<string> pythonEntries)
    {
        int rejected = 0;
        try
        {
            if (!TryReadContainedManifestText(rootDir, pyProjPath, MaxManifestBytes, out string? content) || content is null)
                return 0;

            string currentSection = string.Empty;
            int count = 0;
            using var reader = new StringReader(content);
            int lineNum = 0;
            while (lineNum < 512 && reader.ReadLine() is string rawLine)
            {
                lineNum++;
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
                    continue;

                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    currentSection = line.Trim('[', ']').Trim().ToLowerInvariant();
                    continue;
                }

                if (currentSection is "project.scripts" or "tool.poetry.scripts")
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string rawEntryName = line[..eq].Trim().Trim('"', '\'');
                    if (count >= MaxEntriesPerManifest)
                        break;
                    if (!TryFormatSafeManifestActionArgument(rawEntryName, shell, out string safeEntry, out string safeArg, out _))
                    {
                        rejected++;
                        continue;
                    }

                    pythonEntries.Add(safeEntry);
                    capabilities.Add(new ProjectDiscoveredCapability(
                        Ecosystem: "python",
                        RunnerTool: "python",
                        ActionName: safeEntry,
                        FullCommandTemplate: safeArg,
                        SourceManifestFile: "pyproject.toml",
                        Provenance: UnifiedKnowledgeProvenance.ProjectDerived));
                    count++;
                }
            }
        }
        catch
        {
            // Ignore unreadable/malformed pyproject.toml
        }
        return rejected;
    }

    private static void ParseDotnetMetadata(
        string directory,
        List<ProjectDiscoveredCapability> capabilities,
        List<string> dotnetProjects,
        List<string> ecosystems)
    {
        try
        {
            List<string> files = Directory.EnumerateFiles(directory)
                .Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
                            f.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ||
                            f.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .Take(16)
                .ToList();

            if (files.Count == 0)
                return;

            ecosystems.Add("dotnet");
            var xmlSettings = new System.Xml.XmlReaderSettings
            {
                DtdProcessing = System.Xml.DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersFromEntities = 1024,
                MaxCharactersInDocument = MaxManifestBytes
            };
            foreach (string f in files)
            {
                string fileName = Path.GetFileName(f);
                dotnetProjects.Add(fileName);
                if (f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    var info = new FileInfo(f);
                    if (info.Exists && info.Length <= MaxManifestBytes)
                    {
                        try
                        {
                            using var reader = System.Xml.XmlReader.Create(f, xmlSettings);
                            XDocument xdoc = XDocument.Load(reader);
                            string? tfm = xdoc.Descendants("TargetFramework").FirstOrDefault()?.Value?.Trim();
                            if (!string.IsNullOrWhiteSpace(tfm))
                                dotnetProjects[^1] = $"{fileName} ({tfm})";
                        }
                        catch
                        {
                            // Keep filename metadata only
                        }
                    }
                }
            }

            capabilities.Add(new ProjectDiscoveredCapability("dotnet", "dotnet", "build", "dotnet build", Path.GetFileName(files[0])));
            capabilities.Add(new ProjectDiscoveredCapability("dotnet", "dotnet", "test", "dotnet test", Path.GetFileName(files[0])));
        }
        catch
        {
            // Ignore inaccessible directory
        }
    }

    private static void AppendFileStamp(StringBuilder sb, string fullPath)
    {
        try
        {
            var info = new FileInfo(fullPath);
            if (info.Exists)
            {
                sb.Append(info.Name.ToLowerInvariant())
                  .Append('|')
                  .Append(info.Length)
                  .Append('|')
                  .Append(info.LastWriteTimeUtc.Ticks)
                  .Append(';');
            }
        }
        catch
        {
            // Ignore unreadable file
        }
    }
}

public enum IntelligenceSnapshotStatus
{
    Ready,
    Initializing,
    Refreshing,
    Stale,
    Unavailable
}

public enum PreparedSnapshotReadinessStage
{
    None = 0,
    ProviderReady = 1,
    ComponentReady = 2,
    WorkspaceEnriched = 3
}

/// <summary>
/// Prepared immutable completion snapshot separating shared provider capability knowledge,
/// session-specific executable availability, project/component manifest knowledge, and generation (Section 8).
/// </summary>
public sealed record PreparedCompletionSnapshot(
    string SessionId,
    long ContextGeneration,
    IntelligenceSnapshotStatus Status,
    IReadOnlyDictionary<string, CommandToolSpec> ProviderCapabilities,
    IReadOnlyDictionary<string, ProviderAvailabilityState> SessionExecutableAvailability,
    ProjectManifestSnapshot ProjectManifest,
    DateTimeOffset CapturedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    DiscoveredComponentDescriptor? ActiveComponent = null,
    SessionDevelopmentServiceSnapshot? DevelopmentServices = null,
    PreparedSnapshotReadinessStage ReadinessStage = PreparedSnapshotReadinessStage.WorkspaceEnriched)
{
    public bool IsFreshFor(long expectedGeneration, DateTimeOffset nowUtc)
        => Status == IntelligenceSnapshotStatus.Ready &&
           ContextGeneration == expectedGeneration &&
           nowUtc < ExpiresAtUtc;
}

/// <summary>
/// Minimum multi-runtime context contract keeping workspace, repository, component, project, file,
/// CWD, runtime binding, dev service, and verification scope distinct without duplicating engines (Section 12 / Phase 2.1).
/// </summary>
public sealed record MultiRuntimeContextEnvelope(
    string? WorkspaceRoot,
    string? ComponentRoot,
    string? AssignedProjectId,
    string? AssignedProjectRoot,
    string? SelectedFile,
    string? TerminalCwd,
    SessionRuntimeBinding RuntimeBinding,
    string? DevelopmentService,
    string? VerificationScope,
    string? RepositoryRoot = null,
    DiscoveredComponentDescriptor? ActiveComponent = null,
    string? ComponentBadgeLabel = null,
    string? ComponentDiscoveryStatus = null,
    SessionDevelopmentServiceSnapshot? DevelopmentServices = null);

/// <summary>
/// Minimal user-facing intelligence status (Ready / Refreshing / Unavailable) with
/// technical provenance tucked under Details (Section 15).
/// </summary>
public sealed record IntelligenceStatusSummary(
    string StatusLabel,
    IReadOnlyList<string> DetailLines);
