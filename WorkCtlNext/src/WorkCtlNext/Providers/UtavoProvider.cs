using System.Collections.Concurrent;
using System.Security.Cryptography;
using WorkCtlNext.Core;

namespace WorkCtlNext.Providers;

public sealed record UtavoStatusResult(
    ProviderStatus Status,
    string? ExecutablePath,
    string? Version,
    string? SummaryText,
    string? ErrorMessage);

/// <summary>
/// Read-only adapter for UTAVO (Universal Test and Verification Orchestrator).
/// Discovers installed utavo.exe via Scoop shims or PATH and exposes bounded status/doctor probes.
/// </summary>
public sealed class UtavoProvider
{
    private readonly IProcessRunner _runner;
    private static readonly ConcurrentDictionary<string, (long MtimeTicks, long Length, string Sha256)> s_exeShaCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// F-04: Bounded off-UI-thread SHA-256 identity computation keyed by (path, mtime, length)
    /// so replacing a provider binary at the same path invalidates the bound plan immediately.
    /// </summary>
    public static async Task<string?> ComputeBoundedExecutableSha256Async(string? exePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(exePath))
            return null;
        string full;
        try { full = Path.GetFullPath(exePath); }
        catch { return null; }
        if (!File.Exists(full))
            return null;

        try
        {
            var fi = new FileInfo(full);
            long mtime = fi.LastWriteTimeUtc.Ticks;
            long len = fi.Length;
            if (s_exeShaCache.TryGetValue(full, out var cached) && cached.MtimeTicks == mtime && cached.Length == len)
                return cached.Sha256;

            if (s_exeShaCache.Count > 16)
                s_exeShaCache.Clear();

            string sha = await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                using FileStream fs = new(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                byte[] hash = SHA256.HashData(fs);
                return Convert.ToHexString(hash).ToLowerInvariant();
            }, cancellationToken).ConfigureAwait(false);

            s_exeShaCache[full] = (mtime, len, sha);
            return sha;
        }
        catch
        {
            return null;
        }
    }

    public UtavoProvider(IProcessRunner runner)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
    }

    public static string? ResolveUtavoExecutable()
    {
        // Prefer actual resolved binary behind Scoop shim so provider identity is exact and unambiguous.
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string app = Path.Combine(userProfile, "scoop", "apps", "utavo", "current", "utavo.exe");
            if (File.Exists(app)) return app;
        }

        string? onPath = ProcessRunner.FindExecutableOnPath("utavo.exe");
        if (onPath is not null)
        {
            string? resolved = TryResolveScoopShimTarget(onPath);
            return resolved ?? onPath;
        }

        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string shim = Path.Combine(userProfile, "scoop", "shims", "utavo.exe");
            if (File.Exists(shim))
            {
                string? resolved = TryResolveScoopShimTarget(shim);
                return resolved ?? shim;
            }
        }
        return null;
    }

    /// <summary>
    /// Resolves the actual target executable behind a Scoop .shim file (if present alongside an .exe).
    /// Returns null if no valid .shim target exists.
    /// </summary>
    public static string? TryResolveScoopShimTarget(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            return null;

        try
        {
            string shimFile = Path.ChangeExtension(executablePath, ".shim");
            if (!File.Exists(shimFile))
                return null;

            foreach (string rawLine in File.ReadLines(shimFile))
            {
                string line = rawLine.Trim();
                if (!line.StartsWith("path", StringComparison.OrdinalIgnoreCase))
                    continue;
                int eq = line.IndexOf('=');
                if (eq < 0) continue;
                string candidate = line[(eq + 1)..].Trim().Trim('"');
                if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
        }
        catch
        {
            // Fall back to caller's original path on I/O errors.
        }
        return null;
    }

    public static (string EffectiveDbPath, bool IsIsolatedOverride, string SourceEnvVar) ResolveEffectiveDatabasePath()
    {
        string? utavoDbEnv = Environment.GetEnvironmentVariable("UTAVO_DB_PATH");
        if (!string.IsNullOrWhiteSpace(utavoDbEnv))
            return (utavoDbEnv.Trim(), true, "UTAVO_DB_PATH");

        string? legacyDbEnv = Environment.GetEnvironmentVariable("PROOFSTACK_DB_PATH");
        if (!string.IsNullOrWhiteSpace(legacyDbEnv))
            return (legacyDbEnv.Trim(), true, "PROOFSTACK_DB_PATH");

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string defaultPath = !string.IsNullOrWhiteSpace(localAppData)
            ? Path.Combine(localAppData, "utavo", "utavo.db")
            : "utavo.db";
        return (defaultPath, false, "default");
    }

    public async Task<UtavoStatusResult> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        string? exe = ResolveUtavoExecutable();
        if (exe is null)
            return new UtavoStatusResult(ProviderStatus.Unavailable, null, null, null, "utavo.exe not found on PATH or Scoop shims.");

        SubprocessResult verRes = await _runner.RunAsync(
            exe,
            ["--version"],
            workingDirectory: null,
            timeout: TimeSpan.FromSeconds(20),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (verRes.TimedOut)
            return new UtavoStatusResult(ProviderStatus.Timeout, exe, null, null, $"utavo --version timed out after 20s.{(string.IsNullOrWhiteSpace(verRes.Stderr) ? "" : " " + verRes.Stderr.Trim())}");
        if (verRes.StartFailed || verRes.ExitCode != 0)
            return new UtavoStatusResult(ProviderStatus.Error, exe, null, null, $"utavo --version failed (exit {verRes.ExitCode}).{(string.IsNullOrWhiteSpace(verRes.Stderr) ? "" : " " + verRes.Stderr.Trim())}");

        string version = verRes.Stdout.Trim();

        SubprocessResult infoRes = await _runner.RunAsync(
            exe,
            ["info"],
            workingDirectory: null,
            timeout: TimeSpan.FromSeconds(20),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (infoRes.TimedOut)
        {
            return new UtavoStatusResult(
                ProviderStatus.Available,
                exe,
                version,
                $"{version} (utavo info timed out)",
                "utavo info timed out; version verified.");
        }

        string summary = !infoRes.StartFailed && infoRes.ExitCode == 0
            ? infoRes.Stdout.Trim()
            : version;

        return new UtavoStatusResult(ProviderStatus.Available, exe, version, summary, null);
    }
}

/// <summary>
/// Distinguishes UTAVO provider health diagnostics, project inspection, verification planning,
/// approved verification execution, and historical verification result retrieval so non-verification
/// commands never report "PASSED".
/// </summary>
public enum VerificationOperationKind
{
    ProviderDiagnostics,
    ProjectInspection,
    VerificationPlanning,
    ProjectVerification,
    VerificationResults
}

public sealed record UtavoRegisteredProject(string ProjectId, string Path, string Name);

public enum UtavoProjectMatchKind
{
    ExactRoot,
    Subdirectory,
    NestedMostSpecific,
    Ambiguous,
    Unregistered,
    InvalidDirectory,
    ParseError
}

public sealed record UtavoProjectResolutionResult(
    UtavoProjectMatchKind MatchKind,
    UtavoRegisteredProject? MatchedProject,
    IReadOnlyList<UtavoRegisteredProject> Candidates,
    string Message)
{
    public bool IsResolved =>
        MatchedProject is not null &&
        MatchKind is UtavoProjectMatchKind.ExactRoot or UtavoProjectMatchKind.Subdirectory or UtavoProjectMatchKind.NestedMostSpecific;
}

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter))]
public enum UtavoVerificationVerdictKind
{
    Unknown,
    TransportFailed,
    PlanningFailed,
    Unavailable,
    Blocked,
    WrongProject,
    WrongPlan,
    MalformedResponse,
    IncompleteEvidence,
    Cancelled,
    QualificationPassedNoProjectSuite,
    QualificationFailed,
    ProjectSuitePassed,
    ProjectSuiteFailed,
    ProjectSuiteError
}

public sealed record UtavoSelectedSuiteInfo(
    string SuiteId,
    string SuiteName,
    string? DefinitionId,
    string? DefinitionName,
    string? Adapter,
    string? TargetPath,
    bool Approved);

public sealed record UtavoPlanBinding(
    string RealExecutablePath,
    string? ProviderVersion,
    string EffectiveDatabasePath,
    string RegisteredProjectId,
    string CanonicalProjectRoot,
    string ConsolidatedPlanId,
    IReadOnlyList<string> SelectedSuiteIds,
    string? Policy,
    long? Seed,
    long ContextGeneration,
    string? ExecutableSha256 = null)
{
    public bool Matches(UtavoPlanBinding? other, out string? mismatchReason)
    {
        mismatchReason = null;
        if (other is null)
        {
            mismatchReason = "No approved plan binding.";
            return false;
        }
        if (!string.Equals(RealExecutablePath, other.RealExecutablePath, StringComparison.OrdinalIgnoreCase))
        {
            mismatchReason = "UTAVO provider executable changed since planning.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(ExecutableSha256) || string.IsNullOrWhiteSpace(other.ExecutableSha256))
        {
            mismatchReason = "UTAVO provider executable binary identity (SHA-256) is unavailable and cannot be verified.";
            return false;
        }
        if (!string.Equals(ExecutableSha256.Trim(), other.ExecutableSha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            mismatchReason = "UTAVO provider executable binary identity (SHA-256) changed since planning.";
            return false;
        }
        if (!string.Equals(ProviderVersion ?? string.Empty, other.ProviderVersion ?? string.Empty, StringComparison.OrdinalIgnoreCase))
        {
            mismatchReason = "UTAVO provider version changed since planning.";
            return false;
        }
        if (!string.Equals(EffectiveDatabasePath, other.EffectiveDatabasePath, StringComparison.OrdinalIgnoreCase))
        {
            mismatchReason = "UTAVO database path changed since planning.";
            return false;
        }
        if (!string.Equals(RegisteredProjectId, other.RegisteredProjectId, StringComparison.OrdinalIgnoreCase))
        {
            mismatchReason = "Registered project ID changed since planning.";
            return false;
        }
        if (!string.Equals(CanonicalProjectRoot, other.CanonicalProjectRoot, StringComparison.OrdinalIgnoreCase))
        {
            mismatchReason = "Canonical project root changed since planning.";
            return false;
        }
        if (!string.Equals(ConsolidatedPlanId, other.ConsolidatedPlanId, StringComparison.OrdinalIgnoreCase))
        {
            mismatchReason = "Consolidated plan ID changed since planning.";
            return false;
        }
        if (ContextGeneration != other.ContextGeneration)
        {
            mismatchReason = "Workspace project context changed since planning.";
            return false;
        }
        if (!string.Equals(Policy ?? string.Empty, other.Policy ?? string.Empty, StringComparison.OrdinalIgnoreCase))
        {
            mismatchReason = "Verification policy changed since planning.";
            return false;
        }
        if (Seed != other.Seed)
        {
            mismatchReason = "Verification seed changed since planning.";
            return false;
        }
        if (!SelectedSuiteIds.OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .SequenceEqual(other.SelectedSuiteIds.OrderBy(s => s, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase))
        {
            mismatchReason = "Selected test suites changed since planning.";
            return false;
        }
        return true;
    }
}

public sealed record UtavoFailureLocation(
    string FilePath,
    int LineNumber,
    string? TestName,
    string Summary,
    string? RunId);

public sealed record UtavoVerifyPlanSummary(
    bool Succeeded,
    bool ConfigurationRequired,
    string? ProjectId,
    string? ConsolidatedPlanId,
    string Message,
    string? ProjectName = null,
    string? ProjectRoot = null,
    string? Policy = null,
    long? Seed = null,
    string? VerificationScope = null,
    IReadOnlyList<UtavoSelectedSuiteInfo>? SelectedSuites = null,
    IReadOnlyList<string>? BlockingIssues = null);

public sealed record UtavoVerifyReceiptSummary(
    bool Passed,
    bool ConfigurationRequired,
    string? RunId,
    string? Verdict,
    string? EvidencePath,
    string Summary,
    string? ProjectId = null,
    string? ConsolidatedPlanId = null,
    UtavoVerificationVerdictKind VerdictKind = UtavoVerificationVerdictKind.Unknown,
    string? ProjectName = null,
    string? Policy = null,
    bool? Approved = null,
    long? Seed = null,
    IReadOnlyList<string>? SelectedSuiteIds = null,
    string? QualificationVerdict = null,
    string? CapabilityVerdict = null,
    string? L4Verdict = null,
    IReadOnlyList<string>? L4RunIds = null,
    IReadOnlyDictionary<string, string>? L4EvidenceDirsByRunId = null,
    IReadOnlyList<UtavoFailureLocation>? FailureLocations = null,
    string? DisplayHeadline = null);

/// <summary>
/// Verified UTAVO v1.3.0 CLI argument builder and JSON response parser.
/// Enforces the real UTAVO verification lifecycle:
///   1) utavo project list --json (resolve registered project UUID by canonical directory)
///   2) utavo verify plan &lt;project_id&gt; --json (resolve consolidated_plan_id; never auto-invents plans)
///   3) utavo verify run &lt;project_id&gt; --approve --plan-id &lt;consolidated_plan_id&gt; --json
///   4) utavo verify list --project-id &lt;project_id&gt; --json / utavo verify show &lt;run_id&gt; --json
/// </summary>
public static class UtavoVerificationContract
{
    public static IReadOnlyList<string> BuildDiagnosticsArgs(string subcommand)
    {
        string sub = (subcommand ?? string.Empty).Trim().ToLowerInvariant();
        if (sub is not ("info" or "doctor"))
            throw new ArgumentException($"Unsupported UTAVO diagnostic subcommand '{subcommand}'.", nameof(subcommand));
        return [sub];
    }

    public static IReadOnlyList<string> BuildInspectArgs(string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
            throw new ArgumentException("Working directory is required for 'utavo inspect'.", nameof(workingDirectory));
        return ["inspect", workingDirectory];
    }

    public static IReadOnlyList<string> BuildProjectListArgs() => ["project", "list", "--json"];

    public static IReadOnlyList<string> BuildVerifyPlanArgs(string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            throw new ArgumentException("Registered UTAVO project UUID is required for 'utavo verify plan'.", nameof(projectId));
        return ["verify", "plan", projectId.Trim(), "--json"];
    }

    public static IReadOnlyList<string> BuildVerifyRunArgs(string projectId, string consolidatedPlanId)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            throw new ArgumentException("Registered UTAVO project UUID is required for 'utavo verify run'.", nameof(projectId));
        if (string.IsNullOrWhiteSpace(consolidatedPlanId))
            throw new ArgumentException("Approved consolidated_plan_id is required for 'utavo verify run'.", nameof(consolidatedPlanId));
        return ["verify", "run", projectId.Trim(), "--approve", "--plan-id", consolidatedPlanId.Trim(), "--json"];
    }

    public static IReadOnlyList<string> BuildVerifyListArgs(string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            throw new ArgumentException("Registered UTAVO project UUID is required for 'utavo verify list'.", nameof(projectId));
        return ["verify", "list", "--project-id", projectId.Trim(), "--json"];
    }

    public static IReadOnlyList<string> BuildVerifyShowArgs(string runId)
    {
        if (string.IsNullOrWhiteSpace(runId))
            throw new ArgumentException("UTAVO verification run UUID is required for 'utavo verify show'.", nameof(runId));
        return ["verify", "show", runId.Trim(), "--json"];
    }

    public static string FormatOutcomeLabel(VerificationOperationKind kind, int exitCode, bool timedOut, bool? receiptPassed = null, bool configurationRequired = false)
    {
        if (timedOut) return "TIMED OUT";
        if (configurationRequired) return "CONFIGURATION REQUIRED";
        return kind switch
        {
            VerificationOperationKind.ProviderDiagnostics =>
                exitCode == 0 ? "DIAGNOSTICS OK (exit 0)" : $"DIAGNOSTICS FAILED (exit {exitCode})",
            VerificationOperationKind.ProjectInspection =>
                exitCode == 0 ? "INSPECTION COMPLETE (exit 0)" : $"INSPECTION FAILED (exit {exitCode})",
            VerificationOperationKind.VerificationPlanning =>
                (exitCode == 0 && receiptPassed != false)
                    ? "PLAN READY (approval required)"
                    : (exitCode == 0 ? "PLAN INVALID (exit 0)" : $"PLAN UNAVAILABLE (exit {exitCode})"),
            VerificationOperationKind.VerificationResults =>
                exitCode == 0 ? "RESULTS LOADED (exit 0)" : $"RESULTS FAILED (exit {exitCode})",
            VerificationOperationKind.ProjectVerification =>
                (exitCode == 0 && receiptPassed == true)
                    ? "VERIFICATION PASSED (exit 0)"
                    : $"VERIFICATION FAILED (exit {exitCode})",
            _ => exitCode == 0 ? "COMPLETED (exit 0)" : $"FAILED (exit {exitCode})"
        };
    }

    public static UtavoProjectResolutionResult ResolveRegisteredProject(string projectListJson, string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
            return new UtavoProjectResolutionResult(UtavoProjectMatchKind.InvalidDirectory, null, [], "Working directory is empty.");

        string targetNorm;
        try
        {
            targetNorm = Path.GetFullPath(workingDirectory.Trim()).TrimEnd('\\', '/');
        }
        catch (Exception ex)
        {
            return new UtavoProjectResolutionResult(UtavoProjectMatchKind.InvalidDirectory, null, [], $"Invalid working directory: {ex.Message}");
        }

        if (string.IsNullOrWhiteSpace(projectListJson))
            return new UtavoProjectResolutionResult(UtavoProjectMatchKind.ParseError, null, [], "UTAVO project list output was empty.");

        try
        {
            using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(projectListJson);
            System.Text.Json.JsonElement arr = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
                ? doc.RootElement
                : (doc.RootElement.TryGetProperty("projects", out var p) && p.ValueKind == System.Text.Json.JsonValueKind.Array ? p : default);
            if (arr.ValueKind != System.Text.Json.JsonValueKind.Array)
                return new UtavoProjectResolutionResult(UtavoProjectMatchKind.ParseError, null, [], "UTAVO project list JSON did not contain an array of projects.");

            var exactMatches = new List<UtavoRegisteredProject>();
            var ancestorMatches = new List<UtavoRegisteredProject>();

            foreach (System.Text.Json.JsonElement item in arr.EnumerateArray())
            {
                if (item.ValueKind != System.Text.Json.JsonValueKind.Object)
                    continue;
                string? id = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == System.Text.Json.JsonValueKind.String ? idEl.GetString() : null;
                string? path = item.TryGetProperty("path", out var pathEl) && pathEl.ValueKind == System.Text.Json.JsonValueKind.String ? pathEl.GetString() : null;
                string? name = item.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == System.Text.Json.JsonValueKind.String ? nameEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(path))
                    continue;
                string candNorm;
                try { candNorm = Path.GetFullPath(path.Trim()).TrimEnd('\\', '/'); }
                catch { continue; }

                var proj = new UtavoRegisteredProject(id.Trim(), candNorm, string.IsNullOrWhiteSpace(name) ? Path.GetFileName(candNorm) : name.Trim());
                if (string.Equals(candNorm, targetNorm, StringComparison.OrdinalIgnoreCase))
                {
                    exactMatches.Add(proj);
                }
                else if (IsPathWithinDirectory(targetNorm, candNorm))
                {
                    ancestorMatches.Add(proj);
                }
            }

            if (exactMatches.Count == 1)
                return new UtavoProjectResolutionResult(UtavoProjectMatchKind.ExactRoot, exactMatches[0], exactMatches, $"Matched registered project root '{exactMatches[0].Name}'.");

            if (exactMatches.Count > 1)
                return new UtavoProjectResolutionResult(UtavoProjectMatchKind.Ambiguous, null, exactMatches, $"Ambiguous UTAVO registration: {exactMatches.Count} projects share root '{targetNorm}'.");

            if (ancestorMatches.Count == 1)
                return new UtavoProjectResolutionResult(UtavoProjectMatchKind.Subdirectory, ancestorMatches[0], ancestorMatches, $"Resolved subdirectory under registered project '{ancestorMatches[0].Name}' ({ancestorMatches[0].Path}).");

            if (ancestorMatches.Count > 1)
            {
                int maxLen = ancestorMatches.Max(m => m.Path.Length);
                List<UtavoRegisteredProject> deepest = ancestorMatches.Where(m => m.Path.Length == maxLen).ToList();
                if (deepest.Count == 1)
                    return new UtavoProjectResolutionResult(UtavoProjectMatchKind.NestedMostSpecific, deepest[0], ancestorMatches, $"Resolved nested subdirectory to most specific project '{deepest[0].Name}' ({deepest[0].Path}).");

                return new UtavoProjectResolutionResult(UtavoProjectMatchKind.Ambiguous, null, deepest, $"Ambiguous nested UTAVO registration: {deepest.Count} projects share deepest root '{deepest[0].Path}'.");
            }

            return new UtavoProjectResolutionResult(UtavoProjectMatchKind.Unregistered, null, [], $"Directory '{targetNorm}' is not registered in UTAVO.");
        }
        catch (Exception ex)
        {
            return new UtavoProjectResolutionResult(UtavoProjectMatchKind.ParseError, null, [], $"Could not parse UTAVO project list JSON: {ex.Message}");
        }
    }

    private static bool IsPathWithinDirectory(string candidatePath, string parentDir)
    {
        if (candidatePath.Length <= parentDir.Length)
            return false;
        if (!candidatePath.StartsWith(parentDir, StringComparison.OrdinalIgnoreCase))
            return false;
        char boundary = candidatePath[parentDir.Length];
        return boundary == Path.DirectorySeparatorChar || boundary == Path.AltDirectorySeparatorChar;
    }

    public static bool TryMatchRegisteredProject(string projectListJson, string workingDirectory, out UtavoRegisteredProject? matched)
    {
        UtavoProjectResolutionResult res = ResolveRegisteredProject(projectListJson, workingDirectory);
        matched = res.IsResolved ? res.MatchedProject : null;
        return res.IsResolved;
    }

    public static UtavoVerifyPlanSummary ParseVerifyPlanOutput(string projectId, int exitCode, string stdout, string stderr)
    {
        string errText = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
        if (exitCode != 0)
        {
            bool cfgReq = errText.Contains("No product classification registered", StringComparison.OrdinalIgnoreCase)
                || errText.Contains("not found", StringComparison.OrdinalIgnoreCase)
                || errText.Contains("not registered", StringComparison.OrdinalIgnoreCase);
            return new UtavoVerifyPlanSummary(false, cfgReq, projectId, null, errText.Trim());
        }

        if (string.IsNullOrWhiteSpace(stdout))
            return new UtavoVerifyPlanSummary(false, false, projectId, null, "UTAVO plan response was empty.");

        try
        {
            using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(stdout);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
                return new UtavoVerifyPlanSummary(false, false, projectId, null, "UTAVO plan response was not a JSON object.");

            string? planId = doc.RootElement.TryGetProperty("consolidated_plan_id", out var el) && el.ValueKind == System.Text.Json.JsonValueKind.String
                ? el.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(planId))
                return new UtavoVerifyPlanSummary(false, true, projectId, null, "UTAVO plan response did not include consolidated_plan_id.");

            string? responseProjectId = TryGetString(doc.RootElement, "project_id");
            if (!string.IsNullOrWhiteSpace(responseProjectId)
                && !string.IsNullOrWhiteSpace(projectId)
                && !string.Equals(responseProjectId.Trim(), projectId.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return new UtavoVerifyPlanSummary(false, false, projectId, null,
                    $"UTAVO plan project_id mismatch: expected '{projectId.Trim()}' but received '{responseProjectId.Trim()}'.");
            }

            string? projectName = TryGetString(doc.RootElement, "project_name");
            string? projectRoot = TryGetString(doc.RootElement, "project_root");
            string? policy = TryGetString(doc.RootElement, "policy");
            string? scope = TryGetString(doc.RootElement, "verification_scope");
            long? seed = TryGetInt64(doc.RootElement, "seed");

            var blockingIssues = new List<string>();
            if (doc.RootElement.TryGetProperty("blocking_issues", out var blockEl)
                && blockEl.ValueKind == System.Text.Json.JsonValueKind.Array
                && blockEl.GetArrayLength() > 0)
            {
                foreach (var item in blockEl.EnumerateArray())
                {
                    if (item.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                        blockingIssues.Add(item.GetString()!.Trim());
                    else if (item.ValueKind == System.Text.Json.JsonValueKind.Object)
                        blockingIssues.Add(TryGetString(item, "message") ?? item.GetRawText());
                }
                return new UtavoVerifyPlanSummary(false, true, projectId, null,
                    $"UTAVO plan reported {blockEl.GetArrayLength()} blocking issue(s); resolve before executing.",
                    ProjectName: projectName,
                    ProjectRoot: projectRoot,
                    Policy: policy,
                    Seed: seed,
                    VerificationScope: scope,
                    SelectedSuites: [],
                    BlockingIssues: blockingIssues);
            }

            var suites = new List<UtavoSelectedSuiteInfo>();
            if (doc.RootElement.TryGetProperty("selected_suites", out var suitesEl)
                && suitesEl.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var sEl in suitesEl.EnumerateArray())
                {
                    if (sEl.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                    string? sId = TryGetString(sEl, "suite_id");
                    if (string.IsNullOrWhiteSpace(sId)) continue;
                    string sName = TryGetString(sEl, "suite_name") ?? sId;
                    bool approved = sEl.TryGetProperty("approved", out var appEl) && appEl.ValueKind == System.Text.Json.JsonValueKind.True;
                    suites.Add(new UtavoSelectedSuiteInfo(
                        SuiteId: sId,
                        SuiteName: sName,
                        DefinitionId: TryGetString(sEl, "definition_id"),
                        DefinitionName: TryGetString(sEl, "definition_name"),
                        Adapter: TryGetString(sEl, "adapter"),
                        TargetPath: TryGetString(sEl, "target_path"),
                        Approved: approved));
                }
            }

            string suiteNote = suites.Count > 0
                ? $"{suites.Count} project suite(s) selected ({string.Join(", ", suites.Select(s => s.SuiteName))})."
                : "No project suites selected (central qualification only).";

            return new UtavoVerifyPlanSummary(
                Succeeded: true,
                ConfigurationRequired: false,
                ProjectId: projectId,
                ConsolidatedPlanId: planId.Trim(),
                Message: $"Plan {planId.Trim()} ready. {suiteNote}",
                ProjectName: projectName,
                ProjectRoot: projectRoot,
                Policy: policy,
                Seed: seed,
                VerificationScope: scope,
                SelectedSuites: suites,
                BlockingIssues: []);
        }
        catch (Exception ex)
        {
            return new UtavoVerifyPlanSummary(false, false, projectId, null, $"Could not parse UTAVO verify plan JSON: {ex.Message}");
        }
    }

    public static UtavoVerifyReceiptSummary ParseVerifyRunOutput(
        int exitCode,
        string stdout,
        string stderr,
        string? expectedProjectId = null,
        string? expectedPlanId = null,
        string? canonicalProjectRoot = null,
        IReadOnlyList<string>? expectedSuiteIds = null,
        string? expectedPolicy = null,
        long? expectedSeed = null)
    {
        if (string.IsNullOrWhiteSpace(stdout))
            return new UtavoVerifyReceiptSummary(
                Passed: false,
                ConfigurationRequired: false,
                RunId: null,
                Verdict: exitCode == 0 ? "EMPTY_RECEIPT" : "FAILED",
                EvidencePath: null,
                Summary: string.IsNullOrWhiteSpace(stderr) ? "UTAVO verification produced no JSON receipt." : stderr.Trim(),
                VerdictKind: exitCode == 0 ? UtavoVerificationVerdictKind.MalformedResponse : UtavoVerificationVerdictKind.TransportFailed,
                DisplayHeadline: exitCode == 0 ? "Malformed response: empty receipt." : "Verification transport failed.");

        try
        {
            using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(stdout);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
                return new UtavoVerifyReceiptSummary(
                    Passed: false,
                    ConfigurationRequired: false,
                    RunId: null,
                    Verdict: "INVALID_RECEIPT",
                    EvidencePath: null,
                    Summary: "UTAVO verification output was not a JSON object.",
                    VerdictKind: UtavoVerificationVerdictKind.MalformedResponse,
                    DisplayHeadline: "Malformed UTAVO receipt.");

            System.Text.Json.JsonElement root = doc.RootElement;
            string? runId = TryGetString(root, "run_id") ?? TryGetString(root, "id");
            string? receiptProjectId = TryGetString(root, "project_id");
            string? receiptProjectName = TryGetString(root, "project_name");
            string? receiptPlanId = TryGetString(root, "consolidated_plan_id");
            string? policy = TryGetString(root, "policy");
            bool? approved = root.TryGetProperty("approved", out var appEl) && appEl.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False
                ? appEl.GetBoolean()
                : null;
            long? seed = TryGetInt64(root, "seed");

            string? verdict = TryGetString(root, "overall_verdict")
                ?? TryGetString(root, "verdict")
                ?? TryGetString(root, "status");
            string? qualVerdict = TryGetString(root, "qualification_verdict");
            string? capVerdict = TryGetString(root, "capability_verdict");
            string? l4Verdict = TryGetString(root, "l4_verdict");

            List<string> selectedSuiteIds = TryGetStringArray(root, "selected_suite_ids");
            List<string> l4RunIds = TryGetStringArray(root, "l4_run_ids");

            // Parse evidence_refs: l4_evidence_dirs is a run-ID-keyed JSON object in UTAVO v1.3.0
            // (also tolerate array format defensively without silently dropping object entries).
            string? qualEvidenceDir = TryGetString(root, "evidence_dir") ?? TryGetString(root, "receipt_path");
            var l4EvidenceDirs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("evidence_refs", out var refsEl)
                && refsEl.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                if (string.IsNullOrWhiteSpace(qualEvidenceDir))
                    qualEvidenceDir = TryGetString(refsEl, "qualification_evidence_dir");

                if (refsEl.TryGetProperty("l4_evidence_dirs", out var l4El))
                {
                    if (l4El.ValueKind == System.Text.Json.JsonValueKind.Object)
                    {
                        foreach (var prop in l4El.EnumerateObject())
                        {
                            if (prop.Value.ValueKind == System.Text.Json.JsonValueKind.String
                                && !string.IsNullOrWhiteSpace(prop.Value.GetString()))
                            {
                                l4EvidenceDirs[prop.Name] = prop.Value.GetString()!.Trim();
                            }
                        }
                    }
                    else if (l4El.ValueKind == System.Text.Json.JsonValueKind.Array)
                    {
                        int idx = 0;
                        foreach (var item in l4El.EnumerateArray())
                        {
                            if (item.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                            {
                                string key = idx < l4RunIds.Count ? l4RunIds[idx] : $"l4_{idx}";
                                l4EvidenceDirs[key] = item.GetString()!.Trim();
                                idx++;
                            }
                        }
                    }
                }
            }

            string? primaryEvidence = l4EvidenceDirs.Values.FirstOrDefault() ?? qualEvidenceDir;

            if (string.IsNullOrWhiteSpace(verdict))
            {
                return new UtavoVerifyReceiptSummary(
                    Passed: false,
                    ConfigurationRequired: false,
                    RunId: runId,
                    Verdict: "MISSING_VERDICT",
                    EvidencePath: primaryEvidence,
                    Summary: $"Invalid UTAVO receipt: missing overall_verdict (run_id={runId ?? "none"}).",
                    ProjectId: receiptProjectId,
                    ConsolidatedPlanId: receiptPlanId,
                    VerdictKind: UtavoVerificationVerdictKind.MalformedResponse,
                    ProjectName: receiptProjectName,
                    Policy: policy,
                    Approved: approved,
                    Seed: seed,
                    SelectedSuiteIds: selectedSuiteIds,
                    QualificationVerdict: qualVerdict,
                    CapabilityVerdict: capVerdict,
                    L4Verdict: l4Verdict,
                    L4RunIds: l4RunIds,
                    L4EvidenceDirsByRunId: l4EvidenceDirs,
                    FailureLocations: [],
                    DisplayHeadline: "Malformed receipt: missing overall_verdict.");
            }

            var validationErrors = new List<string>();
            UtavoVerificationVerdictKind verdictKind = UtavoVerificationVerdictKind.Unknown;

            if (!string.IsNullOrWhiteSpace(expectedProjectId))
            {
                if (string.IsNullOrWhiteSpace(receiptProjectId))
                {
                    validationErrors.Add("missing project_id");
                    verdictKind = UtavoVerificationVerdictKind.WrongProject;
                }
                else if (!string.Equals(receiptProjectId.Trim(), expectedProjectId.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    validationErrors.Add($"project_id mismatch (expected '{expectedProjectId.Trim()}', got '{receiptProjectId.Trim()}')");
                    verdictKind = UtavoVerificationVerdictKind.WrongProject;
                }
            }

            if (verdictKind == UtavoVerificationVerdictKind.Unknown && !string.IsNullOrWhiteSpace(expectedPlanId))
            {
                if (string.IsNullOrWhiteSpace(receiptPlanId))
                {
                    validationErrors.Add("missing consolidated_plan_id");
                    verdictKind = UtavoVerificationVerdictKind.WrongPlan;
                }
                else if (!string.Equals(receiptPlanId.Trim(), expectedPlanId.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    validationErrors.Add($"consolidated_plan_id mismatch (expected '{expectedPlanId.Trim()}', got '{receiptPlanId.Trim()}')");
                    verdictKind = UtavoVerificationVerdictKind.WrongPlan;
                }
            }

            if (verdictKind == UtavoVerificationVerdictKind.Unknown && expectedSuiteIds is not null)
            {
                var expSet = new HashSet<string>(expectedSuiteIds.Where(s => !string.IsNullOrWhiteSpace(s)), StringComparer.OrdinalIgnoreCase);
                var gotSet = new HashSet<string>(selectedSuiteIds.Where(s => !string.IsNullOrWhiteSpace(s)), StringComparer.OrdinalIgnoreCase);
                if (!expSet.SetEquals(gotSet))
                {
                    validationErrors.Add($"selected_suite_ids mismatch (expected [{string.Join(",", expSet)}], got [{string.Join(",", gotSet)}])");
                    verdictKind = UtavoVerificationVerdictKind.WrongPlan;
                }
                else if (expSet.Count == 0 && l4RunIds.Count > 0)
                {
                    validationErrors.Add($"approved plan authorized zero project suites, but receipt reported {l4RunIds.Count} executed L4 run(s)");
                    verdictKind = UtavoVerificationVerdictKind.WrongPlan;
                }
            }

            if (verdictKind == UtavoVerificationVerdictKind.Unknown && !string.IsNullOrWhiteSpace(expectedPolicy))
            {
                if (string.IsNullOrWhiteSpace(policy)
                    || !string.Equals(expectedPolicy.Trim(), policy.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    validationErrors.Add($"policy missing or mismatch (expected '{expectedPolicy.Trim()}', got '{policy?.Trim() ?? "<missing>"}')");
                    verdictKind = UtavoVerificationVerdictKind.WrongPlan;
                }
            }

            if (verdictKind == UtavoVerificationVerdictKind.Unknown && expectedSeed.HasValue)
            {
                if (!seed.HasValue || expectedSeed.Value != seed.Value)
                {
                    validationErrors.Add($"seed missing or mismatch (expected {expectedSeed.Value}, got {(seed.HasValue ? seed.Value.ToString() : "<missing>")})");
                    verdictKind = UtavoVerificationVerdictKind.WrongPlan;
                }
            }

            if (string.IsNullOrWhiteSpace(runId))
            {
                validationErrors.Add("missing run_id/id");
                if (verdictKind == UtavoVerificationVerdictKind.Unknown)
                    verdictKind = UtavoVerificationVerdictKind.MalformedResponse;
            }

            bool overallPass = IsPassToken(verdict);
            bool overallBlocked = verdict.Equals("BLOCKED", StringComparison.OrdinalIgnoreCase);
            bool qualFail = IsFailToken(qualVerdict) || IsErrorToken(qualVerdict);
            bool hasSelectedSuites = selectedSuiteIds.Count > 0 || l4RunIds.Count > 0;
            bool l4Pass = IsPassToken(l4Verdict);
            bool l4Fail = IsFailToken(l4Verdict);
            bool l4Error = IsErrorToken(l4Verdict);

            if (verdictKind == UtavoVerificationVerdictKind.Unknown)
            {
                if (overallBlocked)
                {
                    verdictKind = UtavoVerificationVerdictKind.Blocked;
                    validationErrors.Add("overall_verdict='blocked'");
                }
                else if (qualFail)
                {
                    verdictKind = UtavoVerificationVerdictKind.QualificationFailed;
                    validationErrors.Add($"qualification_verdict='{qualVerdict}'");
                }
                else if (hasSelectedSuites)
                {
                    if (l4Fail)
                    {
                        verdictKind = UtavoVerificationVerdictKind.ProjectSuiteFailed;
                        validationErrors.Add($"l4_verdict='{l4Verdict}'");
                    }
                    else if (l4Error)
                    {
                        verdictKind = UtavoVerificationVerdictKind.ProjectSuiteError;
                        validationErrors.Add($"l4_verdict='{l4Verdict}'");
                    }
                    else if (l4Pass && overallPass)
                    {
                        // F-03: Strict L4 project-suite evidence contract.
                        // Never accept selected suites with zero L4 run IDs, and never accept central qualification
                        // evidence as a substitute for actual L4 run evidence directories.
                        if (selectedSuiteIds.Count > 0 && l4RunIds.Count == 0)
                        {
                            verdictKind = UtavoVerificationVerdictKind.IncompleteEvidence;
                            validationErrors.Add("selected project suites reported zero executed L4 run IDs");
                        }
                        else if (l4RunIds.Count > 0 && (l4EvidenceDirs.Count == 0 || !l4RunIds.All(id => l4EvidenceDirs.TryGetValue(id, out string? evDir) && !string.IsNullOrWhiteSpace(evDir))))
                        {
                            verdictKind = UtavoVerificationVerdictKind.IncompleteEvidence;
                            validationErrors.Add("one or more executed L4 runs lack matching L4 evidence directory references");
                        }
                        else
                        {
                            verdictKind = UtavoVerificationVerdictKind.ProjectSuitePassed;
                        }
                    }
                    else
                    {
                        verdictKind = UtavoVerificationVerdictKind.ProjectSuiteFailed;
                        validationErrors.Add($"overall_verdict='{verdict}', l4_verdict='{l4Verdict ?? "none"}'");
                    }
                }
                else
                {
                    // No project suites selected or executed: never report generic project-suite PASS.
                    if (overallPass && !qualFail)
                    {
                        verdictKind = UtavoVerificationVerdictKind.QualificationPassedNoProjectSuite;
                    }
                    else
                    {
                        verdictKind = UtavoVerificationVerdictKind.QualificationFailed;
                        validationErrors.Add($"verdict='{verdict}'");
                    }
                }
            }

            if (exitCode != 0)
            {
                validationErrors.Add($"exit_code={exitCode}");
                if (verdictKind is UtavoVerificationVerdictKind.ProjectSuitePassed or UtavoVerificationVerdictKind.QualificationPassedNoProjectSuite)
                    verdictKind = UtavoVerificationVerdictKind.TransportFailed;
            }

            IReadOnlyList<UtavoFailureLocation> failureLocations = verdictKind is UtavoVerificationVerdictKind.ProjectSuiteFailed or UtavoVerificationVerdictKind.ProjectSuiteError
                ? ExtractFailureLocations(l4EvidenceDirs, canonicalProjectRoot)
                : [];

            bool passed = validationErrors.Count == 0
                && verdictKind is UtavoVerificationVerdictKind.ProjectSuitePassed or UtavoVerificationVerdictKind.QualificationPassedNoProjectSuite;

            string headline = verdictKind switch
            {
                UtavoVerificationVerdictKind.ProjectSuitePassed =>
                    $"Project suite passed ({Math.Max(selectedSuiteIds.Count, l4RunIds.Count)} suite run(s)).",
                UtavoVerificationVerdictKind.QualificationPassedNoProjectSuite =>
                    "Qualification passed. No project suite executed.",
                UtavoVerificationVerdictKind.ProjectSuiteFailed =>
                    $"Project suite failed ({Math.Max(selectedSuiteIds.Count, l4RunIds.Count)} suite run(s)).",
                UtavoVerificationVerdictKind.ProjectSuiteError =>
                    "Project suite errored during execution.",
                UtavoVerificationVerdictKind.QualificationFailed =>
                    "Central qualification failed.",
                UtavoVerificationVerdictKind.Blocked =>
                    "Verification blocked.",
                UtavoVerificationVerdictKind.WrongProject =>
                    "Verification rejected: receipt project mismatch.",
                UtavoVerificationVerdictKind.WrongPlan =>
                    "Verification rejected: receipt plan mismatch.",
                UtavoVerificationVerdictKind.IncompleteEvidence =>
                    "Incomplete evidence: expected L4 evidence missing.",
                UtavoVerificationVerdictKind.MalformedResponse =>
                    "Malformed UTAVO receipt.",
                UtavoVerificationVerdictKind.TransportFailed =>
                    $"Verification command failed (exit {exitCode}).",
                _ => $"Verification result: {verdict}"
            };

            string detail = passed
                ? $"{headline} run_id={runId} overall={verdict} qual={qualVerdict ?? "n/a"} l4={l4Verdict ?? "none"} suites={selectedSuiteIds.Count} evidence={primaryEvidence ?? "none"}"
                : $"{headline} run_id={runId ?? "none"} overall={verdict} qual={qualVerdict ?? "n/a"} l4={l4Verdict ?? "none"} ({string.Join("; ", validationErrors)})";

            return new UtavoVerifyReceiptSummary(
                Passed: passed,
                ConfigurationRequired: false,
                RunId: runId,
                Verdict: verdict,
                EvidencePath: primaryEvidence,
                Summary: detail,
                ProjectId: receiptProjectId,
                ConsolidatedPlanId: receiptPlanId,
                VerdictKind: verdictKind,
                ProjectName: receiptProjectName,
                Policy: policy,
                Approved: approved,
                Seed: seed,
                SelectedSuiteIds: selectedSuiteIds,
                QualificationVerdict: qualVerdict,
                CapabilityVerdict: capVerdict,
                L4Verdict: l4Verdict,
                L4RunIds: l4RunIds,
                L4EvidenceDirsByRunId: l4EvidenceDirs,
                FailureLocations: failureLocations,
                DisplayHeadline: headline);
        }
        catch
        {
            return new UtavoVerifyReceiptSummary(
                Passed: false,
                ConfigurationRequired: false,
                RunId: null,
                Verdict: "PARSE_ERROR",
                EvidencePath: null,
                Summary: (string.IsNullOrWhiteSpace(stderr) ? stdout : stderr).Trim(),
                VerdictKind: UtavoVerificationVerdictKind.MalformedResponse,
                DisplayHeadline: "Malformed UTAVO JSON response.");
        }
    }

    public static IReadOnlyList<UtavoFailureLocation> ExtractFailureLocations(
        IReadOnlyDictionary<string, string>? l4EvidenceDirsByRunId,
        string? canonicalProjectRoot)
    {
        var results = new List<UtavoFailureLocation>();
        if (l4EvidenceDirsByRunId is null || l4EvidenceDirsByRunId.Count == 0 || string.IsNullOrWhiteSpace(canonicalProjectRoot))
            return results;

        string? normalizedRoot;
        try { normalizedRoot = Path.GetFullPath(canonicalProjectRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch { return results; }

        if (!Directory.Exists(normalizedRoot))
            return results;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Strip ANSI/VT CSI escape sequences (e.g., pytest colored output: \x1b[1m\x1b[31mtests\test_calc.py\x1b[0m:4: ...)
        var ansiRegex = new System.Text.RegularExpressions.Regex(
            @"\x1B\[[0-9;?]*[ -/]*[@-~]",
            System.Text.RegularExpressions.RegexOptions.Compiled);
        // F-06: Supports relative paths, absolute Windows drive paths (C:\...), spaces, and Unicode filenames.
        // Captures path ending in a supported source extension immediately followed by :<line>(: <msg>)?
        var fileLineRegex = new System.Text.RegularExpressions.Regex(
            @"(?:^|[\s""'\[(])(?<file>(?:[A-Za-z]:[\\/])?[^:*?""<>|\r\n]+?\.(?:py|cs|ts|tsx|js|jsx|cpp|h|rs|go|java)):(?<line>\d+)(?::\s*(?<msg>.*))?$",
            System.Text.RegularExpressions.RegexOptions.Compiled);

        foreach (KeyValuePair<string, string> kv in l4EvidenceDirsByRunId)
        {
            string runId = kv.Key;
            string dir = kv.Value;
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;

            string[] candidateLogs = [Path.Combine(dir, "stdout.log"), Path.Combine(dir, "stderr.log")];
            foreach (string logPath in candidateLogs)
            {
                if (!File.Exists(logPath)) continue;
                try
                {
                    foreach (string rawLine in File.ReadLines(logPath).Take(2000))
                    {
                        string trimmed = ansiRegex.Replace(rawLine, string.Empty).Trim();
                        if (string.IsNullOrWhiteSpace(trimmed)) continue;
                        var match = fileLineRegex.Match(trimmed);
                        if (!match.Success) continue;

                        string rawFile = match.Groups["file"].Value.Trim();
                        if (!int.TryParse(match.Groups["line"].Value, out int lineNum) || lineNum <= 0)
                            continue;

                        string candidateFull;
                        try
                        {
                            candidateFull = Path.IsPathFullyQualified(rawFile)
                                ? Path.GetFullPath(rawFile)
                                : Path.GetFullPath(Path.Combine(normalizedRoot, rawFile));
                        }
                        catch { continue; }

                        // Security & project-ownership guard: resolved file must reside strictly inside canonicalProjectRoot and exist.
                        string rootPrefix = normalizedRoot + Path.DirectorySeparatorChar;
                        if (!candidateFull.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (!File.Exists(candidateFull))
                            continue;

                        string dedupKey = $"{candidateFull}:{lineNum}";
                        if (!seen.Add(dedupKey))
                            continue;

                        string summary = match.Groups["msg"].Success && !string.IsNullOrWhiteSpace(match.Groups["msg"].Value)
                            ? match.Groups["msg"].Value.Trim()
                            : trimmed;
                        results.Add(new UtavoFailureLocation(candidateFull, lineNum, null, summary, runId));
                    }
                }
                catch
                {
                    // Ignore unreadable evidence log files; never crash UI parsing.
                }
            }
        }

        return results;
    }

    private static bool IsPassToken(string? token) =>
        !string.IsNullOrWhiteSpace(token) &&
        (token.Equals("PASS", StringComparison.OrdinalIgnoreCase)
         || token.Equals("PASSED", StringComparison.OrdinalIgnoreCase)
         || token.Equals("QUALIFIED", StringComparison.OrdinalIgnoreCase)
         || token.Equals("ACCEPTED", StringComparison.OrdinalIgnoreCase));

    private static bool IsFailToken(string? token) =>
        !string.IsNullOrWhiteSpace(token) &&
        (token.Equals("FAIL", StringComparison.OrdinalIgnoreCase)
         || token.Equals("FAILED", StringComparison.OrdinalIgnoreCase)
         || token.Equals("REJECTED", StringComparison.OrdinalIgnoreCase)
         || token.Equals("NOT_ACCEPTED", StringComparison.OrdinalIgnoreCase)
         || token.Equals("NOT_QUALIFIED", StringComparison.OrdinalIgnoreCase));

    private static bool IsErrorToken(string? token) =>
        !string.IsNullOrWhiteSpace(token) &&
        (token.Equals("ERROR", StringComparison.OrdinalIgnoreCase)
         || token.Equals("ERRORED", StringComparison.OrdinalIgnoreCase));

    private static string? TryGetString(System.Text.Json.JsonElement obj, string propertyName)
    {
        if (obj.TryGetProperty(propertyName, out var el) && el.ValueKind == System.Text.Json.JsonValueKind.String)
        {
            string? val = el.GetString();
            return string.IsNullOrWhiteSpace(val) ? null : val.Trim();
        }
        return null;
    }

    private static long? TryGetInt64(System.Text.Json.JsonElement obj, string propertyName)
    {
        if (obj.TryGetProperty(propertyName, out var el) && el.ValueKind == System.Text.Json.JsonValueKind.Number && el.TryGetInt64(out long val))
            return val;
        return null;
    }

    private static List<string> TryGetStringArray(System.Text.Json.JsonElement obj, string propertyName)
    {
        var list = new List<string>();
        if (obj.TryGetProperty(propertyName, out var el) && el.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    list.Add(item.GetString()!.Trim());
            }
        }
        return list;
    }
}

/// <summary>
/// R7.1 F-02: Shared cross-pane guard for unconfirmed UTAVO process terminations.
/// Tracks all authoritative scope aliases (effectiveDbPath + registeredProjectId, canonicalProjectRoot,
/// and workingDirectory) so a sibling Verification pane that has not yet run PlanVerify (and thus has
/// _resolvedUtavoProjectId == null) STILL fails closed before launching potentially conflicting
/// Plan / Run / Results operations, while independent projects or independent DBs remain unblocked.
/// </summary>
public sealed class VerificationScopeGuard
{
    public sealed record UnconfirmedScopeRecord(
        int? ProcessId,
        DateTimeOffset RecordedAtUtc,
        string NormalizedDbPath,
        IReadOnlyList<string> AliasKeys);

    public static VerificationScopeGuard Shared { get; } = new();

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, UnconfirmedScopeRecord> _records =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<int?, bool> _isProcessExited;

    public VerificationScopeGuard(Func<int?, bool>? isProcessExited = null)
    {
        _isProcessExited = isProcessExited ?? DefaultIsProcessConfirmedExited;
    }

    public static string NormalizeDbPath(string? dbPath)
        => string.IsNullOrWhiteSpace(dbPath) ? "default" : dbPath.Trim().ToLowerInvariant();

    public static string NormalizeScopeToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return string.Empty;

        string trimmed = token.Trim();
        try
        {
            if (Path.IsPathRooted(trimmed))
                trimmed = Path.GetFullPath(trimmed);
        }
        catch
        {
            // Keep trimmed token if path normalization fails
        }
        return trimmed.TrimEnd('\\', '/').ToLowerInvariant();
    }

    public static string BuildScopeKey(string? dbPath, string? projectOrPath)
    {
        string normDb = NormalizeDbPath(dbPath);
        string normToken = NormalizeScopeToken(projectOrPath);
        if (string.IsNullOrEmpty(normToken))
            normToken = "unknown";
        return $"{normDb}||{normToken}";
    }

    public static IReadOnlyList<string> BuildAliasKeys(string? dbPath, params string?[] scopeTokens)
    {
        string normDb = NormalizeDbPath(dbPath);
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? raw in scopeTokens)
        {
            string normToken = NormalizeScopeToken(raw);
            if (!string.IsNullOrEmpty(normToken))
                keys.Add($"{normDb}||{normToken}");
        }
        return keys.ToList();
    }

    public UnconfirmedScopeRecord RecordUnconfirmed(string? dbPath, int? processId, params string?[] scopeTokens)
    {
        string normDb = NormalizeDbPath(dbPath);
        IReadOnlyList<string> keys = BuildAliasKeys(dbPath, scopeTokens);
        if (keys.Count == 0)
            keys = [$"{normDb}||unknown"];

        var record = new UnconfirmedScopeRecord(processId, DateTimeOffset.UtcNow, normDb, keys);
        foreach (string key in keys)
            _records[key] = record;
        return record;
    }

    public bool HasActiveUnconfirmed(string? dbPath, params string?[] scopeTokens)
    {
        string normDb = NormalizeDbPath(dbPath);
        IReadOnlyList<string> keys = BuildAliasKeys(dbPath, scopeTokens);

        // Fail closed when a pane has no resolved project ID or valid directory yet,
        // if ANY unconfirmed termination is currently active on the same effective DB.
        if (keys.Count == 0)
        {
            foreach (UnconfirmedScopeRecord rec in _records.Values.Distinct())
            {
                if (!string.Equals(rec.NormalizedDbPath, normDb, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (rec.ProcessId.HasValue && _isProcessExited(rec.ProcessId))
                {
                    RemoveRecord(rec);
                    continue;
                }
                return true;
            }
            return false;
        }

        foreach (string key in keys)
        {
            if (_records.TryGetValue(key, out UnconfirmedScopeRecord? rec))
            {
                if (rec.ProcessId.HasValue && _isProcessExited(rec.ProcessId))
                {
                    RemoveRecord(rec);
                    continue;
                }
                return true;
            }
        }

        return false;
    }

    public void AcknowledgeSafeDetachment(string? dbPath, params string?[] scopeTokens)
    {
        IReadOnlyList<string> keys = BuildAliasKeys(dbPath, scopeTokens);
        foreach (string key in keys)
        {
            if (_records.TryRemove(key, out UnconfirmedScopeRecord? rec))
                RemoveRecord(rec);
        }
    }

    public void ClearAll() => _records.Clear();

    private void RemoveRecord(UnconfirmedScopeRecord rec)
    {
        foreach (string alias in rec.AliasKeys)
            _records.TryRemove(alias, out _);
    }

    public static bool DefaultIsProcessConfirmedExited(int? pid)
    {
        if (!pid.HasValue || pid.Value <= 0)
            return false;
        try
        {
            using System.Diagnostics.Process proc = System.Diagnostics.Process.GetProcessById(pid.Value);
            return proc.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }
}


public sealed record UtavoRerunRequest(
    string ProjectId, string? EffectiveRuntimeId, IReadOnlyList<string> SuiteSelection, string? TestSelection,
    string ProviderId, string DatabasePath, string? Policy, long? Seed, string? PreviousPlanId,
    bool RequiresNewPlan, bool ExplicitUserAuthorized, long ContextGeneration = 0,
    string? OriginatingConsolidatedRunId = null, string? OriginatingL4RunId = null,
    string? NamedTestTargetingLimitation = null)
{
    public bool CanExecuteNow =>
        ExplicitUserAuthorized && !RequiresNewPlan && !string.IsNullOrWhiteSpace(ProjectId) &&
        !string.IsNullOrWhiteSpace(DatabasePath) && SuiteSelection.Count > 0 && ContextGeneration > 0;
}

public sealed record UtavoRerunApprovalBinding(
    string PlanId, string ProjectId, string? EffectiveRuntimeId, string ProviderId,
    string DatabasePath, IReadOnlyList<string> SuiteSelection, long ContextGeneration, DateTimeOffset ApprovedAtUtc);

public sealed record UtavoRunComparison(
    string? ProjectId, string? PreviousRunId, string? CurrentRunId, string PreviousVerdict, string CurrentVerdict,
    bool PreviousProjectSuiteExecuted, bool CurrentProjectSuiteExecuted, bool CanDisplayPassed,
    string? NamedTestName, string? CurrentEvidencePath, string Summary,
    bool IsComparable = false, string? IncomparabilityReason = null, string ComparisonScope = "NotComparable",
    string? PreviousNamedTestOutcome = null, string? CurrentNamedTestOutcome = null,
    string? PreviousL4RunId = null, string? CurrentL4RunId = null);

public static class UtavoRerunCoordinator
{
    public static UtavoRerunRequest CreateExplicitRerunRequest(
        UtavoVerifyReceiptSummary previousReceipt, string? effectiveRuntimeId, string databasePath,
        string? namedTestSelection = null, bool previousApprovalStale = true, bool explicitUserAuthorized = false,
        long contextGeneration = 1, bool sourceEditedSincePreviousRun = true, bool utavoSupportsSingleNamedTest = false)
    {
        ArgumentNullException.ThrowIfNull(previousReceipt);
        bool needsNewPlan = sourceEditedSincePreviousRun || previousApprovalStale ||
            string.IsNullOrWhiteSpace(previousReceipt.ConsolidatedPlanId) || previousReceipt.Approved != true || contextGeneration <= 0;
        string? limitation = (!string.IsNullOrWhiteSpace(namedTestSelection) && !utavoSupportsSingleNamedTest)
            ? $"UTAVO executes at approved suite granularity; single named test '{namedTestSelection}' cannot be isolated directly. Approve a fresh plan for the exact originating suite to rerun."
            : null;
        return new UtavoRerunRequest(
            previousReceipt.ProjectId ?? string.Empty, effectiveRuntimeId, previousReceipt.SelectedSuiteIds ?? [],
            namedTestSelection, "utavo", databasePath, previousReceipt.Policy, previousReceipt.Seed,
            needsNewPlan ? null : previousReceipt.ConsolidatedPlanId, needsNewPlan, explicitUserAuthorized,
            contextGeneration, previousReceipt.RunId,
            previousReceipt.L4RunIds?.Count == 1 ? previousReceipt.L4RunIds[0] : null, limitation);
    }

    public static bool ValidateApprovalForExecution(
        UtavoRerunApprovalBinding? approval, string? currentPlanId, string? currentProjectId,
        string? currentRuntimeId, string? currentProviderId, string? currentDatabasePath,
        IReadOnlyList<string>? currentSuiteSelection, long currentContextGeneration, out string rejectionReason)
    {
        rejectionReason = string.Empty;
        if (approval is null || string.IsNullOrWhiteSpace(approval.PlanId)) { rejectionReason = "MissingFreshPlanApproval"; return false; }
        if (approval.ContextGeneration <= 0 || currentContextGeneration <= 0 || approval.ContextGeneration != currentContextGeneration) { rejectionReason = $"ContextGenerationMismatch:{approval.ContextGeneration}!={currentContextGeneration}"; return false; }
        if (!string.Equals(approval.PlanId, currentPlanId, StringComparison.OrdinalIgnoreCase)) { rejectionReason = "PlanIdChanged"; return false; }
        if (string.IsNullOrWhiteSpace(approval.ProjectId) || !string.Equals(approval.ProjectId, currentProjectId, StringComparison.OrdinalIgnoreCase)) { rejectionReason = "ProjectIdentityChanged"; return false; }
        if (!string.IsNullOrWhiteSpace(approval.EffectiveRuntimeId) && !string.Equals(approval.EffectiveRuntimeId, currentRuntimeId, StringComparison.OrdinalIgnoreCase)) { rejectionReason = "RuntimeIdentityChanged"; return false; }
        if (!string.Equals(approval.ProviderId, currentProviderId, StringComparison.OrdinalIgnoreCase)) { rejectionReason = "ProviderIdentityChanged"; return false; }
        if (string.IsNullOrWhiteSpace(approval.DatabasePath) || string.IsNullOrWhiteSpace(currentDatabasePath) ||
            !string.Equals(Path.GetFullPath(approval.DatabasePath), Path.GetFullPath(currentDatabasePath), StringComparison.OrdinalIgnoreCase)) { rejectionReason = "DatabaseIdentityChanged"; return false; }
        if (!ExactSuiteSetEquals(approval.SuiteSelection, currentSuiteSelection)) { rejectionReason = "SuiteSelectionChanged"; return false; }
        return true;
    }

    private static bool ExactSuiteSetEquals(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
    {
        if (a is null || b is null || a.Count == 0 || b.Count == 0) return false;
        var setA = new HashSet<string>(a.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()), StringComparer.OrdinalIgnoreCase);
        var setB = new HashSet<string>(b.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()), StringComparer.OrdinalIgnoreCase);
        return setA.Count > 0 && setA.SetEquals(setB);
    }

    public static UtavoRunComparison CompareRuns(
        UtavoVerifyReceiptSummary previous, UtavoVerifyReceiptSummary current, string? namedTestName = null,
        string? previousRuntimeId = null, string? currentRuntimeId = null,
        string? previousDatabasePath = null, string? currentDatabasePath = null,
        IReadOnlyDictionary<string, string>? previousTestOutcomes = null,
        IReadOnlyDictionary<string, string>? currentTestOutcomes = null)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(current);
        bool prevSuiteRan = previous.L4RunIds is { Count: > 0 };
        bool currSuiteRan = current.L4RunIds is { Count: > 0 };
        string prevVerdict = prevSuiteRan ? (previous.Verdict ?? (previous.Passed ? "PASSED" : "FAILED")) : "NO_PROJECT_SUITE_EXECUTED";
        string? prevL4 = previous.L4RunIds?.Count == 1 ? previous.L4RunIds[0] : previous.L4RunIds?.FirstOrDefault();
        string? currL4 = current.L4RunIds?.Count == 1 ? current.L4RunIds[0] : current.L4RunIds?.FirstOrDefault();

        UtavoRunComparison NotComp(string reason) => new(
            current.ProjectId ?? previous.ProjectId, previous.RunId, current.RunId, prevVerdict, "NOT_COMPARABLE",
            prevSuiteRan, currSuiteRan, false, null, current.EvidencePath,
            $"Run {previous.RunId ?? "?"} vs Run {current.RunId ?? "?"}: NOT_COMPARABLE ({reason})",
            false, reason, "NotComparable", null, null, prevL4, currL4);

        if (string.IsNullOrWhiteSpace(previous.ProjectId) || string.IsNullOrWhiteSpace(current.ProjectId) ||
            !string.Equals(previous.ProjectId, current.ProjectId, StringComparison.OrdinalIgnoreCase)) return NotComp("ProjectMismatchOrMissing");
        if ((!string.IsNullOrWhiteSpace(previousRuntimeId) || !string.IsNullOrWhiteSpace(currentRuntimeId)) &&
            !string.Equals(previousRuntimeId, currentRuntimeId, StringComparison.OrdinalIgnoreCase)) return NotComp("RuntimeMismatch");
        if ((!string.IsNullOrWhiteSpace(previousDatabasePath) || !string.IsNullOrWhiteSpace(currentDatabasePath)) &&
            !string.Equals(previousDatabasePath, currentDatabasePath, StringComparison.OrdinalIgnoreCase)) return NotComp("DatabaseMismatch");
        if (string.IsNullOrWhiteSpace(previous.RunId) || string.IsNullOrWhiteSpace(current.RunId) ||
            string.Equals(previous.RunId, current.RunId, StringComparison.OrdinalIgnoreCase)) return NotComp("SameOrMissingConsolidatedRunId");
        if (!prevSuiteRan) return NotComp("PreviousProjectSuiteNotExecuted");
        if (!currSuiteRan) return NotComp("CurrentProjectSuiteNotExecuted");
        var prevL4Set = new HashSet<string>(previous.L4RunIds!, StringComparer.OrdinalIgnoreCase);
        if (current.L4RunIds!.Any(id => prevL4Set.Contains(id))) return NotComp("L4RunIdsNotDistinct");
        if (previous.SelectedSuiteIds is not { Count: > 0 } || current.SelectedSuiteIds is not { Count: > 0 }) return NotComp("MissingSuiteSelectionIdentity");
        if (!ExactSuiteSetEquals(previous.SelectedSuiteIds, current.SelectedSuiteIds)) return NotComp("SuiteSelectionNotIdentical");
        if (string.IsNullOrWhiteSpace(current.EvidencePath)) return NotComp("CurrentEvidenceAbsent");

        string? verifiedNamedTest = null, prevNamedOutcome = null, currNamedOutcome = null;
        string scope = "SuiteLevel";
        if (!string.IsNullOrWhiteSpace(namedTestName))
        {
            if (previousTestOutcomes is null || currentTestOutcomes is null ||
                !previousTestOutcomes.TryGetValue(namedTestName, out prevNamedOutcome) ||
                !currentTestOutcomes.TryGetValue(namedTestName, out currNamedOutcome))
                return NotComp($"NamedTestNotVerifiedInBothRuns:{namedTestName}");
            verifiedNamedTest = namedTestName;
            scope = "NamedTest";
        }
        string currVerdict = current.Verdict ?? (current.Passed ? "PASSED" : "FAILED");
        bool canDisplayPassed = current.Passed && !current.ConfigurationRequired &&
            (scope != "NamedTest" || string.Equals(currNamedOutcome, "PASSED", StringComparison.OrdinalIgnoreCase));
        string summary = scope == "NamedTest"
            ? $"[{scope}] {verifiedNamedTest}: Run {previous.RunId} ({prevNamedOutcome}) -> Run {current.RunId} ({currNamedOutcome})"
            : $"[{scope}] Run {previous.RunId} ({prevVerdict}) -> Run {current.RunId} ({currVerdict})";
        return new(current.ProjectId, previous.RunId, current.RunId, prevVerdict, currVerdict, true, true,
            canDisplayPassed, verifiedNamedTest, current.EvidencePath, summary, true, null, scope,
            prevNamedOutcome, currNamedOutcome, prevL4, currL4);
    }
}
