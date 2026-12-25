using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace WorkCtlNext.Core;

/// <summary>
/// Central approval-token and privileged-credential redactor and leak scanner (SC.4 Sec 3 & 19).
/// Ensures raw approval tokens and broker secrets never leak into nested JSON, command hints,
/// CLI arguments, exception messages, audit logs, completion context, assistant prompts, or evidence.
/// </summary>
public static partial class ApprovalTokenRedactor
{
    public const string RedactedPlaceholder = "[REDACTED_APPROVAL_TOKEN]";

    private static readonly HashSet<string> SensitivePropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "approvalToken",
        "approval_token",
        "brokerSecret",
        "broker_secret",
        "brokerCredential",
        "broker_credential",
        "authorizationToken",
        "authorization_token"
    };

    [GeneratedRegex(@"(--approval-token(?:=|\s+))([^\s""'&;|]+)", RegexOptions.IgnoreCase)]
    private static partial Regex CliApprovalTokenRegex();

    [GeneratedRegex(@"\b(apr-tok-[A-Za-z0-9_\-]{8,}|wkctl-canary-[A-Za-z0-9_\-]{6,})\b", RegexOptions.IgnoreCase)]
    private static partial Regex SyntheticOrPrefixedTokenRegex();

    [GeneratedRegex(@"(?i)(""(?:approvalToken|approval_token|brokerSecret|broker_secret)""\s*:\s*"")([^""]{8,})("")")]
    private static partial Regex NestedJsonSecretFieldRegex();

    public static string RedactText(string? input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        string s = CliApprovalTokenRegex().Replace(input, m =>
        {
            string val = m.Groups[2].Value;
            if (string.Equals(val, "<approval-token>", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(val, RedactedPlaceholder, StringComparison.OrdinalIgnoreCase))
                return m.Value;
            return m.Groups[1].Value + RedactedPlaceholder;
        });

        s = NestedJsonSecretFieldRegex().Replace(s, m =>
        {
            string val = m.Groups[2].Value;
            if (string.Equals(val, "<approval-token>", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(val, RedactedPlaceholder, StringComparison.OrdinalIgnoreCase))
                return m.Value;
            return m.Groups[1].Value + RedactedPlaceholder + m.Groups[3].Value;
        });

        s = SyntheticOrPrefixedTokenRegex().Replace(s, RedactedPlaceholder);
        return s;
    }

    public static string RedactJsonForSharing(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            return rawJson;
        try
        {
            JsonNode? root = JsonNode.Parse(rawJson);
            if (root is null) return RedactText(rawJson);
            RedactNodeRecursive(root);
            return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }
        catch
        {
            return RedactText(rawJson);
        }
    }

    private static void RedactNodeRecursive(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            var keys = obj.Select(kv => kv.Key).ToList();
            foreach (string key in keys)
            {
                JsonNode? val = obj[key];
                if (SensitivePropertyNames.Contains(key) && val is JsonValue)
                {
                    string? str = val.GetValue<string?>();
                    if (!string.IsNullOrWhiteSpace(str) &&
                        !string.Equals(str, "<approval-token>", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(str, RedactedPlaceholder, StringComparison.OrdinalIgnoreCase))
                    {
                        obj[key] = RedactedPlaceholder;
                    }
                    continue;
                }

                if (val is JsonValue jv && jv.TryGetValue<string>(out string? s) && s is not null)
                {
                    string redacted = RedactText(s);
                    if (!string.Equals(redacted, s, StringComparison.Ordinal))
                        obj[key] = redacted;
                }
                else
                {
                    RedactNodeRecursive(val);
                }
            }
        }
        else if (node is JsonArray arr)
        {
            for (int i = 0; i < arr.Count; i++)
            {
                JsonNode? item = arr[i];
                if (item is JsonValue jv && jv.TryGetValue<string>(out string? s) && s is not null)
                {
                    string redacted = RedactText(s);
                    if (!string.Equals(redacted, s, StringComparison.Ordinal))
                        arr[i] = redacted;
                }
                else
                {
                    RedactNodeRecursive(item);
                }
            }
        }
    }

    public static IReadOnlyList<string> ScanForLeakedTokens(string? payload, IEnumerable<string>? knownCanaries = null)
    {
        var hits = new List<string>();
        if (string.IsNullOrEmpty(payload))
            return hits;

        foreach (Match m in CliApprovalTokenRegex().Matches(payload))
        {
            string val = m.Groups[2].Value;
            if (!string.Equals(val, "<approval-token>", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(val, RedactedPlaceholder, StringComparison.OrdinalIgnoreCase))
                hits.Add("cli_approval_token_leak");
        }

        foreach (Match m in NestedJsonSecretFieldRegex().Matches(payload))
        {
            string val = m.Groups[2].Value;
            if (!string.Equals(val, "<approval-token>", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(val, RedactedPlaceholder, StringComparison.OrdinalIgnoreCase))
                hits.Add("nested_json_token_leak");
        }

        if (SyntheticOrPrefixedTokenRegex().IsMatch(payload))
            hits.Add("prefixed_canary_token_leak");

        if (knownCanaries is not null)
        {
            foreach (string canary in knownCanaries)
            {
                if (!string.IsNullOrWhiteSpace(canary) &&
                    payload.Contains(canary, StringComparison.Ordinal))
                    hits.Add("exact_canary_leak");
            }
        }

        return hits;
    }
}