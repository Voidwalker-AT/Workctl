using System.Text.RegularExpressions;
using WorkCtlNext.Assistant;
using WorkCtlNext.Core;

namespace WorkCtlNext.Intelligence;

public enum VerifiedActionKind
{
    OpenFailureLocation = 0,
    ViewFailureEvidence = 1,
    ExplainDiagnostic = 2,
    CopyVerifiedCommand = 3,
    InsertVerifiedCommand = 4,
    OpenRelevantGuide = 5,
    RequestExplicitRerun = 6
}

public sealed record VerifiedActionProposal(
    VerifiedActionKind ActionKind,
    string? DiagnosticId,
    string? ExpectedProjectId,
    string? ExpectedRuntimeId,
    string? ExpectedSessionId,
    long? ExpectedContextGeneration,
    string? TargetFilePath = null,
    int? TargetLine = null,
    int? TargetColumn = null,
    string? EvidenceReference = null,
    string? GuideCode = null,
    string? ApprovedCommandTemplateId = null,
    IReadOnlyDictionary<string, string>? TypedArguments = null,
    bool OriginatedFromAi = false);

public sealed record VerifiedActionValidationResult(
    bool IsAllowed,
    string? ConstructedCommand,
    string? RejectionReason,
    IReadOnlyList<string> DriftReasons);

public sealed record ValidatedProcessInvocation(
    string Executable,
    IReadOnlyList<string> ArgumentList,
    bool IsReadOnly);

public static class VerifiedActionAuthorizer
{
    private static readonly Regex DisallowedPowerShellOrNestedShellRegex = new(
        @"(?i)(?:^|[\s;|&])(?:iex|invoke-expression|invoke-command|icm)\b|(?:^|\s)-(?:e|en|enc|encodedcommand)\b|(?:^|[\s;|&])(?:pwsh|powershell|cmd|bash|sh)(?:\.exe)?\s+(?:-c|-command|/c|/k)\b",
        RegexOptions.Compiled);

    private static readonly Regex EnvEnumerationRegex = new(
        @"(?i)(?:^|[\s;|&])(?:printenv|env|set)(?:$|\s)|\b(?:get-childitem|gci|dir|ls)\s+(?:-path\s+)?env:|GetEnvironmentVariables|\$env:",
        RegexOptions.Compiled);

    private static readonly IReadOnlyDictionary<string, Func<IReadOnlyDictionary<string, string>?, string?>> ApprovedCommandTemplates =
        new Dictionary<string, Func<IReadOnlyDictionary<string, string>?, string?>>(StringComparer.OrdinalIgnoreCase)
        {
            ["dotnet.build"] = _ => "dotnet build",
            ["dotnet.test"] = _ => "dotnet test",
            ["cargo.build"] = _ => "cargo build",
            ["cargo.test"] = _ => "cargo test",
            ["pytest.run"] = args => args is not null && args.TryGetValue("test_path", out var tp) && IsSafeRelativeToken(tp) ? $"pytest {tp}" : "pytest",
            ["git.status"] = _ => "git status",
            ["ulvo.ls"] = _ => "ulvo ls",
            ["wsl.status"] = _ => "wsl --status",
            ["wsl.list_verbose"] = _ => "wsl --list --verbose",
            ["wsl.version"] = _ => "wsl --version"
        };

    /// <summary>
    /// Direct process launch helper using validated ArgumentList (no shell interpolation).
    /// Note: ArgumentList applies to direct process launches and is NOT a substitute for
    /// shell-specific parsing/revalidation when inserting text into a live terminal.
    /// </summary>
    public static bool TryBuildValidatedProcessInvocation(
        string templateId,
        IReadOnlyDictionary<string, string>? args,
        out ValidatedProcessInvocation? invocation,
        out string? rejectionReason)
    {
        invocation = null;
        rejectionReason = null;
        if (string.IsNullOrWhiteSpace(templateId))
        {
            rejectionReason = "UnapprovedCommandTemplateRejected";
            return false;
        }
        if (args is not null && args.Count > 0 && !templateId.Equals("pytest.run", StringComparison.OrdinalIgnoreCase))
        {
            rejectionReason = "UnexpectedArgumentsRejected";
            return false;
        }

        switch (templateId.ToLowerInvariant())
        {
            case "wsl.status":
                invocation = new ValidatedProcessInvocation("wsl", ["--status"], IsReadOnly: true);
                return true;
            case "wsl.list_verbose":
                invocation = new ValidatedProcessInvocation("wsl", ["--list", "--verbose"], IsReadOnly: true);
                return true;
            case "wsl.version":
                invocation = new ValidatedProcessInvocation("wsl", ["--version"], IsReadOnly: true);
                return true;
            case "dotnet.build":
                invocation = new ValidatedProcessInvocation("dotnet", ["build"], IsReadOnly: false);
                return true;
            case "dotnet.test":
                invocation = new ValidatedProcessInvocation("dotnet", ["test"], IsReadOnly: false);
                return true;
            case "git.status":
                invocation = new ValidatedProcessInvocation("git", ["status"], IsReadOnly: true);
                return true;
            case "ulvo.ls":
                invocation = new ValidatedProcessInvocation("ulvo", ["ls"], IsReadOnly: true);
                return true;
            case "pytest.run":
                if (args is not null && args.TryGetValue("test_path", out var tp))
                {
                    if (!IsSafeRelativeToken(tp))
                    {
                        rejectionReason = "SensitiveOrUnsafeArgumentRejected";
                        return false;
                    }
                    invocation = new ValidatedProcessInvocation("pytest", [tp], IsReadOnly: true);
                    return true;
                }
                invocation = new ValidatedProcessInvocation("pytest", [], IsReadOnly: true);
                return true;
            default:
                rejectionReason = "UnapprovedCommandTemplateRejected";
                return false;
        }
    }

    /// <summary>
    /// Strict typed authorization for WSL commands:
    /// - Allows ONLY read-only WSL inspection: `wsl --status`, `wsl --list --verbose`, `wsl --version`.
    /// - Explicitly rejects disruptive operations (`--shutdown`, `--terminate`, `--unregister`).
    /// - Explicitly rejects nested/arbitrary WSL shell execution (`-e`, `--exec`, `-d`, bare `wsl`, extra args).
    /// </summary>
    public static bool ValidateWslCommandAuthorization(string? command, out string rejectionReason)
    {
        rejectionReason = string.Empty;
        if (string.IsNullOrWhiteSpace(command))
        {
            rejectionReason = "EmptyWslCommand";
            return false;
        }
        string[] tokens = command.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
        {
            rejectionReason = "EmptyWslCommand";
            return false;
        }
        string exe = Path.GetFileNameWithoutExtension(tokens[0]).Trim('"', '\'');
        if (!exe.Equals("wsl", StringComparison.OrdinalIgnoreCase))
        {
            rejectionReason = "NotAWslCommand";
            return false;
        }

        // Check disruptive flags anywhere in arguments first
        foreach (string tok in tokens.Skip(1))
        {
            if (tok.Equals("--shutdown", StringComparison.OrdinalIgnoreCase) ||
                tok.Equals("--terminate", StringComparison.OrdinalIgnoreCase) ||
                tok.Equals("-t", StringComparison.OrdinalIgnoreCase) ||
                tok.Equals("--unregister", StringComparison.OrdinalIgnoreCase))
            {
                rejectionReason = $"DisruptiveWslOperationRejected:{tok}";
                return false;
            }
            if (tok.Equals("-e", StringComparison.OrdinalIgnoreCase) ||
                tok.Equals("--exec", StringComparison.OrdinalIgnoreCase) ||
                tok.Equals("--shell-type", StringComparison.OrdinalIgnoreCase))
            {
                rejectionReason = $"NestedWslShellInvocationRejected:{tok}";
                return false;
            }
        }

        // Exact typed read-only inspection allowlist only
        if (tokens.Length == 2 &&
            (tokens[1].Equals("--status", StringComparison.OrdinalIgnoreCase) ||
             tokens[1].Equals("--version", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (tokens.Length == 3 &&
            tokens[1].Equals("--list", StringComparison.OrdinalIgnoreCase) &&
            tokens[2].Equals("--verbose", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        rejectionReason = tokens.Length == 1
            ? "NestedWslShellInvocationRejected:BareWsl"
            : "UnapprovedWslArgumentsRejected";
        return false;
    }

    public static bool HasUnsafeShellConstruct(string? command, out string reason)
    {
        reason = string.Empty;
        if (string.IsNullOrWhiteSpace(command)) return false;
        if (command.IndexOfAny(['\r', '\n', '\0']) >= 0) { reason = "ShellSafety:EmbeddedNewlineOrNull"; return true; }
        if (command.Contains('^')) { reason = "ShellSafety:CmdCaretEscape"; return true; }
        if (command.Contains('&')) { reason = "ShellSafety:AmpersandOrPowerShellCallOperator"; return true; }
        if (command.Contains("$(") || command.Contains("@(") || command.Contains("${") || command.Contains('`')) { reason = "ShellSafety:CommandSubstitution"; return true; }
        if (WorkCtlAssistantService.HasDisallowedShellMetacharacters(command, out string metaReason)) { reason = $"ShellSafety:{metaReason}"; return true; }
        if (DisallowedPowerShellOrNestedShellRegex.IsMatch(command)) { reason = "ShellSafety:DisallowedInvocationOrNestedShell"; return true; }
        if (EnvEnumerationRegex.IsMatch(command)) { reason = "SensitiveTarget:EnvironmentEnumeration"; return true; }
        if (WorkstationContextBuilder.ContainsSensitiveTargetCommand(command, out string? target)) { reason = $"SensitiveTarget:{target}"; return true; }
        string firstTok = command.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        string exe = Path.GetFileNameWithoutExtension(firstTok).Trim('"', '\'');
        if (exe.Equals("wsl", StringComparison.OrdinalIgnoreCase) && !ValidateWslCommandAuthorization(command, out string wslReason))
        {
            reason = wslReason;
            return true;
        }
        return false;
    }

    public static VerifiedActionValidationResult ValidateAndAuthorize(
        VerifiedActionProposal proposal,
        string? currentProjectId,
        string? currentRuntimeId,
        string? currentSessionId,
        long? currentContextGeneration,
        string? currentProjectRoot = null)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        var drifts = new List<string>();
        if (!string.IsNullOrWhiteSpace(proposal.ExpectedProjectId) && !string.Equals(proposal.ExpectedProjectId, currentProjectId, StringComparison.OrdinalIgnoreCase))
            drifts.Add($"ProjectDrift:{proposal.ExpectedProjectId}->{currentProjectId ?? "<null>"}");
        if (!string.IsNullOrWhiteSpace(proposal.ExpectedRuntimeId) && !string.Equals(proposal.ExpectedRuntimeId, currentRuntimeId, StringComparison.OrdinalIgnoreCase))
            drifts.Add($"RuntimeDrift:{proposal.ExpectedRuntimeId}->{currentRuntimeId ?? "<null>"}");
        if (!string.IsNullOrWhiteSpace(proposal.ExpectedSessionId) && !string.Equals(proposal.ExpectedSessionId, currentSessionId, StringComparison.OrdinalIgnoreCase))
            drifts.Add($"SessionDrift:{proposal.ExpectedSessionId}->{currentSessionId ?? "<null>"}");
        if (proposal.ExpectedContextGeneration.HasValue && currentContextGeneration.HasValue && proposal.ExpectedContextGeneration.Value != currentContextGeneration.Value)
            drifts.Add($"ContextGenerationDrift:{proposal.ExpectedContextGeneration}->{currentContextGeneration}");
        if (drifts.Count > 0)
            return new VerifiedActionValidationResult(false, null, "ContextDriftRejected", drifts);

        if (!string.IsNullOrWhiteSpace(proposal.TargetFilePath) && proposal.OriginatedFromAi && IsSensitiveOrOutsideProject(proposal.TargetFilePath, currentProjectRoot))
            return new VerifiedActionValidationResult(false, null, "SensitiveOrOutOfScopeTargetRejected", ["SensitiveTarget"]);
        if (!string.IsNullOrWhiteSpace(proposal.EvidenceReference) && proposal.OriginatedFromAi && WorkstationContextBuilder.IsSensitiveFilePath(proposal.EvidenceReference))
            return new VerifiedActionValidationResult(false, null, "SensitiveEvidenceTargetRejected", ["SensitiveTarget"]);

        if (proposal.ActionKind is VerifiedActionKind.InsertVerifiedCommand or VerifiedActionKind.CopyVerifiedCommand)
        {
            if (string.IsNullOrWhiteSpace(proposal.ApprovedCommandTemplateId) || !ApprovedCommandTemplates.TryGetValue(proposal.ApprovedCommandTemplateId, out var builder))
                return new VerifiedActionValidationResult(false, null, "UnapprovedCommandTemplateRejected", ["UnapprovedTemplate"]);
            string? constructed = builder(proposal.TypedArguments);
            if (string.IsNullOrWhiteSpace(constructed))
                return new VerifiedActionValidationResult(false, null, "CommandConstructionFailed", ["InvalidArguments"]);
            if (HasUnsafeShellConstruct(constructed, out string unsafeReason))
                return new VerifiedActionValidationResult(false, null, unsafeReason, ["UnsafeShellConstruct"]);
            return new VerifiedActionValidationResult(true, constructed, null, []);
        }
        return new VerifiedActionValidationResult(true, null, null, []);
    }

    public static bool IsSensitiveOrOutsideProject(string path, string? projectRoot)
    {
        if (WorkstationContextBuilder.IsSensitiveFilePath(path)) return true;
        if (string.IsNullOrWhiteSpace(projectRoot)) return false;
        try
        {
            string fullTarget = Path.GetFullPath(path);
            string fullRoot = Path.GetFullPath(projectRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!fullTarget.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)) return true;
            var fi = new FileInfo(fullTarget);
            if (fi.Exists && !string.IsNullOrWhiteSpace(fi.LinkTarget))
            {
                string resolvedLink = Path.GetFullPath(fi.LinkTarget, Path.GetDirectoryName(fullTarget) ?? projectRoot);
                if (WorkstationContextBuilder.IsSensitiveFilePath(resolvedLink) || !resolvedLink.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch { return true; }
        return false;
    }

    private static bool IsSafeRelativeToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return false;
        if (token.Contains("..") || token.IndexOfAny(['\r', '\n', ';', '|', '&', '^', '`', '$', '>', '<', '"', '\'']) >= 0) return false;
        return !WorkstationContextBuilder.IsSensitiveFilePath(token);
    }
}
