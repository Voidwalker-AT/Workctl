using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using WorkCtlNext.Providers;

namespace WorkCtlNext.Core;

/// <summary>
/// Production SC.4 / SC.4.1 single-operation elevation broker engine.
/// Shared identically by WorkCtl.ElevationBroker.exe and controlled non-elevated qualification.
/// Enforces verified caller identity binding, cross-launch persistent nonce replay protection,
/// broker-authoritative confirmation prompts, shared start-stage preconditions on restart,
/// fail-closed load-order group handling, and post-confirmation final TOCTOU revalidation.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record QualificationFixtureManifest(
    string SchemaVersion,
    string ServiceName,
    string CanonicalExecutablePath,
    string ExpectedExecutableSha256,
    string RequiredServiceAccount,
    string RequiredStartupType,
    string RequiredServiceType,
    string RequiredLaunchProtection,
    IReadOnlyDictionary<string, string> RequiredFilesSha256);

public sealed record QualificationManifestLoadResult(
    bool Loaded,
    QualificationFixtureManifest? Manifest,
    string ReasonCode,
    string Detail);

public sealed record QualificationExecutableVerificationResult(
    bool Verified,
    string ReasonCode,
    string Detail,
    string? CanonicalPath,
    string? ObservedSha256);

public interface IQualificationExecutableVerifier
{
    QualificationExecutableVerificationResult Verify(
        string? rawServiceBinaryPath,
        string approvedExecutablePath,
        string? expectedSha256,
        bool requireProtectedStorage);
}

public sealed class DefaultQualificationExecutableVerifier : IQualificationExecutableVerifier
{
    public static bool TryExtractExactExecutablePath(string? rawBinaryPath, out string? canonicalPath, out string? error)
    {
        canonicalPath = null;
        error = null;
        if (string.IsNullOrWhiteSpace(rawBinaryPath))
        {
            error = "Service binary path is empty.";
            return false;
        }
        string trimmed = rawBinaryPath.Trim();
        string extracted;
        if (trimmed.StartsWith('"'))
        {
            int endQuote = trimmed.IndexOf('"', 1);
            if (endQuote <= 1) { error = "Service binary path has unterminated quote."; return false; }
            if (!string.IsNullOrEmpty(trimmed[(endQuote + 1)..].Trim()))
            {
                error = "Qualification service binary path must not include command-line arguments.";
                return false;
            }
            extracted = trimmed[1..endQuote];
        }
        else
        {
            if (trimmed.Any(char.IsWhiteSpace))
            {
                error = "Qualification service binary path containing whitespace must be unambiguously double-quoted with zero arguments.";
                return false;
            }
            extracted = trimmed;
        }
        if (extracted.Contains('"')) { error = "Service binary path contains unexpected quote characters."; return false; }
        if (!Path.IsPathRooted(extracted)) { error = "Service binary path must be an absolute path."; return false; }
        try { canonicalPath = Path.GetFullPath(extracted); return true; }
        catch (Exception ex) { error = $"Invalid executable path syntax: {ex.Message}"; return false; }
    }

    public QualificationExecutableVerificationResult Verify(
        string? rawServiceBinaryPath,
        string approvedExecutablePath,
        string? expectedSha256,
        bool requireProtectedStorage)
    {
        if (!TryExtractExactExecutablePath(rawServiceBinaryPath, out string? canonical, out string? parseErr) || canonical is null)
            return new(false, "QUALIFICATION_EXECUTABLE_PATH_INVALID", parseErr ?? "Invalid binary path.", null, null);

        string approvedFull = Path.GetFullPath(approvedExecutablePath);
        if (!string.Equals(canonical, approvedFull, StringComparison.OrdinalIgnoreCase))
            return new(false, "QUALIFICATION_EXECUTABLE_LOCATION_MISMATCH",
                $"Service executable '{canonical}' does not match exact approved qualification path '{approvedFull}'.", canonical, null);

        if (!File.Exists(canonical))
            return new(false, "QUALIFICATION_EXECUTABLE_MISSING",
                $"Approved qualification executable '{canonical}' does not exist on disk.", canonical, null);

        if (BrokerDeploymentTrustHardening.HasReparsePointInPathChainPublic(canonical))
            return new(false, "QUALIFICATION_EXECUTABLE_REPARSE_DETECTED",
                "Reparse point / symlink / junction detected in qualification executable path chain.", canonical, null);

        if (requireProtectedStorage && OperatingSystem.IsWindows())
        {
            string? dir = Path.GetDirectoryName(canonical);
            if (string.IsNullOrWhiteSpace(dir) ||
                !BrokerDeploymentTrustHardening.AreAncestorDirectoriesProtectedPublic(dir) ||
                !BrokerDeploymentTrustHardening.IsTrustedAdminOwnerPublic(canonical) ||
                BrokerDeploymentTrustHardening.IsPathWritableByNonAdminsPublic(canonical) ||
                !BrokerDeploymentTrustHardening.IsTrustedAdminOwnerPublic(dir) ||
                BrokerDeploymentTrustHardening.IsPathWritableByNonAdminsPublic(dir))
            {
                return new(false, "QUALIFICATION_EXECUTABLE_UNPROTECTED",
                    $"Qualification executable '{canonical}' is not in administrator-protected, non-admin-read-only storage.", canonical, null);
            }
        }

        string observedSha;
        try
        {
            using var fs = File.OpenRead(canonical);
            observedSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs)).ToLowerInvariant();
        }
        catch (Exception ex)
        {
            return new(false, "QUALIFICATION_EXECUTABLE_HASH_UNAVAILABLE", $"Failed to compute SHA-256: {ex.Message}", canonical, null);
        }

        if (string.IsNullOrWhiteSpace(expectedSha256) || expectedSha256.Trim().Length != 64)
            return new(false, "QUALIFICATION_EXECUTABLE_HASH_MISSING", "Expected 64-character hex SHA-256 content identity is required.", canonical, observedSha);

        if (!string.Equals(observedSha, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            return new(false, "QUALIFICATION_EXECUTABLE_HASH_MISMATCH", $"Qualification executable SHA-256 mismatch (expected '{expectedSha256}', observed '{observedSha}').", canonical, observedSha);

        return new(true, "QUALIFICATION_EXECUTABLE_VERIFIED", "Exact qualification executable path, protection, and SHA-256 content identity verified.", canonical, observedSha);
    }

    private static readonly string[] CoreRequiredFixtureFiles =
    [
        "QualDisposableTestSvc.exe",
        "QualDisposableTestSvc.dll",
        "QualDisposableTestSvc.deps.json",
        "QualDisposableTestSvc.runtimeconfig.json"
    ];

    public static QualificationManifestLoadResult LoadAndVerifyManifest(string manifestPath, bool requireProtectedStorage)
    {
        if (string.IsNullOrWhiteSpace(manifestPath) || !Path.IsPathRooted(manifestPath))
            return new(false, null, "QUALIFICATION_FIXTURE_MANIFEST_PATH_INVALID", "Qualification fixture manifest path must be absolute.");
        string fullPath = Path.GetFullPath(manifestPath);
        if (!File.Exists(fullPath))
            return new(false, null, "QUALIFICATION_FIXTURE_MANIFEST_MISSING", $"Administrator-controlled qualification fixture manifest not found at '{fullPath}'.");
        if (BrokerDeploymentTrustHardening.HasReparsePointInPathChainPublic(fullPath))
            return new(false, null, "QUALIFICATION_FIXTURE_MANIFEST_REPARSE_DETECTED", "Reparse point detected in qualification fixture manifest path chain.");

        if (requireProtectedStorage && OperatingSystem.IsWindows())
        {
            string? dir = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrWhiteSpace(dir) ||
                !BrokerDeploymentTrustHardening.AreAncestorDirectoriesProtectedPublic(dir) ||
                !BrokerDeploymentTrustHardening.IsTrustedAdminOwnerPublic(fullPath) ||
                BrokerDeploymentTrustHardening.IsPathWritableByNonAdminsPublic(fullPath) ||
                !BrokerDeploymentTrustHardening.IsTrustedAdminOwnerPublic(dir) ||
                BrokerDeploymentTrustHardening.IsPathWritableByNonAdminsPublic(dir))
            {
                return new(false, null, "QUALIFICATION_FIXTURE_MANIFEST_UNPROTECTED",
                    $"Qualification fixture manifest '{fullPath}' is not in administrator-protected, non-admin-read-only storage.");
            }
        }

        try
        {
            byte[] raw = File.ReadAllBytes(fullPath);
            if (raw.Length == 0 || raw.Length > 64 * 1024)
                return new(false, null, "QUALIFICATION_FIXTURE_MANIFEST_INVALID", "Qualification fixture manifest is empty or exceeds 64 KB bound.");
            var manifest = JsonSerializer.Deserialize<QualificationFixtureManifest>(raw, BrokerIpcFraming.StrictJsonOptions);
            if (manifest is null ||
                string.IsNullOrWhiteSpace(manifest.CanonicalExecutablePath) ||
                string.IsNullOrWhiteSpace(manifest.ExpectedExecutableSha256) ||
                manifest.ExpectedExecutableSha256.Trim().Length != 64 ||
                manifest.RequiredFilesSha256 is null ||
                manifest.RequiredFilesSha256.Count == 0)
            {
                return new(false, null, "QUALIFICATION_FIXTURE_MANIFEST_INVALID", "Qualification fixture manifest is missing required identity or dependency hashes.");
            }

            foreach (string reqFile in CoreRequiredFixtureFiles)
            {
                bool found = manifest.RequiredFilesSha256.Keys.Any(k => string.Equals(k, reqFile, StringComparison.OrdinalIgnoreCase));
                if (!found)
                    return new(false, null, "QUALIFICATION_FIXTURE_MANIFEST_INCOMPLETE",
                        $"Qualification fixture manifest must bind required core file '{reqFile}'.");
            }

            return new(true, manifest, "QUALIFICATION_FIXTURE_MANIFEST_LOADED", "Administrator-controlled qualification fixture manifest loaded and verified.");
        }
        catch (Exception ex)
        {
            return new(false, null, "QUALIFICATION_FIXTURE_MANIFEST_INVALID", $"Failed to parse qualification fixture manifest: {ex.Message}");
        }
    }

    public QualificationExecutableVerificationResult VerifyWithManifest(
        string? rawServiceBinaryPath,
        string approvedExecutablePath,
        QualificationFixtureManifest manifest,
        bool requireProtectedStorage)
    {
        if (string.IsNullOrWhiteSpace(rawServiceBinaryPath) || !rawServiceBinaryPath.Trim().StartsWith('"'))
        {
            // If path has whitespace, TryExtractExactExecutablePath also rejects it; enforce unambiguous quoting whenever spaces exist.
            if (!string.IsNullOrWhiteSpace(rawServiceBinaryPath) && rawServiceBinaryPath.Trim().Any(char.IsWhiteSpace))
                return new(false, "QUALIFICATION_EXECUTABLE_PATH_UNQUOTED",
                    "Qualification service SCM binary path with whitespace must be unambiguously quoted with zero arguments.", null, null);
        }

        string manifestCanon = Path.GetFullPath(manifest.CanonicalExecutablePath);
        string approvedCanon = Path.GetFullPath(approvedExecutablePath);
        if (!string.Equals(manifestCanon, approvedCanon, StringComparison.OrdinalIgnoreCase))
            return new(false, "QUALIFICATION_MANIFEST_PATH_MISMATCH",
                $"Manifest executable path '{manifestCanon}' does not match approved qualification path '{approvedCanon}'.", manifestCanon, null);

        QualificationExecutableVerificationResult exeRes = Verify(
            rawServiceBinaryPath, manifestCanon, manifest.ExpectedExecutableSha256, requireProtectedStorage);
        if (!exeRes.Verified || exeRes.CanonicalPath is null)
            return exeRes;

        string? fixtureDir = Path.GetDirectoryName(exeRes.CanonicalPath);
        if (string.IsNullOrWhiteSpace(fixtureDir) || !Directory.Exists(fixtureDir))
            return new(false, "QUALIFICATION_FIXTURE_DIR_MISSING", "Qualification fixture directory does not exist.", exeRes.CanonicalPath, exeRes.ObservedSha256);

        string fixtureDirFull = Path.GetFullPath(fixtureDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var kvp in manifest.RequiredFilesSha256)
        {
            string relName = kvp.Key?.Trim() ?? string.Empty;
            string expectedHash = kvp.Value?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(relName) || Path.IsPathRooted(relName) || relName.Contains("..") || expectedHash.Length != 64)
                return new(false, "QUALIFICATION_FIXTURE_MANIFEST_INVALID",
                    $"Invalid dependency entry '{relName}' in qualification fixture manifest.", exeRes.CanonicalPath, exeRes.ObservedSha256);

            string depPath = Path.GetFullPath(Path.Combine(fixtureDir, relName));
            if (!depPath.StartsWith(fixtureDirFull, StringComparison.OrdinalIgnoreCase))
                return new(false, "QUALIFICATION_DEPENDENCY_PATH_ESCAPE",
                    $"Qualification dependency '{relName}' escapes fixture directory.", exeRes.CanonicalPath, exeRes.ObservedSha256);

            if (!File.Exists(depPath))
                return new(false, "QUALIFICATION_DEPENDENCY_MISSING",
                    $"Required qualification dependency '{relName}' is missing from '{fixtureDir}'.", exeRes.CanonicalPath, exeRes.ObservedSha256);

            if (BrokerDeploymentTrustHardening.HasReparsePointInPathChainPublic(depPath))
                return new(false, "QUALIFICATION_DEPENDENCY_REPARSE_DETECTED",
                    $"Reparse point detected in qualification dependency '{relName}'.", exeRes.CanonicalPath, exeRes.ObservedSha256);

            if (requireProtectedStorage && OperatingSystem.IsWindows())
            {
                if (!BrokerDeploymentTrustHardening.IsTrustedAdminOwnerPublic(depPath) ||
                    BrokerDeploymentTrustHardening.IsPathWritableByNonAdminsPublic(depPath))
                {
                    return new(false, "QUALIFICATION_DEPENDENCY_UNPROTECTED",
                        $"Qualification dependency '{relName}' is not administrator-owned and non-admin read-only.", exeRes.CanonicalPath, exeRes.ObservedSha256);
                }
            }

            string depObserved;
            try
            {
                using var fs = File.OpenRead(depPath);
                depObserved = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
            }
            catch (Exception ex)
            {
                return new(false, "QUALIFICATION_DEPENDENCY_HASH_UNAVAILABLE",
                    $"Failed to hash qualification dependency '{relName}': {ex.Message}", exeRes.CanonicalPath, exeRes.ObservedSha256);
            }

            if (!string.Equals(depObserved, expectedHash, StringComparison.OrdinalIgnoreCase))
                return new(false, "QUALIFICATION_DEPENDENCY_HASH_MISMATCH",
                    $"Qualification dependency '{relName}' SHA-256 mismatch (expected '{expectedHash}', observed '{depObserved}').", exeRes.CanonicalPath, exeRes.ObservedSha256);
        }

        return new(true, "QUALIFICATION_FIXTURE_MANIFEST_VERIFIED",
            $"Qualification executable and all {manifest.RequiredFilesSha256.Count} manifest-bound dependencies verified.",
            exeRes.CanonicalPath, exeRes.ObservedSha256);
    }
}

public sealed class ScopedElevationBrokerEngine
{
    private static readonly Regex ValidServiceNameRegex = new(@"^[A-Za-z0-9_.\-$]{1,128}$", RegexOptions.Compiled);

    private readonly INativeServiceControlBackend _backend;
    private readonly IElevatedConfirmationProvider _confirmation;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<int, CancellationToken, Task> _delayAsync;
    private readonly string _expectedCallerSid;
    private readonly int _expectedCallerSessionId;
    private readonly IReadOnlySet<string>? _operatorProtectedServices;
    private readonly IReadOnlySet<string>? _explicitlyRegisteredDisposableServices;
    private readonly BrokerNonceStore? _persistentNonceStore;
    private readonly Func<int, long, (bool Alive, string? Error)>? _liveCallerVerifier;
    private readonly bool _enforceExclusiveQualificationScope;
    private readonly IQualificationExecutableVerifier _qualificationExecutableVerifier;
    private readonly string _approvedQualificationExePath;
    private readonly string? _pinnedQualificationExeSha256;
    private readonly bool _requireProtectedQualificationExecutable;
    private readonly QualificationFixtureManifest? _qualificationFixtureManifest;
    private readonly bool _requireIndependentFixtureTrust;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _usedNonces = new(StringComparer.Ordinal);
    private readonly List<ServiceAuditReceipt> _auditReceipts = [];
    private int _operationExecutedFlag;

    public ScopedElevationBrokerEngine(
        INativeServiceControlBackend backend,
        IElevatedConfirmationProvider confirmation,
        string expectedCallerSid,
        int expectedCallerSessionId,
        Func<DateTimeOffset>? clock = null,
        Func<int, CancellationToken, Task>? delayAsync = null,
        IReadOnlySet<string>? operatorProtectedServices = null,
        BrokerNonceStore? persistentNonceStore = null,
        Func<int, long, (bool Alive, string? Error)>? liveCallerVerifier = null,
        IReadOnlySet<string>? explicitlyRegisteredDisposableServices = null,
        bool enforceExclusiveQualificationScope = false,
        IQualificationExecutableVerifier? qualificationExecutableVerifier = null,
        string? approvedQualificationExePath = null,
        string? pinnedQualificationExeSha256 = null,
        bool requireProtectedQualificationExecutable = true,
        QualificationFixtureManifest? qualificationFixtureManifest = null,
        bool requireIndependentFixtureTrust = false)
    {
        _backend = backend;
        _confirmation = confirmation;
        _expectedCallerSid = expectedCallerSid;
        _expectedCallerSessionId = expectedCallerSessionId;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _delayAsync = delayAsync ?? ((ms, ct) => Task.Delay(ms, ct));
        _operatorProtectedServices = operatorProtectedServices;
        _persistentNonceStore = persistentNonceStore;
        _liveCallerVerifier = liveCallerVerifier;
        _explicitlyRegisteredDisposableServices = explicitlyRegisteredDisposableServices;
        _enforceExclusiveQualificationScope = enforceExclusiveQualificationScope;
        _qualificationExecutableVerifier = qualificationExecutableVerifier ?? new DefaultQualificationExecutableVerifier();
        _approvedQualificationExePath = string.IsNullOrWhiteSpace(approvedQualificationExePath)
            ? BrokerProtocolConstants.ApprovedQualificationServiceExePath
            : approvedQualificationExePath;
        _pinnedQualificationExeSha256 = pinnedQualificationExeSha256;
        _requireProtectedQualificationExecutable = requireProtectedQualificationExecutable;
        _qualificationFixtureManifest = qualificationFixtureManifest;
        _requireIndependentFixtureTrust = requireIndependentFixtureTrust;
    }

    public IReadOnlyList<ServiceAuditReceipt> AuditReceipts => _auditReceipts;
    public AuthoritativeConfirmationPrompt? LastAuthoritativePrompt { get; private set; }

    public async Task<BrokerResponse> ExecuteSingleOperationAsync(
        BrokerRequest request,
        CancellationToken ct = default,
        int pollBudgetMs = BrokerProtocolConstants.DefaultPollBudgetMs,
        bool enforceSingleOperationPerLaunch = true,
        BrokerClientIdentity? verifiedClient = null)
    {
        var sw = Stopwatch.StartNew();
        DateTimeOffset now = _clock();

        if (enforceSingleOperationPerLaunch && Interlocked.Exchange(ref _operationExecutedFlag, 1) != 0)
            return Reject(request, "CONCURRENT_OR_SECOND_REQUEST_REJECTED",
                "Broker executes at most one operation per launch; concurrent or subsequent requests are rejected.", sw, now);

        if (ct.IsCancellationRequested)
            return Reject(request, "CANCELLED_BEFORE_AUTHORIZATION",
                "Operation cancelled before authorization.", sw, now,
                status: ServiceMutationOutcomeStatus.CancelledBeforeAuthorization,
                cancelStatus: ServiceMutationOutcomeStatus.CancelledBeforeAuthorization);

        if (!string.Equals(request.ProtocolVersion, BrokerProtocolConstants.ProtocolVersion, StringComparison.Ordinal))
            return Reject(request, "UNSUPPORTED_PROTOCOL_VERSION", $"Unsupported protocol version '{request.ProtocolVersion}'.", sw, now);

        if (string.IsNullOrWhiteSpace(request.RequestId) || string.IsNullOrWhiteSpace(request.Nonce) || request.Nonce.Length < 12)
            return Reject(request, "INVALID_REQUEST_IDENTITY", "RequestId and single-use Nonce (>=12 chars) are required.", sw, now);

        if (!BrokerProtocolConstants.AllowedCapabilities.Contains(request.CapabilityId, StringComparer.OrdinalIgnoreCase))
            return Reject(request, "CAPABILITY_NOT_ALLOWLISTED", $"Capability '{request.CapabilityId}' is not on the SC.4 allowlist.", sw, now);

        string expectedOp = request.CapabilityId.ToLowerInvariant() switch
        {
            "svc.start" => "start",
            "svc.stop" => "stop",
            "svc.restart" => "restart",
            _ => string.Empty
        };
        if (!string.Equals(request.Operation, expectedOp, StringComparison.OrdinalIgnoreCase))
            return Reject(request, "OPERATION_MISMATCH", $"Operation '{request.Operation}' does not match capability '{request.CapabilityId}'.", sw, now);

        if (string.IsNullOrWhiteSpace(request.CanonicalServiceName) || !ValidServiceNameRegex.IsMatch(request.CanonicalServiceName))
            return Reject(request, "INVALID_SERVICE_NAME", "Service name failed strict canonical syntax validation.", sw, now);

        if (_enforceExclusiveQualificationScope)
        {
            if (!request.QualificationMode ||
                !string.Equals(request.CanonicalServiceName, BrokerProtocolConstants.QualificationServiceName, StringComparison.OrdinalIgnoreCase))
            {
                return Reject(request, "QUALIFICATION_SCOPE_VIOLATION",
                    $"Exclusive broker qualification scope permits only '{BrokerProtocolConstants.QualificationServiceName}' with QualificationMode=true; rejected '{request.CanonicalServiceName}' (QualificationMode={request.QualificationMode}).",
                    sw, now);
            }
        }

        if (request.ExpiresAtUtc <= now)
            return Reject(request, "REQUEST_EXPIRED", $"Request expired at {request.ExpiresAtUtc:O}.", sw, now);
        if ((request.ExpiresAtUtc - request.CreatedAtUtc).TotalSeconds > BrokerProtocolConstants.MaxRequestLifetimeSeconds ||
            request.CreatedAtUtc > now.AddSeconds(30))
            return Reject(request, "INVALID_REQUEST_LIFETIME", "Request lifetime exceeds broker bounds.", sw, now);

        // SC41-02: Bind verified pipe/client identity to request caller fields.
        if (verifiedClient is not null)
        {
            if (request.CallerPid != verifiedClient.Pid ||
                request.CallerSessionId != verifiedClient.SessionId ||
                !string.Equals(request.CallerUserSid, verifiedClient.UserSid, StringComparison.OrdinalIgnoreCase))
            {
                return Reject(request, "CALLER_IDENTITY_MISMATCH",
                    $"Verified IPC client (PID={verifiedClient.Pid}, Session={verifiedClient.SessionId}) does not match request caller metadata.", sw, now);
            }
            if (request.CallerCreationTicks.HasValue && request.CallerCreationTicks.Value != verifiedClient.CreationTicks)
            {
                return Reject(request, "CALLER_CREATION_TIME_MISMATCH",
                    "Verified IPC client process creation timestamp does not match request metadata (possible PID reuse).", sw, now);
            }
        }

        if (!string.Equals(request.CallerUserSid, _expectedCallerSid, StringComparison.OrdinalIgnoreCase) ||
            request.CallerSessionId != _expectedCallerSessionId ||
            request.CallerPid <= 0)
            return Reject(request, "UNAUTHORIZED_CALLER_IDENTITY", "Caller SID, session ID, or PID failed broker verification.", sw, now);

        // In-process + cross-launch persistent nonce replay protection (V19).
        if (!_usedNonces.TryAdd(request.Nonce, request.ExpiresAtUtc))
            return Reject(request, "REPLAY_DETECTED", "Single-use request nonce was already seen; replay rejected.", sw, now);

        if (_persistentNonceStore is not null)
        {
            var nonceRes = _persistentNonceStore.TryConsumeNonce(request.Nonce, request.RequestId, request.CapabilityId, request.CanonicalServiceName, request.ExpiresAtUtc);
            if (!nonceRes.Accepted)
                return Reject(request, nonceRes.ReasonCode, nonceRes.Detail, sw, now);
        }

        ServiceQueryResult pre = _backend.InspectService(request.CanonicalServiceName);
        if (pre.NotFound) return Reject(request, "SERVICE_NOT_FOUND", $"Service '{request.CanonicalServiceName}' was not found.", sw, now);
        if (pre.AccessDenied) return Reject(request, "SERVICE_ACCESS_DENIED", $"Access denied inspecting '{request.CanonicalServiceName}'.", sw, now);
        if (pre.Service is null || pre.Error is not null) return Reject(request, "SERVICE_INSPECTION_FAILED", $"Service inspection failed: {pre.Error}.", sw, now);

        var live = pre.Service;
        BrokerResponse? preErr = ValidateServiceSnapshotAndPreconditions(request, live, expectedOp, sw, now);
        if (preErr is not null) return preErr;

        string op = expectedOp;
        if ((op == "start" && string.Equals(live.CurrentState, "RUNNING", StringComparison.OrdinalIgnoreCase)) ||
            (op == "stop" && string.Equals(live.CurrentState, "STOPPED", StringComparison.OrdinalIgnoreCase)))
        {
            var already = new BrokerResponse(
                BrokerProtocolConstants.ProtocolVersion, request.RequestId, ServiceMutationOutcomeStatus.AlreadyInDesiredState,
                false, false, request.CapabilityId, live.CanonicalServiceName, live.CurrentState, "NO_NATIVE_DISPATCH",
                live.CurrentState, ServiceMutationOutcomeStatus.AlreadyInDesiredState, "NONE", false, null, null,
                sw.ElapsedMilliseconds, 0, 0, null, $"Service '{live.CanonicalServiceName}' is already {live.CurrentState}.", _clock());
            RecordAudit(request, already);
            return already;
        }

        // SC41-06: Build broker-authoritative confirmation prompt strictly from live SCM metadata.
        // Untrusted client request.ExpectedConsequences is NEVER forwarded to confirmation.
        AuthoritativeConfirmationPrompt authPrompt = BuildAuthoritativeConfirmationPrompt(op, live, request.ExpiresAtUtc);
        LastAuthoritativePrompt = authPrompt;

        ElevatedConfirmationDecision conf = await _confirmation.ConfirmAsync(
            request, live, authPrompt.AuthoritativeConsequences, ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested)
            return Reject(request, "CANCELLED_BEFORE_DISPATCH", "Cancelled before native dispatch.", sw, _clock(), preState: live.CurrentState,
                status: ServiceMutationOutcomeStatus.CancelledBeforeDispatch, cancelStatus: ServiceMutationOutcomeStatus.CancelledBeforeDispatch);
        if (!conf.Confirmed)
            return Reject(request, conf.Code, conf.Detail, sw, _clock(), preState: live.CurrentState);

        // SC41-03 & SC41-07: Post-confirmation final revalidation immediately before native dispatch.
        DateTimeOffset postConfNow = _clock();
        if (request.ExpiresAtUtc <= postConfNow)
            return Reject(request, "REQUEST_EXPIRED_POST_CONFIRMATION",
                $"Request expired at {request.ExpiresAtUtc:O} before native dispatch could begin.", sw, postConfNow, preState: live.CurrentState);

        long? callerTicksToCheck = verifiedClient?.CreationTicks ?? request.CallerCreationTicks;
        if (_liveCallerVerifier is not null && callerTicksToCheck.HasValue)
        {
            var (alive, aliveErr) = _liveCallerVerifier(request.CallerPid, callerTicksToCheck.Value);
            if (!alive)
                return Reject(request, "CALLER_IDENTITY_CHANGED_POST_CONFIRMATION",
                    $"Caller process identity could not be re-verified before dispatch: {aliveErr ?? "process exited or PID reused"}.",
                    sw, postConfNow, preState: live.CurrentState);
        }

        ServiceQueryResult recheck = _backend.InspectService(request.CanonicalServiceName);
        if (recheck.NotFound || recheck.AccessDenied || recheck.Service is null || recheck.Error is not null)
            return Reject(request, "POST_CONFIRMATION_INSPECTION_FAILED",
                $"Final pre-dispatch service revalidation failed ({recheck.Error ?? (recheck.NotFound ? "NOT_FOUND" : "ACCESS_DENIED")}).",
                sw, postConfNow, preState: live.CurrentState);

        var fresh = recheck.Service;
        if (!string.Equals(fresh.CurrentState, live.CurrentState, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(fresh.StartupType, live.StartupType, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(fresh.ServiceType, live.ServiceType, StringComparison.OrdinalIgnoreCase))
        {
            return Reject(request, "SERVICE_DRIFT_POST_CONFIRMATION",
                $"Service metadata drifted during confirmation (state {live.CurrentState}->{fresh.CurrentState}, startup {live.StartupType}->{fresh.StartupType}); failing closed.",
                sw, postConfNow, preState: fresh.CurrentState);
        }

        BrokerResponse? postConfErr = ValidateServiceSnapshotAndPreconditions(request, fresh, op, sw, postConfNow);
        if (postConfErr is not null) return postConfErr;

        if (ct.IsCancellationRequested)
            return Reject(request, "CANCELLED_BEFORE_DISPATCH",
                "Operation cancelled immediately before native service dispatch; zero native calls issued.",
                sw, _clock(), preState: fresh.CurrentState,
                status: ServiceMutationOutcomeStatus.CancelledBeforeDispatch,
                cancelStatus: ServiceMutationOutcomeStatus.CancelledBeforeDispatch);

        if (op == "start") return await ExecuteSingleStepAsync(request, fresh.CurrentState, true, pollBudgetMs, sw, ct).ConfigureAwait(false);
        if (op == "stop") return await ExecuteSingleStepAsync(request, fresh.CurrentState, false, pollBudgetMs, sw, ct).ConfigureAwait(false);

        ServiceStepOutcome stopStep = string.Equals(fresh.CurrentState, "STOPPED", StringComparison.OrdinalIgnoreCase)
            ? new ServiceStepOutcome("stop", false, "ALREADY_STOPPED", ServiceMutationOutcomeStatus.AlreadyInDesiredState, "STOPPED", 0, 0, 0, "Already stopped.")
            : await RunStepAsync(fresh.CanonicalServiceName, false, pollBudgetMs / 2, ct).ConfigureAwait(false);

        if (!string.Equals(stopStep.VerificationStatus, ServiceMutationOutcomeStatus.VerifiedDesiredState, StringComparison.Ordinal) &&
            !string.Equals(stopStep.VerificationStatus, ServiceMutationOutcomeStatus.AlreadyInDesiredState, StringComparison.Ordinal))
        {
            var failStop = new BrokerResponse(
                BrokerProtocolConstants.ProtocolVersion, request.RequestId, stopStep.VerificationStatus,
                true, true, request.CapabilityId, fresh.CanonicalServiceName, fresh.CurrentState, stopStep.NativeResult,
                stopStep.ObservedStateAfter, stopStep.VerificationStatus,
                ct.IsCancellationRequested ? ServiceMutationOutcomeStatus.CancelledAfterDispatchPending : "NONE",
                false, stopStep, null, sw.ElapsedMilliseconds, stopStep.Win32Error, stopStep.ServiceSpecificError,
                stopStep.VerificationStatus, $"Restart aborted because stop phase ended in {stopStep.VerificationStatus}.", _clock());
            RecordAudit(request, failStop);
            return failStop;
        }

        if (ct.IsCancellationRequested)
        {
            var canc = new BrokerResponse(
                BrokerProtocolConstants.ProtocolVersion, request.RequestId, ServiceMutationOutcomeStatus.PartialRestartFailed,
                true, true, request.CapabilityId, fresh.CanonicalServiceName, fresh.CurrentState, "STOP_VERIFIED_START_CANCELLED",
                stopStep.ObservedStateAfter, ServiceMutationOutcomeStatus.PartialRestartFailed, ServiceMutationOutcomeStatus.CancelledBeforeDispatch,
                true, stopStep, null, sw.ElapsedMilliseconds, 0, 0, "PARTIAL_RESTART_CANCELLED_BEFORE_START",
                "Restart stopped service, but cancellation prevented start; service remains STOPPED.", _clock());
            RecordAudit(request, canc);
            return canc;
        }

        // SC41-04: Post-stop revalidation before dispatching restart's start phase.
        string? postStopFail = ValidatePostStopBeforeRestartStart(request, fresh.CanonicalServiceName, _clock());
        if (postStopFail is not null)
        {
            var partialFail = new BrokerResponse(
                BrokerProtocolConstants.ProtocolVersion, request.RequestId, ServiceMutationOutcomeStatus.PartialRestartFailed,
                true, true, request.CapabilityId, fresh.CanonicalServiceName, fresh.CurrentState, "STOP_VERIFIED_START_BLOCKED",
                stopStep.ObservedStateAfter, ServiceMutationOutcomeStatus.PartialRestartFailed, "NONE",
                true, stopStep, null, sw.ElapsedMilliseconds, 0, 0, "POST_STOP_REVALIDATION_FAILED",
                $"PARTIAL_RESTART_FAILED: service stopped, but pre-start revalidation blocked start ({postStopFail}).", _clock());
            RecordAudit(request, partialFail);
            return partialFail;
        }

        ServiceStepOutcome startStep = await RunStepAsync(fresh.CanonicalServiceName, true, pollBudgetMs / 2, ct).ConfigureAwait(false);
        bool startOk = string.Equals(startStep.VerificationStatus, ServiceMutationOutcomeStatus.VerifiedDesiredState, StringComparison.Ordinal);
        string finalStatus = startOk ? ServiceMutationOutcomeStatus.VerifiedDesiredState : ServiceMutationOutcomeStatus.PartialRestartFailed;
        var resp = new BrokerResponse(
            BrokerProtocolConstants.ProtocolVersion, request.RequestId, finalStatus, true, true,
            request.CapabilityId, fresh.CanonicalServiceName, fresh.CurrentState, startStep.NativeResult,
            startStep.ObservedStateAfter, finalStatus,
            ct.IsCancellationRequested ? ServiceMutationOutcomeStatus.CancelledAfterDispatchPending : "NONE",
            !startOk, stopStep, startStep, sw.ElapsedMilliseconds, startStep.Win32Error, startStep.ServiceSpecificError,
            startOk ? null : "PARTIAL_RESTART_FAILED",
            startOk ? $"Service '{fresh.CanonicalServiceName}' restarted and verified RUNNING."
                    : $"PARTIAL_RESTART_FAILED: stopped, but start ended in {startStep.VerificationStatus}.", _clock());
        RecordAudit(request, resp);
        return resp;
    }

    private BrokerResponse? ValidateServiceSnapshotAndPreconditions(
        BrokerRequest request,
        Win32ElevationAndServiceInterop.RawExtendedServiceRecord live,
        string op,
        Stopwatch sw,
        DateTimeOffset now)
    {
        if (!string.Equals(live.CanonicalServiceName, request.CanonicalServiceName, StringComparison.OrdinalIgnoreCase))
            return Reject(request, "SERVICE_IDENTITY_MISMATCH", $"Live service identity '{live.CanonicalServiceName}' does not match '{request.CanonicalServiceName}'.", sw, now, preState: live.CurrentState);
        if (!string.IsNullOrWhiteSpace(request.ExpectedCurrentState) &&
            !string.Equals(live.CurrentState, request.ExpectedCurrentState, StringComparison.OrdinalIgnoreCase))
            return Reject(request, "SERVICE_STATE_CHANGED", $"Service state changed: expected '{request.ExpectedCurrentState}', observed '{live.CurrentState}'.", sw, now, preState: live.CurrentState);
        if (!string.IsNullOrWhiteSpace(request.ExpectedStartupType) &&
            !string.Equals(live.StartupType, request.ExpectedStartupType, StringComparison.OrdinalIgnoreCase))
            return Reject(request, "SERVICE_CONFIG_CHANGED", $"Service startup type changed: expected '{request.ExpectedStartupType}', observed '{live.StartupType}'.", sw, now, preState: live.CurrentState);
        if (!string.IsNullOrWhiteSpace(request.ExpectedServiceType) &&
            !string.Equals(live.ServiceType, request.ExpectedServiceType, StringComparison.OrdinalIgnoreCase))
            return Reject(request, "SERVICE_TYPE_CHANGED", $"Service type changed: expected '{request.ExpectedServiceType}', observed '{live.ServiceType}'.", sw, now, preState: live.CurrentState);

        // GATE-08: Complete service identity & configuration binding
        if (!string.IsNullOrWhiteSpace(request.ExpectedBinaryPath) &&
            !string.Equals(live.BinaryPath, request.ExpectedBinaryPath, StringComparison.OrdinalIgnoreCase))
            return Reject(request, "SERVICE_BINARY_PATH_CHANGED", $"Service executable path changed: expected '{request.ExpectedBinaryPath}', observed '{live.BinaryPath}'.", sw, now, preState: live.CurrentState);
        if (!string.IsNullOrWhiteSpace(request.ExpectedServiceAccount) &&
            !string.Equals(live.ServiceAccount, request.ExpectedServiceAccount, StringComparison.OrdinalIgnoreCase))
            return Reject(request, "SERVICE_ACCOUNT_CHANGED", $"Service account changed: expected '{request.ExpectedServiceAccount}', observed '{live.ServiceAccount}'.", sw, now, preState: live.CurrentState);
        if (!string.IsNullOrWhiteSpace(request.ExpectedLaunchProtectionStatus) &&
            !string.Equals(live.LaunchProtectionStatus, request.ExpectedLaunchProtectionStatus, StringComparison.OrdinalIgnoreCase))
            return Reject(request, "SERVICE_LAUNCH_PROTECTION_CHANGED", $"Service launch protection changed: expected '{request.ExpectedLaunchProtectionStatus}', observed '{live.LaunchProtectionStatus}'.", sw, now, preState: live.CurrentState);
        if (!string.IsNullOrWhiteSpace(request.ExpectedConfigFingerprint) &&
            !string.IsNullOrWhiteSpace(live.ConfigFingerprint) &&
            !string.Equals(live.ConfigFingerprint, request.ExpectedConfigFingerprint, StringComparison.OrdinalIgnoreCase))
            return Reject(request, "SERVICE_CONFIG_FINGERPRINT_CHANGED", "Service configuration fingerprint drifted from authorized snapshot.", sw, now, preState: live.CurrentState);

        // OG-03 / OG-04: Exact verified disposable-service identity enforcement (zero substring matching).
        if (_enforceExclusiveQualificationScope || request.QualificationMode)
        {
            BrokerResponse? qualErr = ValidateVerifiedDisposableServiceIdentity(request, live, sw, now);
            if (qualErr is not null) return qualErr;
        }

        // GATE-03: Authoritative launch-protection status & conservative shared-host rejection wired in production
        ServiceProtectionDecision policy = ServiceProtectionPolicy.Evaluate(
            live, _operatorProtectedServices, launchProtectionStatus: live.LaunchProtectionStatus, rejectSharedHostProcess: true, explicitlyRegisteredDisposableServices: _explicitlyRegisteredDisposableServices);
        if (!policy.Allowed)
            return Reject(request, policy.ReasonCode, policy.ReasonMessage, sw, now, preState: live.CurrentState);

        if (op is "stop" or "restart")
        {
            var activeDeps = live.DependentServices.Where(d => !string.Equals(d.CurrentState, "STOPPED", StringComparison.OrdinalIgnoreCase)).ToList();
            if (activeDeps.Count > 0)
                return Reject(request, "ACTIVE_DEPENDENT_SERVICES_CONFLICT",
                    $"Cannot {op} '{live.CanonicalServiceName}': active dependent services ({string.Join(", ", activeDeps.Select(d => d.ServiceName))}).", sw, now, preState: live.CurrentState);
            if (string.Equals(live.CurrentState, "RUNNING", StringComparison.OrdinalIgnoreCase) &&
                !live.AcceptedControls.Contains("STOP", StringComparer.OrdinalIgnoreCase))
                return Reject(request, "SERVICE_DOES_NOT_ACCEPT_STOP", $"Service '{live.CanonicalServiceName}' does not accept STOP.", sw, now, preState: live.CurrentState);
        }

        // SC41-04 & SC41-05: Shared start-stage preconditions on start AND restart BEFORE stopping,
        // and fail-closed on '+' load-order dependency groups.
        if (op is "start" or "restart")
        {
            if (string.Equals(live.StartupType, "Disabled", StringComparison.OrdinalIgnoreCase))
                return Reject(request, "SERVICE_DISABLED", $"Service '{live.CanonicalServiceName}' is Disabled; cannot {op}.", sw, now, preState: live.CurrentState);

            var stoppedDeps = new List<string>();
            foreach (string depName in live.Dependencies)
            {
                if (string.IsNullOrWhiteSpace(depName)) continue;
                if (depName.StartsWith('+'))
                    return Reject(request, "UNRESOLVED_DEPENDENCY_GROUP",
                        $"Service '{live.CanonicalServiceName}' declares load-order dependency group '{depName}' which cannot be verified without implicit starts; failing closed.",
                        sw, now, preState: live.CurrentState);

                var depQ = _backend.InspectService(depName);
                if (depQ.Service is null)
                    return Reject(request, "DEPENDENCY_STATE_UNVERIFIED", $"Dependency '{depName}' could not be verified; failing closed.", sw, now, preState: live.CurrentState);
                if (!string.Equals(depQ.Service.CurrentState, "RUNNING", StringComparison.OrdinalIgnoreCase))
                    stoppedDeps.Add(depName);
            }
            if (stoppedDeps.Count > 0)
                return Reject(request, "STOPPED_DEPENDENCY_CONFLICT",
                    $"{op.ToUpperInvariant()} of '{live.CanonicalServiceName}' would implicitly start stopped dependencies ({string.Join(", ", stoppedDeps)}); blocked.", sw, now, preState: live.CurrentState);
        }

        return null;
    }

    private BrokerResponse? ValidateVerifiedDisposableServiceIdentity(
        BrokerRequest request,
        Win32ElevationAndServiceInterop.RawExtendedServiceRecord live,
        Stopwatch sw,
        DateTimeOffset now)
    {
        if (!string.Equals(live.CanonicalServiceName, BrokerProtocolConstants.QualificationServiceName, StringComparison.OrdinalIgnoreCase))
            return Reject(request, "QUALIFICATION_SCOPE_VIOLATION",
                $"Restricted qualification permits only canonical service '{BrokerProtocolConstants.QualificationServiceName}'; observed '{live.CanonicalServiceName}'.",
                sw, now, preState: live.CurrentState);

        if (string.IsNullOrWhiteSpace(live.BinaryPath) ||
            string.IsNullOrWhiteSpace(live.ServiceAccount) ||
            string.IsNullOrWhiteSpace(live.StartupType) ||
            string.IsNullOrWhiteSpace(live.ServiceType) ||
            string.IsNullOrWhiteSpace(live.LaunchProtectionStatus) ||
            string.IsNullOrWhiteSpace(live.ConfigFingerprint))
        {
            return Reject(request, "MISSING_REQUIRED_SERVICE_METADATA",
                "Required live service metadata (BinaryPath, ServiceAccount, StartupType, ServiceType, LaunchProtectionStatus, ConfigFingerprint) is incomplete; failing closed.",
                sw, now, preState: live.CurrentState);
        }

        bool ownProcOk = string.Equals(live.ServiceType, "OWN_PROCESS", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(live.ServiceType, "WIN32_OWN_PROCESS", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(live.ServiceType, "Win32OwnProcess", StringComparison.OrdinalIgnoreCase);
        if (!ownProcOk)
            return Reject(request, "QUALIFICATION_SERVICE_TYPE_INVALID",
                $"Qualification service must be standalone WIN32_OWN_PROCESS; observed '{live.ServiceType}'.",
                sw, now, preState: live.CurrentState);

        if (!string.Equals(live.ServiceAccount, BrokerProtocolConstants.ApprovedQualificationServiceAccount, StringComparison.OrdinalIgnoreCase))
            return Reject(request, "QUALIFICATION_SERVICE_ACCOUNT_INVALID",
                $"Qualification service must run under least-privileged account '{BrokerProtocolConstants.ApprovedQualificationServiceAccount}'; observed '{live.ServiceAccount}'.",
                sw, now, preState: live.CurrentState);

        if (!string.Equals(live.StartupType, BrokerProtocolConstants.ApprovedQualificationStartupType, StringComparison.OrdinalIgnoreCase))
            return Reject(request, "QUALIFICATION_SERVICE_STARTUP_INVALID",
                $"Qualification service must have '{BrokerProtocolConstants.ApprovedQualificationStartupType}' startup configuration; observed '{live.StartupType}'.",
                sw, now, preState: live.CurrentState);

        if (!string.Equals(live.LaunchProtectionStatus, BrokerProtocolConstants.ApprovedQualificationLaunchProtection, StringComparison.OrdinalIgnoreCase))
            return Reject(request, "QUALIFICATION_LAUNCH_PROTECTION_INVALID",
                $"Qualification service must have LaunchProtectionStatus='{BrokerProtocolConstants.ApprovedQualificationLaunchProtection}'; observed '{live.LaunchProtectionStatus}'.",
                sw, now, preState: live.CurrentState);

        if (live.Dependencies.Count > 0)
            return Reject(request, "QUALIFICATION_DEPENDENCIES_NOT_EMPTY",
                $"Qualification service must declare zero dependencies; observed {live.Dependencies.Count}.",
                sw, now, preState: live.CurrentState);

        QualificationExecutableVerificationResult exeCheck;
        if (_qualificationFixtureManifest is not null && _qualificationExecutableVerifier is DefaultQualificationExecutableVerifier defaultVerif)
        {
            exeCheck = defaultVerif.VerifyWithManifest(
                live.BinaryPath, _approvedQualificationExePath, _qualificationFixtureManifest, _requireProtectedQualificationExecutable);
        }
        else if (_requireIndependentFixtureTrust && string.IsNullOrWhiteSpace(_pinnedQualificationExeSha256))
        {
            return Reject(request, "QUALIFICATION_FIXTURE_MANIFEST_MISSING",
                "Independent administrator-controlled qualification fixture manifest is required; client-supplied hashes alone are never trusted as approved provenance.",
                sw, now, preState: live.CurrentState);
        }
        else
        {
            string? expectedSha = _pinnedQualificationExeSha256 ?? request.ExpectedExecutableSha256;
            exeCheck = _qualificationExecutableVerifier.Verify(
                live.BinaryPath, _approvedQualificationExePath, expectedSha, _requireProtectedQualificationExecutable);
        }

        if (!exeCheck.Verified)
            return Reject(request, exeCheck.ReasonCode, exeCheck.Detail, sw, now, preState: live.CurrentState);

        if (!string.IsNullOrWhiteSpace(request.ExpectedExecutableSha256) &&
            !string.Equals(exeCheck.ObservedSha256, request.ExpectedExecutableSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            return Reject(request, "QUALIFICATION_CLIENT_HASH_MISMATCH",
                "Client-supplied expected executable SHA-256 does not match independently verified qualification fixture hash.",
                sw, now, preState: live.CurrentState);

        string recomputedFp = Win32ElevationAndServiceInterop.ComputeServiceConfigFingerprint(
            live.CanonicalServiceName, live.BinaryPath, live.ServiceAccount, live.StartupType, live.ServiceType, live.LaunchProtectionStatus, live.Dependencies);
        if (!string.Equals(recomputedFp, live.ConfigFingerprint, StringComparison.OrdinalIgnoreCase))
            return Reject(request, "SERVICE_CONFIG_FINGERPRINT_MISMATCH",
                "Authoritative recomputed service configuration fingerprint does not match live snapshot.",
                sw, now, preState: live.CurrentState);

        return null;
    }

    private string? ValidatePostStopBeforeRestartStart(BrokerRequest request, string serviceName, DateTimeOffset now)
    {
        if (request.ExpiresAtUtc <= now)
            return "Request expired before restart start phase.";

        ServiceQueryResult q = _backend.InspectService(serviceName);
        if (q.Service is null || q.Error is not null)
            return $"Post-stop inspection failed: {q.Error ?? "unavailable"}";

        var s = q.Service;
        if (string.Equals(s.StartupType, "Disabled", StringComparison.OrdinalIgnoreCase))
            return "Service became Disabled after stop.";

        if (!string.IsNullOrWhiteSpace(request.ExpectedBinaryPath) &&
            !string.Equals(s.BinaryPath, request.ExpectedBinaryPath, StringComparison.OrdinalIgnoreCase))
            return "Service binary path changed after stop before restart start.";
        if (!string.IsNullOrWhiteSpace(request.ExpectedConfigFingerprint) &&
            !string.IsNullOrWhiteSpace(s.ConfigFingerprint) &&
            !string.Equals(s.ConfigFingerprint, request.ExpectedConfigFingerprint, StringComparison.OrdinalIgnoreCase))
            return "Service configuration fingerprint changed after stop before restart start.";
        if (_enforceExclusiveQualificationScope || request.QualificationMode)
        {
            var dummySw = Stopwatch.StartNew();
            BrokerResponse? qualReval = ValidateVerifiedDisposableServiceIdentity(request, s, dummySw, now);
            if (qualReval is not null)
                return $"Post-stop disposable service identity revalidation failed ({qualReval.ErrorCode}): {qualReval.Message}";
        }
        ServiceProtectionDecision pol = ServiceProtectionPolicy.Evaluate(
            s, _operatorProtectedServices, launchProtectionStatus: s.LaunchProtectionStatus, rejectSharedHostProcess: true, explicitlyRegisteredDisposableServices: _explicitlyRegisteredDisposableServices);
        if (!pol.Allowed)
            return $"Protection policy blocked start: {pol.ReasonCode}";

        foreach (string dep in s.Dependencies)
        {
            if (string.IsNullOrWhiteSpace(dep)) continue;
            if (dep.StartsWith('+')) return $"Unresolved dependency group '{dep}'.";
            var dq = _backend.InspectService(dep);
            if (dq.Service is null || !string.Equals(dq.Service.CurrentState, "RUNNING", StringComparison.OrdinalIgnoreCase))
                return $"Dependency '{dep}' is not RUNNING.";
        }

        return null;
    }

    public static AuthoritativeConfirmationPrompt BuildAuthoritativeConfirmationPrompt(
        string op,
        Win32ElevationAndServiceInterop.RawExtendedServiceRecord live,
        DateTimeOffset expiresAtUtc)
    {
        var activeDeps = live.DependentServices
            .Where(d => !string.Equals(d.CurrentState, "STOPPED", StringComparison.OrdinalIgnoreCase))
            .Select(d => $"{d.ServiceName} ({d.CurrentState})")
            .ToList();

        var consequences = new List<string>
        {
            $"Authoritative SCM target: canonical service '{live.CanonicalServiceName}' (Display='{live.DisplayName}', Type={live.ServiceType}, Startup={live.StartupType}).",
            $"Requested operation: {op.ToUpperInvariant()} from verified current state {live.CurrentState}.",
            $"Declared dependencies: {(live.Dependencies.Count > 0 ? string.Join(", ", live.Dependencies) : "none")}."
        };

        var irreversible = new List<string>();
        if (op is "stop" or "restart")
            irreversible.Add("Active connections, in-memory state, or in-flight work held by this service will be interrupted and cannot be automatically rolled back.");
        if (op is "start" or "restart")
            irreversible.Add("Service process will execute under its configured Windows service account upon start.");

        consequences.AddRange(irreversible);

        return new AuthoritativeConfirmationPrompt(
            CanonicalServiceName: live.CanonicalServiceName,
            Operation: op,
            CurrentVerifiedState: live.CurrentState,
            RelevantDependencies: live.Dependencies,
            ActiveDependentServices: activeDeps,
            AuthoritativeConsequences: consequences,
            IrreversibleEffects: irreversible,
            RequiredPrivilege: "SCOPED_ELEVATED_BROKER",
            ExpiresAtUtc: expiresAtUtc);
    }

    private async Task<BrokerResponse> ExecuteSingleStepAsync(BrokerRequest request, string preState, bool isStart, int pollBudgetMs, Stopwatch sw, CancellationToken ct)
    {
        ServiceStepOutcome step = await RunStepAsync(request.CanonicalServiceName, isStart, pollBudgetMs, ct).ConfigureAwait(false);
        var resp = new BrokerResponse(
            BrokerProtocolConstants.ProtocolVersion, request.RequestId, step.VerificationStatus, true, true,
            request.CapabilityId, request.CanonicalServiceName, preState, step.NativeResult, step.ObservedStateAfter,
            step.VerificationStatus, ct.IsCancellationRequested ? ServiceMutationOutcomeStatus.CancelledAfterDispatchPending : "NONE",
            false, isStart ? null : step, isStart ? step : null, sw.ElapsedMilliseconds, step.Win32Error, step.ServiceSpecificError,
            step.VerificationStatus == ServiceMutationOutcomeStatus.VerifiedDesiredState ? null : step.VerificationStatus,
            step.Detail ?? step.VerificationStatus, _clock());
        RecordAudit(request, resp);
        return resp;
    }

    private async Task<ServiceStepOutcome> RunStepAsync(string serviceName, bool isStart, int pollBudgetMs, CancellationToken ct)
    {
        var stepSw = Stopwatch.StartNew();
        string stepName = isStart ? "start" : "stop";
        string desired = isStart ? "RUNNING" : "STOPPED";
        string pending = isStart ? "START_PENDING" : "STOP_PENDING";

        ServiceDispatchResult disp = isStart ? _backend.StartService(serviceName) : _backend.StopService(serviceName);
        if (!disp.Accepted)
            return new ServiceStepOutcome(stepName, false, ServiceMutationOutcomeStatus.NativeRequestRejected,
                ServiceMutationOutcomeStatus.NativeRequestRejected, null, disp.Win32Error, disp.ServiceSpecificError,
                stepSw.ElapsedMilliseconds, disp.Detail ?? $"Native {stepName} rejected (Win32={disp.Win32Error}).");

        int remainingMs = Math.Max(100, pollBudgetMs);
        string? lastObserved = null;
        for (int iter = 0; iter < 40 && remainingMs > 0; iter++)
        {
            ServiceQueryResult q = _backend.InspectService(serviceName);
            if (q.Service is null || q.Error is not null)
                return new ServiceStepOutcome(stepName, true, ServiceMutationOutcomeStatus.NativeRequestAccepted,
                    ServiceMutationOutcomeStatus.VerificationUnavailable, lastObserved, 0, 0,
                    stepSw.ElapsedMilliseconds, $"Post-action status query failed ({q.Error ?? "unavailable"}).");

            lastObserved = q.Service.CurrentState;
            if (string.Equals(lastObserved, desired, StringComparison.OrdinalIgnoreCase))
                return new ServiceStepOutcome(stepName, true, ServiceMutationOutcomeStatus.NativeRequestAccepted,
                    ServiceMutationOutcomeStatus.VerifiedDesiredState, lastObserved, (int)q.Service.Win32ExitCode,
                    q.Service.ServiceSpecificExitCode, stepSw.ElapsedMilliseconds, $"Verified service '{serviceName}' reached {desired}.");

            if (ct.IsCancellationRequested)
                return new ServiceStepOutcome(stepName, true, ServiceMutationOutcomeStatus.NativeRequestAccepted,
                    ServiceMutationOutcomeStatus.CancelledAfterDispatchPending, lastObserved, 0, 0,
                    stepSw.ElapsedMilliseconds, $"Cancelled after dispatch; service currently {lastObserved}.");

            int waitSlice = q.Service.WaitHintMs > 0 ? Math.Clamp((int)(q.Service.WaitHintMs / 10), 50, 1000) : 150;
            waitSlice = Math.Min(waitSlice, remainingMs);
            try { await _delayAsync(waitSlice, ct).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                return new ServiceStepOutcome(stepName, true, ServiceMutationOutcomeStatus.NativeRequestAccepted,
                    ServiceMutationOutcomeStatus.CancelledAfterDispatchPending, lastObserved, 0, 0,
                    stepSw.ElapsedMilliseconds, $"Cancellation interrupted poll; last observed {lastObserved}.");
            }
            remainingMs -= waitSlice;
        }

        string st = string.Equals(lastObserved, pending, StringComparison.OrdinalIgnoreCase)
            ? ServiceMutationOutcomeStatus.TransitionPending : ServiceMutationOutcomeStatus.Timeout;
        return new ServiceStepOutcome(stepName, true, ServiceMutationOutcomeStatus.NativeRequestAccepted, st, lastObserved, 0, 0,
            stepSw.ElapsedMilliseconds, $"Poll budget elapsed without reaching {desired} (last observed: {lastObserved ?? "UNKNOWN"}).");
    }

    private BrokerResponse Reject(BrokerRequest req, string code, string msg, Stopwatch sw, DateTimeOffset now,
        string? preState = null, string? status = null, string cancelStatus = "NONE")
    {
        var resp = new BrokerResponse(BrokerProtocolConstants.ProtocolVersion, req.RequestId ?? string.Empty,
            status ?? ServiceMutationOutcomeStatus.Blocked, false, false, req.CapabilityId ?? string.Empty,
            req.CanonicalServiceName ?? string.Empty, preState, "NOT_DISPATCHED", preState,
            status ?? ServiceMutationOutcomeStatus.Blocked, cancelStatus, false, null, null,
            sw.ElapsedMilliseconds, 0, 0, code, msg, now);
        RecordAudit(req, resp);
        return resp;
    }

    private void RecordAudit(BrokerRequest req, BrokerResponse resp)
    {
        _auditReceipts.Add(new ServiceAuditReceipt(
            resp.RequestId, resp.CapabilityId, resp.CanonicalServiceName,
            $"sid_verified_session_{req.CallerSessionId}",
            resp.Authorized ? "AUTHORIZED_ELEVATED_CONFIRMED" : (resp.ErrorCode ?? "DENIED"),
            "SC4_SCOPED_ELEVATION_BROKER", resp.PreActionState, resp.NativeResult, resp.PostActionState,
            resp.VerificationStatus, resp.CancellationStatus, resp.DurationMs, resp.Win32Error, resp.ErrorCode, resp.CompletedAtUtc));
    }
}
