using System.Buffers.Binary;
using System.Text;

namespace WorkCtlNext.Workspaces;

public enum PreviewLifecycleState
{
    Requested,
    Validating,
    Loading,
    Rendered,
    Failed,
    Cancelled
}

public enum PreviewKind
{
    Unsupported,
    BlockedActiveContent,
    RasterImage,
    PlainText,
    Markdown,
    Json,
    Csv
}

public sealed record VisualPreviewResult(
    bool Succeeded,
    bool IsStale,
    PreviewKind Kind,
    string FilePath,
    long FileSizeBytes,
    int? ImageWidthPx,
    int? ImageHeightPx,
    string? TextContent,
    bool Truncated,
    string? ErrorMessage = null,
    byte[]? ImageBytes = null);

/// <summary>
/// Bounded, read-only Visual Preview loader for raster images (PNG/JPEG/BMP/GIF) and
/// safe text formats (TXT/MD/JSON/CSV). Explicitly blocks active web/script formats
/// (HTML/SVG/JS) to prevent embedded script execution or remote resource loading,
/// enforces file-size and image-dimension limits, and rejects stale asynchronous requests.
/// </summary>
public sealed class VisualPreviewService
{
    public const long MaxImageBytes = 5 * 1024 * 1024; // 5 MB
    public const long MaxTextBytes = 512 * 1024;       // 512 KB
    public const int MaxImageDimensionPx = 8192;
    public const long MaxDecodedPixels = 25_000_000L;  // 25 MP cap to prevent decompression bombs
    public const long MaxEstimatedDecodedBytes = 100L * 1024 * 1024; // 100 MB RGBA cap
    public const int MaxTextPreviewChars = 64 * 1024;

    /// <summary>
    /// Classifies a file-based preview target into StaticDocument, SourceArtifact, or VerificationEvidence
    /// (Phase 4B Stage B3). Service endpoints use ContextualServicePreviewBuilder.
    /// </summary>
    public static Intelligence.PreviewTargetKind ClassifyFileTargetKind(string? filePath, string? runId = null)
    {
        if (!string.IsNullOrWhiteSpace(runId))
            return Intelligence.PreviewTargetKind.VerificationEvidence;

        string path = filePath ?? string.Empty;
        string lower = path.ToLowerInvariant();
        if (lower.Contains(".trx") || lower.Contains("utavo") || lower.Contains("verification") ||
            lower.Contains("evidence") || lower.EndsWith(".log", StringComparison.Ordinal))
        {
            return Intelligence.PreviewTargetKind.VerificationEvidence;
        }

        string ext = Path.GetExtension(lower);
        if (ext is ".cs" or ".ts" or ".tsx" or ".js" or ".jsx" or ".py" or ".rs" or ".go" or ".java" or ".json" or ".toml" or ".yaml" or ".yml" or ".xml" or ".xaml")
            return Intelligence.PreviewTargetKind.SourceArtifact;

        return Intelligence.PreviewTargetKind.StaticDocument;
    }

    private static readonly HashSet<string> WindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly string[] SensitiveFileFragments =
    [
        ".env", "secret", "credential", "password", "apikey", "api_key", "token", "private_key", "id_rsa", "vault"
    ];

    private static readonly HashSet<string> BlockedActiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".html", ".htm", ".svg", ".svgz", ".xhtml", ".js", ".mjs", ".ps1", ".bat", ".cmd", ".exe", ".dll"
    };

    private static readonly HashSet<string> RasterImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif"
    };

    private long _latestRequestSeq;

    public long BeginRequest() => Interlocked.Increment(ref _latestRequestSeq);

    /// <summary>
    /// Fast, zero-content-read synchronous preflight validation for UI thread responsiveness.
    /// Rejects UNC/device paths, sensitive filenames, missing files, reparse points, blocked active
    /// extensions, unsupported formats, and oversized/empty files without reading file bytes.
    /// Actual file read, header dimension validation, and decoding always execute asynchronously off the UI thread.
    /// </summary>
    public static VisualPreviewResult PreflightValidate(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return new VisualPreviewResult(false, false, PreviewKind.Unsupported, string.Empty, 0, null, null, null, false, "File path is empty.");

        string trimmed = filePath.Trim();
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
            return new VisualPreviewResult(false, false, PreviewKind.BlockedActiveContent, trimmed, 0, null, null, null, false, "UNC network paths and Windows device namespace paths are blocked in Visual Preview.");

        string rawName = Path.GetFileNameWithoutExtension(trimmed);
        if (WindowsDeviceNames.Contains(rawName))
            return new VisualPreviewResult(false, false, PreviewKind.BlockedActiveContent, trimmed, 0, null, null, null, false, "Windows reserved device names are blocked in Visual Preview.");

        string fullPath;
        try { fullPath = Path.GetFullPath(trimmed); }
        catch (Exception ex)
        {
            return new VisualPreviewResult(false, false, PreviewKind.Unsupported, trimmed, 0, null, null, null, false, $"Invalid preview path: {ex.GetType().Name}");
        }

        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal) || fullPath.StartsWith("//", StringComparison.Ordinal))
            return new VisualPreviewResult(false, false, PreviewKind.BlockedActiveContent, fullPath, 0, null, null, null, false, "Resolved UNC/device path is blocked in Visual Preview.");

        string fileName = Path.GetFileName(fullPath);
        if (SensitiveFileFragments.Any(f => fileName.Contains(f, StringComparison.OrdinalIgnoreCase)))
            return new VisualPreviewResult(false, false, PreviewKind.BlockedActiveContent, fullPath, 0, null, null, null, false, "Sensitive or secret-bearing files are blocked in Visual Preview.");

        if (!File.Exists(fullPath))
            return new VisualPreviewResult(false, false, PreviewKind.Unsupported, fullPath, 0, null, null, null, false, "File not found.");

        var fi = new FileInfo(fullPath);
        if ((fi.Attributes & FileAttributes.ReparsePoint) != 0 || fi.LinkTarget is not null)
            return new VisualPreviewResult(false, false, PreviewKind.BlockedActiveContent, fullPath, 0, null, null, null, false, "Symbolic links, junctions, and reparse points are blocked in Visual Preview.");

        string ext = Path.GetExtension(fullPath);
        if (BlockedActiveExtensions.Contains(ext))
            return new VisualPreviewResult(false, false, PreviewKind.BlockedActiveContent, fullPath, 0, null, null, null, false,
                $"Format '{ext}' is blocked in Visual Preview as potentially active content (no script execution or remote resource loading).");

        if (RasterImageExtensions.Contains(ext))
        {
            if (fi.Length == 0)
                return new VisualPreviewResult(false, false, PreviewKind.RasterImage, fullPath, 0, null, null, null, false, "Image file is empty or corrupted.");
            if (fi.Length > MaxImageBytes)
                return new VisualPreviewResult(false, false, PreviewKind.RasterImage, fullPath, fi.Length, null, null, null, false, $"Image exceeds maximum preview size ({MaxImageBytes / (1024 * 1024)} MB).");
            return new VisualPreviewResult(true, false, PreviewKind.RasterImage, fullPath, fi.Length, null, null, null, false);
        }

        PreviewKind kind = ext.ToLowerInvariant() switch
        {
            ".txt" or ".log" => PreviewKind.PlainText,
            ".md" or ".markdown" => PreviewKind.Markdown,
            ".json" or ".jsonl" => PreviewKind.Json,
            ".csv" => PreviewKind.Csv,
            _ => PreviewKind.Unsupported
        };

        if (kind == PreviewKind.Unsupported)
            return new VisualPreviewResult(false, false, PreviewKind.Unsupported, fullPath, fi.Length, null, null, null, false, $"Unsupported preview format '{ext}'.");

        if (fi.Length > MaxTextBytes)
            return new VisualPreviewResult(false, false, kind, fullPath, fi.Length, null, null, null, false, $"Text file exceeds maximum preview size ({MaxTextBytes / 1024} KB).");

        return new VisualPreviewResult(true, false, kind, fullPath, fi.Length, null, null, null, false);
    }

    public VisualPreviewResult LoadPreview(string filePath, long requestSeq, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (requestSeq < Volatile.Read(ref _latestRequestSeq))
        {
            return new VisualPreviewResult(false, IsStale: true, PreviewKind.Unsupported, filePath, 0, null, null, null, false, "Stale preview request superseded by a newer selection.");
        }

        if (string.IsNullOrWhiteSpace(filePath))
        {
            return new VisualPreviewResult(false, false, PreviewKind.Unsupported, string.Empty, 0, null, null, null, false, "File path is empty.");
        }

        string trimmed = filePath.Trim();
        // Reject UNC network paths (\\server\share, //server/share) and Windows device namespace paths (\\.\, \\?\)
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return new VisualPreviewResult(false, false, PreviewKind.BlockedActiveContent, trimmed, 0, null, null, null, false, "UNC network paths and Windows device namespace paths are blocked in Visual Preview.");
        }

        string rawName = Path.GetFileNameWithoutExtension(trimmed);
        if (WindowsDeviceNames.Contains(rawName))
        {
            return new VisualPreviewResult(false, false, PreviewKind.BlockedActiveContent, trimmed, 0, null, null, null, false, "Windows reserved device names are blocked in Visual Preview.");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(trimmed);
        }
        catch (Exception ex)
        {
            return new VisualPreviewResult(false, false, PreviewKind.Unsupported, trimmed, 0, null, null, null, false, $"Invalid preview path: {ex.GetType().Name}");
        }

        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal) || fullPath.StartsWith("//", StringComparison.Ordinal))
        {
            return new VisualPreviewResult(false, false, PreviewKind.BlockedActiveContent, fullPath, 0, null, null, null, false, "Resolved UNC/device path is blocked in Visual Preview.");
        }

        string fileName = Path.GetFileName(fullPath);
        if (SensitiveFileFragments.Any(f => fileName.Contains(f, StringComparison.OrdinalIgnoreCase)))
        {
            return new VisualPreviewResult(false, false, PreviewKind.BlockedActiveContent, fullPath, 0, null, null, null, false, "Sensitive or secret-bearing files are blocked in Visual Preview.");
        }

        if (!File.Exists(fullPath))
        {
            return new VisualPreviewResult(false, false, PreviewKind.Unsupported, fullPath, 0, null, null, null, false, "File not found.");
        }

        var fi = new FileInfo(fullPath);
        if ((fi.Attributes & FileAttributes.ReparsePoint) != 0 || fi.LinkTarget is not null)
        {
            return new VisualPreviewResult(false, false, PreviewKind.BlockedActiveContent, fullPath, 0, null, null, null, false, "Symbolic links, junctions, and reparse points are blocked in Visual Preview.");
        }

        string ext = Path.GetExtension(fullPath);

        if (BlockedActiveExtensions.Contains(ext))
        {
            return new VisualPreviewResult(
                false,
                false,
                PreviewKind.BlockedActiveContent,
                fullPath,
                0,
                null,
                null,
                null,
                false,
                $"Format '{ext}' is blocked in Visual Preview as potentially active content (no script execution or remote resource loading).");
        }

        if (RasterImageExtensions.Contains(ext))
        {
            if (fi.Length == 0)
                return new VisualPreviewResult(false, false, PreviewKind.RasterImage, fullPath, 0, null, null, null, false, "Image file is empty or corrupted.");
            if (fi.Length > MaxImageBytes)
                return new VisualPreviewResult(false, false, PreviewKind.RasterImage, fullPath, fi.Length, null, null, null, false, $"Image exceeds maximum preview size ({MaxImageBytes / (1024 * 1024)} MB).");

            cancellationToken.ThrowIfCancellationRequested();
            // Single-read invariant: read bytes ONCE and validate header dimensions from the exact same byte buffer.
            byte[] imageBytes = File.ReadAllBytes(fullPath);
            if (imageBytes.Length == 0)
                return new VisualPreviewResult(false, false, PreviewKind.RasterImage, fullPath, 0, null, null, null, false, "Image file is empty or corrupted.");
            if (imageBytes.Length > MaxImageBytes)
                return new VisualPreviewResult(false, false, PreviewKind.RasterImage, fullPath, imageBytes.Length, null, null, null, false, "Image size changed outside safe preview limits during load.");

            if (!TryReadImageDimensionsFromBytes(imageBytes, ext, out int w, out int h, out string? imgErr))
                return new VisualPreviewResult(false, false, PreviewKind.RasterImage, fullPath, imageBytes.Length, null, null, null, false, imgErr ?? "Invalid or corrupted image header.");

            if (w <= 0 || h <= 0 || w > MaxImageDimensionPx || h > MaxImageDimensionPx)
                return new VisualPreviewResult(false, false, PreviewKind.RasterImage, fullPath, imageBytes.Length, w, h, null, false, $"Image dimensions ({w}x{h}) exceed safe preview limit ({MaxImageDimensionPx}px).");

            // Overflow-safe long pixel count and RGBA memory budget check
            long totalPixels = (long)w * (long)h;
            long estimatedRgbaBytes = totalPixels * 4L;
            if (totalPixels > MaxDecodedPixels || estimatedRgbaBytes > MaxEstimatedDecodedBytes)
                return new VisualPreviewResult(false, false, PreviewKind.RasterImage, fullPath, imageBytes.Length, w, h, null, false, $"Image decoded pixel count ({totalPixels:N0} px, ~{estimatedRgbaBytes / (1024 * 1024)} MB RGBA) exceeds safe preview budget ({MaxDecodedPixels:N0} px).");

            return new VisualPreviewResult(true, false, PreviewKind.RasterImage, fullPath, imageBytes.Length, w, h, null, false, null, imageBytes);
        }

        PreviewKind kind = ext.ToLowerInvariant() switch
        {
            ".txt" or ".log" => PreviewKind.PlainText,
            ".md" or ".markdown" => PreviewKind.Markdown,
            ".json" or ".jsonl" => PreviewKind.Json,
            ".csv" => PreviewKind.Csv,
            _ => PreviewKind.Unsupported
        };

        if (kind == PreviewKind.Unsupported)
        {
            return new VisualPreviewResult(false, false, PreviewKind.Unsupported, fullPath, fi.Length, null, null, null, false, $"Unsupported preview format '{ext}'.");
        }

        if (fi.Length > MaxTextBytes)
        {
            return new VisualPreviewResult(false, false, kind, fullPath, fi.Length, null, null, null, false, $"Text file exceeds maximum preview size ({MaxTextBytes / 1024} KB).");
        }

        cancellationToken.ThrowIfCancellationRequested();
        string text = File.ReadAllText(fullPath, Encoding.UTF8);
        bool truncated = text.Length > MaxTextPreviewChars;
        if (truncated)
            text = text[..MaxTextPreviewChars];

        return new VisualPreviewResult(true, false, kind, fullPath, fi.Length, null, null, text, truncated);
    }

    private static bool TryReadImageDimensionsFromBytes(ReadOnlySpan<byte> data, string ext, out int width, out int height, out string? error)
    {
        width = 0;
        height = 0;
        error = null;
        try
        {
            int read = data.Length;
            if (ext.Equals(".png", StringComparison.OrdinalIgnoreCase))
            {
                if (read < 24 || data[0] != 0x89 || data[1] != 0x50 || data[2] != 0x4E || data[3] != 0x47)
                {
                    error = "Corrupted PNG signature.";
                    return false;
                }
                width = BinaryPrimitives.ReadInt32BigEndian(data.Slice(16, 4));
                height = BinaryPrimitives.ReadInt32BigEndian(data.Slice(20, 4));
                return true;
            }
            if (ext.Equals(".gif", StringComparison.OrdinalIgnoreCase))
            {
                if (read < 10 || data[0] != (byte)'G' || data[1] != (byte)'I' || data[2] != (byte)'F')
                {
                    error = "Corrupted GIF signature.";
                    return false;
                }
                width = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(6, 2));
                height = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(8, 2));
                return true;
            }
            if (ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase))
            {
                if (read < 26 || data[0] != (byte)'B' || data[1] != (byte)'M')
                {
                    error = "Corrupted BMP signature.";
                    return false;
                }
                width = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(18, 4));
                height = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(data.Slice(22, 4)));
                return true;
            }
            if (ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
            {
                if (read < 2 || data[0] != 0xFF || data[1] != 0xD8)
                {
                    error = "Corrupted JPEG signature.";
                    return false;
                }
                // Minimal valid JPEG SOF scan on the exact in-memory buffer
                int pos = 2;
                while (pos < data.Length)
                {
                    if (data[pos] != 0xFF) break;
                    pos++;
                    while (pos < data.Length && data[pos] == 0xFF) pos++;
                    if (pos >= data.Length) break;
                    byte marker = data[pos++];
                    if (marker is 0xC0 or 0xC1 or 0xC2)
                    {
                        if (pos + 7 <= data.Length)
                        {
                            height = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 3, 2));
                            width = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 5, 2));
                            return true;
                        }
                        break;
                    }
                    if (pos + 2 > data.Length) break;
                    int segLen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
                    if (segLen < 2) break;
                    pos += segLen;
                }
                error = "JPEG SOF dimension marker not found.";
                return false;
            }
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}


public sealed record EvidencePreviewBinding(
    string? ProjectId,
    string? ProjectRoot,
    string? ConsolidatedRunId,
    string? L4RunId,
    long ContextGeneration,
    string? EvidencePath);

public sealed record EvidencePreviewResolution(
    bool Available,
    string DisplayStatus,
    EvidencePreviewBinding Binding,
    string? ResolvedPath,
    string? RejectionReason);

public static class EvidencePreviewOwnership
{
    public static EvidencePreviewResolution ResolveForDisplay(
        EvidencePreviewBinding binding, string? activeProjectId, long activeContextGeneration,
        bool originatedFromAi = false, string? activeProjectRoot = null)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (string.IsNullOrWhiteSpace(binding.ProjectId) || string.IsNullOrWhiteSpace(activeProjectId))
            return new(false, "Evidence unavailable", binding, null, "MissingProjectIdentity");
        if (!string.Equals(binding.ProjectId, activeProjectId, StringComparison.OrdinalIgnoreCase))
            return new(false, "Evidence unavailable", binding, null, $"ProjectOwnershipMismatch:{binding.ProjectId}!={activeProjectId}");
        if (!string.IsNullOrWhiteSpace(activeProjectRoot) && !string.IsNullOrWhiteSpace(binding.ProjectRoot))
        {
            try
            {
                string na = Path.GetFullPath(activeProjectRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string nb = Path.GetFullPath(binding.ProjectRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!string.Equals(na, nb, StringComparison.OrdinalIgnoreCase))
                    return new(false, "Evidence unavailable", binding, null, "ProjectRootMismatch");
            }
            catch { return new(false, "Evidence unavailable", binding, null, "InvalidProjectRoot"); }
        }
        if (binding.ContextGeneration <= 0 || activeContextGeneration <= 0 || binding.ContextGeneration != activeContextGeneration)
            return new(false, "Evidence unavailable", binding, null, $"StaleOrMissingContextGeneration:{binding.ContextGeneration}!={activeContextGeneration}");
        if (string.IsNullOrWhiteSpace(binding.ConsolidatedRunId) || string.IsNullOrWhiteSpace(binding.L4RunId))
            return new(false, "Evidence unavailable", binding, null, "MissingRunOrL4Identity");
        if (string.IsNullOrWhiteSpace(binding.EvidencePath))
            return new(false, "Evidence unavailable", binding, null, "EvidencePathMissing");
        if (WorkCtlNext.Assistant.WorkstationContextBuilder.IsSensitiveFilePath(binding.EvidencePath))
            return new(false, "Evidence unavailable", binding, null, "SensitiveEvidencePathBlocked");
        string fullEvidencePath;
        try { fullEvidencePath = Path.GetFullPath(binding.EvidencePath); }
        catch { return new(false, "Evidence unavailable", binding, null, "InvalidEvidencePath"); }
        if (!fullEvidencePath.Contains(binding.L4RunId, StringComparison.OrdinalIgnoreCase) &&
            !fullEvidencePath.Contains(binding.ConsolidatedRunId, StringComparison.OrdinalIgnoreCase))
            return new(false, "Evidence unavailable", binding, null, "EvidenceRunMembershipUnproven");
        if (!File.Exists(fullEvidencePath) && !Directory.Exists(fullEvidencePath))
            return new(false, "Evidence unavailable", binding, null, "EvidenceNotFoundOnDisk");
        return new(true, "Evidence loaded", binding, fullEvidencePath, null);
    }
}
