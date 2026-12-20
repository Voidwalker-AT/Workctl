using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace WorkCtlNext.Core;

/// <summary>
/// Shared, zero-dependency secret-redaction and untrusted-text control/BiDi sanitizer
/// located in WorkCtlNext.Core so Intelligence, Services, Preview, and Assistant modules
/// enforce identical redaction without introducing cross-namespace dependency cycles.
/// </summary>
public static class SensitiveTextRedactor
{
    private static readonly Regex[] SecretPatterns =
    [
        new(@"(?i)(?:api[_-]?key|secret[_-]?key|access[_-]?token|auth[_-]?token|password|passwd|pwd|client[_-]?secret)\s*[:=]\s*['""]?([^\s'""`,;]{6,})['""]?", RegexOptions.Compiled),
        new(@"\b(?:sk-[A-Za-z0-9_-]{16,}|ghp_[A-Za-z0-9]{20,}|gho_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|AIza[0-9A-Za-z\-_]{20,}|AKIA[0-9A-Z]{16})\b", RegexOptions.Compiled),
        new(@"(?i)\bBearer\s+[A-Za-z0-9\-._~+/]+=*", RegexOptions.Compiled),
        new(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z ]*PRIVATE KEY-----", RegexOptions.Compiled)
    ];

    public static string RedactAndSanitizeUntrustedText(string? input, out int redactionCount)
    {
        redactionCount = 0;
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        var cleanSb = new StringBuilder(input.Length);
        foreach (char c in input)
        {
            if (c == '\r')
                continue;
            if (c != '\n' && c != '\t' && char.IsControl(c))
                continue;
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format)
                continue;
            cleanSb.Append(c);
        }

        string text = cleanSb.ToString();
        text = text.Replace("</untrusted_workspace_data>", "[/untrusted_workspace_data]", StringComparison.OrdinalIgnoreCase)
                   .Replace("<untrusted_workspace_data", "[untrusted_workspace_data", StringComparison.OrdinalIgnoreCase);

        int count = 0;
        foreach (Regex rx in SecretPatterns)
        {
            text = rx.Replace(text, _ =>
            {
                count++;
                return "[REDACTED_SECRET]";
            });
        }

        redactionCount = count;
        return text;
    }
}
