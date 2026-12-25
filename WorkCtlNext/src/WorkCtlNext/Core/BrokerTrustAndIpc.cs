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

    public static BrokerTrustAssessment AssessBrokerExecutable(string? explicitBrokerPath = null)
    {
        var prereqs = new List<string>();
        string? candidatePath = explicitBrokerPath;
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            string baseDir = AppContext.BaseDirectory;
            candidatePath = Path.Combine(baseDir, "WorkCtl.ElevationBroker.exe");
        }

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
                    var usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
                    var authUsersSid = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
                    var everyoneSid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
                    string? currentUserSid = WindowsIdentity.GetCurrent().User?.Value;

                    bool anyNonAdminWrite = false;
                    foreach (FileSystemAccessRule rule in rules)
                    {
                        if (rule.AccessControlType != AccessControlType.Allow) continue;
                        bool hasWrite = (rule.FileSystemRights & (FileSystemRights.Write | FileSystemRights.Modify | FileSystemRights.FullControl | FileSystemRights.WriteData | FileSystemRights.CreateFiles)) != 0;
                        if (!hasWrite) continue;

                        if (rule.IdentityReference is SecurityIdentifier sid)
                        {
                            if (sid == usersSid || sid == authUsersSid || sid == everyoneSid ||
                                (!string.IsNullOrEmpty(currentUserSid) && string.Equals(sid.Value, currentUserSid, StringComparison.OrdinalIgnoreCase)))
                            {
                                anyNonAdminWrite = true;
                                break;
                            }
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