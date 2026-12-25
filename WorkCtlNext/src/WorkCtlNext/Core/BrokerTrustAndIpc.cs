using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using WorkCtlNext.Ipc;
using WorkCtlNext.Providers;

namespace WorkCtlNext.Core;

/// <summary>
/// Evaluates broker executable deployment trust (SC.4 Sec 9).
/// Refuses real UAC elevation from Temp, Audits/Staging, Downloads, or standard-user writable paths.
/// A locally calculated binary hash is never a substitute for protected deployment.
/// </summary>
public static class BrokerTrustValidator
{
    private static readonly string[] DisallowedPathSegments =
    [
        "\\temp\\",
        "\\tmp\\",
        "\\audits\\",
        "\\staging\\",
        "\\downloads\\",
        "\\appdata\\local\\temp\\",
        "\\workctl_r83_",
        "\\workspace\\active\\"
    ];

    /// <summary>
    /// Authoritative default production broker resolution path (OP-06 / OP-04):
    /// prefers the canonical protected Program Files installation when present,
    /// falling back to AppContext.BaseDirectory (which fails closed unless protected).
    /// </summary>
    public static string ResolveDefaultBrokerExecutablePath(Func<string, bool>? fileExists = null)
    {
        Func<string, bool> exists = fileExists ?? File.Exists;
        string canonicalProtected = BrokerProtocolConstants.ApprovedProductionBrokerExePath;
        if (exists(canonicalProtected))
            return canonicalProtected;
        return Path.Combine(AppContext.BaseDirectory, "WorkCtl.ElevationBroker.exe");
    }

    public static BrokerTrustAssessment AssessBrokerExecutable(string? explicitBrokerPath = null)
    {
        var prereqs = new List<string>();
        string? candidatePath = explicitBrokerPath;
        if (string.IsNullOrWhiteSpace(candidatePath))
            candidatePath = ResolveDefaultBrokerExecutablePath();

        string fullPath;
        try { fullPath = Path.GetFullPath(candidatePath); }
        catch
        {
            return new BrokerTrustAssessment(false, ServiceMutationOutcomeStatus.BrokerRealElevationBlocked,
                candidatePath, false, false, false, true, "Invalid broker path.",
                ["Deploy WorkCtl.ElevationBroker.exe in an administrator-owned protected directory (e.g. Program Files)."]);
        }

        if (!Path.IsPathRooted(candidatePath))
        {
            return new BrokerTrustAssessment(false, ServiceMutationOutcomeStatus.BrokerRealElevationBlocked,
                fullPath, File.Exists(fullPath), false, false, true,
                "Relative broker path rejected; absolute trusted path is required.",
                ["Provide an absolute path under an administrator-protected directory."]);
        }

        bool exists = File.Exists(fullPath);
        if (!exists)
            prereqs.Add($"Broker executable not found at '{fullPath}'.");

        string lower = fullPath.Replace('/', '\\').ToLowerInvariant();
        string? untrustedReason = null;
        foreach (string seg in DisallowedPathSegments)
        {
            if (lower.Contains(seg, StringComparison.Ordinal))
            {
                untrustedReason = $"Broker resides in disallowed/untrusted location matching '{seg}'.";
                break;
            }
        }

        string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).ToLowerInvariant();
        string progFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).ToLowerInvariant();
        bool inProtectedDir =
            (!string.IsNullOrEmpty(progFiles) && lower.StartsWith(progFiles + "\\", StringComparison.Ordinal)) ||
            (!string.IsNullOrEmpty(progFilesX86) && lower.StartsWith(progFilesX86 + "\\", StringComparison.Ordinal));

        if (!inProtectedDir && untrustedReason is null)
            untrustedReason = "Broker is outside protected Program Files installation directories.";

        bool aclProtected = false;
        bool writableByStandardUsers = true;
        if (OperatingSystem.IsWindows() && exists)
        {
            try
            {
                string? dir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                {
                    var dirInfo = new DirectoryInfo(dir);
                    DirectorySecurity sec = dirInfo.GetAccessControl(AccessControlSections.Access);
                    var rules = sec.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
                    bool anyNonAdminWrite = false;
                    foreach (FileSystemAccessRule rule in rules)
                    {
                        if (rule.AccessControlType != AccessControlType.Allow) continue;
                        if (rule.IdentityReference is SecurityIdentifier sid &&
                            BrokerDeploymentTrustHardening.IsAclWritableByNonAdminsForMaskAndSid(rule.FileSystemRights, sid))
                        {
                            anyNonAdminWrite = true;
                            break;
                        }
                    }

                    writableByStandardUsers = anyNonAdminWrite;
                    aclProtected = !anyNonAdminWrite;
                }
            }
            catch
            {
                writableByStandardUsers = true;
                aclProtected = false;
            }
        }

        if (!inProtectedDir)
            prereqs.Add("Install WorkCtl.ElevationBroker.exe and its dependencies under an administrator-owned Program Files directory.");
        if (writableByStandardUsers)
            prereqs.Add("Remove standard-user write/modify ACLs from the broker installation directory.");
        prereqs.Add("Complete operator-supervised UAC + disposable-service qualification before enabling live privileged execution.");

        bool trusted = exists && inProtectedDir && aclProtected && !writableByStandardUsers && untrustedReason is null;
        return new BrokerTrustAssessment(
            IsTrustedForRealElevation: trusted,
            StatusCode: trusted ? "PROTECTED_DEPLOYMENT_VERIFIED" : ServiceMutationOutcomeStatus.BrokerRealElevationBlocked,
            BrokerExecutablePath: fullPath,
            ExecutableExists: exists,
            InProtectedDirectory: inProtectedDir,
            DirectoryAclProtected: aclProtected,
            WritableByStandardUsers: writableByStandardUsers,
            UntrustedLocationReason: untrustedReason,
            Prerequisites: prereqs);
    }
}

/// <summary>
/// Strict bounded JSON framing and local-only Named Pipe helpers for the SC.4 broker (Sec 11).
/// Rejects oversized frames, excessive JSON depth, unknown properties, and duplicate security-critical keys.
/// </summary>
public static class BrokerIpcFraming
{
    public static readonly JsonSerializerOptions StrictJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        MaxDepth = BrokerProtocolConstants.MaxJsonDepth,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    public static (BrokerRequest? Request, string? ErrorCode, string? ErrorMessage) TryParseStrictRequest(byte[] utf8Frame)
    {
        if (utf8Frame is null || utf8Frame.Length == 0)
            return (null, "MALFORMED_FRAME", "Empty broker request frame.");
        if (utf8Frame.Length > BrokerProtocolConstants.MaxFrameBytes)
            return (null, "FRAME_OVERSIZED", $"Broker frame ({utf8Frame.Length} bytes) exceeds max bound ({BrokerProtocolConstants.MaxFrameBytes} bytes).");

        // Reject duplicate keys anywhere in the JSON object before deserialization.
        if (HasDuplicateJsonKeys(utf8Frame, out string? dupKey))
            return (null, "DUPLICATE_SECURITY_FIELD", $"Duplicate JSON property '{dupKey}' rejected.");

        try
        {
            BrokerRequest? req = JsonSerializer.Deserialize<BrokerRequest>(utf8Frame, StrictJsonOptions);
            if (req is null)
                return (null, "MALFORMED_PAYLOAD", "Deserialized null broker request.");
            return (req, null, null);
        }
        catch (JsonException ex)
        {
            return (null, "MALFORMED_OR_UNKNOWN_FIELD", ApprovalTokenRedactor.RedactText(ex.Message));
        }
    }

    public static bool HasDuplicateJsonKeys(byte[] utf8, out string? duplicateKey)
    {
        duplicateKey = null;
        try
        {
            var reader = new Utf8JsonReader(utf8, new JsonReaderOptions
            {
                MaxDepth = BrokerProtocolConstants.MaxJsonDepth,
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false
            });

            var objectKeyStacks = new Stack<HashSet<string>>();
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        objectKeyStacks.Push(new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                        break;
                    case JsonTokenType.EndObject:
                        if (objectKeyStacks.Count > 0) objectKeyStacks.Pop();
                        break;
                    case JsonTokenType.PropertyName:
                        string name = reader.GetString() ?? string.Empty;
                        if (objectKeyStacks.Count > 0 && !objectKeyStacks.Peek().Add(name))
                        {
                            duplicateKey = name;
                            return true;
                        }
                        break;
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static async Task WriteFramedMessageAsync(Stream stream, byte[] payload, CancellationToken ct)
    {
        if (payload.Length == 0 || payload.Length > BrokerProtocolConstants.MaxFrameBytes)
            throw new InvalidOperationException($"Frame length {payload.Length} out of bounds.");
        byte[] lenPrefix = BitConverter.GetBytes(payload.Length);
        await stream.WriteAsync(lenPrefix, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<(byte[]? Payload, string? ErrorCode, string? ErrorMessage)> ReadFramedMessageAsync(Stream stream, CancellationToken ct)
    {
        byte[] lenBuf = new byte[4];
        int readLen = await ReadExactAsync(stream, lenBuf, ct).ConfigureAwait(false);
        if (readLen < 4)
            return (null, "MALFORMED_FRAME", "Truncated frame length header.");
        int len = BitConverter.ToInt32(lenBuf, 0);
        if (len <= 0 || len > BrokerProtocolConstants.MaxFrameBytes)
            return (null, "FRAME_OVERSIZED", $"Frame length {len} exceeds allowed range (1..{BrokerProtocolConstants.MaxFrameBytes}).");

        byte[] payload = new byte[len];
        int readPayload = await ReadExactAsync(stream, payload, ct).ConfigureAwait(false);
        if (readPayload < len)
            return (null, "MALFORMED_FRAME", "Truncated frame payload.");
        return (payload, null, null);
    }

    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    public static NamedPipeServerStream CreateSingleUseBrokerPipe(string pipeName)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("SC.4 broker named pipe is Windows-only.");
        // Reuses IpcSecurity's protected current-user DACL + explicit NetworkSid Deny,
        // restricted to maxInstances = 1 (single operation per launch).
        return IpcSecurity.CreateSecureServerPipe(pipeName, maxInstances: 1);
    }
}

/// <summary>
/// Production call-site coordinator registering and reconciling mission-owned broker processes
/// in ProcessOwnershipLedger (ENTRY-05, Sec 5 & 18).
/// </summary>
public sealed class BrokerProcessLifecycleCoordinator
{
    private readonly ManagedProcessLifecycle.ProcessOwnershipLedger _ledger;
    private readonly INativeProcessControlBackend _processBackend;

    public BrokerProcessLifecycleCoordinator(
        ManagedProcessLifecycle.ProcessOwnershipLedger ledger,
        INativeProcessControlBackend? processBackend = null)
    {
        _ledger = ledger;
        _processBackend = processBackend ?? new Win32NativeProcessControlBackend();
    }

    public void RegisterBrokerLaunch(string runId, string requestId, int brokerPid, long creationTicks, string executablePath)
    {
        _ledger.Register(new ManagedProcessLifecycle.OwnedResourceEntry(
            RunId: runId,
            FixtureId: $"broker-{requestId}",
            Pid: brokerPid,
            CreationTimeUtcTicks: creationTicks,
            ExecutablePath: executablePath,
            ProcessName: Path.GetFileNameWithoutExtension(executablePath),
            ExpectedCleanupAction: "VERIFY_BROKER_EXIT_OR_TERMINATE",
            RegisteredAtUtc: DateTimeOffset.UtcNow,
            WindowHandle: null,
            SocketEndpoint: null,
            State: ManagedProcessLifecycle.ProcessOwnershipLedger.LedgerStates.Active));
    }

    public void RecordBrokerExited(string requestId, int brokerPid, long creationTicks)
    {
        _ledger.MarkState($"broker-{requestId}", brokerPid, creationTicks,
            ManagedProcessLifecycle.ProcessOwnershipLedger.LedgerStates.ExitConfirmed);
    }

    public IReadOnlyList<ManagedProcessLifecycle.LedgerCleanupItemResult> ReconcileOutstandingBrokers(int waitTimeoutMs = 1500)
        => _ledger.CleanupAllActive(_processBackend, waitTimeoutMs, retryUnresolved: true);

    public IReadOnlyList<ManagedProcessLifecycle.OwnedResourceEntry> GetUnresolvedBrokers()
        => _ledger.GetUnresolvedResources();
}
/// <summary>
/// SC.4.1 Strict Protected Deployment Trust Verifier (SC41-01, Sec 4).
/// Evaluates canonical executable identity (SHA-256), protected installation root,
/// owner trust (Administrators/SYSTEM/TrustedInstaller), ancestor-directory ACLs,
/// executable + managed/native/runtime-config dependency ACLs, reparse-point absence,
/// and runtime environment/CWD safety. Fails closed on any missing or unverifiable check.
/// </summary>
public static class BrokerDeploymentTrustHardening
{
    private static readonly string[] DangerousEnvVars =
    [
        "DOTNET_STARTUP_HOOKS",
        "COR_ENABLE_PROFILING",
        "CORECLR_ENABLE_PROFILING",
        "COMPLUS_ProfAPI_ProfilerCompatibilitySetting",
        "DOTNET_ADDITIONAL_DEPS",
        "DOTNET_SHARED_STORE"
    ];

    private static readonly string[] UntrustedCwdSegments =
    [
        "\\temp\\", "\\tmp\\", "\\downloads\\", "\\audits\\", "\\staging\\", "\\workctl_r83_"
    ];

    private static readonly string[] DependencyExtensions =
    [
        ".exe", ".dll", ".deps.json", ".runtimeconfig.json"
    ];

    /// <summary>
    /// Controlled filesystem/ACL/owner probe seam enabling unit tests to independently isolate each
    /// deployment trust boundary without modifying Program Files or weakening Windows Security.
    /// Production callers pass null to use live Windows OS checks.
    /// </summary>
    public interface IBrokerDeploymentProbe
    {
        BrokerTrustAssessment AssessBase(string? candidatePath);
        string? ComputeCanonicalSha256(string fullPath, out string? error);
        bool HasReparsePointInChain(string fullPath);
        bool IsOwnerTrusted(string fullPath);
        bool AreAncestorsTrusted(string directoryPath);
        bool AreDependenciesTrusted(string directoryPath, ref bool reparseAbsent);
    }
    public static BrokerTrustAssessment AssessBrokerDeploymentStrict(
        string? candidatePath,
        bool operatorQualificationComplete = false,
        IReadOnlyDictionary<string, string?>? environmentOverride = null,
        string? workingDirectoryOverride = null,
        IBrokerDeploymentProbe? probe = null,
        bool restrictedQualificationRequested = false)
    {
        BrokerTrustAssessment baseAssessment = probe is not null
            ? probe.AssessBase(candidatePath)
            : BrokerTrustValidator.AssessBrokerExecutable(candidatePath);
        var prereqs = new List<string>(baseAssessment.Prerequisites);

        bool envSafe = true;
        foreach (string v in DangerousEnvVars)
        {
            string? val = environmentOverride is not null
                ? (environmentOverride.TryGetValue(v, out string? ov) ? ov : null)
                : Environment.GetEnvironmentVariable(v);
            if (!string.IsNullOrWhiteSpace(val))
            {
                envSafe = false;
                prereqs.Add($"Untrusted runtime environment variable '{v}' is set.");
            }
        }

        string cwd = (workingDirectoryOverride ?? Environment.CurrentDirectory).ToLowerInvariant() + "\\";
        foreach (string seg in UntrustedCwdSegments)
        {
            if (cwd.Contains(seg, StringComparison.Ordinal))
            {
                envSafe = false;
                prereqs.Add($"Working directory is in an untrusted path segment '{seg.Trim('\\')}'.");
                break;
            }
        }

        if (!baseAssessment.ExecutableExists || string.IsNullOrWhiteSpace(baseAssessment.BrokerExecutablePath))
        {
            return baseAssessment with
            {
                IsTrustedForRealElevation = false,
                StatusCode = ServiceMutationOutcomeStatus.BrokerRealElevationBlocked,
                TrustTier = BrokerTrustState.RealExecutionBlocked,
                EnvironmentAndCwdSafe = envSafe,
                Prerequisites = prereqs,
                ProtectedDeploymentMetadataVerified = false,
                RestrictedQualificationEligible = false,
                RestrictedQualificationAuthorized = false,
                LiveQualificationCompleted = false,
                GeneralProductionExecutionAuthorized = false
            };
        }

        string fullPath = Path.GetFullPath(baseAssessment.BrokerExecutablePath);
        string? canonicalSha = null;
        if (probe is not null)
        {
            canonicalSha = probe.ComputeCanonicalSha256(fullPath, out string? shaErr);
            if (!string.IsNullOrWhiteSpace(shaErr))
                prereqs.Add($"Failed to compute canonical executable SHA-256: {shaErr}");
        }
        else
        {
            try
            {
                using var fs = File.OpenRead(fullPath);
                canonicalSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs)).ToLowerInvariant();
            }
            catch (Exception ex)
            {
                prereqs.Add($"Failed to compute canonical executable SHA-256: {ex.Message}");
            }
        }

        bool reparseAbsent = probe is not null ? !probe.HasReparsePointInChain(fullPath) : !HasReparsePointInPathChain(fullPath);
        if (!reparseAbsent)
            prereqs.Add("Reparse point / symlink / junction detected in broker executable or ancestor directory chain.");

        bool ownerTrusted = false;
        bool ancestorsTrusted = false;
        bool depsTrusted = false;

        if (probe is not null)
        {
            ownerTrusted = probe.IsOwnerTrusted(fullPath);
            if (!ownerTrusted)
                prereqs.Add("Broker executable or install directory is not owned by Administrators, SYSTEM, or TrustedInstaller.");

            ancestorsTrusted = probe.AreAncestorsTrusted(Path.GetDirectoryName(fullPath)!);
            if (!ancestorsTrusted)
                prereqs.Add("One or more ancestor directories allow write/modify access to non-administrative identities.");

            depsTrusted = probe.AreDependenciesTrusted(Path.GetDirectoryName(fullPath)!, ref reparseAbsent);
            if (!depsTrusted)
                prereqs.Add("Broker executable or one or more managed/native/runtime-config dependencies allow non-admin write access or contain reparse points.");
        }
        else if (OperatingSystem.IsWindows())
        {
            ownerTrusted = IsTrustedAdminOwner(fullPath) && IsTrustedAdminOwner(Path.GetDirectoryName(fullPath)!);
            if (!ownerTrusted)
                prereqs.Add("Broker executable or install directory is not owned by Administrators, SYSTEM, or TrustedInstaller.");

            ancestorsTrusted = AreAncestorDirectoriesProtected(Path.GetDirectoryName(fullPath)!);
            if (!ancestorsTrusted)
                prereqs.Add("One or more ancestor directories allow write/modify access to non-administrative identities.");

            depsTrusted = AreBrokerFilesAndDependenciesProtected(Path.GetDirectoryName(fullPath)!, ref reparseAbsent);
            if (!depsTrusted)
                prereqs.Add("Broker executable or one or more managed/native/runtime-config dependencies allow non-admin write access or contain reparse points.");
        }
        else
        {
            prereqs.Add("Windows ACL/owner verification unavailable on non-Windows host.");
        }

        bool metadataVerified =
            baseAssessment.ExecutableExists &&
            baseAssessment.InProtectedDirectory &&
            baseAssessment.DirectoryAclProtected &&
            !baseAssessment.WritableByStandardUsers &&
            ownerTrusted &&
            ancestorsTrusted &&
            depsTrusted &&
            reparseAbsent &&
            envSafe &&
            !string.IsNullOrWhiteSpace(canonicalSha);

        string tier;
        bool trustedForRealElevation;
        string statusCode;
        if (!metadataVerified)
        {
            tier = baseAssessment.ExecutableExists ? BrokerTrustState.BrokerPresent : BrokerTrustState.RealExecutionBlocked;
            trustedForRealElevation = false;
            statusCode = ServiceMutationOutcomeStatus.BrokerRealElevationBlocked;
        }
        else if (!operatorQualificationComplete)
        {
            tier = BrokerTrustState.OperatorQualificationPending;
            trustedForRealElevation = false;
            statusCode = BrokerTrustState.OperatorQualificationPending;
            prereqs.Add("Operator-supervised UAC qualification gate has not been completed for this deployment.");
        }
        else
        {
            tier = BrokerTrustState.ProtectedDeploymentVerified;
            trustedForRealElevation = true;
            statusCode = BrokerTrustState.ProtectedDeploymentVerified;
        }

        bool restrictedEligible = metadataVerified;
        bool restrictedAuthorized = metadataVerified && restrictedQualificationRequested;
        bool liveQualCompleted = metadataVerified && operatorQualificationComplete;
        bool generalProdAuthorized = metadataVerified && operatorQualificationComplete;

        return baseAssessment with
        {
            IsTrustedForRealElevation = trustedForRealElevation,
            StatusCode = statusCode,
            OwnerTrusted = ownerTrusted,
            AncestorDirsTrusted = ancestorsTrusted,
            DependenciesTrusted = depsTrusted,
            ReparsePointsAbsent = reparseAbsent,
            EnvironmentAndCwdSafe = envSafe,
            TrustTier = tier,
            CanonicalExecutableSha256 = canonicalSha,
            Prerequisites = prereqs.Distinct(StringComparer.Ordinal).ToList(),
            ProtectedDeploymentMetadataVerified = metadataVerified,
            RestrictedQualificationEligible = restrictedEligible,
            RestrictedQualificationAuthorized = restrictedAuthorized,
            LiveQualificationCompleted = liveQualCompleted,
            GeneralProductionExecutionAuthorized = generalProdAuthorized
        };
    }

    private static bool HasReparsePointInPathChain(string fullPath)
    {
        try
        {
            if (File.Exists(fullPath) && (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
                return true;
            var dir = new DirectoryInfo(Path.GetDirectoryName(fullPath)!);
            while (dir is not null)
            {
                if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                    return true;
                dir = dir.Parent;
            }
            return false;
        }
        catch { return true; } // Fail closed
    }

    public static bool HasReparsePointInPathChainPublic(string path) => HasReparsePointInPathChain(path);
    public static bool AreAncestorDirectoriesProtectedPublic(string directoryPath) => OperatingSystem.IsWindows() && AreAncestorDirectoriesProtected(directoryPath);

    public static bool IsTrustedAdminOwnerPublic(string path) =>
        OperatingSystem.IsWindows() && IsTrustedAdminOwner(path);

    public static bool IsPathWritableByNonAdminsPublic(string path)
    {
        if (!OperatingSystem.IsWindows()) return true;
        try
        {
            System.Security.AccessControl.FileSystemSecurity acl = File.Exists(path)
                ? new FileInfo(path).GetAccessControl()
                : new DirectoryInfo(path).GetAccessControl();
            return IsAclWritableByNonAdmins(acl);
        }
        catch { return true; }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static System.Security.AccessControl.FileSystemRights AtomicWriteOrAclRights =>
        System.Security.AccessControl.FileSystemRights.WriteData |
        System.Security.AccessControl.FileSystemRights.AppendData |
        System.Security.AccessControl.FileSystemRights.WriteExtendedAttributes |
        System.Security.AccessControl.FileSystemRights.WriteAttributes |
        System.Security.AccessControl.FileSystemRights.Delete |
        System.Security.AccessControl.FileSystemRights.DeleteSubdirectoriesAndFiles |
        System.Security.AccessControl.FileSystemRights.ChangePermissions |
        System.Security.AccessControl.FileSystemRights.TakeOwnership;

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static bool IsTrustedAdministrativeSid(System.Security.Principal.SecurityIdentifier sid)
    {
        var admins = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid, null);
        var creatorOwner = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.CreatorOwnerSid, null);
        return sid == admins ||
               sid == system ||
               sid == creatorOwner ||
               string.Equals(sid.Value, "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464", StringComparison.OrdinalIgnoreCase);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static bool IsAclWritableByNonAdminsForMaskAndSid(
        System.Security.AccessControl.FileSystemRights rights,
        System.Security.Principal.SecurityIdentifier sid)
    {
        if ((rights & AtomicWriteOrAclRights) == 0)
            return false;
        return !IsTrustedAdministrativeSid(sid);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool IsTrustedAdminOwner(string path)
    {
        try
        {
            var sec = File.Exists(path)
                ? (System.Security.AccessControl.FileSystemSecurity)new FileInfo(path).GetAccessControl()
                : new DirectoryInfo(path).GetAccessControl();
            var owner = sec.GetOwner(typeof(System.Security.Principal.SecurityIdentifier)) as System.Security.Principal.SecurityIdentifier;
            if (owner is null) return false;
            var admins = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null);
            var system = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid, null);
            return owner == admins || owner == system ||
                   string.Equals(owner.Value, "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool IsAclWritableByNonAdmins(System.Security.AccessControl.FileSystemSecurity acl)
    {
        foreach (System.Security.AccessControl.FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)))
        {
            if (rule.AccessControlType != System.Security.AccessControl.AccessControlType.Allow) continue;
            if (rule.IdentityReference is System.Security.Principal.SecurityIdentifier sid &&
                IsAclWritableByNonAdminsForMaskAndSid(rule.FileSystemRights, sid))
                return true;
        }
        return false;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool AreAncestorDirectoriesProtected(string startDir)
    {
        try
        {
            var dir = new DirectoryInfo(startDir);
            while (dir is not null && dir.Parent is not null)
            {
                if (!dir.Exists) return false;
                if (IsAclWritableByNonAdmins(dir.GetAccessControl()))
                    return false;
                dir = dir.Parent;
            }
            return true;
        }
        catch { return false; }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool AreBrokerFilesAndDependenciesProtected(string brokerDir, ref bool reparseAbsent)
    {
        try
        {
            foreach (string sub in Directory.EnumerateDirectories(brokerDir, "*", SearchOption.AllDirectories))
            {
                if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                {
                    reparseAbsent = false;
                    return false;
                }
                if (!IsTrustedAdminOwner(sub) || IsAclWritableByNonAdmins(new DirectoryInfo(sub).GetAccessControl()))
                    return false;
            }

            foreach (string file in Directory.EnumerateFiles(brokerDir, "*", SearchOption.AllDirectories))
            {
                string lower = file.ToLowerInvariant();
                if (!DependencyExtensions.Any(ext => lower.EndsWith(ext, StringComparison.Ordinal)))
                    continue;
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                {
                    reparseAbsent = false;
                    return false;
                }
                if (!IsTrustedAdminOwner(file) || IsAclWritableByNonAdmins(new FileInfo(file).GetAccessControl()))
                    return false;
            }
            return true;
        }
        catch { return false; }
    }
}
