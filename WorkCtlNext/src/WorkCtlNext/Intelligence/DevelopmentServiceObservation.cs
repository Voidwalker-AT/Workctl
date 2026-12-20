using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using WorkCtlNext.Core;

namespace WorkCtlNext.Intelligence;

/// <summary>
/// Phase 4A development service lifecycle states.
/// Responding is explicitly RESERVED for Phase 4B+ and MUST NEVER be entered in Phase 4A
/// because Phase 4A sends zero HTTP/HTTPS requests.
/// </summary>
public enum DevServiceLifecycleState
{
    Unknown = 0,
    Starting = 1,
    Running = 2,
    Responding = 3, // Reserved for Phase 4B+; NEVER entered in Phase 4A
    Failed = 4,
    Stopped = 5
}

public enum DevServiceOwnershipConfidence
{
    Unowned = 0,
    Ambiguous = 1,
    Detached = 2,
    SessionProcessOwned = 3,
    VerifiedSessionAndEndpoint = 4
}

public enum DevServiceEndpointOrigin
{
    DeclaredStatic = 0,
    ObservedListeningTcp = 1
}

/// <summary>
/// Immutable process identity key pairing PID with creation timestamp so PID reuse
/// NEVER silently aliases an old service to a different process.
/// </summary>
public sealed record ProcessIdentityKey(
    int Pid,
    long CreationTimeUtcTicks,
    string ProcessName,
    string? ExecutablePath,
    int ParentPid)
{
    public bool MatchesIdentity(ProcessIdentityKey? other)
        => other is not null &&
           Pid == other.Pid &&
           CreationTimeUtcTicks > 0 &&
           other.CreationTimeUtcTicks > 0 &&
           CreationTimeUtcTicks == other.CreationTimeUtcTicks;
}

/// <summary>
/// Static declared endpoint hint parsed safely without executing JS/Python or reading .env secrets.
/// Declared hints are NEVER equated with live running endpoints.
/// </summary>
public sealed record DeclaredServiceEndpointHint(
    string ServiceName,
    string SourceFile,
    string ComponentRoot,
    int? DeclaredPort,
    string? DeclaredHost,
    string Ecosystem,
    string? CommandHint,
    bool IsUnresolved = false,
    string? UnresolvedReason = null)
{
    public DevServiceEndpointOrigin Origin => DevServiceEndpointOrigin.DeclaredStatic;
    public bool IsLiveEndpointVerified => false;
}

/// <summary>
/// Explicit HTTP evidence provenance classification (Phase 4B.1).
/// Never promotes TCP socket observation to HTTP response evidence.
/// </summary>
public enum HttpEvidenceKind
{
    TcpListenerObserved = 0,
    HttpDeclared = 1,
    HttpInferred = 2,
    HttpResponseObserved = 3
}

/// <summary>
/// Read-only observed listening TCP socket owned by a verified process identity.
/// Never classifies arbitrary TCP sockets as HTTP APIs and never sends network requests.
/// </summary>
public sealed record ObservedServiceEndpoint(
    string LocalAddress,
    int LocalPort,
    string AddressFamily,
    string BindScope,
    int OwningPid,
    long OwningProcessCreationUtcTicks,
    DateTimeOffset ObservedAtUtc,
    bool IsStale = false,
    string ProtocolNote = "tcp-listener-unverified-protocol",
    HttpEvidenceKind HttpEvidence = HttpEvidenceKind.TcpListenerObserved,
    string Transport = "tcp",
    bool WildcardLoopbackVerified = false)
{
    public DevServiceEndpointOrigin Origin => DevServiceEndpointOrigin.ObservedListeningTcp;
}

/// <summary>
/// Immutable observed development service record owned by a WorkCtl terminal session.
/// Read-only observation only: provides zero start/stop/restart or termination controls.
/// </summary>
public sealed record ObservedDevelopmentService(
    string ServiceKey,
    string DisplayName,
    string SessionId,
    string? PaneId,
    string? WorkspaceId,
    string? ComponentId,
    string? ComponentRoot,
    ComponentRoleKind ComponentRole,
    DevServiceLifecycleState LifecycleState,
    DevServiceOwnershipConfidence OwnershipConfidence,
    ProcessIdentityKey? OwningProcess,
    IReadOnlyList<ProcessIdentityKey> ProcessTree,
    IReadOnlyList<ObservedServiceEndpoint> ObservedEndpoints,
    IReadOnlyList<DeclaredServiceEndpointHint> DeclaredHints,
    int? LastExitCode,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset LastObservedAtUtc,
    DateTimeOffset? StoppedAtUtc,
    string StatusSummary);

public sealed record SessionDevelopmentServiceSnapshot(
    string SessionId,
    long ContextGeneration,
    string? ComponentRoot,
    IReadOnlyList<ObservedDevelopmentService> Services,
    IReadOnlyList<DeclaredServiceEndpointHint> DeclaredHints,
    DateTimeOffset ObservedAtUtc,
    bool HasAmbiguousOwnership,
    bool HasStaleEndpoints,
    bool FromCoalescedCache = false,
    bool ObservationUnavailable = false,
    string? ObservationError = null)
{
    public static SessionDevelopmentServiceSnapshot Empty(string sessionId, long generation = 0, string? componentRoot = null)
        => new(sessionId, generation, componentRoot, [], [], DateTimeOffset.MinValue, false, false, false, false, null);
}

public sealed record SessionProcessObservationInput(
    string SessionId,
    string? PaneId,
    string? WorkspaceId,
    long ContextGeneration,
    string? ActiveComponentId,
    string? ActiveComponentRoot,
    ComponentRoleKind ActiveComponentRole,
    int LauncherPid,
    long LauncherCreationTimeUtcTicks,
    int? ShellPid,
    long ShellCreationTimeUtcTicks,
    bool SessionExited,
    IReadOnlyList<DeclaredServiceEndpointHint> DeclaredHints,
    IReadOnlyList<ProcessIdentityKey> ProcessSnapshot,
    IReadOnlyList<ListeningTcpEndpointSnapshot> ListeningEndpoints,
    SessionDevelopmentServiceSnapshot? PreviousSnapshot,
    DateTimeOffset NowUtc,
    IReadOnlyDictionary<int, int>? KnownExitCodes = null,
    IReadOnlySet<(int Pid, long CreatedTicks)>? OtherSessionOwnedProcesses = null,
    bool ObservationUnavailable = false,
    string? ObservationError = null);

/// <summary>
/// Safe, bounded, zero-execution static readers for declared development service endpoints.
/// Strictly skips .env* and sensitive files, enforces 128 KB byte cap and reparse-point safety.
/// </summary>
public static class DeclaredDevEndpointScanner
{
    private const long MaxFileBytes = 128 * 1024;
    private const int MaxHintsPerComponent = 16;

    private static readonly Regex PortFlagRegex = new(@"(?:--port|-p)\s*[=\s]\s*(\d{2,5})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PortEnvRegex = new(@"\bPORT\s*=\s*(\d{2,5})\b", RegexOptions.Compiled);
    private static readonly Regex JsPortPropRegex = new(@"\bport\s*:\s*(\d{2,5})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HostFlagRegex = new(@"(?:--host|-H)\s*[=\s]\s*([A-Za-z0-9\.\-:]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UrlPortRegex = new(@"https?://([A-Za-z0-9\.\-\[\]:]+):(\d{2,5})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex JavaPortRegex = new(@"^\s*server\.port\s*[:=]\s*(\d{2,5})\s*$", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex ComposePortRegex = new(@"^\s*-\s*[""']?(?:([0-9\.]+):)?(\d{2,5}):\d{2,5}[""']?", RegexOptions.Multiline | RegexOptions.Compiled);

    public static IReadOnlyList<DeclaredServiceEndpointHint> ScanComponentDirectory(
        string? componentRoot,
        IReadOnlyList<DeclaredDevServiceSpec>? existingDockerSpecs = null)
    {
        if (string.IsNullOrWhiteSpace(componentRoot) ||
            WorkspaceFactsCache.IsNetworkOrUncPath(componentRoot) ||
            !Directory.Exists(componentRoot) ||
            StructuredCompletionService.HasReparsePointInPath(componentRoot))
        {
            return Array.Empty<DeclaredServiceEndpointHint>();
        }

        var hints = new List<DeclaredServiceEndpointHint>(8);

        ScanPackageJson(componentRoot, hints);
        ScanViteOrNextConfig(componentRoot, hints);
        ScanPyprojectToml(componentRoot, hints);
        ScanDotnetLaunchSettings(componentRoot, hints);
        ScanJavaProperties(componentRoot, hints);
        ScanDockerCompose(componentRoot, existingDockerSpecs, hints);

        return hints.Count <= MaxHintsPerComponent ? hints : hints.Take(MaxHintsPerComponent).ToList();
    }

    private static string? TryReadSafeStaticFile(string path, string? componentRoot = null)
    {
        try
        {
            if (StructuredCompletionService.IsExcludedSensitivePath(path))
                return null;
            string name = Path.GetFileName(path);
            if (name.StartsWith(".env", StringComparison.OrdinalIgnoreCase))
                return null;
            if (!File.Exists(path) || StructuredCompletionService.HasReparsePointInPath(path))
                return null;

            // F1.5: Verify canonical path containment within componentRoot (blocks symlink/junction escape & sibling-prefix collisions).
            if (!string.IsNullOrWhiteSpace(componentRoot))
            {
                string normRoot = PathNormalizer.NormalizeForCompare(componentRoot);
                if (string.IsNullOrEmpty(normRoot))
                    return null;
                if (OperatingSystem.IsWindows())
                {
                    if (!ProjectManifestDiscovery.TryResolveCanonicalPathForFile(path, out string canonicalFile))
                        return null;
                    string normCanonical = PathNormalizer.NormalizeForCompare(canonicalFile);
                    if (string.IsNullOrEmpty(normCanonical) ||
                        (!normCanonical.Equals(normRoot, StringComparison.OrdinalIgnoreCase) &&
                         !normCanonical.StartsWith(normRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                    {
                        return null;
                    }
                }
            }

            var fi = new FileInfo(path);
            if (fi.Length <= 0 || fi.Length > MaxFileBytes)
                return null;
            return File.ReadAllText(path);
        }
        catch
        {
            return null;
        }
    }

    // F1.6: Structured secret redaction covering Bearer tokens, API keys, passwords, connection strings,
    // URL userinfo, query-string credentials, quoted credentials, multiline/Unicode values, and mixed-case field names.
    private static readonly Regex UrlUserInfoRegex = new(
        @"([a-zA-Z][a-zA-Z0-9+\-.]*://)([^/\s:@""']+):([^/\s@""']+)@",
        RegexOptions.Compiled);

    private static readonly Regex QuerySecretRegex = new(
        @"(?i)([?&](?:api[-_]?key|token|access[-_]?token|auth|password|passwd|pwd|secret|key|sig|signature)=)([^&#\s""']+)",
        RegexOptions.Compiled);

    private static readonly Regex ConnectionStringSecretRegex = new(
        @"(?i)((?:password|pwd|accountkey|sharedaccesskey|sas|secret|accesskey)\s*=\s*)(?:""([^""]*)""|'([^']*)'|([^;\r\n""']+))",
        RegexOptions.Compiled);

    private static readonly Regex QuotedOrBareCliSecretRegex = new(
        @"(?i)((?:--?(?:token|password|passwd|pwd|secret|api[-_]?key|auth|authorization|x-api-key)\s*[=:\s]\s*)|(?:(?:authorization|x-api-key)\s*:\s*(?:bearer\s+)?))(?:""([^""]*)""|'([^']*)'|([^\s""']+))",
        RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex BearerOrKnownPrefixRegex = new(
        @"(?i)(Bearer\s+)([^\s""'\r\n]+)|(gh[pousr]_[A-Za-z0-9_]{8,})|(sk-[A-Za-z0-9_\-]{12,})|(AIza[0-9A-Za-z_\-]{20,})",
        RegexOptions.Compiled);

    internal static string RedactServiceText(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;
        string redacted = DiagnosticsRedactor.Redact(text);
        redacted = UrlUserInfoRegex.Replace(redacted, "$1[REDACTED]:[REDACTED]@");
        redacted = QuerySecretRegex.Replace(redacted, "$1[REDACTED]");
        redacted = ConnectionStringSecretRegex.Replace(redacted, "$1[REDACTED]");
        redacted = QuotedOrBareCliSecretRegex.Replace(redacted, "$1[REDACTED]");
        redacted = BearerOrKnownPrefixRegex.Replace(redacted, m =>
            m.Groups[1].Success ? $"{m.Groups[1].Value}[REDACTED]" : "[REDACTED]");
        return redacted;
    }

    private static void ScanPackageJson(string root, List<DeclaredServiceEndpointHint> hints)
    {
        string path = Path.Combine(root, "package.json");
        string? text = TryReadSafeStaticFile(path, root);
        if (text is null) return;

        try
        {
            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("scripts", out JsonElement scripts) || scripts.ValueKind != JsonValueKind.Object)
                return;

            foreach (JsonProperty prop in scripts.EnumerateObject())
            {
                if (hints.Count >= MaxHintsPerComponent) break;
                string scriptName = prop.Name;
                if (scriptName is not ("dev" or "start" or "serve" or "preview" or "dev:api" or "dev:web"))
                    continue;
                string? cmd = prop.Value.GetString();
                if (string.IsNullOrWhiteSpace(cmd)) continue;

                int? port = ExtractPort(cmd);
                string? host = ExtractHost(cmd);
                string sanitized = RedactServiceText(cmd);
                hints.Add(new DeclaredServiceEndpointHint(
                    ServiceName: $"npm:{scriptName}",
                    SourceFile: "package.json",
                    ComponentRoot: root,
                    DeclaredPort: port,
                    DeclaredHost: host,
                    Ecosystem: "node",
                    CommandHint: sanitized));
            }
        }
        catch { }
    }

    private static void ScanViteOrNextConfig(string root, List<DeclaredServiceEndpointHint> hints)
    {
        string[] candidates = ["vite.config.ts", "vite.config.js", "vite.config.mjs", "next.config.mjs", "next.config.js", "next.config.ts"];
        foreach (string file in candidates)
        {
            if (hints.Count >= MaxHintsPerComponent) break;
            string path = Path.Combine(root, file);
            string? text = TryReadSafeStaticFile(path, root);
            if (text is null) continue;

            Match m = JsPortPropRegex.Match(text);
            if (m.Success && int.TryParse(m.Groups[1].Value, out int port) && IsValidPort(port))
            {
                string svc = file.StartsWith("vite", StringComparison.OrdinalIgnoreCase) ? "vite" : "next";
                hints.Add(new DeclaredServiceEndpointHint(svc, file, root, port, null, "node", null));
            }
        }
    }

    private static void ScanPyprojectToml(string root, List<DeclaredServiceEndpointHint> hints)
    {
        string path = Path.Combine(root, "pyproject.toml");
        string? text = TryReadSafeStaticFile(path, root);
        if (text is null) return;

        Match m = PortFlagRegex.Match(text);
        if (m.Success && int.TryParse(m.Groups[1].Value, out int port) && IsValidPort(port))
        {
            hints.Add(new DeclaredServiceEndpointHint("python-service", "pyproject.toml", root, port, ExtractHost(text), "python", null));
        }
    }

    private static void ScanDotnetLaunchSettings(string root, List<DeclaredServiceEndpointHint> hints)
    {
        string path = Path.Combine(root, "Properties", "launchSettings.json");
        string? text = TryReadSafeStaticFile(path, root);
        if (text is null) return;

        try
        {
            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("profiles", out JsonElement profiles) || profiles.ValueKind != JsonValueKind.Object)
                return;

            foreach (JsonProperty profile in profiles.EnumerateObject())
            {
                if (hints.Count >= MaxHintsPerComponent) break;
                if (profile.Value.ValueKind != JsonValueKind.Object) continue;
                if (!profile.Value.TryGetProperty("applicationUrl", out JsonElement urlElem)) continue;
                string? appUrls = urlElem.GetString();
                if (string.IsNullOrWhiteSpace(appUrls)) continue;

                foreach (Match m in UrlPortRegex.Matches(appUrls))
                {
                    if (hints.Count >= MaxHintsPerComponent) break;
                    if (int.TryParse(m.Groups[2].Value, out int port) && IsValidPort(port))
                    {
                        hints.Add(new DeclaredServiceEndpointHint(
                            ServiceName: $"dotnet:{profile.Name}",
                            SourceFile: Path.Combine("Properties", "launchSettings.json"),
                            ComponentRoot: root,
                            DeclaredPort: port,
                            DeclaredHost: m.Groups[1].Value,
                            Ecosystem: "dotnet",
                            CommandHint: null));
                    }
                }
            }
        }
        catch { }
    }

    private static void ScanJavaProperties(string root, List<DeclaredServiceEndpointHint> hints)
    {
        string[] candidates =
        [
            Path.Combine("src", "main", "resources", "application.properties"),
            Path.Combine("src", "main", "resources", "application.yml"),
            "application.properties"
        ];

        foreach (string rel in candidates)
        {
            if (hints.Count >= MaxHintsPerComponent) break;
            string? text = TryReadSafeStaticFile(Path.Combine(root, rel));
            if (text is null) continue;

            Match m = JavaPortRegex.Match(text);
            if (m.Success && int.TryParse(m.Groups[1].Value, out int port) && IsValidPort(port))
            {
                hints.Add(new DeclaredServiceEndpointHint("java-service", rel, root, port, null, "java", null));
            }
        }
    }

    private static void ScanDockerCompose(
        string root,
        IReadOnlyList<DeclaredDevServiceSpec>? existingSpecs,
        List<DeclaredServiceEndpointHint> hints)
    {
        if (existingSpecs is { Count: > 0 })
        {
            foreach (var spec in existingSpecs)
            {
                if (hints.Count >= MaxHintsPerComponent) break;
                foreach (string portSpec in spec.DeclaredPorts)
                {
                    int? port = ParseComposeHostPort(portSpec);
                    hints.Add(new DeclaredServiceEndpointHint(
                        ServiceName: $"compose:{spec.ServiceName}",
                        SourceFile: spec.SourceFile,
                        ComponentRoot: root,
                        DeclaredPort: port,
                        DeclaredHost: null,
                        Ecosystem: "docker",
                        CommandHint: null));
                }
            }
            return;
        }

        string[] files = ["compose.yml", "compose.yaml", "docker-compose.yml", "docker-compose.yaml"];
        foreach (string f in files)
        {
            if (hints.Count >= MaxHintsPerComponent) break;
            string? text = TryReadSafeStaticFile(Path.Combine(root, f), root);
            if (text is null) continue;
            ParseStaticComposeYaml(f, root, text, hints);
        }
    }

    private static void ParseStaticComposeYaml(
        string fileName,
        string root,
        string text,
        List<DeclaredServiceEndpointHint> hints)
    {
        // Lightweight, zero-execution static line parser for Compose services & ports.
        // Never executes Docker Compose, never follows external include/extends paths, never reads .env.
        bool inServices = false;
        int servicesIndent = -1;
        string? currentService = null;
        int currentServiceIndent = -1;
        bool inPorts = false;
        int portsIndent = -1;

        foreach (string rawLine in text.Split('\n'))
        {
            if (hints.Count >= MaxHintsPerComponent) break;
            string line = rawLine.TrimEnd('\r');
            string trimmed = line.Trim();
            if (string.IsNullOrWhiteSpace(trimmed) || trimmed.StartsWith('#'))
                continue;

            int indent = 0;
            while (indent < line.Length && line[indent] == ' ')
                indent++;

            // Top-level sections
            if (indent == 0 && trimmed.EndsWith(':'))
            {
                string key = trimmed[..^1].Trim();
                inServices = key.Equals("services", StringComparison.OrdinalIgnoreCase);
                servicesIndent = inServices ? indent : -1;
                currentService = null;
                inPorts = false;
                continue;
            }

            if (!inServices)
                continue;

            if (indent <= servicesIndent)
            {
                inServices = false;
                currentService = null;
                inPorts = false;
                continue;
            }

            // Direct child under services: -> service name
            if ((currentService is null || indent <= currentServiceIndent) &&
                !trimmed.StartsWith('-') && trimmed.EndsWith(':'))
            {
                string svcName = trimmed[..^1].Trim().Trim('"', '\'');
                if (!string.IsNullOrWhiteSpace(svcName))
                {
                    currentService = svcName;
                    currentServiceIndent = indent;
                    inPorts = false;
                }
                continue;
            }

            if (currentService is null)
                continue;

            if (trimmed.Equals("ports:", StringComparison.OrdinalIgnoreCase))
            {
                inPorts = true;
                portsIndent = indent;
                continue;
            }

            if (inPorts)
            {
                if (indent <= portsIndent && !trimmed.StartsWith('-'))
                {
                    inPorts = false;
                    continue;
                }

                if (trimmed.StartsWith('-'))
                {
                    string spec = trimmed[1..].Trim().Trim('"', '\'');
                    int hashIdx = spec.IndexOf('#');
                    if (hashIdx >= 0) spec = spec[..hashIdx].Trim().Trim('"', '\'');
                    if (string.IsNullOrWhiteSpace(spec))
                        continue;

                    // Explicit unresolved environment-variable port expression (never interpolate .env)
                    if (spec.Contains("${", StringComparison.Ordinal) || spec.Contains('$'))
                    {
                        hints.Add(new DeclaredServiceEndpointHint(
                            ServiceName: $"compose:{currentService}",
                            SourceFile: fileName,
                            ComponentRoot: root,
                            DeclaredPort: null,
                            DeclaredHost: null,
                            Ecosystem: "docker",
                            CommandHint: null,
                            IsUnresolved: true,
                            UnresolvedReason: "environment_variable_port_expression"));
                        continue;
                    }

                    Match m = ComposePortRegex.Match(line);
                    if (m.Success && int.TryParse(m.Groups[2].Value, out int port) && IsValidPort(port))
                    {
                        hints.Add(new DeclaredServiceEndpointHint(
                            ServiceName: $"compose:{currentService}",
                            SourceFile: fileName,
                            ComponentRoot: root,
                            DeclaredPort: port,
                            DeclaredHost: string.IsNullOrWhiteSpace(m.Groups[1].Value) ? null : m.Groups[1].Value,
                            Ecosystem: "docker",
                            CommandHint: null));
                    }
                    else
                    {
                        hints.Add(new DeclaredServiceEndpointHint(
                            ServiceName: $"compose:{currentService}",
                            SourceFile: fileName,
                            ComponentRoot: root,
                            DeclaredPort: null,
                            DeclaredHost: null,
                            Ecosystem: "docker",
                            CommandHint: null,
                            IsUnresolved: true,
                            UnresolvedReason: "unparsed_or_unsupported_port_syntax"));
                    }
                }
            }
        }
    }

    private static int? ParseComposeHostPort(string spec)
    {
        string[] parts = spec.Trim().Trim('"', '\'').Split(':');
        if (parts.Length >= 2 && int.TryParse(parts[^2], out int hostPort) && IsValidPort(hostPort))
            return hostPort;
        if (parts.Length == 1 && int.TryParse(parts[0], out int singlePort) && IsValidPort(singlePort))
            return singlePort;
        return null;
    }

    private static int? ExtractPort(string text)
    {
        Match m = PortFlagRegex.Match(text);
        if (m.Success && int.TryParse(m.Groups[1].Value, out int p1) && IsValidPort(p1))
            return p1;
        Match m2 = PortEnvRegex.Match(text);
        if (m2.Success && int.TryParse(m2.Groups[1].Value, out int p2) && IsValidPort(p2))
            return p2;
        return null;
    }

    private static string? ExtractHost(string text)
    {
        Match m = HostFlagRegex.Match(text);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static bool IsValidPort(int port) => port >= 1 && port <= 65535;
}

/// <summary>
/// Pure deterministic development service process-tree & endpoint ownership state machine (Phase 4A).
/// Zero I/O, zero subprocesses, zero HTTP requests; safe for 1,000-seed property testing and production use.
/// </summary>
public static class DevelopmentServiceStateMachine
{
    public const int MaxServicesPerSession = 16;
    public const int MaxEndpointsPerService = 16;

    private static readonly HashSet<string> IgnoredInfrastructureNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "conhost", "conhost.exe", "openconsole", "openconsole.exe", "csrss", "csrss.exe"
    };

    private static readonly HashSet<string> ShellWrapperNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "pwsh", "pwsh.exe", "powershell", "powershell.exe", "cmd", "cmd.exe", "bash", "bash.exe", "sh", "sh.exe"
    };

    public static SessionDevelopmentServiceSnapshot Evaluate(SessionProcessObservationInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var procByPid = new Dictionary<int, ProcessIdentityKey>(input.ProcessSnapshot.Count);
        var childrenByParent = new Dictionary<int, List<ProcessIdentityKey>>();
        foreach (ProcessIdentityKey p in input.ProcessSnapshot)
        {
            if (p.Pid <= 4) continue;
            procByPid[p.Pid] = p;
            if (!childrenByParent.TryGetValue(p.ParentPid, out var list))
            {
                list = new List<ProcessIdentityKey>(4);
                childrenByParent[p.ParentPid] = list;
            }
            list.Add(p);
        }

        // Index listening endpoints by owning PID
        var listenersByPid = new Dictionary<int, List<ListeningTcpEndpointSnapshot>>();
        foreach (var ep in input.ListeningEndpoints)
        {
            if (ep.OwningPid <= 4) continue;
            if (!listenersByPid.TryGetValue(ep.OwningPid, out var epList))
            {
                epList = new List<ListeningTcpEndpointSnapshot>(4);
                listenersByPid[ep.OwningPid] = epList;
            }
            epList.Add(ep);
        }

        // Collect all live descendant processes rooted at this session's verified launcher/shell PID+creation identity.
        // F1.3 Fail-closed: CreationTimeUtcTicks MUST be > 0 on BOTH expected root and live OS process!
        var sessionDescendants = new Dictionary<int, ProcessIdentityKey>();
        var rootPids = new List<int>(2);
        if (!input.SessionExited)
        {
            if (input.LauncherPid > 4 &&
                input.LauncherCreationTimeUtcTicks > 0 &&
                procByPid.TryGetValue(input.LauncherPid, out var launcherProc) &&
                launcherProc.CreationTimeUtcTicks > 0 &&
                launcherProc.CreationTimeUtcTicks == input.LauncherCreationTimeUtcTicks)
            {
                rootPids.Add(input.LauncherPid);
            }
            if (input.ShellPid is int spid && spid > 4 &&
                input.ShellCreationTimeUtcTicks > 0 &&
                procByPid.TryGetValue(spid, out var shellProc) &&
                shellProc.CreationTimeUtcTicks > 0 &&
                shellProc.CreationTimeUtcTicks == input.ShellCreationTimeUtcTicks)
            {
                if (!rootPids.Contains(spid))
                    rootPids.Add(spid);
            }
        }

        // If native TCP/OS observation failed, never fabricate an empty successful table or mark live services Stopped.
        if (input.ObservationUnavailable)
        {
            var prevList = input.PreviousSnapshot?.Services ?? Array.Empty<ObservedDevelopmentService>();
            var degraded = new List<ObservedDevelopmentService>(Math.Min(MaxServicesPerSession, prevList.Count));
            bool anyStale = false;
            foreach (var prev in prevList)
            {
                if (degraded.Count >= MaxServicesPerSession) break;
                if (prev.LifecycleState is DevServiceLifecycleState.Stopped or DevServiceLifecycleState.Failed)
                {
                    degraded.Add(prev);
                    continue;
                }
                var staleEps = prev.ObservedEndpoints.Select(e => e with { IsStale = true }).ToList();
                if (staleEps.Count > 0) anyStale = true;
                degraded.Add(prev with
                {
                    LifecycleState = DevServiceLifecycleState.Unknown,
                    OwnershipConfidence = DevServiceOwnershipConfidence.Ambiguous,
                    ObservedEndpoints = staleEps,
                    LastObservedAtUtc = input.NowUtc,
                    StatusSummary = DiagnosticsRedactor.Redact($"{prev.DisplayName}: Observation unavailable ({input.ObservationError ?? "native_error"}).")
                });
            }

            return new SessionDevelopmentServiceSnapshot(
                SessionId: input.SessionId,
                ContextGeneration: input.ContextGeneration,
                ComponentRoot: input.ActiveComponentRoot,
                Services: degraded,
                DeclaredHints: input.DeclaredHints,
                ObservedAtUtc: input.NowUtc,
                HasAmbiguousOwnership: true,
                HasStaleEndpoints: anyStale,
                FromCoalescedCache: false,
                ObservationUnavailable: true,
                ObservationError: input.ObservationError ?? "observation_unavailable");
        }

        var queue = new Queue<int>(rootPids);
        var visited = new HashSet<int>(rootPids);
        while (queue.Count > 0)
        {
            int cur = queue.Dequeue();
            procByPid.TryGetValue(cur, out var parentProc);
            if (!childrenByParent.TryGetValue(cur, out var kids))
                continue;
            foreach (ProcessIdentityKey kid in kids)
            {
                if (!visited.Add(kid.Pid))
                    continue;
                if (IgnoredInfrastructureNames.Contains(kid.ProcessName))
                    continue;
                // F1.3 P07: Guard against parent PID reuse — a child cannot have been created BEFORE its verified parent.
                if (parentProc is { CreationTimeUtcTicks: > 0 } &&
                    kid.CreationTimeUtcTicks > 0 &&
                    kid.CreationTimeUtcTicks < parentProc.CreationTimeUtcTicks)
                {
                    continue;
                }
                sessionDescendants[kid.Pid] = kid;
                queue.Enqueue(kid.Pid);
            }
        }

        // Identify top-level service roots within this session's descendants:
        // direct children of root shell/launcher (excluding the interactive shell itself) or wrapper descendants that own listeners.
        var rootSet = new HashSet<int>(rootPids);
        var serviceRoots = new List<ProcessIdentityKey>();
        foreach (ProcessIdentityKey proc in sessionDescendants.Values)
        {
            if (rootSet.Contains(proc.Pid))
                continue;
            if (rootSet.Contains(proc.ParentPid))
            {
                serviceRoots.Add(proc);
            }
        }

        // Map previous tracked services strictly by verified process-tree identity (Pid, CreationTimeUtcTicks).
        // Phase 4B.1: NEVER use port equality alone to establish service continuity!
        var prevServices = input.PreviousSnapshot?.Services ?? Array.Empty<ObservedDevelopmentService>();
        var prevByProcessId = new Dictionary<(int Pid, long Created), ObservedDevelopmentService>();
        var prevByTreeMemberId = new Dictionary<(int Pid, long Created), ObservedDevelopmentService>();
        foreach (var prev in prevServices)
        {
            if (prev.OwningProcess is { CreationTimeUtcTicks: > 0 } op)
                prevByProcessId[(op.Pid, op.CreationTimeUtcTicks)] = prev;
            foreach (var member in prev.ProcessTree)
            {
                if (member.CreationTimeUtcTicks > 0 && !prevByTreeMemberId.ContainsKey((member.Pid, member.CreationTimeUtcTicks)))
                    prevByTreeMemberId[(member.Pid, member.CreationTimeUtcTicks)] = prev;
            }
        }

        var results = new List<ObservedDevelopmentService>(Math.Min(MaxServicesPerSession, serviceRoots.Count + prevServices.Count));
        var matchedPrevKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasAmbiguous = false;
        bool hasStale = false;

        foreach (ProcessIdentityKey rootProc in serviceRoots.OrderBy(p => p.Pid))
        {
            if (results.Count >= MaxServicesPerSession)
                break;

            // Gather full subtree of this service root (handles npm.cmd -> node -> vite, uv -> python -> uvicorn, dotnet -> app)
            var subtree = CollectSubtree(rootProc, childrenByParent, sessionDescendants);

            // Check for cross-session ownership conflict (ambiguity)
            bool crossSessionConflict = false;
            if (input.OtherSessionOwnedProcesses is { Count: > 0 })
            {
                foreach (var p in subtree)
                {
                    if (input.OtherSessionOwnedProcesses.Contains((p.Pid, p.CreationTimeUtcTicks)))
                    {
                        crossSessionConflict = true;
                        break;
                    }
                }
            }

            // Collect live listening TCP endpoints owned by ANY verified process in this subtree (F1.3 fail-closed: CreationTimeUtcTicks > 0 required)
            var liveEndpoints = new List<ObservedServiceEndpoint>();
            bool hasUnverifiedEndpointOwner = false;
            ProcessIdentityKey primaryProcess = SelectPrimaryServiceProcess(rootProc, subtree, listenersByPid);
            foreach (ProcessIdentityKey p in subtree)
            {
                if (!listenersByPid.TryGetValue(p.Pid, out var eps))
                    continue;
                if (p.CreationTimeUtcTicks <= 0)
                {
                    hasUnverifiedEndpointOwner = true;
                    continue;
                }
                foreach (var ep in eps)
                {
                    if (liveEndpoints.Count >= MaxEndpointsPerService) break;
                    bool wildcardVerified = IsWildcardLoopbackUnshadowed(ep, p.Pid, input.ListeningEndpoints);
                    liveEndpoints.Add(new ObservedServiceEndpoint(
                        LocalAddress: ep.LocalAddress,
                        LocalPort: ep.LocalPort,
                        AddressFamily: ep.AddressFamily,
                        BindScope: ep.BindScope,
                        OwningPid: p.Pid,
                        OwningProcessCreationUtcTicks: p.CreationTimeUtcTicks,
                        ObservedAtUtc: input.NowUtc,
                        IsStale: false,
                        WildcardLoopbackVerified: wildcardVerified));
                }
            }

            // Preserve original ComponentRoot ONLY for verified process-tree continuity
            // (CWD change or project switch NEVER reassigns a running service; port equality alone NEVER establishes continuity).
            ObservedDevelopmentService? matchedPrev = null;
            if (primaryProcess.CreationTimeUtcTicks > 0 &&
                prevByProcessId.TryGetValue((primaryProcess.Pid, primaryProcess.CreationTimeUtcTicks), out var exactPrev) &&
                !matchedPrevKeys.Contains(exactPrev.ServiceKey))
            {
                matchedPrev = exactPrev;
            }
            else if (rootProc.CreationTimeUtcTicks > 0 &&
                     prevByProcessId.TryGetValue((rootProc.Pid, rootProc.CreationTimeUtcTicks), out var rootPrev) &&
                     !matchedPrevKeys.Contains(rootPrev.ServiceKey))
            {
                matchedPrev = rootPrev;
            }
            else
            {
                // Verified continuity via surviving process-tree member:
                // handles wrapper exiting while an already-observed child stays alive,
                // or a surviving wrapper/parent spawning a replacement worker in the same tree.
                foreach (var member in subtree)
                {
                    if (member.CreationTimeUtcTicks > 0 &&
                        prevByTreeMemberId.TryGetValue((member.Pid, member.CreationTimeUtcTicks), out var treePrev) &&
                        !matchedPrevKeys.Contains(treePrev.ServiceKey))
                    {
                        matchedPrev = treePrev;
                        break;
                    }
                }
            }

            if (matchedPrev is not null)
                matchedPrevKeys.Add(matchedPrev.ServiceKey);

            // Sticky component ownership: keep original component root once started
            string? stickyComponentRoot = !string.IsNullOrWhiteSpace(matchedPrev?.ComponentRoot)
                ? matchedPrev.ComponentRoot
                : input.ActiveComponentRoot;
            string? stickyComponentId = !string.IsNullOrWhiteSpace(matchedPrev?.ComponentId)
                ? matchedPrev.ComponentId
                : input.ActiveComponentId;
            ComponentRoleKind stickyRole = matchedPrev is not null && matchedPrev.ComponentRole != ComponentRoleKind.Unknown
                ? matchedPrev.ComponentRole
                : input.ActiveComponentRole;

            // Lifecycle state (NEVER Responding in Phase 4A!)
            DevServiceLifecycleState state;
            DevServiceOwnershipConfidence confidence;
            if (crossSessionConflict)
            {
                hasAmbiguous = true;
                confidence = DevServiceOwnershipConfidence.Ambiguous;
                state = DevServiceLifecycleState.Unknown;
            }
            else if (primaryProcess.CreationTimeUtcTicks <= 0 || hasUnverifiedEndpointOwner)
            {
                confidence = DevServiceOwnershipConfidence.Ambiguous;
                hasAmbiguous = true;
                state = DevServiceLifecycleState.Unknown;
            }
            else if (liveEndpoints.Count > 0)
            {
                confidence = DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint;
                state = DevServiceLifecycleState.Running;
            }
            else
            {
                confidence = DevServiceOwnershipConfidence.SessionProcessOwned;
                // If process has been alive across multiple observations without binding, or is a non-wrapper worker,
                // start in Starting and transition to Running once established or bound.
                state = matchedPrev is { LifecycleState: DevServiceLifecycleState.Running }
                    ? DevServiceLifecycleState.Running
                    : DevServiceLifecycleState.Starting;
            }

            string serviceKey = matchedPrev?.ServiceKey ??
                $"{input.SessionId}:{primaryProcess.ProcessName}:{primaryProcess.Pid}:{primaryProcess.CreationTimeUtcTicks}";
            string displayName = BuildDisplayName(primaryProcess, stickyComponentId, liveEndpoints);
            string summary = BuildSummary(displayName, state, confidence, primaryProcess, liveEndpoints, stickyComponentRoot);

            results.Add(new ObservedDevelopmentService(
                ServiceKey: serviceKey,
                DisplayName: displayName,
                SessionId: input.SessionId,
                PaneId: input.PaneId,
                WorkspaceId: input.WorkspaceId,
                ComponentId: stickyComponentId,
                ComponentRoot: stickyComponentRoot,
                ComponentRole: stickyRole,
                LifecycleState: state,
                OwnershipConfidence: confidence,
                OwningProcess: primaryProcess,
                ProcessTree: subtree,
                ObservedEndpoints: liveEndpoints,
                DeclaredHints: input.DeclaredHints,
                LastExitCode: null,
                StartedAtUtc: matchedPrev?.StartedAtUtc ?? input.NowUtc,
                LastObservedAtUtc: input.NowUtc,
                StoppedAtUtc: null,
                StatusSummary: DiagnosticsRedactor.Redact(summary)));
        }

        // Transition previously active services that are no longer in this session's live descendant tree
        foreach (ObservedDevelopmentService prev in prevServices)
        {
            if (results.Count >= MaxServicesPerSession)
                break;
            if (matchedPrevKeys.Contains(prev.ServiceKey))
                continue;

            // Already terminal? Keep bounded recent terminal record only if within 60s, marking endpoints stale
            if (prev.LifecycleState is DevServiceLifecycleState.Stopped or DevServiceLifecycleState.Failed)
            {
                if (prev.StoppedAtUtc is DateTimeOffset stoppedAt && (input.NowUtc - stoppedAt) > TimeSpan.FromSeconds(60))
                    continue;
                results.Add(prev);
                continue;
            }

            // Check if the exact same PID+CreationTime is STILL alive outside this session tree (detached!)
            bool isDetachedAlive = prev.OwningProcess is { } prevProc &&
                                   procByPid.TryGetValue(prevProc.Pid, out var liveExternal) &&
                                   prevProc.MatchesIdentity(liveExternal);

            // Check for PID reuse: same PID exists in OS snapshot with a DIFFERENT CreationTimeUtcTicks
            bool isPidReused = prev.OwningProcess is { } prevProc2 &&
                               procByPid.TryGetValue(prevProc2.Pid, out var reusedProc) &&
                               !prevProc2.MatchesIdentity(reusedProc);

            var staleEndpoints = prev.ObservedEndpoints
                .Select(e => e with { IsStale = true })
                .ToList();
            if (staleEndpoints.Count > 0)
                hasStale = true;

            if (isDetachedAlive)
            {
                hasAmbiguous = true;
                results.Add(prev with
                {
                    LifecycleState = DevServiceLifecycleState.Unknown,
                    OwnershipConfidence = DevServiceOwnershipConfidence.Detached,
                    ObservedEndpoints = staleEndpoints,
                    LastObservedAtUtc = input.NowUtc,
                    StatusSummary = DiagnosticsRedactor.Redact($"{prev.DisplayName}: Detached from session tree (ownership unverified).")
                });
                continue;
            }

            int? exitCode = null;
            if (prev.OwningProcess is { } op && input.KnownExitCodes is not null && input.KnownExitCodes.TryGetValue(op.Pid, out int ec))
                exitCode = ec;

            DevServiceLifecycleState terminalState;
            string reason;
            if (exitCode is int code && code != 0)
            {
                terminalState = DevServiceLifecycleState.Failed;
                reason = $"Exited with code {code}";
            }
            else if (prev.LifecycleState == DevServiceLifecycleState.Starting && !input.SessionExited && exitCode is null)
            {
                // Crashed/exited before ever reaching Running without explicit clean exit code
                terminalState = isPidReused ? DevServiceLifecycleState.Unknown : DevServiceLifecycleState.Failed;
                reason = isPidReused ? "Original process exited (PID reused by another process)" : "Exited before listening endpoint was observed";
            }
            else
            {
                terminalState = DevServiceLifecycleState.Stopped;
                reason = isPidReused ? "Stopped (PID subsequently reused by another process)" : "Stopped";
            }

            results.Add(prev with
            {
                LifecycleState = terminalState,
                OwnershipConfidence = DevServiceOwnershipConfidence.Unowned,
                ProcessTree = [],
                ObservedEndpoints = staleEndpoints,
                LastExitCode = exitCode,
                LastObservedAtUtc = input.NowUtc,
                StoppedAtUtc = input.NowUtc,
                StatusSummary = DiagnosticsRedactor.Redact($"{prev.DisplayName}: {reason}.")
            });
        }

        return new SessionDevelopmentServiceSnapshot(
            SessionId: input.SessionId,
            ContextGeneration: input.ContextGeneration,
            ComponentRoot: input.ActiveComponentRoot,
            Services: results,
            DeclaredHints: input.DeclaredHints,
            ObservedAtUtc: input.NowUtc,
            HasAmbiguousOwnership: hasAmbiguous,
            HasStaleEndpoints: hasStale,
            FromCoalescedCache: false);
    }

    private static bool IsWildcardLoopbackUnshadowed(
        ListeningTcpEndpointSnapshot candidate,
        int owningPid,
        IReadOnlyList<ListeningTcpEndpointSnapshot> allListeners)
    {
        if (candidate.LocalPort <= 0 || candidate.LocalPort > 65535 || owningPid <= 0)
            return false;

        string cleaned = (candidate.LocalAddress ?? string.Empty).Trim().Trim('[', ']');
        if (!System.Net.IPAddress.TryParse(cleaned, out System.Net.IPAddress? ip))
            return false;
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        bool isV4Wildcard = ip.Equals(System.Net.IPAddress.Any);
        bool isV6Wildcard = ip.Equals(System.Net.IPAddress.IPv6Any);
        if (!isV4Wildcard && !isV6Wildcard)
            return false;

        foreach (ListeningTcpEndpointSnapshot other in allListeners)
        {
            if (other.LocalPort != candidate.LocalPort)
                continue;
            if (other.OwningPid == owningPid)
                continue;

            string otherCleaned = (other.LocalAddress ?? string.Empty).Trim().Trim('[', ']');
            if (!System.Net.IPAddress.TryParse(otherCleaned, out System.Net.IPAddress? otherIp))
                continue;
            if (otherIp.IsIPv4MappedToIPv6)
                otherIp = otherIp.MapToIPv4();

            if (isV4Wildcard &&
                otherIp.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                (System.Net.IPAddress.IsLoopback(otherIp) || otherIp.Equals(System.Net.IPAddress.Any)))
            {
                return false;
            }

            if (isV6Wildcard &&
                otherIp.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 &&
                (System.Net.IPAddress.IsLoopback(otherIp) || otherIp.Equals(System.Net.IPAddress.IPv6Any)))
            {
                return false;
            }
        }

        return true;
    }

    private static List<ProcessIdentityKey> CollectSubtree(
        ProcessIdentityKey root,
        Dictionary<int, List<ProcessIdentityKey>> childrenByParent,
        Dictionary<int, ProcessIdentityKey> sessionDescendants)
    {
        var list = new List<ProcessIdentityKey>(8) { root };
        var q = new Queue<int>();
        var seen = new HashSet<int> { root.Pid };
        q.Enqueue(root.Pid);
        while (q.Count > 0 && list.Count < 32)
        {
            int cur = q.Dequeue();
            if (!childrenByParent.TryGetValue(cur, out var kids))
                continue;
            foreach (var k in kids)
            {
                if (!sessionDescendants.ContainsKey(k.Pid) || !seen.Add(k.Pid))
                    continue;
                list.Add(k);
                q.Enqueue(k.Pid);
            }
        }
        return list;
    }

    private static ProcessIdentityKey SelectPrimaryServiceProcess(
        ProcessIdentityKey root,
        List<ProcessIdentityKey> subtree,
        Dictionary<int, List<ListeningTcpEndpointSnapshot>> listenersByPid)
    {
        // Prefer the descendant process that actually owns a listening TCP socket
        foreach (var p in subtree)
        {
            if (listenersByPid.TryGetValue(p.Pid, out var eps) && eps.Count > 0)
                return p;
        }
        // Otherwise prefer first non-shell-wrapper descendant (e.g., node.exe/python.exe under cmd.exe/npm.cmd)
        foreach (var p in subtree)
        {
            if (!ShellWrapperNames.Contains(p.ProcessName))
                return p;
        }
        return root;
    }

    private static string BuildDisplayName(
        ProcessIdentityKey primary,
        string? componentId,
        List<ObservedServiceEndpoint> endpoints)
    {
        string proc = Path.GetFileNameWithoutExtension(primary.ProcessName);
        if (string.IsNullOrWhiteSpace(proc)) proc = $"pid-{primary.Pid}";
        string comp = !string.IsNullOrWhiteSpace(componentId) ? $"{componentId} ({proc})" : proc;
        if (endpoints.Count > 0)
            return $"{comp} :{endpoints[0].LocalPort}";
        return comp;
    }

    private static string BuildSummary(
        string displayName,
        DevServiceLifecycleState state,
        DevServiceOwnershipConfidence confidence,
        ProcessIdentityKey primary,
        List<ObservedServiceEndpoint> endpoints,
        string? componentRoot)
    {
        string epPart = endpoints.Count > 0
            ? $"listening TCP {endpoints[0].LocalAddress}:{endpoints[0].LocalPort} ({endpoints[0].BindScope}, protocol unverified)"
            : "no listening TCP endpoint observed";
        return $"{displayName} · {state} ({confidence}) · PID {primary.Pid} · {epPart}";
    }
}

/// <summary>
/// Bounded, coalesced, read-only development service observation coordinator (Phase 4A).
/// Enforces max session cache cap and minimum refresh coalescing window so rapid UI/focus polling
/// never thrashes OS process or socket tables.
/// </summary>
public sealed class DevelopmentServiceObservationService
{
    public const int MaxCachedSessions = 64;
    private readonly TimeSpan _coalesceWindow;
    private readonly Func<IReadOnlyList<ProcessIdentityKey>> _captureProcesses;
    private readonly Func<TcpTableEnumerationResult> _captureListenersDetailed;
    private readonly ConcurrentDictionary<string, SessionDevelopmentServiceSnapshot> _sessionCache = new(StringComparer.OrdinalIgnoreCase);
    private long _osRefreshCount;

    public long OsRefreshCount => Volatile.Read(ref _osRefreshCount);
    public int CachedSessionCount => _sessionCache.Count;

    public DevelopmentServiceObservationService(
        TimeSpan? coalesceWindow = null,
        Func<IReadOnlyList<ProcessIdentityKey>>? captureProcesses = null,
        Func<IReadOnlyList<ListeningTcpEndpointSnapshot>>? captureListeners = null,
        Func<TcpTableEnumerationResult>? captureListenersDetailed = null)
    {
        _coalesceWindow = coalesceWindow ?? TimeSpan.FromMilliseconds(500);
        _captureProcesses = captureProcesses ?? CaptureLiveWindowsProcesses;
        _captureListenersDetailed = captureListenersDetailed ??
            (captureListeners is not null
                ? () => new TcpTableEnumerationResult(true, captureListeners(), 0, null)
                : () => Win32ProcessInterop.EnumerateListeningTcpEndpointsDetailed());
    }

    public SessionDevelopmentServiceSnapshot? TryGetCached(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return null;
        return _sessionCache.TryGetValue(sessionId.Trim(), out var snap) ? snap : null;
    }

    public void RemoveSession(string? sessionId)
    {
        if (!string.IsNullOrWhiteSpace(sessionId))
            _sessionCache.TryRemove(sessionId.Trim(), out _);
    }

    public SessionDevelopmentServiceSnapshot ObserveSession(
        string sessionId,
        string? paneId,
        string? workspaceId,
        long contextGeneration,
        string? activeComponentId,
        string? activeComponentRoot,
        ComponentRoleKind activeComponentRole,
        int launcherPid,
        long launcherCreationTimeUtcTicks,
        int? shellPid,
        long shellCreationTimeUtcTicks,
        bool sessionExited,
        IReadOnlyList<DeclaredServiceEndpointHint>? declaredHints = null,
        bool forceRefresh = false,
        DateTimeOffset? nowOverride = null)
    {
        DateTimeOffset now = nowOverride ?? DateTimeOffset.UtcNow;
        string key = sessionId.Trim();

        if (!forceRefresh &&
            _sessionCache.TryGetValue(key, out SessionDevelopmentServiceSnapshot? cached) &&
            cached.ContextGeneration == contextGeneration &&
            (now - cached.ObservedAtUtc) < _coalesceWindow)
        {
            return cached with { FromCoalescedCache = true };
        }

        Interlocked.Increment(ref _osRefreshCount);
        IReadOnlyList<ProcessIdentityKey> procs = _captureProcesses();
        TcpTableEnumerationResult tcpResult = _captureListenersDetailed();
        IReadOnlyList<ListeningTcpEndpointSnapshot> listeners = tcpResult.Succeeded
            ? tcpResult.Endpoints
            : Array.Empty<ListeningTcpEndpointSnapshot>();

        // Gather process keys owned by OTHER cached sessions for ambiguity detection
        var otherOwned = new HashSet<(int Pid, long CreatedTicks)>();
        foreach (var kv in _sessionCache)
        {
            if (kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var svc in kv.Value.Services)
            {
                if (svc.LifecycleState is DevServiceLifecycleState.Stopped or DevServiceLifecycleState.Failed)
                    continue;
                foreach (var p in svc.ProcessTree)
                {
                    if (p.CreationTimeUtcTicks > 0)
                        otherOwned.Add((p.Pid, p.CreationTimeUtcTicks));
                }
            }
        }

        _sessionCache.TryGetValue(key, out var previous);
        var input = new SessionProcessObservationInput(
            SessionId: key,
            PaneId: paneId,
            WorkspaceId: workspaceId,
            ContextGeneration: contextGeneration,
            ActiveComponentId: activeComponentId,
            ActiveComponentRoot: activeComponentRoot,
            ActiveComponentRole: activeComponentRole,
            LauncherPid: launcherPid,
            LauncherCreationTimeUtcTicks: launcherCreationTimeUtcTicks,
            ShellPid: shellPid,
            ShellCreationTimeUtcTicks: shellCreationTimeUtcTicks,
            SessionExited: sessionExited,
            DeclaredHints: declaredHints ?? DeclaredDevEndpointScanner.ScanComponentDirectory(activeComponentRoot),
            ProcessSnapshot: procs,
            ListeningEndpoints: listeners,
            PreviousSnapshot: previous,
            NowUtc: now,
            OtherSessionOwnedProcesses: otherOwned,
            ObservationUnavailable: !tcpResult.Succeeded,
            ObservationError: tcpResult.ErrorMessage);

        SessionDevelopmentServiceSnapshot updated = DevelopmentServiceStateMachine.Evaluate(input);

        if (_sessionCache.Count >= MaxCachedSessions && !_sessionCache.ContainsKey(key))
        {
            string? oldest = _sessionCache.OrderBy(kv => kv.Value.ObservedAtUtc).Select(kv => kv.Key).FirstOrDefault();
            if (oldest is not null)
                _sessionCache.TryRemove(oldest, out _);
        }

        _sessionCache[key] = updated;
        return updated;
    }

    public static IReadOnlyList<ProcessIdentityKey> CaptureLiveWindowsProcesses()
    {
        if (!OperatingSystem.IsWindows())
            return Array.Empty<ProcessIdentityKey>();

        Dictionary<int, Win32ProcessInterop.ToolhelpEntry> map = Win32ProcessInterop.CaptureToolhelpMap();
        var list = new List<ProcessIdentityKey>(map.Count);
        foreach (var kv in map)
        {
            Win32ProcessInterop.ToolhelpEntry th = kv.Value;
            if (th.Pid <= 4) continue;
            Win32ProcessInterop.TryQueryProcessMetadata(
                th.Pid,
                includeOwner: false,
                out long createdTicks,
                out string? exePath,
                out _,
                out _);
            list.Add(new ProcessIdentityKey(
                Pid: th.Pid,
                CreationTimeUtcTicks: createdTicks,
                ProcessName: th.ExeFile,
                ExecutablePath: exePath,
                ParentPid: th.ParentPid));
        }
        return list;
    }
}
