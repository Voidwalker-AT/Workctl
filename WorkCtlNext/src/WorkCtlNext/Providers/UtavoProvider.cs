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

    public UtavoProvider(IProcessRunner runner)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
    }

    public static string? ResolveUtavoExecutable()
    {
        string? onPath = ProcessRunner.FindExecutableOnPath("utavo.exe");
        if (onPath is not null) return onPath;

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string shim = Path.Combine(userProfile, "scoop", "shims", "utavo.exe");
            if (File.Exists(shim)) return shim;
            string app = Path.Combine(userProfile, "scoop", "apps", "utavo", "current", "utavo.exe");
            if (File.Exists(app)) return app;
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

public sealed record UtavoVerifyPlanSummary(
    bool Succeeded,
    bool ConfigurationRequired,
    string? ProjectId,
    string? ConsolidatedPlanId,
    string Message);

public sealed record UtavoVerifyReceiptSummary(
    bool Passed,
    bool ConfigurationRequired,
    string? RunId,
    string? Verdict,
    string? EvidencePath,
    string Summary,
    string? ProjectId = null,
    string? ConsolidatedPlanId = null);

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

            string? responseProjectId = doc.RootElement.TryGetProperty("project_id", out var pEl) && pEl.ValueKind == System.Text.Json.JsonValueKind.String
                ? pEl.GetString()
                : null;
            if (!string.IsNullOrWhiteSpace(responseProjectId)
                && !string.IsNullOrWhiteSpace(projectId)
                && !string.Equals(responseProjectId.Trim(), projectId.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return new UtavoVerifyPlanSummary(false, false, projectId, null,
                    $"UTAVO plan project_id mismatch: expected '{projectId.Trim()}' but received '{responseProjectId.Trim()}'.");
            }

            if (doc.RootElement.TryGetProperty("blocking_issues", out var blockEl)
                && blockEl.ValueKind == System.Text.Json.JsonValueKind.Array
                && blockEl.GetArrayLength() > 0)
            {
                return new UtavoVerifyPlanSummary(false, true, projectId, null,
                    $"UTAVO plan reported {blockEl.GetArrayLength()} blocking issue(s); resolve before executing.");
            }

            return new UtavoVerifyPlanSummary(true, false, projectId, planId.Trim(), $"Plan {planId.Trim()} ready for explicit execution.");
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
        string? expectedPlanId = null)
    {
        if (string.IsNullOrWhiteSpace(stdout))
            return new UtavoVerifyReceiptSummary(false, false, null, exitCode == 0 ? "EMPTY_RECEIPT" : "FAILED", null,
                string.IsNullOrWhiteSpace(stderr) ? "UTAVO verification produced no JSON receipt." : stderr.Trim());

        try
        {
            using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(stdout);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
                return new UtavoVerifyReceiptSummary(false, false, null, "INVALID_RECEIPT", null, "UTAVO verification output was not a JSON object.");

            System.Text.Json.JsonElement root = doc.RootElement;
            string? runId = TryGetString(root, "run_id") ?? TryGetString(root, "id");
            string? receiptProjectId = TryGetString(root, "project_id");
            string? receiptPlanId = TryGetString(root, "consolidated_plan_id");
            string? verdict = TryGetString(root, "overall_verdict")
                ?? TryGetString(root, "verdict")
                ?? TryGetString(root, "status");
            string? qualVerdict = TryGetString(root, "qualification_verdict");

            string? evidence = TryGetString(root, "evidence_dir") ?? TryGetString(root, "receipt_path");
            if (string.IsNullOrWhiteSpace(evidence)
                && root.TryGetProperty("evidence_refs", out var refsEl)
                && refsEl.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                evidence = TryGetString(refsEl, "qualification_evidence_dir");
                if (string.IsNullOrWhiteSpace(evidence)
                    && refsEl.TryGetProperty("l4_evidence_dirs", out var l4El)
                    && l4El.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var item in l4El.EnumerateArray())
                    {
                        if (item.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                        {
                            evidence = item.GetString();
                            break;
                        }
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(verdict))
            {
                return new UtavoVerifyReceiptSummary(
                    Passed: false,
                    ConfigurationRequired: false,
                    RunId: runId,
                    Verdict: "MISSING_VERDICT",
                    EvidencePath: evidence,
                    Summary: $"Invalid UTAVO receipt: missing overall_verdict (run_id={runId ?? "none"}).",
                    ProjectId: receiptProjectId,
                    ConsolidatedPlanId: receiptPlanId);
            }

            bool explicitPass =
                verdict.Equals("PASS", StringComparison.OrdinalIgnoreCase)
                || verdict.Equals("PASSED", StringComparison.OrdinalIgnoreCase)
                || verdict.Equals("QUALIFIED", StringComparison.OrdinalIgnoreCase)
                || verdict.Equals("ACCEPTED", StringComparison.OrdinalIgnoreCase);

            bool qualExplicitFail = !string.IsNullOrWhiteSpace(qualVerdict) &&
                (qualVerdict.Equals("FAIL", StringComparison.OrdinalIgnoreCase)
                || qualVerdict.Equals("FAILED", StringComparison.OrdinalIgnoreCase)
                || qualVerdict.Equals("REJECTED", StringComparison.OrdinalIgnoreCase)
                || qualVerdict.Equals("NOT_ACCEPTED", StringComparison.OrdinalIgnoreCase)
                || qualVerdict.Equals("NOT_QUALIFIED", StringComparison.OrdinalIgnoreCase)
                || qualVerdict.Equals("ERROR", StringComparison.OrdinalIgnoreCase));

            var validationErrors = new List<string>();
            if (exitCode != 0)
                validationErrors.Add($"exit_code={exitCode}");
            if (!explicitPass)
                validationErrors.Add($"verdict='{verdict}'");
            if (qualExplicitFail)
                validationErrors.Add($"qualification_verdict='{qualVerdict}'");
            if (string.IsNullOrWhiteSpace(runId))
                validationErrors.Add("missing run_id/id");

            if (!string.IsNullOrWhiteSpace(expectedProjectId))
            {
                if (string.IsNullOrWhiteSpace(receiptProjectId))
                    validationErrors.Add("missing project_id");
                else if (!string.Equals(receiptProjectId.Trim(), expectedProjectId.Trim(), StringComparison.OrdinalIgnoreCase))
                    validationErrors.Add($"project_id mismatch (expected '{expectedProjectId.Trim()}', got '{receiptProjectId.Trim()}')");
            }

            if (!string.IsNullOrWhiteSpace(expectedPlanId))
            {
                if (string.IsNullOrWhiteSpace(receiptPlanId))
                    validationErrors.Add("missing consolidated_plan_id");
                else if (!string.Equals(receiptPlanId.Trim(), expectedPlanId.Trim(), StringComparison.OrdinalIgnoreCase))
                    validationErrors.Add($"consolidated_plan_id mismatch (expected '{expectedPlanId.Trim()}', got '{receiptPlanId.Trim()}')");
            }

            bool passed = validationErrors.Count == 0;
            string detail = passed
                ? $"run_id={runId} verdict={verdict} evidence={evidence ?? "none"}"
                : $"run_id={runId ?? "none"} verdict={verdict} evidence={evidence ?? "none"} ({string.Join("; ", validationErrors)})";

            return new UtavoVerifyReceiptSummary(
                Passed: passed,
                ConfigurationRequired: false,
                RunId: runId,
                Verdict: verdict,
                EvidencePath: evidence,
                Summary: detail,
                ProjectId: receiptProjectId,
                ConsolidatedPlanId: receiptPlanId);
        }
        catch
        {
            return new UtavoVerifyReceiptSummary(false, false, null, "PARSE_ERROR", null, (string.IsNullOrWhiteSpace(stderr) ? stdout : stderr).Trim());
        }
    }

    private static string? TryGetString(System.Text.Json.JsonElement obj, string propertyName)
    {
        if (obj.TryGetProperty(propertyName, out var el) && el.ValueKind == System.Text.Json.JsonValueKind.String)
        {
            string? val = el.GetString();
            return string.IsNullOrWhiteSpace(val) ? null : val.Trim();
        }
        return null;
    }
}
