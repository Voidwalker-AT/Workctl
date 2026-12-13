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
    IReadOnlyList<string> Warnings);

public sealed record SettingsSaveResult(
    bool Succeeded,
    bool ConflictDetected,
    long SavedRevision,
    string? BackupPath,
    IReadOnlyList<SettingsValidationError> ValidationErrors,
    string? ErrorMessage);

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
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public string SettingsFilePath { get; }
    public string SettingsDirectory { get; }
    public string BackupFilePath => SettingsFilePath + ".bak";
    private readonly string _mutexName;

    public const string SettingsPathEnvVar = "WORKCTL_SETTINGS_PATH";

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

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(SettingsFilePath.ToLowerInvariant()));
        _mutexName = @"Local\WorkCtlSettings_" + Convert.ToHexString(hash)[..16];
    }

    public SettingsLoadResult Load()
    {
        return WithCrossProcessLock(() => LoadCore());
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

            WorkCtlSettings? parsed = JsonSerializer.Deserialize<WorkCtlSettings>(raw, SerializerOptions);
            if (parsed is null)
                return QuarantineAndFallback("Settings JSON deserialized to null; preserved for recovery and loaded defaults.");

            bool migrated = MigrateInPlace(parsed, warnings);
            NormalizeMissingSubsections(parsed);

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

    public SettingsSaveResult Save(WorkCtlSettings draft, long expectedRevision, bool forceOverwrite = false)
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
        });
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
            WorkCtlSettings? parsed = JsonSerializer.Deserialize<WorkCtlSettings>(raw, SerializerOptions);
            if (parsed is null)
                return (null, [new SettingsValidationError("Import", "Import file did not contain a valid settings object.")], warnings);

            MigrateInPlace(parsed, warnings);
            NormalizeMissingSubsections(parsed);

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
            if (doc.RootElement.TryGetProperty("revision", out JsonElement rev) && rev.TryGetInt64(out long r))
                return r;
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

    private static void NormalizeMissingSubsections(WorkCtlSettings settings)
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

        settings.Shortcuts ??= ShortcutRegistry.CreateDefaultBindings();
        foreach (ShortcutActionDescriptor action in ShortcutRegistry.Actions)
        {
            if (!settings.Shortcuts.ContainsKey(action.ActionId))
                settings.Shortcuts[action.ActionId] = action.DefaultChord;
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

    private T WithCrossProcessLock<T>(Func<T> action)
    {
        using var mutex = new Mutex(initiallyOwned: false, _mutexName);
        bool acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(TimeSpan.FromSeconds(5));
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }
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
