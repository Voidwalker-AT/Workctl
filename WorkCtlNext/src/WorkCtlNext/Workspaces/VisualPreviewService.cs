using System.Buffers.Binary;
using System.Text;

namespace WorkCtlNext.Workspaces;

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

            if (!TryReadImageDimensions(fullPath, ext, out int w, out int h, out string? imgErr))
                return new VisualPreviewResult(false, false, PreviewKind.RasterImage, fullPath, fi.Length, null, null, null, false, imgErr ?? "Invalid or corrupted image header.");

            if (w <= 0 || h <= 0 || w > MaxImageDimensionPx || h > MaxImageDimensionPx)
                return new VisualPreviewResult(false, false, PreviewKind.RasterImage, fullPath, fi.Length, w, h, null, false, $"Image dimensions ({w}x{h}) exceed safe preview limit ({MaxImageDimensionPx}px).");

            // Overflow-safe long pixel count and RGBA memory budget check
            long totalPixels = (long)w * (long)h;
            long estimatedRgbaBytes = totalPixels * 4L;
            if (totalPixels > MaxDecodedPixels || estimatedRgbaBytes > MaxEstimatedDecodedBytes)
                return new VisualPreviewResult(false, false, PreviewKind.RasterImage, fullPath, fi.Length, w, h, null, false, $"Image decoded pixel count ({totalPixels:N0} px, ~{estimatedRgbaBytes / (1024 * 1024)} MB RGBA) exceeds safe preview budget ({MaxDecodedPixels:N0} px).");

            cancellationToken.ThrowIfCancellationRequested();
            byte[] imageBytes = File.ReadAllBytes(fullPath);
            if (imageBytes.Length == 0 || imageBytes.Length > MaxImageBytes)
                return new VisualPreviewResult(false, false, PreviewKind.RasterImage, fullPath, imageBytes.Length, w, h, null, false, "Image size changed outside safe preview limits during load.");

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

    private static bool TryReadImageDimensions(string path, string ext, out int width, out int height, out string? error)
    {
        width = 0;
        height = 0;
        error = null;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            byte[] header = new byte[32];
            int read = fs.Read(header, 0, header.Length);
            if (ext.Equals(".png", StringComparison.OrdinalIgnoreCase))
            {
                if (read < 24 || header[0] != 0x89 || header[1] != 0x50 || header[2] != 0x4E || header[3] != 0x47)
                {
                    error = "Corrupted PNG signature.";
                    return false;
                }
                width = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(16, 4));
                height = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(20, 4));
                return true;
            }
            if (ext.Equals(".gif", StringComparison.OrdinalIgnoreCase))
            {
                if (read < 10 || header[0] != (byte)'G' || header[1] != (byte)'I' || header[2] != (byte)'F')
                {
                    error = "Corrupted GIF signature.";
                    return false;
                }
                width = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6, 2));
                height = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(8, 2));
                return true;
            }
            if (ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase))
            {
                if (read < 26 || header[0] != (byte)'B' || header[1] != (byte)'M')
                {
                    error = "Corrupted BMP signature.";
                    return false;
                }
                width = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(18, 4));
                height = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(22, 4)));
                return true;
            }
            if (ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
            {
                if (read < 2 || header[0] != 0xFF || header[1] != 0xD8)
                {
                    error = "Corrupted JPEG signature.";
                    return false;
                }
                // Minimal valid JPEG SOF scan
                fs.Position = 2;
                while (fs.Position < fs.Length)
                {
                    int b = fs.ReadByte();
                    if (b != 0xFF) break;
                    int marker = fs.ReadByte();
                    while (marker == 0xFF) marker = fs.ReadByte();
                    if (marker is 0xC0 or 0xC1 or 0xC2)
                    {
                        byte[] sof = new byte[7];
                        if (fs.Read(sof, 0, 7) == 7)
                        {
                            height = BinaryPrimitives.ReadUInt16BigEndian(sof.AsSpan(3, 2));
                            width = BinaryPrimitives.ReadUInt16BigEndian(sof.AsSpan(5, 2));
                            return true;
                        }
                        break;
                    }
                    byte[] lenBuf = new byte[2];
                    if (fs.Read(lenBuf, 0, 2) != 2) break;
                    int segLen = BinaryPrimitives.ReadUInt16BigEndian(lenBuf);
                    if (segLen < 2) break;
                    fs.Position += segLen - 2;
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
