using System.Text.RegularExpressions;

namespace WorkCtlNext.Core;

/// <summary>
/// Deterministic redactor for diagnostics text, paths, and shareable exports.
/// Removes private user paths, usernames, email addresses, URL credentials, and common secret/token formats.
/// </summary>
public static partial class DiagnosticsRedactor
{
    public static string Redact(string? input, IEnumerable<string>? additionalPrivatePaths = null)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        string result = input;

        // 1. Replace explicit well-known local user directories (longest first)
        var pathReplacements = new List<(string Raw, string Token)>();

        void AddPath(string? path, string token)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string trimmed = path.TrimEnd('\\', '/');
            if (trimmed.Length < 4) return;
            pathReplacements.Add((trimmed, token));
            string slashVariant = trimmed.Replace('\\', '/');
            if (!string.Equals(slashVariant, trimmed, StringComparison.Ordinal))
                pathReplacements.Add((slashVariant, token));
        }

        AddPath(Path.GetTempPath(), "<TEMP>");
        AddPath(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "<LOCAL_APPDATA>");
        AddPath(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "<APPDATA>");
        AddPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "<USER_HOME>");

        if (additionalPrivatePaths is not null)
        {
            foreach (string extra in additionalPrivatePaths)
                AddPath(extra, "<WORKSPACE_PATH>");
        }

        foreach (var (raw, token) in pathReplacements.OrderByDescending(p => p.Raw.Length))
        {
            result = result.Replace(raw, token, StringComparison.OrdinalIgnoreCase);
        }

        // 2. Redact any remaining C:\Users\<username> or C:/Users/<username> paths
        result = WindowsUserPathRegex().Replace(result, "$1<USER_HOME>");

        // 3. Redact PEM private keys
        result = PemPrivateKeyRegex().Replace(result, "<PRIVATE_KEY_REDACTED>");

        // 4. Redact URLs with embedded credentials (scheme://user:pass@host)
        result = UrlUserInfoRegex().Replace(result, "$1<CREDENTIALS_REDACTED>@");

        // 5. Redact common bearer / API token prefixes
        result = BearerTokenRegex().Replace(result, "$1<TOKEN_REDACTED>");
        result = KnownSecretPrefixRegex().Replace(result, "<SECRET_REDACTED>");
        result = KeyValueSecretRegex().Replace(result, "$1<SECRET_REDACTED>");

        // 6. Redact email addresses
        result = EmailRegex().Replace(result, "<EMAIL_REDACTED>");

        return result;
    }

    public static string RedactPath(string? path, IEnumerable<string>? additionalPrivatePaths = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "(none)";
        return Redact(path, additionalPrivatePaths);
    }

    [GeneratedRegex(@"([A-Za-z]:[\\/])Users[\\/][^\\/\s""'`;,]+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex WindowsUserPathRegex();

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z0-9 ]*PRIVATE KEY-----", RegexOptions.Compiled)]
    private static partial Regex PemPrivateKeyRegex();

    [GeneratedRegex(@"(https?://)[^/\s@""']+@", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex UrlUserInfoRegex();

    [GeneratedRegex(@"(Bearer\s+)[A-Za-z0-9\-._~+/]+=*", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"\b(?:ghp_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|sk-[A-Za-z0-9\-_]{16,}|AIza[0-9A-Za-z\-_]{20,}|xox[baprs]-[A-Za-z0-9\-]{10,})\b", RegexOptions.Compiled)]
    private static partial Regex KnownSecretPrefixRegex();

    [GeneratedRegex(@"(\b(?:api[_-]?key|access[_-]?token|auth[_-]?token|secret|password|passwd|client[_-]?secret)\s*[:=]\s*[""']?)([^\s""',;}{]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex KeyValueSecretRegex();

    [GeneratedRegex(@"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b", RegexOptions.Compiled)]
    private static partial Regex EmailRegex();
}
