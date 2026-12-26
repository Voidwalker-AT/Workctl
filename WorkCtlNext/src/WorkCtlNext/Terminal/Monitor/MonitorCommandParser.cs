using System.Text;

namespace WorkCtlNext.Terminal.Monitor;

public enum MonitorCommandParseStatus
{
    Ok = 0,
    Empty = 1,
    BuiltInQuit = 2,
    UnknownCommand = 3,
    InvalidArgument = 4,
    AmbiguousArgument = 5,
    UnknownFlag = 6,
    MalformedQuotes = 7,
    UnexpectedTrailingArgument = 8,
    UnsupportedArgument = 9
}

public enum MonitorTargetResolutionKind
{
    NotApplicable = 0,
    ExplicitArgument = 1,
    OmittedFallbackAllowed = 2
}

public sealed record MonitorParsedCommand(
    MonitorCommandParseStatus Status,
    string NormalizedText,
    string? CapabilityId = null,
    int? ExplicitPid = null,
    int? ExplicitPort = null,
    MonitorTargetResolutionKind TargetResolution = MonitorTargetResolutionKind.NotApplicable,
    string? ErrorMessage = null);

/// <summary>
/// Strict, typed parser for embedded ':' native monitor commands (MON-01).
/// Distinguishes intentionally omitted targets from malformed, invalid, ambiguous, or unknown arguments
/// so invalid input NEVER silently falls back to a selected process or port.
/// </summary>
public static class MonitorCommandParser
{
    private static readonly HashSet<string> MonitorSupportedCapabilities = new(StringComparer.OrdinalIgnoreCase)
    {
        "proc.inspect",
        "proc.tree",
        "proc.list",
        "proc.top",
        "proc.stop",
        "proc.kill",
        "port.list",
        "port.who",
        "sys.health",
        "sys.summary",
        "gpu.status",
        "fan.status",
        "power.mode",
        "svc.list",
        "disk.list"
    };

    public static MonitorParsedCommand Parse(string rawCommand)
    {
        string normalized = (rawCommand ?? string.Empty).Trim();
        if (normalized.StartsWith("workctl ", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[8..].Trim();

        if (string.IsNullOrWhiteSpace(normalized))
            return new(MonitorCommandParseStatus.Empty, string.Empty);

        if (!TryTokenize(normalized, out List<string> tokens, out string? quoteErr))
            return new(MonitorCommandParseStatus.MalformedQuotes, normalized, ErrorMessage: quoteErr);

        if (tokens.Count == 0)
            return new(MonitorCommandParseStatus.Empty, normalized);

        if (tokens.Count == 1 &&
            (tokens[0].Equals("q", StringComparison.OrdinalIgnoreCase) ||
             tokens[0].Equals("quit", StringComparison.OrdinalIgnoreCase) ||
             tokens[0].Equals("exit", StringComparison.OrdinalIgnoreCase)))
        {
            return new(MonitorCommandParseStatus.BuiltInQuit, normalized);
        }

        string twoWord = tokens.Count >= 2
            ? $"{tokens[0].ToLowerInvariant()} {tokens[1].ToLowerInvariant()}"
            : tokens[0].ToLowerInvariant();

        // Shared single source of truth with AgentCli (no divergent monitor-only aliases)
        string? resolvedCapId = WorkCtlNext.Cli.AgentCli.TryResolveSystemControlCapabilityId(twoWord);
        string? capId = resolvedCapId is not null && MonitorSupportedCapabilities.Contains(resolvedCapId)
            ? resolvedCapId
            : null;

        if (capId is null)
            return new(MonitorCommandParseStatus.UnknownCommand, normalized, ErrorMessage: $"Unknown monitor command '{normalized}'.");

        var rest = tokens.Skip(2).ToList();

        // PID-targeted commands
        if (capId is "proc.inspect" or "proc.stop" or "proc.kill")
            return ParsePidTargetedCommand(normalized, capId, rest);

        // Port-targeted commands
        if (capId == "port.who")
            return ParsePortTargetedCommand(normalized, capId, rest);

        // Zero-target read-only commands: reject unknown flags or unexpected trailing arguments
        if (rest.Count > 0)
        {
            if (rest[0].StartsWith('-'))
                return new(MonitorCommandParseStatus.UnknownFlag, normalized, capId, ErrorMessage: $"Unknown or unsupported flag '{rest[0]}' for '{twoWord}'.");
            return new(MonitorCommandParseStatus.UnexpectedTrailingArgument, normalized, capId, ErrorMessage: $"Unexpected trailing argument '{rest[0]}' for '{twoWord}'.");
        }

        return new(MonitorCommandParseStatus.Ok, normalized, capId);
    }

    private static MonitorParsedCommand ParsePidTargetedCommand(string normalized, string capId, List<string> args)
    {
        if (args.Count == 0)
        {
            return new(
                MonitorCommandParseStatus.Ok,
                normalized,
                capId,
                ExplicitPid: null,
                TargetResolution: MonitorTargetResolutionKind.OmittedFallbackAllowed);
        }

        int? parsedPid = null;
        for (int i = 0; i < args.Count; i++)
        {
            string tok = args[i];
            if (tok.Equals("--pid", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Count)
                    return new(MonitorCommandParseStatus.InvalidArgument, normalized, capId, ErrorMessage: $"Missing value after '--pid' for '{capId}'.");

                string rawVal = args[++i];
                if (!int.TryParse(rawVal, out int p) || p <= 0)
                    return new(MonitorCommandParseStatus.InvalidArgument, normalized, capId, ErrorMessage: $"Invalid PID '{rawVal}' for '{capId}' (must be a positive integer).");

                if (parsedPid.HasValue)
                    return new(MonitorCommandParseStatus.AmbiguousArgument, normalized, capId, ErrorMessage: $"Conflicting or duplicate PID arguments ({parsedPid.Value} and {p}) for '{capId}'.");

                parsedPid = p;
            }
            else if (tok.StartsWith("--pid=", StringComparison.OrdinalIgnoreCase))
            {
                string rawVal = tok[6..];
                if (!int.TryParse(rawVal, out int p) || p <= 0)
                    return new(MonitorCommandParseStatus.InvalidArgument, normalized, capId, ErrorMessage: $"Invalid PID '{rawVal}' for '{capId}' (must be a positive integer).");

                if (parsedPid.HasValue)
                    return new(MonitorCommandParseStatus.AmbiguousArgument, normalized, capId, ErrorMessage: $"Conflicting or duplicate PID arguments ({parsedPid.Value} and {p}) for '{capId}'.");

                parsedPid = p;
            }
            else if (tok.StartsWith('-'))
            {
                return new(MonitorCommandParseStatus.UnknownFlag, normalized, capId, ErrorMessage: $"Unknown or unsupported flag '{tok}' for '{capId}'.");
            }
            else
            {
                if (parsedPid.HasValue)
                {
                    if (int.TryParse(tok, out int secondPid))
                        return new(MonitorCommandParseStatus.AmbiguousArgument, normalized, capId, ErrorMessage: $"Conflicting PID targets ({parsedPid.Value} and {secondPid}) for '{capId}'.");
                    return new(MonitorCommandParseStatus.UnexpectedTrailingArgument, normalized, capId, ErrorMessage: $"Unexpected trailing argument '{tok}' for '{capId}'.");
                }

                if (!int.TryParse(tok, out int posPid) || posPid <= 0)
                    return new(MonitorCommandParseStatus.InvalidArgument, normalized, capId, ErrorMessage: $"Invalid PID '{tok}' for '{capId}' (must be a positive integer).");

                parsedPid = posPid;
            }
        }

        return new(
            MonitorCommandParseStatus.Ok,
            normalized,
            capId,
            ExplicitPid: parsedPid,
            TargetResolution: MonitorTargetResolutionKind.ExplicitArgument);
    }

    private static MonitorParsedCommand ParsePortTargetedCommand(string normalized, string capId, List<string> args)
    {
        if (args.Count == 0)
        {
            return new(
                MonitorCommandParseStatus.Ok,
                normalized,
                capId,
                ExplicitPort: null,
                TargetResolution: MonitorTargetResolutionKind.OmittedFallbackAllowed);
        }

        int? parsedPort = null;
        for (int i = 0; i < args.Count; i++)
        {
            string tok = args[i];
            if (tok.Equals("--port", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Count)
                    return new(MonitorCommandParseStatus.InvalidArgument, normalized, capId, ErrorMessage: "Missing value after '--port'.");

                string rawVal = args[++i];
                if (!int.TryParse(rawVal, out int p) || p is < 1 or > 65535)
                    return new(MonitorCommandParseStatus.InvalidArgument, normalized, capId, ErrorMessage: $"Invalid port '{rawVal}' (must be 1..65535).");

                if (parsedPort.HasValue)
                    return new(MonitorCommandParseStatus.AmbiguousArgument, normalized, capId, ErrorMessage: $"Conflicting or duplicate port arguments ({parsedPort.Value} and {p}).");

                parsedPort = p;
            }
            else if (tok.StartsWith("--port=", StringComparison.OrdinalIgnoreCase))
            {
                string rawVal = tok[7..];
                if (!int.TryParse(rawVal, out int p) || p is < 1 or > 65535)
                    return new(MonitorCommandParseStatus.InvalidArgument, normalized, capId, ErrorMessage: $"Invalid port '{rawVal}' (must be 1..65535).");

                if (parsedPort.HasValue)
                    return new(MonitorCommandParseStatus.AmbiguousArgument, normalized, capId, ErrorMessage: $"Conflicting or duplicate port arguments ({parsedPort.Value} and {p}).");

                parsedPort = p;
            }
            else if (tok.StartsWith('-'))
            {
                return new(MonitorCommandParseStatus.UnknownFlag, normalized, capId, ErrorMessage: $"Unknown or unsupported flag '{tok}' for 'port.who'.");
            }
            else
            {
                if (parsedPort.HasValue)
                {
                    if (int.TryParse(tok, out int secondPort))
                        return new(MonitorCommandParseStatus.AmbiguousArgument, normalized, capId, ErrorMessage: $"Conflicting port targets ({parsedPort.Value} and {secondPort}).");
                    return new(MonitorCommandParseStatus.UnexpectedTrailingArgument, normalized, capId, ErrorMessage: $"Unexpected trailing argument '{tok}' for 'port.who'.");
                }

                if (!int.TryParse(tok, out int posPort) || posPort is < 1 or > 65535)
                    return new(MonitorCommandParseStatus.InvalidArgument, normalized, capId, ErrorMessage: $"Invalid port '{tok}' (must be 1..65535).");

                parsedPort = posPort;
            }
        }

        return new(
            MonitorCommandParseStatus.Ok,
            normalized,
            capId,
            ExplicitPort: parsedPort,
            TargetResolution: MonitorTargetResolutionKind.ExplicitArgument);
    }

    public static bool TryTokenize(string input, out List<string> tokens, out string? error)
    {
        tokens = [];
        error = null;
        var current = new StringBuilder();
        bool inQuotes = false;
        char quoteChar = '\0';
        bool tokenStarted = false;

        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (inQuotes)
            {
                if (c == '\\' && i + 1 < input.Length && input[i + 1] == quoteChar)
                {
                    current.Append(quoteChar);
                    i++;
                }
                else if (c == quoteChar)
                {
                    inQuotes = false;
                }
                else
                {
                    current.Append(c);
                }
            }
            else
            {
                if (char.IsWhiteSpace(c))
                {
                    if (tokenStarted)
                    {
                        tokens.Add(current.ToString());
                        current.Clear();
                        tokenStarted = false;
                    }
                }
                else if (c is '"' or '\'')
                {
                    inQuotes = true;
                    quoteChar = c;
                    tokenStarted = true;
                }
                else
                {
                    current.Append(c);
                    tokenStarted = true;
                }
            }
        }

        if (inQuotes)
        {
            error = $"Malformed command: unclosed {quoteChar} quote.";
            tokens.Clear();
            return false;
        }

        if (tokenStarted)
            tokens.Add(current.ToString());

        return true;
    }
}
