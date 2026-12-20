using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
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

    public bool HasCompleteActionOwnership =>
        !string.IsNullOrWhiteSpace(CompletionProjectId) &&
        !string.IsNullOrWhiteSpace(ExecutionWorkingDirectory) &&
        ContextGeneration is > 0 &&
        IsOwnedByCurrentDisplayContext;
}

public sealed record BoundedSourceExcerptResult(
    bool Succeeded,
    string? Excerpt,
    string? SourcePath,
    int? RequestedStartLine,
    int? RequestedEndLine,
    int? ReturnedStartLine,
    int? ReturnedEndLine,
    bool Truncated,
    string? EvidenceId,
    string? RejectionReason);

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
    DiagnosticContextBinding? Ownership = null,
    string? SuiteId = null,
    string? NamedTestId = null)
{
    public bool HasExactLocation => !string.IsNullOrWhiteSpace(FilePath) && Line is > 0;
    public bool HasExactColumn => HasExactLocation && Column is > 0;
    public bool HasFileOnly => !string.IsNullOrWhiteSpace(FilePath) && !HasExactLocation;
}

public sealed record MultiL4EvidenceDisambiguationResult(
    bool RequiresDisambiguation,
    IReadOnlyList<string> AvailableL4RunIds,
    string? SelectedL4RunId,
    IReadOnlyList<VerifiedDiagnosticRecord> ScopedRecords,
    string StatusMessage);

/// <summary>
/// Deterministic multi-L4 evidence selector (R8.1F): when a consolidated UTAVO run spans
/// multiple distinct L4 runs, never silently pick an arbitrary L4 run; require explicit selection.
/// </summary>
public static class MultiL4EvidenceDisambiguator
{
    public static MultiL4EvidenceDisambiguationResult Resolve(
        IReadOnlyList<VerifiedDiagnosticRecord> records,
        string? selectedL4RunId = null)
    {
        if (records is null || records.Count == 0)
            return new MultiL4EvidenceDisambiguationResult(false, [], null, [], "No diagnostic records available.");

        var distinctL4 = records
            .Where(r => !string.IsNullOrWhiteSpace(r.L4RunId))
            .Select(r => r.L4RunId!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (distinctL4.Count <= 1)
        {
            string? onlyId = distinctL4.Count == 1 ? distinctL4[0] : null;
            return new MultiL4EvidenceDisambiguationResult(false, distinctL4, onlyId, records, "Single or unscoped L4 run.");
        }

        if (!string.IsNullOrWhiteSpace(selectedL4RunId))
        {
            string target = selectedL4RunId.Trim();
            if (distinctL4.Any(id => string.Equals(id, target, StringComparison.OrdinalIgnoreCase)))
            {
                var scoped = records
                    .Where(r => string.Equals(r.L4RunId?.Trim(), target, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                return new MultiL4EvidenceDisambiguationResult(
                    RequiresDisambiguation: false,
                    AvailableL4RunIds: distinctL4,
                    SelectedL4RunId: target,
                    ScopedRecords: scoped,
                    StatusMessage: $"Scoped to selected L4 run '{target}' ({scoped.Count} record(s)).");
            }
        }

        return new MultiL4EvidenceDisambiguationResult(
            RequiresDisambiguation: true,
            AvailableL4RunIds: distinctL4,
            SelectedL4RunId: null,
            ScopedRecords: [],
            StatusMessage: $"Multiple L4 runs present ({distinctL4.Count}); explicit selection required before opening evidence.");
    }
}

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

    [GeneratedRegex(@"^_{3,}\s+(?<test>.+?)\s+_{3,}$")]
    private static partial Regex PytestBlockHeaderRegex();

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

        // F-04 fix: Parse pytest failures strictly per isolated failure block so multiple failures
        // NEVER combine file/line/expected/actual values across distinct tests.
        ParsePytestBlocks(lines, commandOrSuiteId, projectId, canonicalProjectRoot, effectiveRuntimeId,
            windowId, workspaceId, paneId, sessionId, contextGeneration, consolidatedRunId, l4RunId,
            evidenceReference, ownership, results);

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

    private static void ParsePytestBlocks(
        string[] lines,
        string? commandOrSuiteId,
        string? projectId,
        string? canonicalProjectRoot,
        string? effectiveRuntimeId,
        string? windowId,
        string? workspaceId,
        string? paneId,
        string? sessionId,
        long? contextGeneration,
        string? consolidatedRunId,
        string? l4RunId,
        string? evidenceReference,
        DiagnosticContextBinding ownership,
        List<VerifiedDiagnosticRecord> results)
    {
        var blocks = new List<(string TestName, List<string> Lines)>();
        var summaryFailures = new List<(string File, string TestName, string Msg)>();

        string? currentTest = null;
        List<string>? currentLines = null;

        foreach (string raw in lines)
        {
            string t = raw.Trim();
            var bh = PytestBlockHeaderRegex().Match(t);
            if (bh.Success)
            {
                if (currentTest is not null && currentLines is not null)
                    blocks.Add((currentTest, currentLines));
                currentTest = bh.Groups["test"].Value.Trim();
                currentLines = [];
                continue;
            }

            if (t.StartsWith("=== ", StringComparison.Ordinal) || t.StartsWith("====", StringComparison.Ordinal))
            {
                if (currentTest is not null && currentLines is not null)
                {
                    blocks.Add((currentTest, currentLines));
                    currentTest = null;
                    currentLines = null;
                }
            }
            else if (currentLines is not null)
            {
                currentLines.Add(t);
            }

            var fs = PytestFailedSummaryRegex().Match(t);
            if (fs.Success)
            {
                summaryFailures.Add((
                    ResolveSafePath(fs.Groups["file"].Value.Trim(), canonicalProjectRoot),
                    fs.Groups["test"].Value.Trim(),
                    fs.Groups["msg"].Value.Trim()));
            }
        }
        if (currentTest is not null && currentLines is not null)
            blocks.Add((currentTest, currentLines));

        if (blocks.Count > 0)
        {
            foreach (var (testName, blkLines) in blocks)
            {
                string? ptExp = null, ptAct = null, ptFile = null, ptCode = null;
                int? ptLine = null;
                int eqMatches = 0;
                foreach (string t in blkLines)
                {
                    var eq = PytestAssertEqRegex().Match(t);
                    if (eq.Success)
                    {
                        eqMatches++;
                        if (eqMatches == 1)
                        {
                            ptAct = eq.Groups["actual"].Value.Trim();
                            ptExp = eq.Groups["expected"].Value.Trim();
                        }
                        else
                        {
                            // Conflicting multiple assertion equations inside one block -> do not guess
                            ptAct = null;
                            ptExp = null;
                        }
                    }
                    var fl = PytestFileLineRegex().Match(t);
                    if (fl.Success)
                    {
                        ptFile = ResolveSafePath(fl.Groups["file"].Value.Trim(), canonicalProjectRoot);
                        ptLine = int.TryParse(fl.Groups["line"].Value, out int l) && l > 0 ? l : null;
                        if (!string.IsNullOrWhiteSpace(fl.Groups["code"].Value)) ptCode = fl.Groups["code"].Value.Trim();
                    }
                }
                string code = ptCode ?? "AssertionError";
                GuideCatalog.TryGetAuthoritativeDiagnosticExplanation(code, out string? authExp);
                results.Add(new VerifiedDiagnosticRecord(
                    $"diag-pytest-{results.Count + 1}", DiagnosticSourceKind.PytestAssertion, DiagnosticProvenance.Observed,
                    windowId, workspaceId, paneId, sessionId, contextGeneration, projectId, canonicalProjectRoot,
                    effectiveRuntimeId ?? "python", commandOrSuiteId ?? testName, consolidatedRunId, l4RunId, code,
                    "error", ptFile, ptLine, null, ptExp, ptAct, evidenceReference, DateTimeOffset.UtcNow,
                    $"pytest {testName} failed ({code})", authExp, ownership, SuiteId: commandOrSuiteId, NamedTestId: testName));
            }
            return;
        }

        // No explicit ____ test ____ blocks.
        // If there are multiple FAILED summary lines without isolated blocks, attribution of inline
        // file:line or E assert lines is ambiguous -> emit one summary record per FAILED line with NO guessed line/assertion!
        if (summaryFailures.Count > 1)
        {
            foreach (var (file, testName, msg) in summaryFailures)
            {
                GuideCatalog.TryGetAuthoritativeDiagnosticExplanation("AssertionError", out string? authExp);
                results.Add(new VerifiedDiagnosticRecord(
                    $"diag-pytest-{results.Count + 1}", DiagnosticSourceKind.PytestAssertion, DiagnosticProvenance.Observed,
                    windowId, workspaceId, paneId, sessionId, contextGeneration, projectId, canonicalProjectRoot,
                    effectiveRuntimeId ?? "python", commandOrSuiteId ?? testName, consolidatedRunId, l4RunId, "AssertionError",
                    "error", file, null, null, null, null, evidenceReference, DateTimeOffset.UtcNow,
                    string.IsNullOrWhiteSpace(msg) ? $"pytest {testName} failed" : $"pytest {testName} failed: {msg}",
                    authExp, ownership, SuiteId: commandOrSuiteId, NamedTestId: testName));
            }
            return;
        }

        // Single failure without ____ header
        string? sExp = null, sAct = null, sFile = null, sCode = null, sTest = summaryFailures.Count == 1 ? summaryFailures[0].TestName : null;
        int? sLine = null;
        int fileLineCount = 0;
        int eqCount = 0;
        foreach (string raw in lines)
        {
            string t = raw.Trim();
            var eq = PytestAssertEqRegex().Match(t);
            if (eq.Success)
            {
                eqCount++;
                if (eqCount == 1) { sAct = eq.Groups["actual"].Value.Trim(); sExp = eq.Groups["expected"].Value.Trim(); }
                else { sAct = null; sExp = null; }
            }
            var fl = PytestFileLineRegex().Match(t);
            if (fl.Success)
            {
                fileLineCount++;
                sFile = ResolveSafePath(fl.Groups["file"].Value.Trim(), canonicalProjectRoot);
                sLine = int.TryParse(fl.Groups["line"].Value, out int l) && l > 0 ? l : null;
                if (!string.IsNullOrWhiteSpace(fl.Groups["code"].Value)) sCode = fl.Groups["code"].Value.Trim();
            }
        }
        if (fileLineCount > 1 && summaryFailures.Count == 0)
        {
            // Ambiguous multi-location failure without headers -> suppress exact location
            sFile = null;
            sLine = null;
        }
        if (sFile is null && summaryFailures.Count == 1)
            sFile = summaryFailures[0].File;

        if (!string.IsNullOrWhiteSpace(sTest) || sExp is not null)
        {
            string code = sCode ?? "AssertionError";
            GuideCatalog.TryGetAuthoritativeDiagnosticExplanation(code, out string? authExp);
            results.Add(new VerifiedDiagnosticRecord(
                $"diag-pytest-{results.Count + 1}", DiagnosticSourceKind.PytestAssertion, DiagnosticProvenance.Observed,
                windowId, workspaceId, paneId, sessionId, contextGeneration, projectId, canonicalProjectRoot,
                effectiveRuntimeId ?? "python", sTest ?? commandOrSuiteId, consolidatedRunId, l4RunId, code,
                "error", sFile, sLine, null, sExp, sAct, evidenceReference, DateTimeOffset.UtcNow,
                sTest is not null ? $"pytest {sTest} failed ({code})" : $"pytest failure ({code})",
                authExp, ownership, SuiteId: commandOrSuiteId, NamedTestId: sTest));
        }
    }

    /// <summary>
    /// F-04 fix: Parse structured JUnit XML testcase failure records into one VerifiedDiagnosticRecord
    /// per actual test failure, bound to the exact suite, L4 run, testcase, file/line, and evidence artifact.
    /// Gracefully returns empty on malformed XML without fabricating fields.
    /// </summary>
    public static IReadOnlyList<VerifiedDiagnosticRecord> ParseJUnitFailures(
        string? junitXml,
        string? projectId,
        string? canonicalProjectRoot,
        string? effectiveRuntimeId,
        string? suiteId,
        string? consolidatedRunId,
        string? l4RunId,
        string? evidenceReference,
        string? windowId = null,
        string? workspaceId = null,
        string? paneId = null,
        string? sessionId = null,
        long? contextGeneration = null)
    {
        if (string.IsNullOrWhiteSpace(junitXml)) return [];
        XDocument doc;
        try { doc = XDocument.Parse(junitXml, LoadOptions.None); }
        catch { return []; }

        var results = new List<VerifiedDiagnosticRecord>();
        var ownership = new DiagnosticContextBinding(projectId, canonicalProjectRoot, projectId, projectId, windowId, workspaceId, paneId, sessionId, contextGeneration);

        foreach (XElement tc in doc.Descendants("testcase"))
        {
            XElement? failEl = tc.Element("failure") ?? tc.Element("error");
            if (failEl is null) continue;

            string className = (string?)tc.Attribute("classname") ?? string.Empty;
            string testName = (string?)tc.Attribute("name") ?? string.Empty;
            string fullTestId = !string.IsNullOrWhiteSpace(className) && !string.IsNullOrWhiteSpace(testName)
                ? $"{className}::{testName}"
                : (!string.IsNullOrWhiteSpace(testName) ? testName : className);

            string failMessage = (string?)failEl.Attribute("message") ?? string.Empty;
            string failBody = failEl.Value ?? string.Empty;

            string? filePath = (string?)tc.Attribute("file");
            int? lineNum = int.TryParse((string?)tc.Attribute("line"), out int attrLn) && attrLn > 0 ? attrLn : null;
            string? expectedVal = null;
            string? actualVal = null;
            int eqCount = 0;

            foreach (string raw in (failBody + "\n" + failMessage).Replace("\r\n", "\n").Split('\n'))
            {
                string t = raw.Trim();
                var fl = PytestFileLineRegex().Match(t);
                if (fl.Success)
                {
                    filePath = fl.Groups["file"].Value.Trim();
                    if (int.TryParse(fl.Groups["line"].Value, out int parsedLn) && parsedLn > 0)
                        lineNum = parsedLn;
                }
                var eq = PytestAssertEqRegex().Match(t);
                if (eq.Success)
                {
                    eqCount++;
                    if (eqCount == 1) { actualVal = eq.Groups["actual"].Value.Trim(); expectedVal = eq.Groups["expected"].Value.Trim(); }
                    else { actualVal = null; expectedVal = null; }
                }
                else if (eqCount == 0 && t.StartsWith("assert ", StringComparison.Ordinal))
                {
                    var m2 = Regex.Match(t, @"^assert\s+(?<actual>.+?)\s*==\s*(?<expected>.+?)\s*$");
                    if (m2.Success)
                    {
                        eqCount++;
                        actualVal = m2.Groups["actual"].Value.Trim();
                        expectedVal = m2.Groups["expected"].Value.Trim();
                    }
                }
            }

            string? safeFile = !string.IsNullOrWhiteSpace(filePath) ? ResolveSafePath(filePath, canonicalProjectRoot) : null;
            string code = "UTAVO_TEST_FAILURE";
            GuideCatalog.TryGetAuthoritativeDiagnosticExplanation(code, out string? authExp);
            string summary = !string.IsNullOrWhiteSpace(failMessage)
                ? $"{fullTestId}: {failMessage.Trim()}"
                : $"{fullTestId} failed";

            results.Add(new VerifiedDiagnosticRecord(
                $"diag-utavo-junit-{l4RunId ?? consolidatedRunId ?? "run"}-{results.Count + 1}",
                DiagnosticSourceKind.UtavoTestFailure, DiagnosticProvenance.Observed,
                windowId, workspaceId, paneId, sessionId, contextGeneration,
                projectId, canonicalProjectRoot, effectiveRuntimeId,
                suiteId ?? fullTestId, consolidatedRunId, l4RunId, code, "error",
                safeFile, lineNum, null, expectedVal, actualVal, evidenceReference,
                DateTimeOffset.UtcNow, summary, authExp, ownership,
                SuiteId: suiteId, NamedTestId: fullTestId));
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
        // F-04 fix: Never blindly pick the first L4 run ID when multiple L4 runs exist and location.RunId is absent.
        string? l4RunId = !string.IsNullOrWhiteSpace(location?.RunId)
            ? location!.RunId
            : (receipt.L4RunIds is { Count: 1 } ? receipt.L4RunIds[0] : null);
        int? validLine = location?.LineNumber is > 0 ? location.LineNumber : null;
        string? suiteId = receipt.SelectedSuiteIds is { Count: 1 } ? receipt.SelectedSuiteIds[0] : null;
        string? namedTest = !string.IsNullOrWhiteSpace(location?.TestName) ? location!.TestName : null;

        GuideCatalog.TryGetAuthoritativeDiagnosticExplanation(code, out string? authExp);
        return new VerifiedDiagnosticRecord(
            $"diag-utavo-{receipt.RunId ?? "run"}-{l4RunId ?? "nol4"}-{validLine ?? 0}",
            DiagnosticSourceKind.UtavoTestFailure, DiagnosticProvenance.Observed,
            windowId, workspaceId, paneId, sessionId, contextGeneration,
            receipt.ProjectId, canonicalProjectRoot, effectiveRuntimeId,
            namedTest ?? suiteId,
            receipt.RunId, l4RunId, code, "error", safeFile, validLine, null,
            null, null, receipt.EvidencePath, DateTimeOffset.UtcNow,
            !string.IsNullOrWhiteSpace(location?.Summary) ? location!.Summary! : (receipt.Summary ?? "UTAVO verification failed"),
            authExp,
            new DiagnosticContextBinding(receipt.ProjectId, canonicalProjectRoot, receipt.ProjectId, receipt.ProjectId, windowId, workspaceId, paneId, sessionId, contextGeneration),
            SuiteId: suiteId,
            NamedTestId: namedTest);
    }

    public static IReadOnlyList<VerifiedDiagnosticRecord> FromUtavoFailures(
        UtavoVerifyReceiptSummary receipt,
        string? canonicalProjectRoot,
        string? effectiveRuntimeId = null,
        string? windowId = null,
        string? workspaceId = null,
        string? paneId = null,
        string? sessionId = null,
        long? contextGeneration = null)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (receipt.FailureLocations is { Count: > 0 })
        {
            return receipt.FailureLocations
                .Select(loc => FromUtavoFailure(receipt, loc, canonicalProjectRoot, effectiveRuntimeId, windowId, workspaceId, paneId, sessionId, contextGeneration))
                .ToList();
        }
        return [FromUtavoFailure(receipt, null, canonicalProjectRoot, effectiveRuntimeId, windowId, workspaceId, paneId, sessionId, contextGeneration)];
    }

    /// <summary>
    /// F-08 fix: Streaming bounded source excerpt reader (never reads entire file into memory).
    /// Requires verified canonicalProjectRoot, blocks traversal/reparse escapes and sensitive files,
    /// and enforces strict byte, line, char, and cancellation limits.
    /// </summary>
    public static async Task<BoundedSourceExcerptResult> ReadBoundedSourceExcerptAsync(
        string? filePath,
        int? line,
        string? canonicalProjectRoot,
        int radiusLines = 4,
        int maxChars = 600,
        int maxReadBytes = 65_536,
        string? evidenceId = null,
        CancellationToken cancellationToken = default,
        int maxProcessingMs = 2000)
    {
        if (string.IsNullOrWhiteSpace(canonicalProjectRoot) || !Directory.Exists(canonicalProjectRoot))
            return new BoundedSourceExcerptResult(false, null, filePath, null, null, null, null, false, evidenceId, "MissingVerifiedProjectRoot");

        if (string.IsNullOrWhiteSpace(filePath))
            return new BoundedSourceExcerptResult(false, null, filePath, null, null, null, null, false, evidenceId, "MissingFilePath");

        if (!VerifiedActionAuthorizer.TryResolveCanonicalPathAndVerifyContainment(filePath, canonicalProjectRoot, out string fullPath, out string preReject))
            return new BoundedSourceExcerptResult(false, null, filePath, null, null, null, null, false, evidenceId, $"SensitiveOrOutsideProjectRoot:{preReject}");

        if (!File.Exists(fullPath))
            return new BoundedSourceExcerptResult(false, null, fullPath, null, null, null, null, false, evidenceId, "FileNotFound");

        int targetLine = line is > 0 ? line.Value : 1;
        int reqStart = Math.Max(1, targetLine - Math.Max(0, radiusLines));
        int reqEnd = targetLine + Math.Max(0, radiusLines);

        var sb = new StringBuilder();
        int? retStart = null;
        int? retEnd = null;
        bool truncated = false;
        bool timedOut = false;
        long bytesRead = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 4096, useAsync: true);

            // Re-verify canonical containment immediately after open (TOCTOU / symlink-swap guard).
            if (!VerifiedActionAuthorizer.TryResolveCanonicalPathAndVerifyContainment(filePath, canonicalProjectRoot, out string postOpenCanonical, out string postReject) ||
                !string.Equals(fullPath, postOpenCanonical, StringComparison.OrdinalIgnoreCase))
            {
                return new BoundedSourceExcerptResult(false, null, fullPath, reqStart, reqEnd, null, null, false, evidenceId, $"PostOpenContainmentFailed:{postReject}");
            }

            using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096);
            int currentLine = 0;
            while (currentLine < reqEnd)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (maxProcessingMs > 0 && sw.ElapsedMilliseconds > maxProcessingMs)
                {
                    truncated = true;
                    timedOut = true;
                    break;
                }
                string? text = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (text is null) break;
                currentLine++;
                bytesRead += Encoding.UTF8.GetByteCount(text) + 2;
                if (bytesRead > maxReadBytes)
                {
                    truncated = true;
                    break;
                }
                if (currentLine < reqStart) continue;

                string formatted = $"{(currentLine == targetLine ? ">" : " ")} {currentLine,4}: {text}";
                if (sb.Length + formatted.Length + 2 > maxChars)
                {
                    int remaining = Math.Max(0, maxChars - sb.Length);
                    if (remaining > 0)
                        sb.Append(formatted.AsSpan(0, Math.Min(remaining, formatted.Length)));
                    truncated = true;
                    retStart ??= currentLine;
                    retEnd = currentLine;
                    break;
                }
                sb.AppendLine(formatted);
                retStart ??= currentLine;
                retEnd = currentLine;
            }
        }
        catch (OperationCanceledException)
        {
            return new BoundedSourceExcerptResult(false, null, fullPath, reqStart, reqEnd, retStart, retEnd, true, evidenceId, "Cancelled");
        }
        catch (Exception ex)
        {
            return new BoundedSourceExcerptResult(false, null, fullPath, reqStart, reqEnd, retStart, retEnd, truncated, evidenceId, $"ReadError:{ex.GetType().Name}");
        }

        string excerpt = sb.ToString();
        if (string.IsNullOrEmpty(excerpt))
            return new BoundedSourceExcerptResult(false, null, fullPath, reqStart, reqEnd, null, null, truncated, evidenceId, timedOut ? "ProcessingTimeBudgetExceeded" : "TargetLineOutOfRangeOrByteCapReached");

        return new BoundedSourceExcerptResult(true, excerpt, fullPath, reqStart, reqEnd, retStart, retEnd, truncated, evidenceId, null);
    }

    public static string? GetBoundedSafeSourceExcerpt(string? filePath, int? line, int radiusLines = 4, int maxChars = 600, string? canonicalProjectRoot = null, int maxReadBytes = 65_536)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath) || WorkstationContextBuilder.IsSensitiveFilePath(filePath))
            return null;
        string root = !string.IsNullOrWhiteSpace(canonicalProjectRoot)
            ? canonicalProjectRoot!
            : (Path.GetDirectoryName(Path.GetFullPath(filePath)) ?? string.Empty);
        var res = ReadBoundedSourceExcerptAsync(filePath, line, root, radiusLines, maxChars, maxReadBytes).GetAwaiter().GetResult();
        return res.Succeeded ? res.Excerpt : null;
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
