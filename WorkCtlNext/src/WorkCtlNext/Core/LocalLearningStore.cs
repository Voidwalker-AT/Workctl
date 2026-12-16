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
    string EventKind = "Accepted");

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
    /// Accepted, and Executed lifecycle states without ever storing raw command buffers, arguments, or paths.
    /// </summary>
    public bool RecordStructuralFeedback(
        string commandTextOrStem,
        string eventKind,
        string contextKind,
        string? workingDirectory)
    {
        lock (_lock)
        {
            if (!_enabled || string.IsNullOrWhiteSpace(commandTextOrStem))
                return false;

            string normalizedKind = eventKind?.Trim().ToLowerInvariant() switch
            {
                "returned" => "Returned",
                "displayed" => "Displayed",
                "accepted" => "Accepted",
                "executed" => "Executed",
                _ => "Accepted"
            };

            string stem = ExtractSafeCommandStem(commandTextOrStem);
            if (string.IsNullOrEmpty(stem))
                return false;

            bool countsAsAccepted = normalizedKind is "Accepted" or "Executed";
            string dirHash = HashDirectory(workingDirectory);
            _events.Add(new LocalUsageEvent(
                CommandStem: stem,
                ContextKind: contextKind ?? "general",
                DirectoryHash: dirHash,
                Accepted: countsAsAccepted,
                TimestampUtc: DateTimeOffset.UtcNow,
                EventKind: normalizedKind));

            if (_events.Count > MaxStoredEvents)
                _events.RemoveRange(0, _events.Count - MaxStoredEvents);

            TryPersistLocked();
            return true;
        }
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
