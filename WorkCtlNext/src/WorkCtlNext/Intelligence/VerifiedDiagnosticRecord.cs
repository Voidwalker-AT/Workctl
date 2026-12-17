using System.Text.RegularExpressions;
using WorkCtlNext.Assistant;
using WorkCtlNext.Providers;

namespace WorkCtlNext.Intelligence;

public enum DiagnosticSourceKind
{
    Unknown = 0,
    CSharpCompiler = 1,
    PythonTraceback = 2,
    PytestAssertion = 3,
    RustCompiler = 4,
    UtavoTestFailure = 5
}

public enum DiagnosticProvenance
{
    Unknown = 0,
    Observed = 1,
    Inferred = 2
}

public sealed record DiagnosticContextBinding(
    string? SubmissionProjectId,
    string? ExecutionWorkingDirectory,
    string? CompletionProjectId,
    string? CurrentDisplayProjectId,
    string? WindowId = null,
    string? WorkspaceId = null,
    string? PaneId = null,
    string? SessionId = null,
    long? ContextGeneration = null)
{
    public bool IsOwnedByCurrentDisplayContext =>
        !string.IsNullOrWhiteSpace(CompletionProjectId) &&
        !string.IsNullOrWhiteSpace(CurrentDisplayProjectId) &&
        string.Equals(CompletionProjectId, CurrentDisplayProjectId, StringComparison.OrdinalIgnoreCase);
}

public sealed record VerifiedDiagnosticRecord(
    string DiagnosticId,
    DiagnosticSourceKind SourceKind,
    DiagnosticProvenance Provenance,
    string? WindowId,
    string? WorkspaceId,
    string? PaneId,
    string? SessionId,
    long? ContextGeneration,
    string? ProjectId,
    string? CanonicalProjectRoot,
    string? EffectiveRuntimeId,
    string? CommandOrSuiteId,
    string? ConsolidatedRunId,
    string? L4RunId,
    string? DiagnosticCode,
    string Severity,
    string? FilePath,
    int? Line,
    int? Column,
    string? ExpectedValue,
    string? ActualValue,
    string? EvidenceReference,
    DateTimeOffset TimestampUtc,
    string Summary,
    string? AuthoritativeExplanation = null,
    DiagnosticContextBinding? Ownership = null);

public static partial class DeterministicDiagnosticParser
{
    [GeneratedRegex(@"^(?<file>.+?)\((?<line>\d+)(?:,(?<col>\d+))?\)\s*:\s*(?<sev>error|warning)\s+(?<code>(?:CS|MSB|NETSDK)\d{4})\s*:\s*(?<msg>.+?)(?:\s+\[[^\]]+\])?$", RegexOptions.IgnoreCase)]
    private static partial Regex CSharpDiagRegex();

    [GeneratedRegex(@"^(?<sev>error|warning)\[(?<code>E\d{4})\]\s*:\s*(?<msg>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex RustHeaderRegex();

    [GeneratedRegex(@"^\s*-->\s*(?<file>.+?):(?<line>\d+):(?<col>\d+)\s*$")]
    private static partial Regex RustLocationRegex();

    [GeneratedRegex(@"^\s*File\s+""(?<file>[^""]+)"",\s+line\s+(?<line>\d+)(?:,\s+in\s+(?<func>.+))?$")]
    private static partial Regex PythonFileLineRegex();

    [GeneratedRegex(@"^(?<code>[A-Za-z_][A-Za-z0-9_]*(?:Error|Exception))\s*:\s*(?<msg>.+)$")]
    private static partial Regex PythonExceptionRegex();

    [GeneratedRegex(@"^FAILED\s+(?<file>[^\s:]+)::(?<test>[^\s]+)(?:\s*-\s*(?<msg>.+))?$")]
    private static partial Regex PytestFailedSummaryRegex();

    [GeneratedRegex(@"^(?<file>[^:\s][^:]*\.py):(?<line>\d+):\s*(?<code>AssertionError|[A-Za-z_]+Error)?\s*(?<msg>.*)$")]
    private static partial Regex PytestFileLineRegex();

    [GeneratedRegex(@"^E\s+assert\s+(?<actual>.+?)\s*==\s*(?<expected>.+?)\s*$")]
    private static partial Regex PytestAssertEqRegex();

    public static IReadOnlyList<VerifiedDiagnosticRecord> ParseOutput(
        string? rawOutput,
        string? commandOrSuiteId,
        string? projectId = null,
        string? canonicalProjectRoot = null,
        string? effectiveRuntimeId = null,
        string? windowId = null,
        string? workspaceId = null,
        string? paneId = null,
        string? sessionId = null,
        long? contextGeneration = null,
        string? consolidatedRunId = null,
        string? l4RunId = null,
        string? evidenceReference = null,
        string? currentDisplayProjectId = null)
    {
        if (string.IsNullOrWhiteSpace(rawOutput)) return [];
        var results = new List<VerifiedDiagnosticRecord>();
        string[] lines = rawOutput.Replace("\r\n", "\n").Split('\n');
        var ownership = new DiagnosticContextBinding(projectId, canonicalProjectRoot, projectId, currentDisplayProjectId ?? projectId, windowId, workspaceId, paneId, sessionId, contextGeneration);

        foreach (string raw in lines)
        {
            var m = CSharpDiagRegex().Match(raw.Trim());
            if (!m.Success) continue;
            string code = m.Groups["code"].Value.ToUpperInvariant();
            GuideCatalog.TryGetAuthoritativeDiagnosticExplanation(code, out string? authExp);
            results.Add(new VerifiedDiagnosticRecord(
                $"diag-cs-{code}-{results.Count + 1}", DiagnosticSourceKind.CSharpCompiler, DiagnosticProvenance.Observed,
                windowId, workspaceId, paneId, sessionId, contextGeneration, projectId, canonicalProjectRoot,
                effectiveRuntimeId ?? "dotnet", commandOrSuiteId, consolidatedRunId, l4RunId, code,
                m.Groups["sev"].Value.ToLowerInvariant(), ResolveSafePath(m.Groups["file"].Value.Trim(), canonicalProjectRoot),
                int.TryParse(m.Groups["line"].Value, out int ln) ? ln : null,
                int.TryParse(m.Groups["col"].Value, out int cn) ? cn : null,
                null, null, evidenceReference, DateTimeOffset.UtcNow, $"{code}: {m.Groups["msg"].Value.Trim()}", authExp, ownership));
        }

        for (int i = 0; i < lines.Length; i++)
        {
            var hm = RustHeaderRegex().Match(lines[i].Trim());
            if (!hm.Success) continue;
            string code = hm.Groups["code"].Value.ToUpperInvariant();
            string? file = null; int? ln = null; int? cn = null;
            for (int j = i + 1; j < Math.Min(i + 5, lines.Length); j++)
            {
                var lm = RustLocationRegex().Match(lines[j]);
                if (!lm.Success) continue;
                file = ResolveSafePath(lm.Groups["file"].Value.Trim(), canonicalProjectRoot);
                ln = int.TryParse(lm.Groups["line"].Value, out int l) ? l : null;
                cn = int.TryParse(lm.Groups["col"].Value, out int c) ? c : null;
                break;
            }
            GuideCatalog.TryGetAuthoritativeDiagnosticExplanation(code, out string? authExp);
            results.Add(new VerifiedDiagnosticRecord(
                $"diag-rs-{code}-{results.Count + 1}", DiagnosticSourceKind.RustCompiler, DiagnosticProvenance.Observed,
                windowId, workspaceId, paneId, sessionId, contextGeneration, projectId, canonicalProjectRoot,
                effectiveRuntimeId ?? "rust", commandOrSuiteId, consolidatedRunId, l4RunId, code,
                hm.Groups["sev"].Value.ToLowerInvariant(), file, ln, cn, null, null, evidenceReference,
                DateTimeOffset.UtcNow, $"{code}: {hm.Groups["msg"].Value.Trim()}", authExp, ownership));
        }

        string? ptExp = null, ptAct = null, ptFile = null, ptCode = null, ptTest = null;
        int? ptLine = null;
        foreach (string raw in lines)
        {
            string t = raw.Trim();
            var eq = PytestAssertEqRegex().Match(t);
            if (eq.Success) { ptAct = eq.Groups["actual"].Value.Trim(); ptExp = eq.Groups["expected"].Value.Trim(); }
            var fl = PytestFileLineRegex().Match(t);
            if (fl.Success)
            {
                ptFile = ResolveSafePath(fl.Groups["file"].Value.Trim(), canonicalProjectRoot);
                ptLine = int.TryParse(fl.Groups["line"].Value, out int l) ? l : null;
                if (!string.IsNullOrWhiteSpace(fl.Groups["code"].Value)) ptCode = fl.Groups["code"].Value.Trim();
            }
            var fs = PytestFailedSummaryRegex().Match(t);
            if (fs.Success) { ptFile ??= ResolveSafePath(fs.Groups["file"].Value.Trim(), canonicalProjectRoot); ptTest = fs.Groups["test"].Value.Trim(); }
        }
        if (!string.IsNullOrWhiteSpace(ptTest) || ptExp is not null)
        {
            string code = ptCode ?? "AssertionError";
            GuideCatalog.TryGetAuthoritativeDiagnosticExplanation(code, out string? authExp);
            results.Add(new VerifiedDiagnosticRecord(
                $"diag-pytest-{results.Count + 1}", DiagnosticSourceKind.PytestAssertion, DiagnosticProvenance.Observed,
                windowId, workspaceId, paneId, sessionId, contextGeneration, projectId, canonicalProjectRoot,
                effectiveRuntimeId ?? "python", ptTest ?? commandOrSuiteId, consolidatedRunId, l4RunId, code,
                "error", ptFile, ptLine, null, ptExp, ptAct, evidenceReference, DateTimeOffset.UtcNow,
                ptTest is not null ? $"pytest {ptTest} failed ({code})" : $"pytest failure ({code})", authExp, ownership));
        }

        if (results.Count == 0)
        {
            string? pyFile = null, pyCode = null, pyMsg = null; int? pyLine = null;
            foreach (string raw in lines)
            {
                var fm = PythonFileLineRegex().Match(raw);
                if (fm.Success) { pyFile = ResolveSafePath(fm.Groups["file"].Value.Trim(), canonicalProjectRoot); pyLine = int.TryParse(fm.Groups["line"].Value, out int l) ? l : null; }
                var em = PythonExceptionRegex().Match(raw.Trim());
                if (em.Success) { pyCode = em.Groups["code"].Value.Trim(); pyMsg = em.Groups["msg"].Value.Trim(); }
            }
            if (!string.IsNullOrWhiteSpace(pyFile) && !string.IsNullOrWhiteSpace(pyCode))
            {
                GuideCatalog.TryGetAuthoritativeDiagnosticExplanation(pyCode, out string? authExp);
                results.Add(new VerifiedDiagnosticRecord(
                    $"diag-py-{pyCode}-{results.Count + 1}", DiagnosticSourceKind.PythonTraceback, DiagnosticProvenance.Observed,
                    windowId, workspaceId, paneId, sessionId, contextGeneration, projectId, canonicalProjectRoot,
                    effectiveRuntimeId ?? "python", commandOrSuiteId, consolidatedRunId, l4RunId, pyCode,
                    "error", pyFile, pyLine, null, null, null, evidenceReference, DateTimeOffset.UtcNow,
                    $"{pyCode}: {pyMsg}", authExp, ownership));
            }
        }
        return results;
    }

    public static VerifiedDiagnosticRecord FromUtavoFailure(
        UtavoVerifyReceiptSummary receipt,
        UtavoFailureLocation? location,
        string? canonicalProjectRoot,
        string? effectiveRuntimeId = null,
        string? windowId = null,
        string? workspaceId = null,
        string? paneId = null,
        string? sessionId = null,
        long? contextGeneration = null)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        string? safeFile = !string.IsNullOrWhiteSpace(location?.FilePath) ? ResolveSafePath(location!.FilePath!, canonicalProjectRoot) : null;
        string code = "UTAVO_TEST_FAILURE";
        string? l4RunId = receipt.L4RunIds?.FirstOrDefault();
        GuideCatalog.TryGetAuthoritativeDiagnosticExplanation(code, out string? authExp);
        return new VerifiedDiagnosticRecord(
            $"diag-utavo-{receipt.RunId ?? "run"}-{location?.LineNumber ?? 0}",
            DiagnosticSourceKind.UtavoTestFailure, DiagnosticProvenance.Observed,
            windowId, workspaceId, paneId, sessionId, contextGeneration,
            receipt.ProjectId, canonicalProjectRoot, effectiveRuntimeId,
            location?.TestName ?? receipt.SelectedSuiteIds?.FirstOrDefault(),
            receipt.RunId, l4RunId, code, "error", safeFile, location?.LineNumber, null,
            null, null, receipt.EvidencePath ?? receipt.RunId, DateTimeOffset.UtcNow,
            !string.IsNullOrWhiteSpace(location?.Summary) ? location!.Summary! : (receipt.Summary ?? "UTAVO verification failed"),
            authExp,
            new DiagnosticContextBinding(receipt.ProjectId, canonicalProjectRoot, receipt.ProjectId, receipt.ProjectId, windowId, workspaceId, paneId, sessionId, contextGeneration));
    }

    public static string? GetBoundedSafeSourceExcerpt(string? filePath, int? line, int radiusLines = 4, int maxChars = 600)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath) || WorkstationContextBuilder.IsSensitiveFilePath(filePath))
            return null;
        try
        {
            string[] allLines = File.ReadAllLines(filePath);
            if (allLines.Length == 0) return null;
            int target = Math.Clamp((line ?? 1) - 1, 0, allLines.Length - 1);
            int start = Math.Max(0, target - radiusLines);
            int end = Math.Min(allLines.Length - 1, target + radiusLines);
            var sb = new System.Text.StringBuilder();
            for (int i = start; i <= end; i++)
            {
                sb.AppendLine($"{(i == target ? ">" : " ")} {i + 1,4}: {allLines[i]}");
                if (sb.Length >= maxChars) break;
            }
            string s = sb.ToString();
            return s.Length > maxChars ? s[..maxChars] : s;
        }
        catch { return null; }
    }

    private static string ResolveSafePath(string rawPath, string? canonicalProjectRoot)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return rawPath;
        try
        {
            if (Path.IsPathRooted(rawPath)) return Path.GetFullPath(rawPath);
            if (!string.IsNullOrWhiteSpace(canonicalProjectRoot)) return Path.GetFullPath(Path.Combine(canonicalProjectRoot, rawPath));
        }
        catch { }
        return rawPath;
    }
}
