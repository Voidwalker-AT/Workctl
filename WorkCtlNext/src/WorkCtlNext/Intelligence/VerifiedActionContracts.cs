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
    RequestExplicitRerun = 6,
    OpenFileLocation = 7,
    DirectProcessLaunch = 8,
    RequestVerificationPlan = 9,
    ApproveVerificationPlan = 10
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

    private static readonly Regex SafeRelativeSelectorRegex = new(
        @"^[A-Za-z0-9_][A-Za-z0-9_./:\\-]*$",
        RegexOptions.Compiled);

    public static bool TryBuildValidatedProcessInvocation(
        string templateId, IReadOnlyDictionary<string, string>? args,
        out ValidatedProcessInvocation? invocation, out string? rejectionReason)
    {
        invocation = null; rejectionReason = null;
        if (string.IsNullOrWhiteSpace(templateId)) { rejectionReason = "UnapprovedCommandTemplateRejected"; return false; }
        bool isPytest = templateId.Equals("pytest.run", StringComparison.OrdinalIgnoreCase);
        if (args is not null && args.Count > 0)
        {
            if (!isPytest) { rejectionReason = "UnexpectedArgumentsRejected"; return false; }
            foreach (string key in args.Keys)
                if (!key.Equals("test_path", StringComparison.OrdinalIgnoreCase)) { rejectionReason = $"UnexpectedArgumentsRejected:{key}"; return false; }
        }
        switch (templateId.ToLowerInvariant())
        {
            case "wsl.status": invocation = new("wsl", ["--status"], true); return true;
            case "wsl.list_verbose": invocation = new("wsl", ["--list", "--verbose"], true); return true;
            case "wsl.version": invocation = new("wsl", ["--version"], true); return true;
            case "dotnet.build": invocation = new("dotnet", ["build"], false); return true;
            case "dotnet.test": invocation = new("dotnet", ["test"], false); return true;
            case "cargo.build": invocation = new("cargo", ["build"], false); return true;
            case "cargo.test": invocation = new("cargo", ["test"], false); return true;
            case "git.status": invocation = new("git", ["status"], true); return true;
            case "ulvo.ls": invocation = new("ulvo", ["ls"], true); return true;
            case "pytest.run":
                if (args is not null && args.TryGetValue("test_path", out var tp))
                {
                    if (!IsSafeRelativeToken(tp)) { rejectionReason = "SensitiveOrUnsafeArgumentRejected"; return false; }
                    invocation = new("pytest", [tp.Trim()], true); return true;
                }
                invocation = new("pytest", [], true); return true;
            default: rejectionReason = "UnapprovedCommandTemplateRejected"; return false;
        }
    }

    public static string FormatShellCommand(ValidatedProcessInvocation inv) =>
        FormatShellInsertionCommand(inv, shellProfile: null, out string formatted, out _)
            ? formatted
            : string.Empty;

    /// <summary>
    /// Formats a validated process invocation for shell insertion or clipboard copy, applying
    /// shell-specific (PowerShell vs CMD) validation and quoting independently from ArgumentList.
    /// </summary>
    public static bool FormatShellInsertionCommand(
        ValidatedProcessInvocation inv,
        string? shellProfile,
        out string formattedCommand,
        out string rejectionReason)
    {
        formattedCommand = string.Empty;
        rejectionReason = string.Empty;
        if (inv is null || string.IsNullOrWhiteSpace(inv.Executable))
        {
            rejectionReason = "InvalidProcessInvocation";
            return false;
        }

        bool isCmd = !string.IsNullOrWhiteSpace(shellProfile) &&
            (shellProfile.Contains("cmd", StringComparison.OrdinalIgnoreCase) ||
             shellProfile.Contains("command prompt", StringComparison.OrdinalIgnoreCase));

        if (!IsSafeShellTokenForProfile(inv.Executable, isCmd, out string exeReject))
        {
            rejectionReason = exeReject;
            return false;
        }

        var parts = new List<string>(1 + inv.ArgumentList.Count) { inv.Executable.Trim() };
        foreach (string rawArg in inv.ArgumentList)
        {
            if (string.IsNullOrWhiteSpace(rawArg))
            {
                rejectionReason = "EmptyArgumentRejected";
                return false;
            }
            string arg = rawArg.Trim();
            if (!IsSafeShellTokenForProfile(arg, isCmd, out string argReject))
            {
                rejectionReason = argReject;
                return false;
            }
            parts.Add(arg);
        }

        string candidate = string.Join(" ", parts);
        if (HasUnsafeShellConstruct(candidate, out string unsafeReason))
        {
            rejectionReason = unsafeReason;
            return false;
        }

        formattedCommand = candidate;
        return true;
    }

    private static bool IsSafeShellTokenForProfile(string token, bool isCmd, out string rejectionReason)
    {
        rejectionReason = string.Empty;
        if (string.IsNullOrWhiteSpace(token))
        {
            rejectionReason = "ShellSafety:EmptyToken";
            return false;
        }
        if (token.IndexOfAny(['\r', '\n', '\0', ' ', '\t', ';', '|', '&', '>', '<', '"', '\'']) >= 0)
        {
            rejectionReason = "ShellSafety:DisallowedShellMetacharacter";
            return false;
        }
        if (token.Contains('%') || token.Contains('!') || token.Contains('^'))
        {
            rejectionReason = isCmd
                ? "ShellSafety:CmdVariableOrEscapeExpansion"
                : "ShellSafety:DisallowedExpansionCharacter";
            return false;
        }
        if (token.Contains('$') || token.Contains('`') || token.Contains("@("))
        {
            rejectionReason = "ShellSafety:PowerShellExpansionOrSubstitution";
            return false;
        }
        return true;
    }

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
        if (command.Contains('%') || command.Contains('!')) { reason = "ShellSafety:CmdVariableOrDelayedExpansion"; return true; }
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
        VerifiedActionProposal proposal, string? currentProjectId, string? currentRuntimeId,
        string? currentSessionId, long? currentContextGeneration, string? currentProjectRoot = null,
        bool requireCompleteOwnership = true, string? shellProfile = null)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        var drifts = new List<string>();
        bool needsContext = requireCompleteOwnership || proposal.OriginatedFromAi ||
            proposal.ActionKind is VerifiedActionKind.OpenFailureLocation or VerifiedActionKind.ViewFailureEvidence
                or VerifiedActionKind.InsertVerifiedCommand or VerifiedActionKind.RequestExplicitRerun or VerifiedActionKind.ApproveVerificationPlan;

        if (needsContext && (!proposal.ExpectedContextGeneration.HasValue || proposal.ExpectedContextGeneration.Value <= 0 || !currentContextGeneration.HasValue || currentContextGeneration.Value <= 0))
            drifts.Add("MissingContextGeneration");
        if (proposal.ExpectedContextGeneration.HasValue && currentContextGeneration.HasValue && proposal.ExpectedContextGeneration.Value != currentContextGeneration.Value)
            drifts.Add($"ContextGenerationDrift:{proposal.ExpectedContextGeneration}->{currentContextGeneration}");
        if (needsContext && (string.IsNullOrWhiteSpace(proposal.ExpectedProjectId) || string.IsNullOrWhiteSpace(currentProjectId)))
            drifts.Add("MissingProjectIdentity");
        else if (!string.IsNullOrWhiteSpace(proposal.ExpectedProjectId) && !string.Equals(proposal.ExpectedProjectId, currentProjectId, StringComparison.OrdinalIgnoreCase))
            drifts.Add($"ProjectDrift:{proposal.ExpectedProjectId}->{currentProjectId ?? "<null>"}");
        if (!string.IsNullOrWhiteSpace(proposal.ExpectedRuntimeId) && !string.Equals(proposal.ExpectedRuntimeId, currentRuntimeId, StringComparison.OrdinalIgnoreCase))
            drifts.Add($"RuntimeDrift:{proposal.ExpectedRuntimeId}->{currentRuntimeId ?? "<null>"}");
        if (proposal.ActionKind == VerifiedActionKind.InsertVerifiedCommand && (string.IsNullOrWhiteSpace(proposal.ExpectedSessionId) || string.IsNullOrWhiteSpace(currentSessionId)))
            drifts.Add("MissingSessionIdentity");
        else if (!string.IsNullOrWhiteSpace(proposal.ExpectedSessionId) && !string.Equals(proposal.ExpectedSessionId, currentSessionId, StringComparison.OrdinalIgnoreCase))
            drifts.Add($"SessionDrift:{proposal.ExpectedSessionId}->{currentSessionId ?? "<null>"}");
        if (drifts.Count > 0) return new(false, null, "ContextDriftOrMissingOwnershipRejected", drifts);

        if (proposal.ActionKind == VerifiedActionKind.OpenFailureLocation)
        {
            if (string.IsNullOrWhiteSpace(proposal.TargetFilePath) || !proposal.TargetLine.HasValue || proposal.TargetLine.Value <= 0)
                return new(false, null, "MissingExactSourceLocationRejected", ["MissingExactSourceLine"]);
            if (string.IsNullOrWhiteSpace(currentProjectRoot))
                return new(false, null, "MissingProjectRootRejected", ["MissingProjectRoot"]);
            if (IsSensitiveOrOutsideProject(proposal.TargetFilePath, currentProjectRoot))
                return new(false, null, "SensitiveOrOutOfScopeTargetRejected", ["SensitiveOrOutsideProject"]);
        }
        if (proposal.ActionKind == VerifiedActionKind.OpenFileLocation)
        {
            if (string.IsNullOrWhiteSpace(proposal.TargetFilePath))
                return new(false, null, "MissingTargetFilePathRejected", ["MissingTargetFilePath"]);
            if (proposal.OriginatedFromAi && IsSensitiveOrOutsideProject(proposal.TargetFilePath, currentProjectRoot))
                return new(false, null, "SensitiveOrOutOfScopeTargetRejected", ["SensitiveTarget"]);
        }
        if (!string.IsNullOrWhiteSpace(proposal.TargetFilePath) && proposal.OriginatedFromAi && IsSensitiveOrOutsideProject(proposal.TargetFilePath, currentProjectRoot))
            return new(false, null, "SensitiveOrOutOfScopeTargetRejected", ["SensitiveTarget"]);
        if (!string.IsNullOrWhiteSpace(proposal.EvidenceReference) && proposal.OriginatedFromAi && WorkstationContextBuilder.IsSensitiveFilePath(proposal.EvidenceReference))
            return new(false, null, "SensitiveEvidenceTargetRejected", ["SensitiveTarget"]);

        if (proposal.ActionKind is VerifiedActionKind.InsertVerifiedCommand or VerifiedActionKind.CopyVerifiedCommand or VerifiedActionKind.DirectProcessLaunch)
        {
            if (string.IsNullOrWhiteSpace(proposal.ApprovedCommandTemplateId))
                return new(false, null, "UnapprovedCommandTemplateRejected", ["UnapprovedTemplate"]);
            if (!TryBuildValidatedProcessInvocation(proposal.ApprovedCommandTemplateId, proposal.TypedArguments, out var inv, out var rej) || inv is null)
                return new(false, null, rej ?? "CommandConstructionFailed", ["InvalidArguments"]);
            if (!FormatShellInsertionCommand(inv, shellProfile, out string constructed, out string formatReject))
                return new(false, null, formatReject, ["UnsafeShellConstruct"]);
            return new(true, constructed, null, []);
        }
        return new(true, null, null, []);
    }

    public static bool IsSensitiveOrOutsideProject(string path, string? projectRoot) =>
        !TryResolveCanonicalPathAndVerifyContainment(path, projectRoot, out _, out _);

    /// <summary>
    /// Resolves ancestor directory and leaf file reparse points (NTFS junctions, directory/file symlinks,
    /// mount points) and verifies that the final canonical target stays strictly inside the canonical
    /// project root and is not a sensitive path. Fail-closed on any resolution error.
    /// </summary>
    public static bool TryResolveCanonicalPathAndVerifyContainment(
        string? path,
        string? projectRoot,
        out string canonicalTarget,
        out string rejectionReason)
    {
        canonicalTarget = string.Empty;
        rejectionReason = string.Empty;

        if (string.IsNullOrWhiteSpace(path) || WorkstationContextBuilder.IsSensitiveFilePath(path))
        {
            rejectionReason = "SensitiveOrEmptyTargetPath";
            return false;
        }
        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            rejectionReason = "MissingProjectRoot";
            return false;
        }

        try
        {
            string rawRoot = Path.GetFullPath(projectRoot);
            if (!TryResolveExistingDirectoryCanonical(rawRoot, out string canonicalRoot, out string rootErr))
            {
                rejectionReason = rootErr;
                return false;
            }

            string rawRootPrefix = EnsureTrailingSeparator(rawRoot);
            string canonicalRootPrefix = EnsureTrailingSeparator(canonicalRoot);
            string fullTarget = Path.GetFullPath(path);

            if (WorkstationContextBuilder.IsSensitiveFilePath(fullTarget))
            {
                rejectionReason = "SensitiveTargetPath";
                return false;
            }

            string relativeBase;
            if (fullTarget.StartsWith(rawRootPrefix, StringComparison.OrdinalIgnoreCase))
                relativeBase = rawRoot;
            else if (fullTarget.StartsWith(canonicalRootPrefix, StringComparison.OrdinalIgnoreCase))
                relativeBase = canonicalRoot;
            else
            {
                rejectionReason = "OutsideProjectRoot";
                return false;
            }

            string rel = Path.GetRelativePath(relativeBase, fullTarget);
            if (string.IsNullOrWhiteSpace(rel) || rel == "." || Path.IsPathRooted(rel) ||
                rel == ".." || rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                rel.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
            {
                rejectionReason = "PathTraversalOutsideProjectRoot";
                return false;
            }

            string[] segments = rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0)
            {
                rejectionReason = "EmptyRelativePath";
                return false;
            }

            string current = canonicalRoot;
            for (int i = 0; i < segments.Length; i++)
            {
                bool isLeaf = i == segments.Length - 1;
                string seg = segments[i];
                if (seg is "." or "..")
                {
                    rejectionReason = "PathTraversalSegmentRejected";
                    return false;
                }

                string next = Path.Combine(current, seg);
                if (!isLeaf)
                {
                    if (Directory.Exists(next))
                    {
                        var di = new DirectoryInfo(next);
                        if ((di.Attributes & FileAttributes.ReparsePoint) != 0 || !string.IsNullOrWhiteSpace(di.LinkTarget))
                        {
                            FileSystemInfo? resolved = di.ResolveLinkTarget(returnFinalTarget: true);
                            if (resolved is null)
                            {
                                rejectionReason = "UnresolvableDirectoryReparsePoint";
                                return false;
                            }
                            string resolvedDir = Path.GetFullPath(resolved.FullName);
                            if (WorkstationContextBuilder.IsSensitiveFilePath(resolvedDir) ||
                                !IsPathEqualOrWithin(resolvedDir, canonicalRoot, canonicalRootPrefix))
                            {
                                rejectionReason = "DirectoryReparsePointEscapesProjectRoot";
                                return false;
                            }
                            next = resolvedDir;
                        }
                    }
                    current = next;
                }
                else
                {
                    string leafResolved = next;
                    if (File.Exists(next))
                    {
                        var fi = new FileInfo(next);
                        if ((fi.Attributes & FileAttributes.ReparsePoint) != 0 || !string.IsNullOrWhiteSpace(fi.LinkTarget))
                        {
                            FileSystemInfo? resolved = fi.ResolveLinkTarget(returnFinalTarget: true);
                            if (resolved is null)
                            {
                                rejectionReason = "UnresolvableFileReparsePoint";
                                return false;
                            }
                            leafResolved = Path.GetFullPath(resolved.FullName);
                        }
                    }
                    else if (Directory.Exists(next))
                    {
                        var di = new DirectoryInfo(next);
                        if ((di.Attributes & FileAttributes.ReparsePoint) != 0 || !string.IsNullOrWhiteSpace(di.LinkTarget))
                        {
                            FileSystemInfo? resolved = di.ResolveLinkTarget(returnFinalTarget: true);
                            if (resolved is null)
                            {
                                rejectionReason = "UnresolvableDirectoryReparsePoint";
                                return false;
                            }
                            leafResolved = Path.GetFullPath(resolved.FullName);
                        }
                    }

                    string finalCanonical = Path.GetFullPath(leafResolved);
                    if (WorkstationContextBuilder.IsSensitiveFilePath(finalCanonical))
                    {
                        rejectionReason = "SensitiveResolvedTarget";
                        return false;
                    }
                    if (!finalCanonical.StartsWith(canonicalRootPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        rejectionReason = "ResolvedTargetOutsideProjectRoot";
                        return false;
                    }

                    canonicalTarget = finalCanonical;
                    return true;
                }
            }

            rejectionReason = "InvalidTargetPath";
            return false;
        }
        catch
        {
            rejectionReason = "CanonicalPathResolutionFailed";
            return false;
        }
    }

    private static bool TryResolveExistingDirectoryCanonical(string fullDirPath, out string canonicalDir, out string error)
    {
        canonicalDir = fullDirPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        error = string.Empty;
        if (!Directory.Exists(fullDirPath))
            return true;

        try
        {
            string? pathRoot = Path.GetPathRoot(fullDirPath);
            if (string.IsNullOrWhiteSpace(pathRoot))
                return true;

            string rel = Path.GetRelativePath(pathRoot, fullDirPath);
            if (rel == ".")
            {
                canonicalDir = pathRoot;
                return true;
            }

            string current = pathRoot;
            foreach (string seg in rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
            {
                string next = Path.Combine(current, seg);
                if (Directory.Exists(next))
                {
                    var di = new DirectoryInfo(next);
                    if ((di.Attributes & FileAttributes.ReparsePoint) != 0 || !string.IsNullOrWhiteSpace(di.LinkTarget))
                    {
                        FileSystemInfo? resolved = di.ResolveLinkTarget(returnFinalTarget: true);
                        if (resolved is null)
                        {
                            error = "UnresolvableProjectRootReparsePoint";
                            return false;
                        }
                        next = Path.GetFullPath(resolved.FullName);
                    }
                }
                current = next;
            }

            canonicalDir = current.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return true;
        }
        catch
        {
            error = "ProjectRootResolutionFailed";
            return false;
        }
    }

    private static string EnsureTrailingSeparator(string path) =>
        path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

    private static bool IsPathEqualOrWithin(string candidate, string rootNoSlash, string rootWithSlash) =>
        string.Equals(candidate.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), rootNoSlash, StringComparison.OrdinalIgnoreCase) ||
        candidate.StartsWith(rootWithSlash, StringComparison.OrdinalIgnoreCase);

    private static bool IsSafeRelativeToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return false;
        string t = token.Trim();
        if (Path.IsPathRooted(t)) return false;
        if (t.StartsWith('-') || t.Contains("..") || t.Contains(":::") || t.EndsWith(':')) return false;
        if (!SafeRelativeSelectorRegex.IsMatch(t)) return false;
        return !WorkstationContextBuilder.IsSensitiveFilePath(t);
    }
}
