using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WorkCtlNext.Observability;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TrainingExampleStatus
{
    PendingReview,
    Approved,
    Rejected
}

public sealed record ReviewedTrainingExample(
    string ExampleId,
    string ReviewedUserIntent,
    string SanitizedContext,
    string? VerifiedToolSchema,
    string? SelectedTool,
    IReadOnlyDictionary<string, string>? ValidatedArguments,
    string ExpectedResponseType,
    string ExpectedResponse,
    string Provenance,
    TrainingExampleStatus Status,
    string? EvaluationOutcome,
    DateTimeOffset CreatedUtc,
    DateTimeOffset? ReviewedUtc = null);

public sealed record TrainingDatasetExportResult(
    bool Succeeded,
    int ExportedApprovedCount,
    int SkippedUnreviewedOrRejectedCount,
    string? DestinationPath,
    string? Warning = null);

/// <summary>
/// Opt-in, human-reviewed supervised AI training example store (%LOCALAPPDATA%\WorkCtl\training\).
/// Disabled by default (Enabled = false). Strictly separated from behavioral heuristic ranking
/// (LocalLearningStore). Never auto-trains on unreviewed model responses and never imports raw
/// PowerShell history. Only explicitly Approved examples are exported to reviewed JSONL datasets.
/// </summary>
public sealed class TrainingDataStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly JsonSerializerOptions JsonlOpts = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly object _lock = new();
    private readonly string _storagePath;
    private readonly List<ReviewedTrainingExample> _examples = [];
    private bool _enabled;

    public TrainingDataStore(string? explicitStoragePath = null, bool enabled = false)
    {
        if (!string.IsNullOrWhiteSpace(explicitStoragePath))
        {
            _storagePath = Path.GetFullPath(explicitStoragePath.Trim());
        }
        else
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
                localAppData = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            _storagePath = Path.Combine(localAppData, "WorkCtl", "training", "reviewed_examples.json");
        }
        _enabled = enabled;
        TryLoadLocked();
    }

    public bool Enabled
    {
        get { lock (_lock) return _enabled; }
        set { lock (_lock) _enabled = value; }
    }

    public string StoragePath => _storagePath;

    public ReviewedTrainingExample? RecordCandidate(
        string sanitizedIntent,
        string sanitizedContext,
        string expectedResponseType,
        string candidateResponse,
        string provenance,
        string? verifiedToolSchema = null,
        string? selectedTool = null,
        IReadOnlyDictionary<string, string>? validatedArguments = null,
        string? evaluationOutcome = null)
    {
        lock (_lock)
        {
            if (!_enabled || string.IsNullOrWhiteSpace(sanitizedIntent))
                return null;

            string normIntent = sanitizedIntent.Trim();
            string normResponse = candidateResponse.Trim();
            // Deduplicate identical intent + response pairs to prevent redundant training examples.
            if (_examples.Any(e =>
                e.ReviewedUserIntent.Equals(normIntent, StringComparison.OrdinalIgnoreCase) &&
                e.ExpectedResponse.Equals(normResponse, StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }

            // Every newly recorded candidate MUST start as PendingReview — never auto-approved.
            var ex = new ReviewedTrainingExample(
                ExampleId: $"trn-{Guid.NewGuid():N}"[..14],
                ReviewedUserIntent: normIntent,
                SanitizedContext: sanitizedContext.Trim(),
                VerifiedToolSchema: verifiedToolSchema,
                SelectedTool: selectedTool,
                ValidatedArguments: TelemetryPrivacyPolicy.SanitizeMetadata(validatedArguments),
                ExpectedResponseType: expectedResponseType,
                ExpectedResponse: normResponse,
                Provenance: provenance,
                Status: TrainingExampleStatus.PendingReview,
                EvaluationOutcome: evaluationOutcome,
                CreatedUtc: DateTimeOffset.UtcNow,
                ReviewedUtc: null);

            _examples.Add(ex);
            TryPersistLocked();
            return ex;
        }
    }

    public IReadOnlyList<ReviewedTrainingExample> ListExamples(TrainingExampleStatus? filterStatus = null)
    {
        lock (_lock)
        {
            return filterStatus.HasValue
                ? _examples.Where(e => e.Status == filterStatus.Value).ToList()
                : _examples.ToList();
        }
    }

    public bool Approve(string exampleId, string? evaluationOutcome = null)
    {
        lock (_lock)
        {
            int idx = _examples.FindIndex(e => e.ExampleId.Equals(exampleId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return false;
            ReviewedTrainingExample candidate = _examples[idx];
            if (ContainsSensitiveMaterial(candidate))
                return false;

            _examples[idx] = candidate with
            {
                Status = TrainingExampleStatus.Approved,
                EvaluationOutcome = evaluationOutcome ?? candidate.EvaluationOutcome,
                ReviewedUtc = DateTimeOffset.UtcNow
            };
            TryPersistLocked();
            return true;
        }
    }

    private static bool ContainsSensitiveMaterial(ReviewedTrainingExample ex)
        => TelemetryPrivacyPolicy.ContainsSecret(ex.ReviewedUserIntent) ||
           TelemetryPrivacyPolicy.ContainsSecret(ex.SanitizedContext) ||
           TelemetryPrivacyPolicy.ContainsSecret(ex.ExpectedResponse) ||
           (ex.ValidatedArguments is not null && ex.ValidatedArguments.Values.Any(TelemetryPrivacyPolicy.ContainsSecret));

    public (int Total, int PendingReview, int Approved, int Rejected, bool ReadyForTraining) GetReadinessStatus(int minApprovedRequired = 200)
    {
        lock (_lock)
        {
            int pending = _examples.Count(e => e.Status == TrainingExampleStatus.PendingReview);
            int approved = _examples.Count(e => e.Status == TrainingExampleStatus.Approved && !ContainsSensitiveMaterial(e));
            int rejected = _examples.Count(e => e.Status == TrainingExampleStatus.Rejected);
            return (_examples.Count, pending, approved, rejected, approved >= minApprovedRequired);
        }
    }

    public bool Reject(string exampleId, string? reason = null)
    {
        lock (_lock)
        {
            int idx = _examples.FindIndex(e => e.ExampleId.Equals(exampleId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return false;
            _examples[idx] = _examples[idx] with
            {
                Status = TrainingExampleStatus.Rejected,
                EvaluationOutcome = reason ?? "rejected",
                ReviewedUtc = DateTimeOffset.UtcNow
            };
            TryPersistLocked();
            return true;
        }
    }

    public bool Correct(string exampleId, string correctedResponse, string? correctedTool = null)
    {
        lock (_lock)
        {
            int idx = _examples.FindIndex(e => e.ExampleId.Equals(exampleId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return false;
            _examples[idx] = _examples[idx] with
            {
                ExpectedResponse = correctedResponse.Trim(),
                SelectedTool = correctedTool ?? _examples[idx].SelectedTool,
                Status = TrainingExampleStatus.PendingReview,
                ReviewedUtc = DateTimeOffset.UtcNow
            };
            TryPersistLocked();
            return true;
        }
    }

    public bool Delete(string exampleId)
    {
        lock (_lock)
        {
            int removed = _examples.RemoveAll(e => e.ExampleId.Equals(exampleId, StringComparison.OrdinalIgnoreCase));
            if (removed > 0) TryPersistLocked();
            return removed > 0;
        }
    }

    public TrainingDatasetExportResult ExportReviewedDataset(string destinationJsonlPath)
    {
        lock (_lock)
        {
            List<ReviewedTrainingExample> approved = _examples
                .Where(e => e.Status == TrainingExampleStatus.Approved && !ContainsSensitiveMaterial(e))
                .ToList();
            int skipped = _examples.Count - approved.Count;

            if (approved.Count == 0)
            {
                return new TrainingDatasetExportResult(
                    Succeeded: false,
                    ExportedApprovedCount: 0,
                    SkippedUnreviewedOrRejectedCount: skipped,
                    DestinationPath: null,
                    Warning: "No Approved training examples available for export. Unreviewed and rejected examples are never exported.");
            }

            string fullDest = Path.GetFullPath(destinationJsonlPath);
            string? dir = Path.GetDirectoryName(fullDest);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            var sb = new StringBuilder();
            foreach (ReviewedTrainingExample ex in approved)
                sb.AppendLine(JsonSerializer.Serialize(ex, JsonlOpts));

            File.WriteAllText(fullDest, sb.ToString(), new UTF8Encoding(false));
            return new TrainingDatasetExportResult(true, approved.Count, skipped, fullDest);
        }
    }

    public int ClearAll()
    {
        lock (_lock)
        {
            int count = _examples.Count;
            _examples.Clear();
            if (File.Exists(_storagePath))
            {
                try { File.Delete(_storagePath); } catch { }
            }
            return count;
        }
    }

    private void TryLoadLocked()
    {
        try
        {
            if (!File.Exists(_storagePath)) return;
            string raw = File.ReadAllText(_storagePath, Encoding.UTF8);
            List<ReviewedTrainingExample>? parsed = JsonSerializer.Deserialize<List<ReviewedTrainingExample>>(raw, JsonOpts);
            if (parsed is not null)
                _examples.AddRange(parsed);
        }
        catch { }
    }

    private void TryPersistLocked()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_storagePath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
            string temp = _storagePath + $".{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_examples, JsonOpts), new UTF8Encoding(false));
            File.Move(temp, _storagePath, overwrite: true);
        }
        catch { }
    }
}
