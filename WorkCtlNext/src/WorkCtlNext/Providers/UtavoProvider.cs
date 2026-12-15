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
    string Summary);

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
                exitCode == 0 ? "PLAN READY (approval required)" : $"PLAN UNAVAILABLE (exit {exitCode})",
            VerificationOperationKind.VerificationResults =>
                exitCode == 0 ? "RESULTS LOADED (exit 0)" : $"RESULTS FAILED (exit {exitCode})",
            VerificationOperationKind.ProjectVerification =>
                (exitCode == 0 && receiptPassed != false)
                    ? "VERIFICATION PASSED (exit 0)"
                    : $"VERIFICATION FAILED (exit {exitCode})",
            _ => exitCode == 0 ? "COMPLETED (exit 0)" : $"FAILED (exit {exitCode})"
        };
    }

    public static bool TryMatchRegisteredProject(string projectListJson, string workingDirectory, out UtavoRegisteredProject? matched)
    {
        matched = null;
        if (string.IsNullOrWhiteSpace(projectListJson) || string.IsNullOrWhiteSpace(workingDirectory))
            return false;

        string targetNorm;
        try { targetNorm = Path.GetFullPath(workingDirectory).TrimEnd('\\', '/'); }
        catch { return false; }

        try
        {
            using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(projectListJson);
            System.Text.Json.JsonElement arr = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
                ? doc.RootElement
                : (doc.RootElement.TryGetProperty("projects", out var p) && p.ValueKind == System.Text.Json.JsonValueKind.Array ? p : default);
            if (arr.ValueKind != System.Text.Json.JsonValueKind.Array)
                return false;

            foreach (System.Text.Json.JsonElement item in arr.EnumerateArray())
            {
                string? id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                string? path = item.TryGetProperty("path", out var pathEl) ? pathEl.GetString() : null;
                string? name = item.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(path))
                    continue;
                string candNorm;
                try { candNorm = Path.GetFullPath(path).TrimEnd('\\', '/'); }
                catch { continue; }
                if (string.Equals(candNorm, targetNorm, StringComparison.OrdinalIgnoreCase))
                {
                    matched = new UtavoRegisteredProject(id.Trim(), candNorm, name ?? Path.GetFileName(candNorm));
                    return true;
                }
            }
        }
        catch
        {
            return false;
        }
        return false;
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

        try
        {
            using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(stdout);
            string? planId = doc.RootElement.TryGetProperty("consolidated_plan_id", out var el) ? el.GetString() : null;
            if (string.IsNullOrWhiteSpace(planId))
                return new UtavoVerifyPlanSummary(false, true, projectId, null, "UTAVO plan response did not include consolidated_plan_id.");
            return new UtavoVerifyPlanSummary(true, false, projectId, planId.Trim(), $"Plan {planId.Trim()} ready for explicit execution.");
        }
        catch (Exception ex)
        {
            return new UtavoVerifyPlanSummary(false, false, projectId, null, $"Could not parse UTAVO verify plan JSON: {ex.Message}");
        }
    }

    public static UtavoVerifyReceiptSummary ParseVerifyRunOutput(int exitCode, string stdout, string stderr)
    {
        if (exitCode != 0 && string.IsNullOrWhiteSpace(stdout))
            return new UtavoVerifyReceiptSummary(false, false, null, "FAILED", null, stderr.Trim());

        try
        {
            using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(stdout);
            System.Text.Json.JsonElement root = doc.RootElement;
            string? runId = root.TryGetProperty("run_id", out var rEl) ? rEl.GetString()
                : (root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null);
            string? verdict = root.TryGetProperty("overall_verdict", out var ovEl) ? ovEl.GetString()
                : (root.TryGetProperty("verdict", out var vEl) ? vEl.GetString()
                : (root.TryGetProperty("status", out var sEl) ? sEl.GetString() : null));
            string? evidence = root.TryGetProperty("evidence_dir", out var eEl) ? eEl.GetString()
                : (root.TryGetProperty("receipt_path", out var rpEl) ? rpEl.GetString() : null);
            if (string.IsNullOrWhiteSpace(evidence)
                && root.TryGetProperty("evidence_refs", out var refsEl)
                && refsEl.ValueKind == System.Text.Json.JsonValueKind.Object
                && refsEl.TryGetProperty("qualification_evidence_dir", out var qDirEl))
            {
                evidence = qDirEl.GetString();
            }

            bool explicitPass = verdict is not null &&
                (verdict.Equals("PASS", StringComparison.OrdinalIgnoreCase)
                || verdict.Equals("PASSED", StringComparison.OrdinalIgnoreCase)
                || verdict.Equals("QUALIFIED", StringComparison.OrdinalIgnoreCase)
                || verdict.Equals("ACCEPTED", StringComparison.OrdinalIgnoreCase));
            bool explicitFail = verdict is not null &&
                (verdict.Equals("FAIL", StringComparison.OrdinalIgnoreCase)
                || verdict.Equals("FAILED", StringComparison.OrdinalIgnoreCase)
                || verdict.Equals("REJECTED", StringComparison.OrdinalIgnoreCase)
                || verdict.Equals("NOT_ACCEPTED", StringComparison.OrdinalIgnoreCase)
                || verdict.Equals("NOT_QUALIFIED", StringComparison.OrdinalIgnoreCase)
                || verdict.Equals("ERROR", StringComparison.OrdinalIgnoreCase));

            bool passed = exitCode == 0 && !explicitFail && (explicitPass || verdict is null);
            return new UtavoVerifyReceiptSummary(passed, false, runId, verdict ?? (passed ? "PASS" : "FAIL"), evidence,
                $"run_id={runId ?? "none"} verdict={verdict ?? "unknown"} evidence={evidence ?? "none"}");
        }
        catch
        {
            return new UtavoVerifyReceiptSummary(false, false, null, "PARSE_ERROR", null, (string.IsNullOrWhiteSpace(stderr) ? stdout : stderr).Trim());
        }
    }
}
