using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WorkCtlNext.Core;

public sealed record SettingsLoadResult(
    WorkCtlSettings Settings,
    bool LoadedFromDisk,
    bool MigratedFromOlderSchema,
    bool RecoveredFromCorruption,
    string? QuarantinedCorruptPath,
    IReadOnlyList<string> Warnings,
    bool IsBusy = false);

public sealed record SettingsSaveResult(
    bool Succeeded,
    bool ConflictDetected,
    long SavedRevision,
    string? BackupPath,
    IReadOnlyList<SettingsValidationError> ValidationErrors,
    string? ErrorMessage,
    long SavedLayoutRevision = 0,
    long DiskLayoutRevision = 0,
    bool IsBusy = false,
    bool StaleOverwriteApproval = false);

/// <summary>
/// Authoritative per-user WorkCtl settings store (%LOCALAPPDATA%\WorkCtl\settings.json).
/// Provides versioned schema migration, strict pre-save validation, atomic Windows file
/// replacement with .bak backup, corruption quarantine (never silently overwrites malformed
/// JSON), and cross-process mutex + optimistic revision concurrency protection.
/// </summary>
public sealed class WorkCtlSettingsStore
{
    public static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static readonly HashSet<string> SecurityOptInFalseSafeKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "allowMutations",
        "enableSuggestionFeedbackCapture",
        "enableReviewedTrainingExport",
        "enableDiagnosticIntelligenceTelemetry",
        "enableShortWcAlias"
    };

    private static readonly HashSet<string> SecurityConfirmTrueSafeKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "confirmCloseRunningTab",
        "confirmCloseActiveEditor",
        "confirmMultilinePaste"
    };

    private static readonly HashSet<string> PreserveRawDictionaryKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "shortcuts"
    };

    /// <summary>
    /// Deterministically resolves duplicate JSON object keys differing only in case before deserialization,
    /// while preserving unknown fields and ensuring security-sensitive boolean settings fail safe on conflict.
    /// </summary>
    private static string NormalizeJsonForCaseInsensitiveLoad(string rawJson, List<string> warnings)
    {
        using JsonDocument doc = JsonDocument.Parse(rawJson, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        });
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return rawJson;

        bool anyConflict = false;
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            WriteNormalizedElement(doc.RootElement, writer, parentKey: null, warnings, ref anyConflict);
        }

        return anyConflict ? Encoding.UTF8.GetString(ms.ToArray()) : rawJson;
    }

    private static void WriteNormalizedElement(
        JsonElement element,
        Utf8JsonWriter writer,
        string? parentKey,
        List<string> warnings,
        ref bool anyConflict)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                writer.WriteStartObject();
                bool preserveExact = parentKey is not null && PreserveRawDictionaryKeys.Contains(parentKey);
                if (preserveExact)
                {
                    foreach (JsonProperty prop in element.EnumerateObject())
                    {
                        writer.WritePropertyName(prop.Name);
                        prop.Value.WriteTo(writer);
                    }
                    writer.WriteEndObject();
                    return;
                }

                // Group properties by case-insensitive key while preserving first-seen order
                var groups = new List<(string LowerKey, List<JsonProperty> Props)>();
                var indexByLower = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    if (!indexByLower.TryGetValue(prop.Name, out int idx))
                    {
                        idx = groups.Count;
                        indexByLower[prop.Name] = idx;
                        groups.Add((prop.Name, [prop]));
                    }
                    else
                    {
                        groups[idx].Props.Add(prop);
                    }
                }

                foreach ((string _, List<JsonProperty> props) in groups)
                {
                    if (props.Count == 1)
                    {
                        JsonProperty single = props[0];
                        writer.WritePropertyName(single.Name);
                        WriteNormalizedElement(single.Value, writer, single.Name, warnings, ref anyConflict);
                        continue;
                    }

                    anyConflict = true;
                    JsonProperty chosen = ResolveDuplicateCaseVariant(props, warnings);
                    writer.WritePropertyName(chosen.Name);
                    WriteNormalizedElement(chosen.Value, writer, chosen.Name, warnings, ref anyConflict);
                }

                writer.WriteEndObject();
                break;
            }
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (JsonElement item in element.EnumerateArray())
                    WriteNormalizedElement(item, writer, parentKey: null, warnings, ref anyConflict);
                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static JsonProperty ResolveDuplicateCaseVariant(List<JsonProperty> variants, List<string> warnings)
    {
        string keyName = variants[0].Name;
        string canonicalCamel = keyName.Length > 0
            ? char.ToLowerInvariant(keyName[0]) + keyName[1..]
            : keyName;

        // Security-sensitive opt-in permissions fail closed (false wins over true on conflict)
        if (SecurityOptInFalseSafeKeys.Contains(keyName))
        {
            foreach (JsonProperty p in variants)
            {
                if (p.Value.ValueKind == JsonValueKind.False)
                {
                    warnings.Add($"Duplicate case-variant key '{keyName}' detected; applied fail-safe value false.");
                    return p;
                }
            }
        }

        // Security-sensitive safety confirmations fail safe (true wins over false on conflict)
        if (SecurityConfirmTrueSafeKeys.Contains(keyName))
        {
            foreach (JsonProperty p in variants)
            {
                if (p.Value.ValueKind == JsonValueKind.True)
                {
                    warnings.Add($"Duplicate case-variant key '{keyName}' detected; applied fail-safe value true.");
                    return p;
                }
            }
        }

        // For non-security keys, prefer canonical camelCase if present; otherwise last occurrence deterministically
        for (int i = variants.Count - 1; i >= 0; i--)
        {
            if (string.Equals(variants[i].Name, canonicalCamel, StringComparison.Ordinal))
            {
                warnings.Add($"Duplicate case-variant key '{keyName}' detected; used canonical camelCase '{canonicalCamel}'.");
                return variants[i];
            }
        }

        warnings.Add($"Duplicate case-variant key '{keyName}' detected; used last occurrence deterministically.");
        return variants[^1];
    }

    public string SettingsFilePath { get; }
    public string SettingsDirectory { get; }
    public string BackupFilePath => SettingsFilePath + ".bak";
    public TimeSpan LockTimeout { get; set; } = TimeSpan.FromSeconds(5);
    private readonly string _mutexName;

    public const string SettingsPathEnvVar = "WORKCTL_SETTINGS_PATH";

    public static string ComputeMutexName(string validatedSettingsPath)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(validatedSettingsPath.ToLowerInvariant()));
        return @"Local\WorkCtlSettings_" + Convert.ToHexString(hash)[..16];
    }

    /// <summary>
    /// Parses --settings-path &lt;path&gt; or --settings-path=&lt;path&gt; from CLI arguments without mutating process environment.
    /// </summary>
    public static bool TryParseSettingsPathArg(IReadOnlyList<string> args, out string? settingsPath, out string? error)
    {
        settingsPath = null;
        error = null;
        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            if (arg.Equals("--settings-path", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Count || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    error = "--settings-path requires a non-empty .json file path.";
                    return false;
                }
                settingsPath = args[++i];
            }
            else if (arg.StartsWith("--settings-path=", StringComparison.OrdinalIgnoreCase))
            {
                string val = arg["--settings-path=".Length..];
                if (string.IsNullOrWhiteSpace(val))
                {
                    error = "--settings-path= requires a non-empty .json file path.";
                    return false;
                }
                settingsPath = val;
            }
        }
        return true;
    }

    /// <summary>
    /// Validates a candidate settings file path. Rejects UNC/network paths, Windows device namespace paths,
    /// malformed paths, existing directories, and non-.json targets.
    /// </summary>
    public static bool TryValidateSettingsFilePath(string? candidate, out string fullPath, out string? error)
    {
        fullPath = string.Empty;
        error = null;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            error = "Settings file path cannot be empty.";
            return false;
        }

        string trimmed = candidate.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            error = "Settings file path cannot be empty.";
            return false;
        }

        // Reject Windows device namespace paths (\\?\, \\.\, //?/, //./) and UNC network paths (\\server\share, //server/share)
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            error = "UNC network paths and Windows device namespace paths are not permitted for WorkCtl settings.";
            return false;
        }

        // Reject NUL/control chars or invalid path chars
        if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || trimmed.Any(char.IsControl))
        {
            error = "Settings file path contains invalid characters.";
            return false;
        }

        string resolved;
        try
        {
            resolved = Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"Malformed settings file path: {ex.Message}";
            return false;
        }

        if (resolved.StartsWith(@"\\", StringComparison.Ordinal) || resolved.StartsWith("//", StringComparison.Ordinal))
        {
            error = "Resolved settings path cannot target a UNC network share or device namespace.";
            return false;
        }

        if (Directory.Exists(resolved) || trimmed.EndsWith('\\') || trimmed.EndsWith('/'))
        {
            error = "Settings file path must target a .json file, not a directory.";
            return false;
        }

        if (!string.Equals(Path.GetExtension(resolved), ".json", StringComparison.OrdinalIgnoreCase))
        {
            error = "Settings file path must have a .json extension.";
            return false;
        }

        fullPath = resolved;
        return true;
    }

    public WorkCtlSettingsStore(string? explicitSettingsFilePath = null)
    {
        if (explicitSettingsFilePath is not null)
        {
            if (!TryValidateSettingsFilePath(explicitSettingsFilePath, out string validatedPath, out string? error))
                throw new ArgumentException(error ?? "Invalid settings file path.", nameof(explicitSettingsFilePath));
            SettingsFilePath = validatedPath;
            SettingsDirectory = Path.GetDirectoryName(SettingsFilePath) ?? Environment.CurrentDirectory;
        }
        else
        {
            string? envOverride = Environment.GetEnvironmentVariable(SettingsPathEnvVar);
            if (!string.IsNullOrWhiteSpace(envOverride))
            {
                if (!TryValidateSettingsFilePath(envOverride, out string validatedEnvPath, out string? envError))
                    throw new ArgumentException(envError ?? "Invalid WORKCTL_SETTINGS_PATH.", SettingsPathEnvVar);
                SettingsFilePath = validatedEnvPath;
                SettingsDirectory = Path.GetDirectoryName(SettingsFilePath) ?? Environment.CurrentDirectory;
            }
            else
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrWhiteSpace(localAppData))
                    localAppData = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                SettingsDirectory = Path.Combine(localAppData, "WorkCtl");
                SettingsFilePath = Path.Combine(SettingsDirectory, "settings.json");
            }
        }

        _mutexName = ComputeMutexName(SettingsFilePath);
    }

    public SettingsLoadResult Load()
    {
        return WithCrossProcessLock(
            () => LoadCore(),
            () => new SettingsLoadResult(
                WorkCtlSettings.CreateDefaults(),
                LoadedFromDisk: false,
                MigratedFromOlderSchema: false,
                RecoveredFromCorruption: false,
                QuarantinedCorruptPath: null,
                Warnings: ["Settings file is currently locked by another WorkCtl process. Retry shortly."],
                IsBusy: true));
    }

    private static bool HasRawShortcutDefaultsVersion(string rawJson)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(rawJson, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name.Equals("shortcutDefaultsVersion", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
        catch
        {
            return true;
        }
    }

    private SettingsLoadResult LoadCore()
    {
        var warnings = new List<string>();
        if (!File.Exists(SettingsFilePath))
            return new SettingsLoadResult(WorkCtlSettings.CreateDefaults(), false, false, false, null, warnings);

        try
        {
            string raw = File.ReadAllText(SettingsFilePath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(raw))
                return QuarantineAndFallback("Settings file was empty; preserved for recovery and loaded defaults.");

            bool rawHasShortcutDefaultsVersion = HasRawShortcutDefaultsVersion(raw);
            string normalizedRaw = NormalizeJsonForCaseInsensitiveLoad(raw, warnings);
            WorkCtlSettings? parsed = JsonSerializer.Deserialize<WorkCtlSettings>(normalizedRaw, SerializerOptions);
            if (parsed is null)
                return QuarantineAndFallback("Settings JSON deserialized to null; preserved for recovery and loaded defaults.");

            bool migrated = MigrateInPlace(parsed, warnings);
            NormalizeMissingSubsections(parsed, rawHasShortcutDefaultsVersion);

            if (parsed.UnknownFields is { Count: > 0 })
                warnings.Add($"Preserved {parsed.UnknownFields.Count} unrecognized setting field(s) for forward compatibility.");

            SettingsValidationResult val = WorkCtlSettingsValidator.Validate(parsed);
            if (!val.IsValid)
            {
                string summary = string.Join("; ", val.Errors.Take(4).Select(e => $"{e.Field}: {e.Message}"));
                return QuarantineAndFallback($"Settings file failed validation ({summary}); preserved for recovery and loaded safe defaults.");
            }

            return new SettingsLoadResult(parsed, true, migrated, false, null, warnings);
        }
        catch (JsonException jex)
        {
            return QuarantineAndFallback($"Malformed settings JSON ({jex.Message}); preserved for recovery and loaded safe defaults.");
        }
        catch (Exception ex)
        {
            warnings.Add($"Could not read settings file ({ex.Message}); loaded defaults without modifying disk.");
            return new SettingsLoadResult(WorkCtlSettings.CreateDefaults(), false, false, false, null, warnings);
        }
    }

    public SettingsSaveResult Save(
        WorkCtlSettings draft,
        long expectedRevision,
        bool forceOverwrite = false,
        long? expectedConflictRevision = null)
    {
        NormalizeMissingSubsections(draft);
        SettingsValidationResult validation = WorkCtlSettingsValidator.Validate(draft);
        if (!validation.IsValid)
            return new SettingsSaveResult(false, false, expectedRevision, null, validation.Errors, "Validation failed; no changes were written.");

        return WithCrossProcessLock(() =>
        {
            Directory.CreateDirectory(SettingsDirectory);

            long diskRevision = 0;
            bool targetExists = File.Exists(SettingsFilePath);
            if (targetExists)
            {
                diskRevision = TryReadDiskRevision();
                if (!forceOverwrite && expectedRevision > 0 && diskRevision > expectedRevision)
                {
                    return new SettingsSaveResult(
                        false,
                        ConflictDetected: true,
                        SavedRevision: diskRevision,
                        BackupPath: null,
                        ValidationErrors: [],
                        ErrorMessage: $"Another WorkCtl instance saved newer settings (disk revision {diskRevision} > loaded revision {expectedRevision}). Reload or confirm overwrite.");
                }

                if (forceOverwrite && expectedConflictRevision.HasValue && diskRevision != expectedConflictRevision.Value)
                {
                    return new SettingsSaveResult(
                        false,
                        ConflictDetected: true,
                        SavedRevision: diskRevision,
                        BackupPath: null,
                        ValidationErrors: [],
                        ErrorMessage: $"Disk settings advanced again while confirming overwrite (disk revision {diskRevision} != approved conflict revision {expectedConflictRevision.Value}). Review and re-confirm.",
                        StaleOverwriteApproval: true);
                }
            }

            WorkCtlSettings toWrite = draft.Clone();
            toWrite.SchemaVersion = WorkCtlSettings.CurrentSchemaVersion;
            toWrite.Revision = Math.Max(diskRevision, expectedRevision) + 1;

            string json = JsonSerializer.Serialize(toWrite, SerializerOptions);
            string tempPath = Path.Combine(SettingsDirectory, $"settings.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");

            try
            {
                using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                using (var sw = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
                {
                    sw.Write(json);
                    sw.Flush();
                    fs.Flush(flushToDisk: true);
                }

                string? backupUsed = null;
                if (targetExists)
                {
                    ReplaceWithBoundedRetry(tempPath, SettingsFilePath, BackupFilePath);
                    backupUsed = BackupFilePath;
                }
                else
                {
                    File.Move(tempPath, SettingsFilePath);
                }

                CleanupStaleTempFiles();
                draft.Revision = toWrite.Revision;
                return new SettingsSaveResult(true, false, toWrite.Revision, backupUsed, [], null);
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                return new SettingsSaveResult(false, false, expectedRevision, null, [], $"Atomic settings save failed: {ex.Message}");
            }
        },
        onTimeout: () => new SettingsSaveResult(
            Succeeded: false,
            ConflictDetected: false,
            SavedRevision: expectedRevision,
            BackupPath: null,
            ValidationErrors: [],
            ErrorMessage: "Settings file is currently busy in another WorkCtl process. Your pending changes were preserved — retry saving shortly.",
            IsBusy: true));
    }

    public SettingsSaveResult ExportSafeSettings(WorkCtlSettings settings, string destinationPath)
    {
        NormalizeMissingSubsections(settings);
        SettingsValidationResult val = WorkCtlSettingsValidator.Validate(settings);
        if (!val.IsValid)
            return new SettingsSaveResult(false, false, settings.Revision, null, val.Errors, "Cannot export invalid settings.");

        try
        {
            string fullDest = Path.GetFullPath(destinationPath);
            string? dir = Path.GetDirectoryName(fullDest);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(settings, SerializerOptions);
            File.WriteAllText(fullDest, json, new UTF8Encoding(false));
            return new SettingsSaveResult(true, false, settings.Revision, null, [], null);
        }
        catch (Exception ex)
        {
            return new SettingsSaveResult(false, false, settings.Revision, null, [], $"Export failed: {ex.Message}");
        }
    }

    public (WorkCtlSettings? Imported, IReadOnlyList<SettingsValidationError> Errors, IReadOnlyList<string> Warnings) ImportValidatedSettings(string sourcePath)
    {
        var warnings = new List<string>();
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return (null, [new SettingsValidationError("Import", "Import file does not exist.")], warnings);

        try
        {
            string raw = File.ReadAllText(sourcePath, Encoding.UTF8);
            bool rawHasShortcutDefaultsVersion = HasRawShortcutDefaultsVersion(raw);
            string normalizedRaw = NormalizeJsonForCaseInsensitiveLoad(raw, warnings);
            WorkCtlSettings? parsed = JsonSerializer.Deserialize<WorkCtlSettings>(normalizedRaw, SerializerOptions);
            if (parsed is null)
                return (null, [new SettingsValidationError("Import", "Import file did not contain a valid settings object.")], warnings);

            MigrateInPlace(parsed, warnings);
            NormalizeMissingSubsections(parsed, rawHasShortcutDefaultsVersion);

            SettingsValidationResult val = WorkCtlSettingsValidator.Validate(parsed);
            if (!val.IsValid)
                return (null, val.Errors, warnings);

            return (parsed, [], warnings);
        }
        catch (JsonException jex)
        {
            return (null, [new SettingsValidationError("Import", $"Malformed JSON in import file: {jex.Message}")], warnings);
        }
        catch (Exception ex)
        {
            return (null, [new SettingsValidationError("Import", $"Failed to read import file: {ex.Message}")], warnings);
        }
    }

    private SettingsLoadResult QuarantineAndFallback(string reason)
    {
        string? quarantinePath = null;
        try
        {
            Directory.CreateDirectory(SettingsDirectory);
            string stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss");
            quarantinePath = Path.Combine(SettingsDirectory, $"settings.corrupt.{stamp}.json");
            File.Copy(SettingsFilePath, quarantinePath, overwrite: true);
        }
        catch
        {
            quarantinePath = null;
        }

        return new SettingsLoadResult(
            WorkCtlSettings.CreateDefaults(),
            LoadedFromDisk: false,
            MigratedFromOlderSchema: false,
            RecoveredFromCorruption: true,
            QuarantinedCorruptPath: quarantinePath,
            Warnings: [reason]);
    }

    private long TryReadDiskRevision()
    {
        try
        {
            string raw = File.ReadAllText(SettingsFilePath, Encoding.UTF8);
            using JsonDocument doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Name.Equals("revision", StringComparison.OrdinalIgnoreCase) && prop.Value.TryGetInt64(out long r))
                        return r;
                }
            }
        }
        catch
        {
        }
        return 0;
    }

    private static bool MigrateInPlace(WorkCtlSettings settings, List<string> warnings)
    {
        if (settings.SchemaVersion == 0)
        {
            settings.SchemaVersion = WorkCtlSettings.CurrentSchemaVersion;
            warnings.Add("Migrated unversioned legacy settings (v0) to schema v1.");
            return true;
        }
        return false;
    }

    public static bool TryValidateLayoutName(string? rawName, out string normalized, out string? error)
    {
        normalized = (rawName ?? string.Empty).Trim();
        error = null;
        if (string.IsNullOrWhiteSpace(normalized))
        {
            error = "Layout name cannot be empty.";
            return false;
        }
        if (normalized.Length > WorkCtlNext.Workspaces.WorkspaceLayoutLimits.MaxLayoutNameLength)
        {
            error = $"Layout name cannot exceed {WorkCtlNext.Workspaces.WorkspaceLayoutLimits.MaxLayoutNameLength} characters.";
            return false;
        }
        if (normalized.Any(c => char.IsControl(c)))
        {
            error = "Layout name cannot contain control characters.";
            return false;
        }
        return true;
    }

    /// <summary>
    /// Atomically saves a named workspace layout into settings.json under the cross-process lock,
    /// preserving distinct named layouts saved by other WorkCtl windows and detecting same-name
    /// concurrent edits via per-layout revision concurrency (never bypassing based on SourceWindowId)
    /// without mutating RestoreWorkspaceLayoutOnStartup.
    /// </summary>
    public SettingsSaveResult SaveNamedLayout(
        string layoutName,
        WorkCtlNext.Workspaces.PersistedNamedLayout layout,
        long expectedRevision,
        bool overwriteSameNameConflict = false,
        long? expectedLayoutRevision = null,
        long? authorizedOverwriteRevision = null)
    {
        if (!TryValidateLayoutName(layoutName, out string cleanName, out string? nameError))
        {
            return new SettingsSaveResult(
                Succeeded: false,
                ConflictDetected: false,
                SavedRevision: expectedRevision,
                BackupPath: null,
                ValidationErrors: [new SettingsValidationError("Layout.Name", nameError!)],
                ErrorMessage: nameError);
        }

        return WithCrossProcessLock(() =>
        {
            if (!TryLoadUnsafeFromDisk(out WorkCtlSettings disk, out string? loadError))
            {
                return new SettingsSaveResult(
                    Succeeded: false,
                    ConflictDetected: false,
                    SavedRevision: expectedRevision,
                    BackupPath: null,
                    ValidationErrors: [],
                    ErrorMessage: $"Refusing to overwrite settings.json because existing settings could not be read safely: {loadError}");
            }

            long diskRev = disk.Revision;
            bool existsOnDisk = disk.Layout.NamedLayouts.TryGetValue(cleanName, out WorkCtlNext.Workspaces.PersistedNamedLayout? existing);
            // Backward-compatible migration: legacy revision-0 layouts on disk count as revision 1.
            long diskLayoutRev = existsOnDisk && existing is not null
                ? (existing.Revision > 0 ? existing.Revision : 1)
                : 0;

            bool isConflict;
            if (expectedLayoutRevision.HasValue)
            {
                bool authorizedExactOverwrite = overwriteSameNameConflict
                    && authorizedOverwriteRevision.HasValue
                    && authorizedOverwriteRevision.Value == diskLayoutRev;
                isConflict = existsOnDisk
                    && diskLayoutRev != expectedLayoutRevision.Value
                    && !authorizedExactOverwrite;
            }
            else
            {
                // Legacy callers passing only settings-level expectedRevision:
                // NEVER bypass conflict using SourceWindowId (cross-process IDs can collide or match).
                isConflict = existsOnDisk
                    && diskRev > expectedRevision
                    && !overwriteSameNameConflict;
            }

            if (isConflict)
            {
                return new SettingsSaveResult(
                    Succeeded: false,
                    ConflictDetected: true,
                    SavedRevision: diskRev,
                    BackupPath: null,
                    ValidationErrors: [],
                    ErrorMessage: expectedLayoutRevision.HasValue
                        ? $"Layout '{cleanName}' changed on disk (layout revision {diskLayoutRev}, expected {expectedLayoutRevision.Value}). Refresh, overwrite explicitly, or save under a different name."
                        : $"Layout '{cleanName}' was modified on disk (settings revision {diskRev} > {expectedRevision}, layout revision {diskLayoutRev}). Choose overwrite or save under a different name.",
                    SavedLayoutRevision: 0,
                    DiskLayoutRevision: diskLayoutRev);
            }

            if (!existsOnDisk
                && disk.Layout.NamedLayouts.Count >= WorkCtlNext.Workspaces.WorkspaceLayoutLimits.MaxNamedLayouts)
            {
                return new SettingsSaveResult(
                    Succeeded: false,
                    ConflictDetected: false,
                    SavedRevision: diskRev,
                    BackupPath: null,
                    ValidationErrors: [],
                    ErrorMessage: $"Maximum named layout limit ({WorkCtlNext.Workspaces.WorkspaceLayoutLimits.MaxNamedLayouts}) reached.",
                    SavedLayoutRevision: 0,
                    DiskLayoutRevision: diskLayoutRev);
            }

            long nextLayoutRev = diskLayoutRev + 1;
            layout.Name = cleanName;
            layout.Revision = nextLayoutRev;
            layout.UpdatedUtc = DateTimeOffset.UtcNow;
            disk.Layout.NamedLayouts[cleanName] = layout;

            // Preserve startup restore preference verbatim; never auto-enable on save
            SettingsSaveResult saved = SaveUnlocked(disk, expectedRevision: diskRev, forceOverwrite: true);
            return saved with
            {
                SavedLayoutRevision = saved.Succeeded ? nextLayoutRev : 0,
                DiskLayoutRevision = saved.Succeeded ? nextLayoutRev : diskLayoutRev
            };
        },
        onTimeout: () => new SettingsSaveResult(
            Succeeded: false,
            ConflictDetected: false,
            SavedRevision: expectedRevision,
            BackupPath: null,
            ValidationErrors: [],
            ErrorMessage: "Settings file is currently busy in another WorkCtl process. Retry saving the layout shortly.",
            SavedLayoutRevision: 0,
            DiskLayoutRevision: expectedLayoutRevision ?? 0,
            IsBusy: true));
    }

    private bool TryLoadUnsafeFromDisk(out WorkCtlSettings settings, out string? error)
    {
        error = null;
        if (!File.Exists(SettingsFilePath))
        {
            settings = WorkCtlSettings.CreateDefaults();
            return true;
        }
        try
        {
            string raw = File.ReadAllText(SettingsFilePath, Encoding.UTF8);
            bool rawHasShortcutDefaultsVersion = HasRawShortcutDefaultsVersion(raw);
            WorkCtlSettings? parsed = JsonSerializer.Deserialize<WorkCtlSettings>(raw, SerializerOptions);
            if (parsed is not null)
            {
                MigrateInPlace(parsed, new List<string>());
                NormalizeMissingSubsections(parsed, rawHasShortcutDefaultsVersion);
                settings = parsed;
                return true;
            }
            error = "settings.json deserialized to null.";
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        settings = WorkCtlSettings.CreateDefaults();
        return false;
    }

    private SettingsSaveResult SaveUnlocked(WorkCtlSettings settings, long expectedRevision, bool forceOverwrite)
    {
        NormalizeMissingSubsections(settings);
        SettingsValidationResult validation = WorkCtlSettingsValidator.Validate(settings);
        if (!validation.IsValid)
        {
            return new SettingsSaveResult(
                Succeeded: false,
                ConflictDetected: false,
                SavedRevision: settings.Revision,
                BackupPath: null,
                ValidationErrors: validation.Errors,
                ErrorMessage: "Settings validation failed.");
        }

        Directory.CreateDirectory(SettingsDirectory);
        CleanupStaleTempFiles();

        long diskRevision = File.Exists(SettingsFilePath) ? TryReadDiskRevision() : 0;
        if (!forceOverwrite && expectedRevision >= 0 && diskRevision > expectedRevision)
        {
            return new SettingsSaveResult(
                Succeeded: false,
                ConflictDetected: true,
                SavedRevision: diskRevision,
                BackupPath: null,
                ValidationErrors: [],
                ErrorMessage: $"Settings were modified externally (disk revision {diskRevision} > expected {expectedRevision}).");
        }

        settings.Revision = Math.Max(diskRevision, settings.Revision) + 1;

        string json = JsonSerializer.Serialize(settings, SerializerOptions);
        string tempPath = Path.Combine(SettingsDirectory, $"settings.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
        string backupPath = BackupFilePath;

        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(fs, new UTF8Encoding(false)))
            {
                writer.Write(json);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }

            if (File.Exists(SettingsFilePath))
                ReplaceWithBoundedRetry(tempPath, SettingsFilePath, backupPath);
            else
                File.Move(tempPath, SettingsFilePath);

            return new SettingsSaveResult(
                Succeeded: true,
                ConflictDetected: false,
                SavedRevision: settings.Revision,
                BackupPath: File.Exists(backupPath) ? backupPath : null,
                ValidationErrors: [],
                ErrorMessage: null);
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            return new SettingsSaveResult(
                Succeeded: false,
                ConflictDetected: false,
                SavedRevision: diskRevision,
                BackupPath: null,
                ValidationErrors: [],
                ErrorMessage: $"Failed to write settings atomically: {ex.Message}");
        }
    }

    private static void NormalizeMissingSubsections(WorkCtlSettings settings, bool rawHasShortcutDefaultsVersion = true)
    {
        settings.Startup ??= new StartupSettings();
        settings.Appearance ??= new AppearanceSettings();
        settings.Terminal ??= new TerminalSettings();
        settings.Modules ??= new ModulesSettings();
        settings.Assistant ??= new AssistantSettings();
        settings.Learning ??= new LearningSettings();
        settings.Performance ??= new PerformanceSettings();
        settings.Agent ??= new AgentSettings();
        settings.Workspace ??= new WorkspaceIntelligenceSettings();
        settings.Observability ??= new ObservabilitySettings();
        settings.Layout ??= new WorkspaceLayoutSettings();
        settings.Layout.SavedWorkspaces ??= [];
        settings.Layout.NamedLayouts = settings.Layout.NamedLayouts is null
            ? new Dictionary<string, WorkCtlNext.Workspaces.PersistedNamedLayout>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, WorkCtlNext.Workspaces.PersistedNamedLayout>(settings.Layout.NamedLayouts, StringComparer.OrdinalIgnoreCase);

        // Backward-compatible migration: carry forward legacy RestoreLayoutOnStartup and SavedWorkspaces without discarding them
        if (settings.Layout.RestoreLayoutOnStartup && !settings.Layout.RestoreWorkspaceLayoutOnStartup)
            settings.Layout.RestoreWorkspaceLayoutOnStartup = true;

        if (settings.Layout.SavedWorkspaces.Count > 0 && settings.Layout.NamedLayouts.Count == 0)
        {
            settings.Layout.NamedLayouts["Default"] = new WorkCtlNext.Workspaces.PersistedNamedLayout
            {
                Name = "Default",
                Workspaces = [.. settings.Layout.SavedWorkspaces],
                ActiveWorkspaceIndex = Math.Clamp(settings.Layout.ActiveWorkspaceIndex, 0, Math.Max(0, settings.Layout.SavedWorkspaces.Count - 1)),
                UpdatedUtc = DateTimeOffset.UtcNow
            };
            if (settings.Layout.RestoreWorkspaceLayoutOnStartup && string.IsNullOrWhiteSpace(settings.Layout.StartupWorkspaceLayoutName))
                settings.Layout.StartupWorkspaceLayoutName = "Default";
        }

        settings.Shortcuts ??= ShortcutRegistry.CreateDefaultBindings();
        settings.ShortcutOverrides ??= [];
        settings.LiveControl ??= new();
        settings.Terminal.ForegroundInputRoutingMode = string.IsNullOrWhiteSpace(settings.Terminal.ForegroundInputRoutingMode)
            ? "Auto"
            : settings.Terminal.ForegroundInputRoutingMode;

        // Backward-compatible shortcut defaults loading:
        // If loading a legacy R4 settings file (ShortcutDefaultsVersion < 5, raw JSON omitted shortcutDefaultsVersion,
        // or R4 chords/missing R5 actions indicate a pre-R5 profile), preserve all existing bindings without
        // forcing a conflicting R5 default for newly added actions (e.g., terminal.select_all).
        bool hasAnyLegacyR4Chord = ShortcutRegistry.LegacyR4Defaults.Any(kv =>
            settings.Shortcuts.TryGetValue(kv.Key, out string? existingVal)
            && !string.IsNullOrWhiteSpace(existingVal)
            && string.Equals(ShortcutRegistry.NormalizeChord(existingVal), ShortcutRegistry.NormalizeChord(kv.Value), StringComparison.OrdinalIgnoreCase));

        bool looksLikeLegacyR4 = settings.ShortcutDefaultsVersion < ShortcutRegistry.CurrentDefaultsVersion
            || !rawHasShortcutDefaultsVersion
            || (hasAnyLegacyR4Chord && !settings.Shortcuts.ContainsKey("terminal.select_all"));

        if (looksLikeLegacyR4 && settings.ShortcutDefaultsVersion >= ShortcutRegistry.CurrentDefaultsVersion)
        {
            settings.ShortcutDefaultsVersion = 4;
        }

        var existingUsed = new HashSet<(ShortcutScope Scope, string Chord)>();
        foreach (ShortcutActionDescriptor action in ShortcutRegistry.Actions)
        {
            if (settings.Shortcuts.TryGetValue(action.ActionId, out string? existing) && !string.IsNullOrWhiteSpace(existing))
                existingUsed.Add((action.Scope, ShortcutRegistry.NormalizeChord(existing)));
        }

        foreach (ShortcutActionDescriptor action in ShortcutRegistry.Actions)
        {
            if (!settings.Shortcuts.ContainsKey(action.ActionId))
            {
                string defChord = ShortcutRegistry.NormalizeChord(action.DefaultChord);
                bool collidesWithExisting = !string.IsNullOrEmpty(defChord) && ShortcutRegistry.Actions.Any(other =>
                    settings.Shortcuts.TryGetValue(other.ActionId, out string? otherVal)
                    && !string.IsNullOrWhiteSpace(otherVal)
                    && ShortcutRegistry.ScopesOverlap(other.Scope, action.Scope)
                    && string.Equals(ShortcutRegistry.NormalizeChord(otherVal), defChord, StringComparison.OrdinalIgnoreCase));

                settings.Shortcuts[action.ActionId] = collidesWithExisting ? string.Empty : action.DefaultChord;
            }
        }

        if (settings.Modules.VisibleCategories is null || settings.Modules.VisibleCategories.Count == 0)
            settings.Modules.VisibleCategories = [.. ModulesSettings.AllCategories];
    }

    private static void ReplaceWithBoundedRetry(string tempPath, string targetPath, string backupPath)
    {
        const int maxAttempts = 3;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                File.Replace(tempPath, targetPath, backupPath, ignoreMetadataErrors: true);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < maxAttempts)
            {
                Thread.Sleep(30 * attempt);
            }
        }
    }

    private void CleanupStaleTempFiles()
    {
        try
        {
            DateTime cutoff = DateTime.UtcNow.AddMinutes(-5);
            foreach (string tmp in Directory.EnumerateFiles(SettingsDirectory, "settings.*.tmp"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(tmp) < cutoff)
                        File.Delete(tmp);
                }
                catch { }
            }
        }
        catch { }
    }

    private T WithCrossProcessLock<T>(Func<T> action, Func<T> onTimeout)
    {
        using var mutex = new Mutex(initiallyOwned: false, _mutexName);
        bool acquired = false;
        try
        {
            TimeSpan timeout = LockTimeout > TimeSpan.Zero ? LockTimeout : TimeSpan.FromMilliseconds(50);
            try
            {
                acquired = mutex.WaitOne(timeout);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
                return onTimeout();

            return action();
        }
        finally
        {
            if (acquired)
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
        }
    }
}
