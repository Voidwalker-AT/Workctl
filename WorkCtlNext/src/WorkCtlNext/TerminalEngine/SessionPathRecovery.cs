namespace WorkCtlNext.TerminalEngine;

/// <summary>
/// Classifies the inherited environment state for session-local PATH recovery.
/// </summary>
public enum SessionPathEnvironmentMode
{
    NormalInteractive,
    StaleNonInteractiveParent,
    ExplicitlyIsolated,
    CustomShellEnvironment
}

/// <summary>
/// Auditable result of session-local PATH recovery for a hosted ConPTY shell.
/// Never mutates global PATH, Windows registry, PowerShell profiles, or external shims.
/// </summary>
public sealed record SessionPathRecoveryResult(
    string EffectivePath,
    SessionPathEnvironmentMode Mode,
    IReadOnlyList<string> RecoveredEntries,
    IReadOnlyList<string> RejectedEntries,
    string DiagnosticSummary);

/// <summary>
/// Minimal, safe, session-local PATH recovery for WorkCtl-hosted shells.
/// Addresses stale non-interactive parent environments (such as GUI launchers or test harnesses
/// launched without updated User PATH entries like %USERPROFILE%\scoop\shims) while preserving:
/// - inherited PATH precedence (recovered entries are ONLY appended, never prepended),
/// - explicit isolation (WORKCTL_ISOLATED_PATH=1),
/// - active ULVO bindings, Python venvs, Conda environments, Node version managers, and project paths,
/// - fixture isolation variables (APPDATA, LOCALAPPDATA, UTAVO_DB_PATH).
/// </summary>
public static class SessionPathRecovery
{
    public const string IsolatedPathEnvVar = "WORKCTL_ISOLATED_PATH";

    /// <summary>
    /// Builds the effective session-local PATH using the live Windows User environment variable (read-only).
    /// </summary>
    public static SessionPathRecoveryResult BuildEffectivePath(
        string? inheritedPath,
        IReadOnlyDictionary<string, string> sessionEnv)
    {
        string? userRegistryPath = null;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                userRegistryPath = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User);
            }
            catch
            {
                userRegistryPath = null;
            }
        }

        string? userProfile = null;
        if (sessionEnv.TryGetValue("USERPROFILE", out string? envProfile) && !string.IsNullOrWhiteSpace(envProfile))
            userProfile = envProfile;
        else
            userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        string? tempPath = Path.GetTempPath();
        return BuildEffectivePath(
            inheritedPath,
            userRegistryPath,
            sessionEnv,
            userProfile,
            tempPath,
            Directory.Exists);
    }

    /// <summary>
    /// Deterministic, unit-testable session-local PATH recovery implementation.
    /// </summary>
    public static SessionPathRecoveryResult BuildEffectivePath(
        string? inheritedPath,
        string? userRegistryPath,
        IReadOnlyDictionary<string, string> sessionEnv,
        string? userProfile,
        string? tempPath,
        Func<string, bool> directoryExists)
    {
        ArgumentNullException.ThrowIfNull(sessionEnv);
        ArgumentNullException.ThrowIfNull(directoryExists);

        string safeInherited = inheritedPath ?? string.Empty;

        // 1. Respect explicit isolation unconditionally.
        if (sessionEnv.TryGetValue(IsolatedPathEnvVar, out string? isoVal) &&
            (string.Equals(isoVal?.Trim(), "1", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(isoVal?.Trim(), "true", StringComparison.OrdinalIgnoreCase)))
        {
            return new SessionPathRecoveryResult(
                EffectivePath: safeInherited,
                Mode: SessionPathEnvironmentMode.ExplicitlyIsolated,
                RecoveredEntries: [],
                RejectedEntries: [],
                DiagnosticSummary: "Explicit PATH isolation requested via WORKCTL_ISOLATED_PATH; inherited PATH preserved unmodified.");
        }

        bool hasCustomRuntimeEnv =
            HasNonEmpty(sessionEnv, "VIRTUAL_ENV") ||
            HasNonEmpty(sessionEnv, "CONDA_PREFIX") ||
            HasNonEmpty(sessionEnv, "ULVO_ACTIVE_ENV") ||
            HasNonEmpty(sessionEnv, "NVM_SYMLINK") ||
            HasNonEmpty(sessionEnv, "FNM_DIR") ||
            HasNonEmpty(sessionEnv, "VOLTA_HOME");

        // Parse inherited entries preserving exact order and precedence.
        var inheritedEntries = new List<string>();
        var seenNormalized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in safeInherited.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string cleaned = raw.Trim('"').Trim();
            if (string.IsNullOrWhiteSpace(cleaned))
                continue;
            inheritedEntries.Add(cleaned);
            seenNormalized.Add(NormalizeDirKey(cleaned));
        }

        // Gather candidate entries strictly from read-only User PATH (and validated user Scoop shims if present in User PATH or standard user profile).
        var rawCandidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(userRegistryPath))
        {
            foreach (string raw in userRegistryPath.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string cleaned = raw.Trim('"').Trim();
                if (!string.IsNullOrWhiteSpace(cleaned))
                    rawCandidates.Add(cleaned);
            }
        }

        // If User PATH didn't list standard user Scoop shims, still check %USERPROFILE%\scoop\shims
        // ONLY when the parent environment appears non-interactive/stale (missing scoop shims).
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string scoopShims = Path.Combine(userProfile, "scoop", "shims");
            if (!rawCandidates.Any(c => string.Equals(NormalizeDirKey(c), NormalizeDirKey(scoopShims), StringComparison.OrdinalIgnoreCase)))
            {
                rawCandidates.Add(scoopShims);
            }
        }

        var recovered = new List<string>();
        var rejected = new List<string>();

        foreach (string candidate in rawCandidates)
        {
            string expanded = ExpandSafeUserVariables(candidate, userProfile);
            string key = NormalizeDirKey(expanded);
            if (string.IsNullOrWhiteSpace(key) || seenNormalized.Contains(key))
                continue;

            if (!IsSafeRecoverableDirectory(expanded, userProfile, tempPath, directoryExists, out string rejectReason))
            {
                rejected.Add($"{expanded} ({rejectReason})");
                continue;
            }

            // Append ONLY after all inherited entries so inherited precedence, venvs, Conda, ULVO, and Node version managers always win.
            seenNormalized.Add(key);
            recovered.Add(expanded);
        }

        if (recovered.Count == 0)
        {
            SessionPathEnvironmentMode mode = hasCustomRuntimeEnv
                ? SessionPathEnvironmentMode.CustomShellEnvironment
                : SessionPathEnvironmentMode.NormalInteractive;

            return new SessionPathRecoveryResult(
                EffectivePath: safeInherited,
                Mode: mode,
                RecoveredEntries: [],
                RejectedEntries: rejected,
                DiagnosticSummary: hasCustomRuntimeEnv
                    ? "Custom runtime environment detected; inherited PATH already complete."
                    : "Inherited PATH already contains all validated user tool directories.");
        }

        string effective = inheritedEntries.Count == 0
            ? string.Join(";", recovered)
            : string.Join(";", inheritedEntries.Concat(recovered));

        SessionPathEnvironmentMode recoveredMode = hasCustomRuntimeEnv
            ? SessionPathEnvironmentMode.CustomShellEnvironment
            : SessionPathEnvironmentMode.StaleNonInteractiveParent;

        return new SessionPathRecoveryResult(
            EffectivePath: effective,
            Mode: recoveredMode,
            RecoveredEntries: recovered,
            RejectedEntries: rejected,
            DiagnosticSummary: $"Appended {recovered.Count} validated user tool path(s) after inherited PATH without altering precedence.");
    }

    private static bool HasNonEmpty(IReadOnlyDictionary<string, string> env, string key)
        => env.TryGetValue(key, out string? v) && !string.IsNullOrWhiteSpace(v);

    private static string ExpandSafeUserVariables(string path, string? userProfile)
    {
        string result = path.Trim('"').Trim();
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            result = result.Replace("%USERPROFILE%", userProfile, StringComparison.OrdinalIgnoreCase);
        }
        return result;
    }

    private static string NormalizeDirKey(string dir)
    {
        string trimmed = dir.Trim().Trim('"').Replace('/', '\\').TrimEnd('\\');
        return trimmed;
    }

    private static bool IsSafeRecoverableDirectory(
        string candidate,
        string? userProfile,
        string? tempPath,
        Func<string, bool> directoryExists,
        out string rejectReason)
    {
        rejectReason = string.Empty;

        if (string.IsNullOrWhiteSpace(candidate))
        {
            rejectReason = "empty";
            return false;
        }

        // Reject unexpanded environment variables or malformed tokens
        if (candidate.Contains('%') || candidate.IndexOfAny(['<', '>', '|', '"', '*', '?']) >= 0)
        {
            rejectReason = "malformed_or_unexpanded";
            return false;
        }

        // Reject UNC / network paths
        if (candidate.StartsWith(@"\\", StringComparison.Ordinal) || candidate.StartsWith("//", StringComparison.Ordinal))
        {
            rejectReason = "unc_network_path";
            return false;
        }

        // Must be an absolute rooted local drive path (e.g. C:\...)
        if (!Path.IsPathRooted(candidate) || candidate.Length < 3 || candidate[1] != ':' || (candidate[2] != '\\' && candidate[2] != '/'))
        {
            rejectReason = "non_rooted_or_relative";
            return false;
        }

        // Reject traversal segments
        string[] segments = candidate.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => s is "." or ".."))
        {
            rejectReason = "relative_traversal";
            return false;
        }

        string norm = NormalizeDirKey(candidate);

        // Reject Temp directories
        if (!string.IsNullOrWhiteSpace(tempPath))
        {
            string normTemp = NormalizeDirKey(tempPath);
            if (!string.IsNullOrWhiteSpace(normTemp) &&
                (norm.Equals(normTemp, StringComparison.OrdinalIgnoreCase) ||
                 norm.StartsWith(normTemp + "\\", StringComparison.OrdinalIgnoreCase)))
            {
                rejectReason = "temp_directory";
                return false;
            }
        }

        // Reject Downloads and Recycle Bin
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string downloads = NormalizeDirKey(Path.Combine(userProfile, "Downloads"));
            if (norm.Equals(downloads, StringComparison.OrdinalIgnoreCase) ||
                norm.StartsWith(downloads + "\\", StringComparison.OrdinalIgnoreCase))
            {
                rejectReason = "downloads_directory";
                return false;
            }
        }

        if (norm.Contains(@"\$Recycle.Bin", StringComparison.OrdinalIgnoreCase) ||
            norm.Contains(@"\AppData\Local\Temp", StringComparison.OrdinalIgnoreCase))
        {
            rejectReason = "unsafe_volatile_directory";
            return false;
        }

        if (!directoryExists(candidate))
        {
            rejectReason = "does_not_exist";
            return false;
        }

        return true;
    }
}
