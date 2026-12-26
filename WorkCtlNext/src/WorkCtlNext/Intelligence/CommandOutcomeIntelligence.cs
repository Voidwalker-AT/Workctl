using System.Text.RegularExpressions;
using WorkCtlNext.Core;

namespace WorkCtlNext.Intelligence;

/// <summary>
/// Distinct command lifecycle states tracked per terminal session (R7.3B).
/// Never infers success merely from prompt visibility or failure merely from stderr text.
/// </summary>
public enum CommandLifecycleState
{
    Unknown,
    Submitted,
    Running,
    Completed,
    Interrupted,
    OutcomeUnavailable
}

/// <summary>
/// Provenance and trust tier for command outcome metadata.
/// Terminal-originated OSC 133 sequences are explicitly tagged as TerminalOsc133 and
/// never treated as authorization for privileged or mutating actions.
/// </summary>
public enum OutcomeEvidenceProvenance
{
    Unknown,
    TerminalOsc133,
    StructuredProvider,
    SessionLifecycle,
    SyntheticEvaluation
}

/// <summary>
/// Epistemic distinction between observed symptoms, verified causes, inferred causes, and unknown causes.
/// </summary>
public enum DiagnosticCertainty
{
    ObservedSymptom,
    VerifiedCause,
    InferredCause,
    UnknownCause
}

/// <summary>
/// Bounded deterministic error classification categories (R7.3B — zero LLM).
/// </summary>
public enum CommandErrorCategory
{
    None,
    CommandNotFound,
    UnavailableExecutable,
    InvalidCommandOrOption,
    PythonImportFailure,
    PythonSyntaxError,
    MissingProjectDependency,
    GitRepositoryError,
    GitBranchOrRefError,
    DotnetBuildFailure,
    NodeNpmScriptFailure,
    UlvoRuntimeResolutionFailure,
    UtavoQualificationFailure,
    TestFailure,
    InterruptedExecution,
    UnknownOrAmbiguousFailure
}

/// <summary>
/// Minimal session-bound command outcome record (R7.3B).
/// Held in a bounded in-memory ring buffer per session; never persists raw command buffers,
/// raw stderr, or arbitrary arguments to disk by default.
/// </summary>
public sealed record CommandOutcomeRecord(
    string OutcomeId,
    string SessionId,
    string WorkspaceId,
    string? ProjectId,
    long ContextGeneration,
    CommandLifecycleState LifecycleState,
    string ObservedCommandCategory,
    string? KnownCatalogCommandId,
    DateTimeOffset? StartedAtUtc,
    DateTimeOffset CompletedAtUtc,
    long? ElapsedMs,
    bool? ObservedSuccess,
    int? NativeExitCode,
    bool? PowerShellSucceeded,
    int NonTerminatingErrorCount,
    bool WasInterrupted,
    CommandErrorCategory ErrorCategory,
    DiagnosticCertainty Certainty,
    string SymptomSummary,
    OutcomeEvidenceProvenance Provenance,
    string? FailureFilePath = null,
    int? FailureLineNumber = null,
    string? VerificationPlanId = null,
    string? VerificationRunId = null,
    string? VerificationL4RunId = null,
    string? FailedRequirement = null,
    string? EvidenceRef = null);

/// <summary>
/// Bounded transient input for deterministic error classification (never persisted).
/// </summary>
public sealed record CommandOutcomeClassificationInput(
    string SessionId,
    string WorkspaceId,
    long ContextGeneration,
    CommandLifecycleState LifecycleState,
    string? KnownCatalogCommandId,
    bool? ObservedSuccess,
    int? NativeExitCode,
    bool? PowerShellSucceeded,
    int NonTerminatingErrorCount,
    bool WasInterrupted,
    string? TransientEvidenceSnippet,
    OutcomeEvidenceProvenance Provenance,
    DateTimeOffset? StartedAtUtc = null,
    DateTimeOffset? CompletedAtUtc = null,
    long? ElapsedMs = null,
    string? ProjectId = null,
    string? ProjectRoot = null,
    SessionWorkspaceFacts? WorkspaceFacts = null,
    SessionRuntimeBinding? RuntimeBinding = null,
    AuthoritativeProjectMapping? ProjectMapping = null,
    string? VerificationPlanId = null,
    string? VerificationRunId = null,
    string? VerificationL4RunId = null,
    string? FailedRequirement = null,
    string? EvidenceRef = null,
    bool UtavoProviderAvailable = true,
    bool UlvoProviderAvailable = true,
    string? ObservedCommandText = null,
    CompletionShellKind ShellKind = CompletionShellKind.PowerShell7,
    string? SubmissionId = null,
    string? TerminalCwd = null,
    string? ProviderCapabilityId = null);

/// <summary>
/// Context-bound, grounded, safety-classified recovery recommendation.
/// Strictly insert-only or copy-only; NEVER auto-executed.
/// </summary>
public sealed record RecoveryRecommendation(
    string RecommendationId,
    string Title,
    string ActionKind,
    string? InsertCommand,
    CommandRiskLevel Risk,
    bool AutoExecute,
    string GroundingReason,
    string? TargetFilePath = null,
    int? TargetLineNumber = null,
    string? EvidenceRef = null);

public sealed record CommandOutcomeAssessment(
    CommandOutcomeRecord Outcome,
    string ClassificationReason,
    IReadOnlyList<RecoveryRecommendation> Recommendations,
    IReadOnlyList<CommandCorrectionCandidate>? Corrections = null,
    string? SubmissionId = null);

/// <summary>
/// Deterministic, bounded, zero-LLM command error classifier and contextual recovery advisor (R7.3B).
/// </summary>
public static partial class CommandOutcomeIntelligence
{
    public const int MaxEvidenceSnippetChars = 4096;
    public const int MaxEvidenceSnippetLines = 32;
    public const int MaxRecommendations = 5;

    // 1. Key=Value / Key: Value (including quoted values)
    [GeneratedRegex(@"(?i)(token|password|passwd|pwd|secret|apikey|api_key|api-key|client_secret|access_token|refresh_token|authorization)\s*[:=]\s*(?:""[^""\r\n]*""|'[^'\r\n]*'|[^\s""']+)", RegexOptions.Compiled)]
    private static partial Regex SecretAssignRegex();

    // 2. Authorization: Bearer <token> or Bearer <token> (whitespace-delimited)
    [GeneratedRegex(@"(?i)\b(bearer|basic)\s+(?:""[^""\r\n]*""|'[^'\r\n]*'|[^\s""']+)", RegexOptions.Compiled)]
    private static partial Regex BearerSchemeRegex();

    // 3. CLI flag whitespace-delimited secrets: --token <val>, --password <val>, --api-key <val>, --secret <val>
    [GeneratedRegex(@"(?i)(--(?:token|password|passwd|api-key|apikey|api_key|secret|access-token|client-secret)|-p)\s+(?:""[^""\r\n]*""|'[^'\r\n]*'|[^\s""']+)", RegexOptions.Compiled)]
    private static partial Regex CliSecretFlagRegex();

    // 4. Credential-bearing URLs: scheme://user:pass@host
    [GeneratedRegex(@"(?i)([a-z][a-z0-9+.-]*://)([^\s/@:]+):([^\s/@]+)@", RegexOptions.Compiled)]
    private static partial Regex CredentialUrlRegex();

    // 5. Known token prefixes (GitHub, OpenAI, Google, Slack, AWS)
    [GeneratedRegex(@"(?i)(ghp_[A-Za-z0-9]{16,}|github_pat_[A-Za-z0-9_]{20,}|sk-[A-Za-z0-9_-]{16,}|AIza[0-9A-Za-z_-]{20,}|xox[bp]-[A-Za-z0-9-]{16,}|AKIA[0-9A-Z]{16})", RegexOptions.Compiled)]
    private static partial Regex KnownSecretTokenRegex();

    // Supports spaces, Unicode, Windows drive paths, and relative paths
    [GeneratedRegex(@"File ""([^""\r\n]+\.py)"",\s*line\s+(\d+)", RegexOptions.Compiled)]
    private static partial Regex PythonFileLineRegex();

    [GeneratedRegex(@"(?m)^\s*(?:[A-Za-z]:\\|\\\\|\.{1,2}[\\/]|[^:\r\n""<>|*?\x00-\x1F]+)?[^\r\n""<>|*?\x00-\x1F]*?\.(?:cs|fs|vb|csproj)\((\d+)(?:,(\d+))?\):\s*error\s+[A-Z]+\d+", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex DotnetFileLineRegex();

    [GeneratedRegex(@"ModuleNotFoundError:\s+No module named ['""]([^'""]+)['""]", RegexOptions.Compiled)]
    private static partial Regex PythonMissingModuleRegex();

    [GeneratedRegex(@"(?i)(?:'([A-Za-z0-9._-]+)'\s+is not recognized as|The executable\s+'([A-Za-z0-9._-]+)'\s+is not installed|([A-Za-z0-9._-]+):\s+command not found)", RegexOptions.Compiled)]
    private static partial Regex MissingCommandNameRegex();

    /// <summary>
    /// Redacts secret patterns BEFORE truncation so truncation never conceals a sensitive suffix.
    /// Never persists raw stderr.
    /// </summary>
    public static string RedactSensitiveText(string? input, int maxLen = 240)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        // Redact on full input (capped at 64 KB safety ceiling) BEFORE applying output truncation.
        string working = input.Length > 65536 ? input[..65536] : input;
        string cleaned = CredentialUrlRegex().Replace(working, "$1$2:[REDACTED]@");
        cleaned = BearerSchemeRegex().Replace(cleaned, "$1 [REDACTED]");
        cleaned = CliSecretFlagRegex().Replace(cleaned, "$1 [REDACTED]");
        cleaned = SecretAssignRegex().Replace(cleaned, "$1=[REDACTED]");
        cleaned = KnownSecretTokenRegex().Replace(cleaned, "[REDACTED_TOKEN]");
        cleaned = cleaned.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return cleaned.Length > maxLen ? cleaned[..maxLen] + "..." : cleaned;
    }

    /// <summary>
    /// Validates that a parsed source file path does not escape the owning project root via traversal.
    /// Returns the resolved normalized path if valid, or null if traversal/out-of-project.
    /// </summary>
    public static string? ValidateProjectOwnedPath(string? candidatePath, string? projectRoot)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
            return null;
        string trimmed = candidatePath.Trim().Trim('"', '\'');
        if (string.IsNullOrWhiteSpace(trimmed))
            return null;

        // Reject raw parent-traversal segments when no project root can canonicalize them safely
        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            string[] segs = trimmed.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            if (segs.Any(s => s == ".."))
                return null;
            return trimmed;
        }

        try
        {
            string normRoot = Path.GetFullPath(projectRoot.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string combined = Path.IsPathRooted(trimmed) ? trimmed : Path.Combine(normRoot, trimmed);
            string normCandidate = Path.GetFullPath(combined);
            bool inside = normCandidate.Equals(normRoot, StringComparison.OrdinalIgnoreCase) ||
                          normCandidate.StartsWith(normRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            return inside ? normCandidate : null;
        }
        catch
        {
            return null;
        }
    }

    public static CommandOutcomeAssessment Assess(CommandOutcomeClassificationInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        DateTimeOffset completedAt = input.CompletedAtUtc ?? DateTimeOffset.UtcNow;
        string outcomeId = "out-" + Guid.NewGuid().ToString("N")[..12];
        string? boundedSnippet = string.IsNullOrEmpty(input.TransientEvidenceSnippet)
            ? null
            : (input.TransientEvidenceSnippet.Length > MaxEvidenceSnippetChars
                ? input.TransientEvidenceSnippet[..MaxEvidenceSnippetChars]
                : input.TransientEvidenceSnippet);

        string cmdCategory = ResolveCommandCategory(input.KnownCatalogCommandId);

        // 1. Interruption: strictly distinguish observed Ctrl+C signal from inferred interrupt-like numeric exit codes (130 / 0xC000013A).
        bool observedInterrupt = input.WasInterrupted || input.LifecycleState == CommandLifecycleState.Interrupted;
        bool inferredInterruptCode = !observedInterrupt && input.NativeExitCode is 130 or -1073741510;
        if (observedInterrupt || inferredInterruptCode)
        {
            var interruptedOutcome = new CommandOutcomeRecord(
                OutcomeId: outcomeId,
                SessionId: input.SessionId,
                WorkspaceId: input.WorkspaceId,
                ProjectId: input.ProjectId,
                ContextGeneration: input.ContextGeneration,
                LifecycleState: observedInterrupt ? CommandLifecycleState.Interrupted : CommandLifecycleState.Completed,
                ObservedCommandCategory: cmdCategory,
                KnownCatalogCommandId: input.KnownCatalogCommandId,
                StartedAtUtc: input.StartedAtUtc,
                CompletedAtUtc: completedAt,
                ElapsedMs: input.ElapsedMs,
                ObservedSuccess: false,
                NativeExitCode: input.NativeExitCode,
                PowerShellSucceeded: false,
                NonTerminatingErrorCount: input.NonTerminatingErrorCount,
                WasInterrupted: observedInterrupt,
                ErrorCategory: CommandErrorCategory.InterruptedExecution,
                Certainty: observedInterrupt ? DiagnosticCertainty.VerifiedCause : DiagnosticCertainty.InferredCause,
                SymptomSummary: observedInterrupt
                    ? "Command execution was interrupted by user signal (Ctrl+C)."
                    : $"Command exited with interrupt-like status code ({input.NativeExitCode}); Ctrl+C was not directly observed.",
                Provenance: input.Provenance);

            return new CommandOutcomeAssessment(
                interruptedOutcome,
                observedInterrupt
                    ? "Observed explicit command interruption (Ctrl+C)."
                    : "Inferred possible interruption from numeric exit code (130 / 0xC000013A) without direct Ctrl+C signal.",
                [],
                SubmissionId: input.SubmissionId);
        }

        // 2. Outcome unavailable or non-completed lifecycle states must remain honest (never infer success).
        if (input.LifecycleState is CommandLifecycleState.Unknown or CommandLifecycleState.OutcomeUnavailable or CommandLifecycleState.Submitted or CommandLifecycleState.Running)
        {
            var unavailableOutcome = new CommandOutcomeRecord(
                OutcomeId: outcomeId,
                SessionId: input.SessionId,
                WorkspaceId: input.WorkspaceId,
                ProjectId: input.ProjectId,
                ContextGeneration: input.ContextGeneration,
                LifecycleState: input.LifecycleState,
                ObservedCommandCategory: cmdCategory,
                KnownCatalogCommandId: input.KnownCatalogCommandId,
                StartedAtUtc: input.StartedAtUtc,
                CompletedAtUtc: completedAt,
                ElapsedMs: input.ElapsedMs,
                ObservedSuccess: null,
                NativeExitCode: null,
                PowerShellSucceeded: null,
                NonTerminatingErrorCount: input.NonTerminatingErrorCount,
                WasInterrupted: false,
                ErrorCategory: CommandErrorCategory.None,
                Certainty: DiagnosticCertainty.UnknownCause,
                SymptomSummary: $"Command outcome is {input.LifecycleState}; no failure diagnosed.",
                Provenance: input.Provenance);

            return new CommandOutcomeAssessment(
                unavailableOutcome,
                $"Lifecycle state is {input.LifecycleState}; abstaining from success or failure inference.",
                [],
                SubmissionId: input.SubmissionId);
        }

        // 3. Explicit success: never infer failure merely from stderr text when ObservedSuccess == true and NonTerminatingErrorCount == 0.
        bool isSuccess = input.ObservedSuccess == true &&
                         input.NonTerminatingErrorCount == 0 &&
                         (input.NativeExitCode is null or 0);

        if (isSuccess)
        {
            var successOutcome = new CommandOutcomeRecord(
                OutcomeId: outcomeId,
                SessionId: input.SessionId,
                WorkspaceId: input.WorkspaceId,
                ProjectId: input.ProjectId,
                ContextGeneration: input.ContextGeneration,
                LifecycleState: CommandLifecycleState.Completed,
                ObservedCommandCategory: cmdCategory,
                KnownCatalogCommandId: input.KnownCatalogCommandId,
                StartedAtUtc: input.StartedAtUtc,
                CompletedAtUtc: completedAt,
                ElapsedMs: input.ElapsedMs,
                ObservedSuccess: true,
                NativeExitCode: input.NativeExitCode ?? 0,
                PowerShellSucceeded: input.PowerShellSucceeded ?? true,
                NonTerminatingErrorCount: 0,
                WasInterrupted: false,
                ErrorCategory: CommandErrorCategory.None,
                Certainty: DiagnosticCertainty.VerifiedCause,
                SymptomSummary: "Command completed successfully.",
                Provenance: input.Provenance);

            return new CommandOutcomeAssessment(
                successOutcome,
                "Observed successful completion (stderr text alone does not override exit status).",
                [],
                SubmissionId: input.SubmissionId);
        }

        // 3b. SC.7C Verified-failure gate: if no failure signal was observed (ObservedSuccess is null, exit code is null/0,
        // PowerShellSucceeded is not false, and NonTerminatingErrorCount == 0), abstain honestly instead of fabricating a failure.
        bool hasVerifiedFailureSignal =
            input.ObservedSuccess == false ||
            (input.NativeExitCode is not null && input.NativeExitCode != 0) ||
            input.PowerShellSucceeded == false ||
            input.NonTerminatingErrorCount > 0;
        if (!hasVerifiedFailureSignal)
        {
            var indeterminateOutcome = new CommandOutcomeRecord(
                OutcomeId: outcomeId,
                SessionId: input.SessionId,
                WorkspaceId: input.WorkspaceId,
                ProjectId: input.ProjectId,
                ContextGeneration: input.ContextGeneration,
                LifecycleState: CommandLifecycleState.OutcomeUnavailable,
                ObservedCommandCategory: cmdCategory,
                KnownCatalogCommandId: input.KnownCatalogCommandId,
                StartedAtUtc: input.StartedAtUtc,
                CompletedAtUtc: completedAt,
                ElapsedMs: input.ElapsedMs,
                ObservedSuccess: null,
                NativeExitCode: input.NativeExitCode,
                PowerShellSucceeded: input.PowerShellSucceeded,
                NonTerminatingErrorCount: 0,
                WasInterrupted: false,
                ErrorCategory: CommandErrorCategory.None,
                Certainty: DiagnosticCertainty.UnknownCause,
                SymptomSummary: "Command completed without a verified non-zero exit code or failure signal; no failure diagnosed.",
                Provenance: input.Provenance);

            return new CommandOutcomeAssessment(
                indeterminateOutcome,
                "No verified failure signal observed; abstaining from failure diagnosis and corrections.",
                [],
                SubmissionId: input.SubmissionId);
        }

        // 4. Deterministic failure classification from structured provider signals and bounded normalized evidence.
        (CommandErrorCategory category, DiagnosticCertainty certainty, string reason, string symptom, string? rawFilePath, int? lineNum, string? missingTarget) =
            ClassifyFailure(input, boundedSnippet);

        string? validatedFilePath = ValidateProjectOwnedPath(rawFilePath, input.ProjectRoot);

        var failedOutcome = new CommandOutcomeRecord(
            OutcomeId: outcomeId,
            SessionId: input.SessionId,
            WorkspaceId: input.WorkspaceId,
            ProjectId: input.ProjectId,
            ContextGeneration: input.ContextGeneration,
            LifecycleState: CommandLifecycleState.Completed,
            ObservedCommandCategory: cmdCategory,
            KnownCatalogCommandId: input.KnownCatalogCommandId,
            StartedAtUtc: input.StartedAtUtc,
            CompletedAtUtc: completedAt,
            ElapsedMs: input.ElapsedMs,
            ObservedSuccess: false,
            NativeExitCode: input.NativeExitCode,
            PowerShellSucceeded: input.PowerShellSucceeded,
            NonTerminatingErrorCount: input.NonTerminatingErrorCount,
            WasInterrupted: false,
            ErrorCategory: category,
            Certainty: certainty,
            SymptomSummary: RedactSensitiveText(symptom),
            Provenance: input.Provenance,
            FailureFilePath: validatedFilePath,
            FailureLineNumber: validatedFilePath is not null ? lineNum : null,
            VerificationPlanId: input.VerificationPlanId,
            VerificationRunId: input.VerificationRunId,
            VerificationL4RunId: input.VerificationL4RunId,
            FailedRequirement: input.FailedRequirement,
            EvidenceRef: input.EvidenceRef);

        IReadOnlyList<RecoveryRecommendation> recs = BuildRecommendations(failedOutcome, input, missingTarget);
        IReadOnlyList<CommandCorrectionCandidate> corrections = CommandCorrectionEngine.GenerateCorrections(input, failedOutcome);
        return new CommandOutcomeAssessment(failedOutcome, reason, recs, corrections, input.SubmissionId);
    }

    private static (
        CommandErrorCategory Category,
        DiagnosticCertainty Certainty,
        string Reason,
        string Symptom,
        string? FilePath,
        int? LineNumber,
        string? MissingModule)
        ClassifyFailure(CommandOutcomeClassificationInput input, string? snippet)
    {
        string text = snippet ?? string.Empty;
        string lower = text.ToLowerInvariant();
        string cmd = (input.KnownCatalogCommandId ?? string.Empty).Trim().ToLowerInvariant();

        // Structured UTAVO qualification failure
        if (input.Provenance == OutcomeEvidenceProvenance.StructuredProvider &&
            (cmd == "utavo" || !string.IsNullOrWhiteSpace(input.VerificationRunId) || !string.IsNullOrWhiteSpace(input.FailedRequirement)))
        {
            string detail = !string.IsNullOrWhiteSpace(input.FailedRequirement)
                ? $"UTAVO qualification failed requirement '{input.FailedRequirement}'."
                : "UTAVO qualification reported a verification failure.";
            return (CommandErrorCategory.UtavoQualificationFailure, DiagnosticCertainty.VerifiedCause,
                "Structured UTAVO provider failure receipt.", detail, null, null, null);
        }

        // Structured or text ULVO runtime resolution failure
        if ((cmd == "ulvo" || lower.Contains("ulvo:") || lower.Contains("ulvo ")) &&
            (lower.Contains("runtime") || lower.Contains("manifest") || lower.Contains("not bound") || lower.Contains("no environment") || lower.Contains("resolve")))
        {
            DiagnosticCertainty cert = input.Provenance == OutcomeEvidenceProvenance.StructuredProvider
                ? DiagnosticCertainty.VerifiedCause
                : DiagnosticCertainty.InferredCause;
            return (CommandErrorCategory.UlvoRuntimeResolutionFailure, cert,
                "ULVO runtime/environment resolution failure signal.",
                "ULVO could not resolve the project runtime binding.", null, null, null);
        }

        // UTAVO text failure
        if ((cmd == "utavo" || lower.Contains("utavo:") || lower.Contains("utavo ")) &&
            (lower.Contains("qualif") || lower.Contains("verif") || lower.Contains("failed") || lower.Contains("blocked")))
        {
            return (CommandErrorCategory.UtavoQualificationFailure, DiagnosticCertainty.InferredCause,
                "UTAVO verification/qualification failure output.",
                "UTAVO verification or qualification failed.", null, null, null);
        }

        // Python syntax error
        if (lower.Contains("syntaxerror:") || lower.Contains("indentationerror:"))
        {
            (string? pyFile, int? pyLine) = ExtractPythonLocation(text);
            return (CommandErrorCategory.PythonSyntaxError, DiagnosticCertainty.VerifiedCause,
                "Python interpreter reported SyntaxError/IndentationError.",
                pyFile is not null ? $"Python syntax error at {Path.GetFileName(pyFile)}:{pyLine}." : "Python syntax error detected.",
                pyFile, pyLine, null);
        }

        // Python import / missing module failure
        Match modMatch = PythonMissingModuleRegex().Match(text);
        if (modMatch.Success || lower.Contains("importerror:"))
        {
            string? mod = modMatch.Success ? modMatch.Groups[1].Value : null;
            (string? pyFile, int? pyLine) = ExtractPythonLocation(text);
            return (CommandErrorCategory.PythonImportFailure, DiagnosticCertainty.VerifiedCause,
                "Python interpreter reported ModuleNotFoundError/ImportError.",
                mod is not null ? $"Python module '{mod}' could not be imported." : "Python import failure detected.",
                pyFile, pyLine, mod);
        }

        // .NET build failure (supports spaces, Unicode, Windows drive paths, and line,col references)
        Match dotnetMatch = DotnetFileLineRegex().Match(text);
        if (dotnetMatch.Success || (lower.Contains("build failed") && (cmd == "dotnet" || lower.Contains("msb") || lower.Contains("error cs"))))
        {
            string? csFile = null;
            int? csLine = null;
            if (dotnetMatch.Success)
            {
                string fullMatch = dotnetMatch.Value.Trim();
                int parenIdx = fullMatch.IndexOf('(');
                if (parenIdx > 0)
                    csFile = fullMatch[..parenIdx].Trim();
                if (int.TryParse(dotnetMatch.Groups[1].Value, out int ln))
                    csLine = ln;
            }
            return (CommandErrorCategory.DotnetBuildFailure, DiagnosticCertainty.VerifiedCause,
                "MSBuild/C# compiler reported compilation error.",
                csFile is not null ? $".NET build error in {Path.GetFileName(csFile)}:{csLine}." : ".NET build failed with compilation errors.",
                csFile, csLine, null);
        }

        // Node / npm script or missing package failure
        if (lower.Contains("npm err!") || lower.Contains("missing script:") || lower.Contains("cannot find module '"))
        {
            if (lower.Contains("cannot find module '") || lower.Contains("err_module_not_found"))
            {
                return (CommandErrorCategory.MissingProjectDependency, DiagnosticCertainty.InferredCause,
                    "Node module resolution reported a missing dependency.",
                    "Node/JavaScript module dependency is missing.", null, null, null);
            }
            return (CommandErrorCategory.NodeNpmScriptFailure, DiagnosticCertainty.VerifiedCause,
                "npm reported a script or package execution failure.",
                "npm script execution failed.", null, null, null);
        }

        // Git branch/ref error vs Git repository error
        if (lower.Contains("not a git repository"))
        {
            return (CommandErrorCategory.GitRepositoryError, DiagnosticCertainty.VerifiedCause,
                "Git reported current directory is not a Git repository.",
                "Current directory is not inside a Git repository.", null, null, null);
        }
        if (lower.Contains("pathspec") && lower.Contains("did not match") ||
            lower.Contains("not a valid object name") ||
            lower.Contains("invalid reference:") ||
            lower.Contains("couldn't find remote ref") ||
            (cmd == "git" && lower.Contains("branch") && lower.Contains("not found")))
        {
            return (CommandErrorCategory.GitBranchOrRefError, DiagnosticCertainty.VerifiedCause,
                "Git reported an unknown branch, ref, or pathspec.",
                "Git could not resolve the specified branch or ref.", null, null, null);
        }

        // Test failure (pytest / xUnit / vstest / jest)
        if ((lower.Contains("failed!") && lower.Contains("passed:")) ||
            (lower.Contains("pytest") && lower.Contains("failed")) ||
            Regex.IsMatch(lower, @"\b\d+\s+failed\b") ||
            lower.Contains("assertionerror"))
        {
            (string? pyFile, int? pyLine) = ExtractPythonLocation(text);
            return (CommandErrorCategory.TestFailure, DiagnosticCertainty.InferredCause,
                "Test runner output reported one or more failing tests.",
                "Automated test run reported failing test(s).", pyFile, pyLine, null);
        }

        // Unavailable executable vs Command not found (check explicit executable-unavailable markers first)
        if (lower.Contains("the system cannot find the file specified") ||
            lower.Contains("win32exception") ||
            lower.Contains("executable not found") ||
            lower.Contains("executable not installed") ||
            lower.Contains("not installed in path") ||
            lower.Contains("not installed or unavailable on path"))
        {
            string? missingExe = ExtractMissingCommandName(text) ?? input.KnownCatalogCommandId;
            return (CommandErrorCategory.UnavailableExecutable, DiagnosticCertainty.VerifiedCause,
                "Process launch reported unavailable executable binary.",
                missingExe is not null
                    ? $"Target executable '{missingExe}' is unavailable on this workstation."
                    : "Target executable binary is unavailable on this workstation.",
                null, null, missingExe);
        }
        if (lower.Contains("is not recognized as the name of a cmdlet") ||
            lower.Contains("is not recognized as an internal or external command") ||
            lower.Contains("commandnotfoundexception") ||
            lower.Contains(": command not found"))
        {
            string? missingCmd = ExtractMissingCommandName(text) ?? input.KnownCatalogCommandId;
            return (CommandErrorCategory.CommandNotFound, DiagnosticCertainty.VerifiedCause,
                "Shell reported command/cmdlet not found.",
                missingCmd is not null
                    ? $"Command or executable '{missingCmd}' was not found in the current session."
                    : "Command or executable was not found in the current session.",
                null, null, missingCmd);
        }

        // Invalid command or option
        if (lower.Contains("no such option:") ||
            lower.Contains("unrecognized option") ||
            lower.Contains("unrecognized arguments") ||
            lower.Contains("unexpected argument") ||
            lower.Contains("unknown option") ||
            lower.Contains("unknown flag") ||
            lower.Contains("a parameter cannot be found that matches parameter name") ||
            lower.Contains("invalid option"))
        {
            return (CommandErrorCategory.InvalidCommandOrOption, DiagnosticCertainty.VerifiedCause,
                "CLI/shell reported an unsupported option or parameter.",
                "Command option or flag is not supported by this tool version.", null, null, null);
        }

        // Missing dependency generic signal
        if (lower.Contains("could not find a version that satisfies") ||
            lower.Contains("nuget") && lower.Contains("unable to find package"))
        {
            return (CommandErrorCategory.MissingProjectDependency, DiagnosticCertainty.InferredCause,
                "Package/dependency resolution failed.",
                "Required project dependency could not be resolved.", null, null, null);
        }

        // Unknown / ambiguous failure: NEVER manufacture a root cause.
        string fallbackSymptom = input.NonTerminatingErrorCount > 0
            ? $"Command recorded {input.NonTerminatingErrorCount} non-terminating error(s) without a specific known signature."
            : $"Command exited with code {input.NativeExitCode?.ToString() ?? "non-zero"}; root cause is unknown.";

        return (CommandErrorCategory.UnknownOrAmbiguousFailure, DiagnosticCertainty.UnknownCause,
            "Failure did not match a verified deterministic error signature; abstaining from root-cause fabrication.",
            fallbackSymptom, null, null, null);
    }

    private static IReadOnlyList<RecoveryRecommendation> BuildRecommendations(
        CommandOutcomeRecord outcome,
        CommandOutcomeClassificationInput input,
        string? missingModule)
    {
        var recs = new List<RecoveryRecommendation>(MaxRecommendations);
        bool isUlvoBound = input.RuntimeBinding?.IsUlvoBound == true || input.WorkspaceFacts?.HasUlvoManifest == true;

        switch (outcome.ErrorCategory)
        {
            case CommandErrorCategory.PythonImportFailure:
                if (isUlvoBound && input.UlvoProviderAvailable)
                {
                    // ULVO-managed project: inspect bound runtime & manifest first; NEVER blindly suggest global pip install.
                    recs.Add(new RecoveryRecommendation(
                        "rec-ulvo-inspect",
                        "Inspect effective ULVO project runtime",
                        "InsertCommand",
                        "ulvo inspect . --json",
                        CommandRiskLevel.ReadOnly,
                        AutoExecute: false,
                        GroundingReason: "Project has a verified ULVO manifest; check bound interpreter before changing packages."));
                    recs.Add(new RecoveryRecommendation(
                        "rec-ulvo-status",
                        "Check ULVO project runtime binding",
                        "InsertCommand",
                        "ulvo project status --json",
                        CommandRiskLevel.ReadOnly,
                        AutoExecute: false,
                        GroundingReason: "Confirm whether the bound ULVO environment is active for this directory."));
                    if (!string.IsNullOrWhiteSpace(missingModule))
                    {
                        recs.Add(new RecoveryRecommendation(
                            "rec-ulvo-check-mod",
                            $"Check '{missingModule}' inside ULVO runtime",
                            "InsertCommand",
                            $"ulvo run . -- python -c \"import importlib.util; print(importlib.util.find_spec('{SanitizeModuleName(missingModule)}'))\"",
                            CommandRiskLevel.ReadOnly,
                            AutoExecute: false,
                            GroundingReason: "Checks module availability inside the project's ULVO-bound interpreter rather than global PATH Python."));
                    }
                }
                else
                {
                    recs.Add(new RecoveryRecommendation(
                        "rec-py-env",
                        "Inspect active Python interpreter and declared dependencies",
                        "InsertCommand",
                        "python -c \"import sys; print(sys.executable)\"",
                        CommandRiskLevel.ReadOnly,
                        AutoExecute: false,
                        GroundingReason: "Verify which interpreter is active before installing dependencies (not assuming PATH Python is the project venv)."));
                }
                break;

            case CommandErrorCategory.PythonSyntaxError:
                if (!string.IsNullOrWhiteSpace(outcome.FailureFilePath))
                {
                    recs.Add(new RecoveryRecommendation(
                        "rec-open-py-syntax",
                        $"Open {Path.GetFileName(outcome.FailureFilePath)}:{outcome.FailureLineNumber ?? 1}",
                        "OpenFileLocation",
                        null,
                        CommandRiskLevel.ReadOnly,
                        AutoExecute: false,
                        GroundingReason: "Verified Python syntax error location.",
                        TargetFilePath: outcome.FailureFilePath,
                        TargetLineNumber: outcome.FailureLineNumber));
                }
                break;

            case CommandErrorCategory.GitBranchOrRefError:
                // Never recommend destructive git reset/checkout automatically.
                recs.Add(new RecoveryRecommendation(
                    "rec-git-status",
                    "Inspect current Git repository status and branch",
                    "InsertCommand",
                    "git status -sb",
                    CommandRiskLevel.ReadOnly,
                    AutoExecute: false,
                    GroundingReason: "Read-only inspection of repository and branch state."));
                recs.Add(new RecoveryRecommendation(
                    "rec-git-branches",
                    "List local and remote branches",
                    "InsertCommand",
                    "git branch -a",
                    CommandRiskLevel.ReadOnly,
                    AutoExecute: false,
                    GroundingReason: "Verify exact branch/ref spelling before switching."));
                if (input.WorkspaceFacts?.IsLinkedWorktree == true)
                {
                    recs.Add(new RecoveryRecommendation(
                        "rec-git-worktree",
                        "Inspect linked Git worktrees",
                        "InsertCommand",
                        "git worktree list",
                        CommandRiskLevel.ReadOnly,
                        AutoExecute: false,
                        GroundingReason: "Session is in a linked Git worktree; a branch checked out in another worktree cannot be checked out twice."));
                }
                break;

            case CommandErrorCategory.GitRepositoryError:
                recs.Add(new RecoveryRecommendation(
                    "rec-git-cwd",
                    "Verify current working directory",
                    "InsertCommand",
                    "Get-Location",
                    CommandRiskLevel.ReadOnly,
                    AutoExecute: false,
                    GroundingReason: "Confirm you are inside the intended repository root."));
                break;

            case CommandErrorCategory.DotnetBuildFailure:
                if (!string.IsNullOrWhiteSpace(outcome.FailureFilePath))
                {
                    recs.Add(new RecoveryRecommendation(
                        "rec-open-cs-err",
                        $"Open {Path.GetFileName(outcome.FailureFilePath)}:{outcome.FailureLineNumber ?? 1}",
                        "OpenFileLocation",
                        null,
                        CommandRiskLevel.ReadOnly,
                        AutoExecute: false,
                        GroundingReason: "Verified compiler diagnostic location.",
                        TargetFilePath: outcome.FailureFilePath,
                        TargetLineNumber: outcome.FailureLineNumber));
                }
                recs.Add(new RecoveryRecommendation(
                    "rec-dotnet-build",
                    "Re-run Release build after fixing error",
                    "InsertCommand",
                    "dotnet build -c Release --no-restore",
                    CommandRiskLevel.ReadOnly,
                    AutoExecute: false,
                    GroundingReason: "Insert-only build command to verify compilation fix."));
                break;

            case CommandErrorCategory.NodeNpmScriptFailure:
                if (input.WorkspaceFacts?.DeclaredActions.Count > 0)
                {
                    recs.Add(new RecoveryRecommendation(
                        "rec-npm-scripts",
                        $"Inspect declared package.json scripts ({string.Join(", ", input.WorkspaceFacts.DeclaredActions.Take(4))})",
                        "InsertCommand",
                        "npm run",
                        CommandRiskLevel.ReadOnly,
                        AutoExecute: false,
                        GroundingReason: "Lists scripts actually declared in this project's package.json."));
                }
                break;

            case CommandErrorCategory.UlvoRuntimeResolutionFailure:
                if (input.UlvoProviderAvailable)
                {
                    recs.Add(new RecoveryRecommendation(
                        "rec-ulvo-ls",
                        "Inspect managed ULVO environments",
                        "InsertCommand",
                        "ulvo ls --json",
                        CommandRiskLevel.ReadOnly,
                        AutoExecute: false,
                        GroundingReason: "Check available ULVO runtimes before rebinding."));
                    recs.Add(new RecoveryRecommendation(
                        "rec-ulvo-inspect-dir",
                        "Inspect project ULVO manifest",
                        "InsertCommand",
                        "ulvo inspect . --json",
                        CommandRiskLevel.ReadOnly,
                        AutoExecute: false,
                        GroundingReason: "Verify .ulvo/manifest.toml status in the current project."));
                }
                break;

            case CommandErrorCategory.UtavoQualificationFailure:
                if (!input.UtavoProviderAvailable)
                    break;
                if (!string.IsNullOrWhiteSpace(outcome.VerificationRunId))
                {
                    recs.Add(new RecoveryRecommendation(
                        "rec-utavo-show-run",
                        $"Inspect exact UTAVO receipt '{outcome.VerificationRunId}'",
                        "InspectVerificationEvidence",
                        $"utavo verify show {outcome.VerificationRunId} --json",
                        CommandRiskLevel.ReadOnly,
                        AutoExecute: false,
                        GroundingReason: $"Grounded in exact verification run '{outcome.VerificationRunId}'" +
                                         (string.IsNullOrWhiteSpace(outcome.VerificationL4RunId) ? "." : $" (L4 run '{outcome.VerificationL4RunId}')."),
                        EvidenceRef: outcome.EvidenceRef));
                }
                else if (input.ProjectMapping?.State is ProjectMappingResolutionState.ExactMatch or ProjectMappingResolutionState.VerifiedSubdirectory &&
                         !string.IsNullOrWhiteSpace(input.ProjectMapping.VerificationProjectId))
                {
                    recs.Add(new RecoveryRecommendation(
                        "rec-utavo-plan",
                        $"Inspect UTAVO verification plan for '{input.ProjectMapping.VerificationProjectId}'",
                        "InsertCommand",
                        $"utavo verify plan {input.ProjectMapping.VerificationProjectId} --json",
                        CommandRiskLevel.ReadOnly,
                        AutoExecute: false,
                        GroundingReason: "Authoritative UTAVO project mapping verified for current directory."));
                }
                else
                {
                    recs.Add(new RecoveryRecommendation(
                        "rec-utavo-doctor",
                        "Run UTAVO diagnostics",
                        "InsertCommand",
                        "utavo doctor --json",
                        CommandRiskLevel.ReadOnly,
                        AutoExecute: false,
                        GroundingReason: "No verified UTAVO project mapping for current directory; run read-only diagnostics instead of guessing a project ID."));
                }
                break;

            case CommandErrorCategory.TestFailure:
                if (!string.IsNullOrWhiteSpace(outcome.FailureFilePath))
                {
                    recs.Add(new RecoveryRecommendation(
                        "rec-open-test-fail",
                        $"Open failing test location {Path.GetFileName(outcome.FailureFilePath)}:{outcome.FailureLineNumber ?? 1}",
                        "OpenFileLocation",
                        null,
                        CommandRiskLevel.ReadOnly,
                        AutoExecute: false,
                        GroundingReason: "Observed failure location from test output.",
                        TargetFilePath: outcome.FailureFilePath,
                        TargetLineNumber: outcome.FailureLineNumber));
                }
                break;

            case CommandErrorCategory.InvalidCommandOrOption:
                if (!string.IsNullOrWhiteSpace(outcome.KnownCatalogCommandId))
                {
                    recs.Add(new RecoveryRecommendation(
                        "rec-help",
                        $"Inspect supported syntax for '{outcome.KnownCatalogCommandId}'",
                        "InsertCommand",
                        $"{outcome.KnownCatalogCommandId} --help",
                        CommandRiskLevel.ReadOnly,
                        AutoExecute: false,
                        GroundingReason: "Verify actual installed-version CLI flags."));
                }
                break;

            case CommandErrorCategory.CommandNotFound:
            case CommandErrorCategory.UnavailableExecutable:
                string? safeTargetCmd = SanitizeExecutableName(missingModule);
                if (!string.IsNullOrWhiteSpace(safeTargetCmd))
                {
                    recs.Add(new RecoveryRecommendation(
                        "rec-check-cmd",
                        $"Check availability of '{safeTargetCmd}' in current session",
                        "InsertCommand",
                        $"Get-Command {safeTargetCmd} -ErrorAction SilentlyContinue",
                        CommandRiskLevel.ReadOnly,
                        AutoExecute: false,
                        GroundingReason: $"Checks resolved executable path for '{safeTargetCmd}' without modifying PATH."));
                }
                else
                {
                    recs.Add(new RecoveryRecommendation(
                        "rec-check-cmd-guidance",
                        "Verify the command spelling or tool installation",
                        "ExplainOnly",
                        null,
                        CommandRiskLevel.ReadOnly,
                        AutoExecute: false,
                        GroundingReason: "Missing executable name could not be safely verified; run 'Get-Command <name>' manually."));
                }
                break;

            case CommandErrorCategory.UnknownOrAmbiguousFailure:
            default:
                // Abstain rather than inventing speculative fixes for unknown failures.
                break;
        }

        return recs;
    }

    private static (string? FilePath, int? LineNumber) ExtractPythonLocation(string text)
    {
        Match m = PythonFileLineRegex().Match(text);
        if (!m.Success) return (null, null);
        string file = m.Groups[1].Value;
        int? line = int.TryParse(m.Groups[2].Value, out int ln) ? ln : null;
        return (file, line);
    }

    private static string ResolveCommandCategory(string? catalogCommandId) =>
        (catalogCommandId ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "git" => "vcs",
            "python" or "pytest" => "python",
            "dotnet" => "dotnet",
            "node" or "npm" => "node",
            "ulvo" => "runtime",
            "utavo" => "verification",
            "workctl" or "wctl" or "workctl-next" or "wsctl" => "workctl",
            _ => "shell"
        };

    private static string? ExtractMissingCommandName(string text)
    {
        Match m = MissingCommandNameRegex().Match(text);
        if (!m.Success) return null;
        for (int i = 1; i <= 3; i++)
        {
            if (m.Groups[i].Success && !string.IsNullOrWhiteSpace(m.Groups[i].Value))
                return SanitizeExecutableName(m.Groups[i].Value);
        }
        return null;
    }

    private static string? SanitizeExecutableName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        string trimmed = name.Trim();
        if (trimmed.Length > 64) return null;
        foreach (char c in trimmed)
        {
            if (!(char.IsLetterOrDigit(c) || c is '.' or '-' or '_'))
                return null;
        }
        return trimmed;
    }

    private static string SanitizeModuleName(string mod)
    {
        var chars = mod.Where(c => char.IsLetterOrDigit(c) || c is '_' or '.').ToArray();
        return chars.Length > 0 ? new string(chars) : "module";
    }
}
