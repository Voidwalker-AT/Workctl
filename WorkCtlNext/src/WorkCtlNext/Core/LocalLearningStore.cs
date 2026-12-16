using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WorkCtlNext.Core;

public sealed record LocalUsageEvent(
    string CommandStem,
    string ContextKind,
    string DirectoryHash,
    bool Accepted,
    DateTimeOffset TimestampUtc,
    string EventKind = "Accepted",
    string? CatalogCommandId = null,
    string? CatalogSubcommandId = null,
    string? SuggestionId = null,
    string? SuggestionCategory = null);

public sealed record LocalLearningStats(
    bool Enabled,
    int EventCount,
    int UniqueStems,
    string StoragePath,
    string ModeDescription);

/// <summary>
/// Privacy-conscious, OPT-IN local command usage event store for WorkCtl heuristic ranking.
/// Disabled by default (Enabled = false). Never imports external PowerShell history,
/// never stores raw command arguments or sensitive paths, and applies only a capped deterministic
/// frequency boost (clearly distinguished from ML/neural models).
/// </summary>
public sealed class LocalLearningStore
{
    private const int MaxStoredEvents = 500;
    private readonly object _lock = new();
    private readonly string _storagePath;
    private readonly List<LocalUsageEvent> _events = [];
    private bool _enabled;

    public LocalLearningStore(string? storagePath = null, bool enabled = false)
    {
        _storagePath = string.IsNullOrWhiteSpace(storagePath)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WorkCtlNext",
                "local_learning_events.json")
            : storagePath;
        _enabled = enabled;
    }

    public bool Enabled
    {
        get { lock (_lock) return _enabled; }
        set { lock (_lock) _enabled = value; }
    }

    public void RecordSelection(string commandText, string contextKind, string? workingDirectory, bool accepted)
    {
        RecordStructuralFeedback(commandText, accepted ? "Accepted" : "Returned", contextKind, workingDirectory);
    }

    /// <summary>
    /// Records opt-in normalized structural suggestion feedback distinguishing Returned, Displayed,
    /// Accepted, Rejected, Submitted, Executed, Succeeded, and Failed lifecycle states using
    /// validated catalog command/subcommand identifiers (never arbitrary positional arguments, raw buffers, or paths).
    /// Only 'Accepted' counts as positive suggestion acceptance so acceptance + execution are never double-counted.
    /// </summary>
    public bool RecordStructuralFeedback(
        string commandTextOrStem,
        string eventKind,
        string contextKind,
        string? workingDirectory,
        string? catalogCommandId = null,
        string? catalogSubcommandId = null,
        string? suggestionId = null,
        string? suggestionCategory = null)
    {
        lock (_lock)
        {
            if (!_enabled)
                return false;

            string normalizedKind = eventKind?.Trim().ToLowerInvariant() switch
            {
                "returned" => "Returned",
                "displayed" => "Displayed",
                "accepted" => "Accepted",
                "rejected" => "Rejected",
                "submitted" => "Submitted",
                "executed" => "Executed",
                "succeeded" => "Succeeded",
                "failed" => "Failed",
                _ => string.Empty
            };
            if (string.IsNullOrEmpty(normalizedKind))
                return false;

            if (!TryResolveValidatedStructuralIdentity(
                    commandTextOrStem,
                    catalogCommandId,
                    catalogSubcommandId,
                    out string validatedCommandId,
                    out string? validatedSubcommandId,
                    out string validatedStem))
            {
                return false;
            }

            string? safeSuggestionId = SanitizeIdentifier(suggestionId, 64);
            string? safeCategory = SanitizeIdentifier(suggestionCategory, 40);

            // Strictly count ONLY explicit 'Accepted' events as positive acceptance (never duplicate with Executed/Succeeded).
            bool countsAsAccepted = normalizedKind == "Accepted";
            string dirHash = HashDirectory(workingDirectory);
            _events.Add(new LocalUsageEvent(
                CommandStem: validatedStem,
                ContextKind: contextKind ?? "general",
                DirectoryHash: dirHash,
                Accepted: countsAsAccepted,
                TimestampUtc: DateTimeOffset.UtcNow,
                EventKind: normalizedKind,
                CatalogCommandId: validatedCommandId,
                CatalogSubcommandId: validatedSubcommandId,
                SuggestionId: safeSuggestionId,
                SuggestionCategory: safeCategory));

            if (_events.Count > MaxStoredEvents)
                _events.RemoveRange(0, _events.Count - MaxStoredEvents);

            TryPersistLocked();
            return true;
        }
    }

    private static readonly Lazy<Dictionary<string, HashSet<string>>> ValidCatalogMap = new(() =>
    {
        var map = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (WorkCtlNext.Intelligence.CommandToolSpec tool in WorkCtlNext.Intelligence.CommandKnowledgeCatalog.All)
        {
            var subs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (WorkCtlNext.Intelligence.CommandSubcommandSpec sub in tool.Subcommands)
            {
                if (sub.Path.Count > 0)
                {
                    subs.Add(string.Join(' ', sub.Path).ToLowerInvariant());
                    subs.Add(sub.Path[0].ToLowerInvariant());
                }
            }
            map[tool.ToolId.ToLowerInvariant()] = subs;
            foreach (string alias in tool.Aliases)
            {
                map[alias.ToLowerInvariant()] = subs;
            }
        }
        return map;
    });

    /// <summary>
    /// Validates that feedback maps strictly to a known CommandKnowledgeCatalog tool (and optional known subcommand).
    /// Rejects arbitrary positional arguments, unknown executables, file paths, or secret-bearing text.
    /// </summary>
    public static bool TryResolveValidatedStructuralIdentity(
        string? commandTextOrStem,
        string? explicitCommandId,
        string? explicitSubcommandId,
        out string commandId,
        out string? subcommandId,
        out string canonicalStem)
    {
        commandId = string.Empty;
        subcommandId = null;
        canonicalStem = string.Empty;

        Dictionary<string, HashSet<string>> map = ValidCatalogMap.Value;

        if (!string.IsNullOrWhiteSpace(explicitCommandId))
        {
            string normCmd = explicitCommandId.Trim().ToLowerInvariant();
            if (!map.TryGetValue(normCmd, out HashSet<string>? allowedSubs))
                return false;

            commandId = normCmd;
            if (!string.IsNullOrWhiteSpace(explicitSubcommandId))
            {
                string normSub = explicitSubcommandId.Trim().ToLowerInvariant();
                if (!allowedSubs.Contains(normSub))
                    return false;
                subcommandId = normSub;
                canonicalStem = $"{commandId} {subcommandId}";
            }
            else
            {
                canonicalStem = commandId;
            }
            return true;
        }

        if (string.IsNullOrWhiteSpace(commandTextOrStem))
            return false;

        string[] parts = commandTextOrStem.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return false;

        string tool = parts[0].Trim('"', '\'').ToLowerInvariant();
        if (!map.TryGetValue(tool, out HashSet<string>? subs))
            return false;

        commandId = tool;
        if (parts.Length >= 3)
        {
            string twoWordSub = $"{parts[1]} {parts[2]}".ToLowerInvariant();
            if (subs.Contains(twoWordSub))
            {
                subcommandId = twoWordSub;
                canonicalStem = $"{commandId} {subcommandId}";
                return true;
            }
        }
        if (parts.Length >= 2)
        {
            string oneWordSub = parts[1].ToLowerInvariant();
            if (subs.Contains(oneWordSub))
            {
                subcommandId = oneWordSub;
                canonicalStem = $"{commandId} {subcommandId}";
                return true;
            }
        }

        canonicalStem = commandId;
        return true;
    }

    private static string? SanitizeIdentifier(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        string trimmed = value.Trim();
        if (trimmed.Length > maxLen)
            trimmed = trimmed[..maxLen];
        foreach (char c in trimmed)
        {
            if (!(char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or ':'))
                return null;
        }
        return trimmed;
    }

    /// <summary>
    /// Returns a bounded deterministic frequency boost (0.0 to 12.0) when opt-in learning is enabled.
    /// </summary>
    public double GetHeuristicFrequencyBoost(string commandText, string? contextKind = null)
    {
        lock (_lock)
        {
            if (!_enabled || _events.Count == 0 || string.IsNullOrWhiteSpace(commandText))
                return 0.0;

            string stem = ExtractSafeCommandStem(commandText);
            if (string.IsNullOrEmpty(stem))
                return 0.0;

            int acceptedCount = 0;
            int contextMatches = 0;
            foreach (LocalUsageEvent ev in _events)
            {
                if (!ev.Accepted) continue;
                if (string.Equals(ev.CommandStem, stem, StringComparison.OrdinalIgnoreCase))
                {
                    acceptedCount++;
                    if (!string.IsNullOrWhiteSpace(contextKind) &&
                        string.Equals(ev.ContextKind, contextKind, StringComparison.OrdinalIgnoreCase))
                    {
                        contextMatches++;
                    }
                }
            }

            if (acceptedCount == 0)
                return 0.0;

            double boost = Math.Min(8.0, acceptedCount * 1.5) + Math.Min(4.0, contextMatches * 1.0);
            return Math.Round(Math.Min(12.0, boost), 2);
        }
    }

    public LocalLearningStats GetStats()
    {
        lock (_lock)
        {
            int unique = _events.Select(e => e.CommandStem).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            return new LocalLearningStats(
                Enabled: _enabled,
                EventCount: _events.Count,
                UniqueStems: unique,
                StoragePath: _storagePath,
                ModeDescription: _enabled
                    ? "Opt-in local frequency heuristic (WorkCtl selections only; no external shell history imported)"
                    : "Disabled (opt-in off by default; pure deterministic ranking)");
        }
    }

    public IReadOnlyList<LocalUsageEvent> InspectEvents()
    {
        lock (_lock)
            return _events.ToArray();
    }

    public void Clear()
    {
        lock (_lock)
        {
            _events.Clear();
            try
            {
                if (File.Exists(_storagePath))
                    File.Delete(_storagePath);
            }
            catch
            {
            }
        }
    }

    public void LoadFromDisk()
    {
        lock (_lock)
        {
            _events.Clear();
            try
            {
                if (!File.Exists(_storagePath))
                    return;
                string json = File.ReadAllText(_storagePath);
                List<LocalUsageEvent>? loaded = JsonSerializer.Deserialize<List<LocalUsageEvent>>(json);
                if (loaded is not null)
                    _events.AddRange(loaded.TakeLast(MaxStoredEvents));
            }
            catch
            {
            }
        }
    }

    private void TryPersistLocked()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_storagePath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(_events, JsonDefaults.Compact);
            File.WriteAllText(_storagePath, json, new UTF8Encoding(false));
        }
        catch
        {
        }
    }

    public static string ExtractSafeCommandStem(string commandText)
    {
        // Keep only the first 1-2 non-secret command tokens (never store file paths, flags with values, or secrets).
        string[] parts = commandText.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return string.Empty;
        string first = parts[0].Trim('"', '\'');
        if (parts.Length >= 2 &&
            !parts[1].StartsWith('-') &&
            !parts[1].Contains('\\') &&
            !parts[1].Contains('/') &&
            parts[1].IndexOfAny(['=', ':', '@']) < 0 &&
            parts[1].Length <= 24)
            return $"{first} {parts[1]}".ToLowerInvariant();
        return first.ToLowerInvariant();
    }

    private static string HashDirectory(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
            return "none";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(dir.Trim().ToLowerInvariant()));
        return Convert.ToHexString(hash)[..12].ToLowerInvariant();
    }
}
