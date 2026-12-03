using System.Security.Cryptography;
using System.Text;
using Avalonia.Media.Imaging;
using Octopus.Platform;
using SkiaSharp;

namespace Octopus.App.Services;

/// <summary>
/// The pictures of project squares. A chosen image is never shown or kept as it is: it is cropped to its centre
/// square and scaled down to a <see cref="ThumbnailSize"/> px PNG under <c>&lt;DataDirectory&gt;/project-icons</c>,
/// so a 20 MB photo costs a few kilobytes on disk and in memory.
/// </summary>
public interface IProjectIconStore
{
    /// <summary>Makes the thumbnail of <paramref name="sourcePath"/>; returns its file name, or null when the file is not a readable image.</summary>
    Task<string?> ImportAsync(string projectId, string sourcePath);

    /// <summary>The thumbnail as a bitmap (cached); null when the file is missing or unreadable.</summary>
    Bitmap? Load(string? fileName);

    /// <summary>Reads the raw PNG bytes of a stored thumbnail (for syncing to paired devices); null when missing or unreadable.</summary>
    byte[]? ReadBytes(string? fileName) => null;

    /// <summary>Returns true when a stored thumbnail file exists and is non-empty on disk.</summary>
    bool Exists(string? fileName) => false;

    /// <summary>Validates and atomically stores raw thumbnail image bytes under <paramref name="fileName"/>.</summary>
    bool SaveBytes(string fileName, byte[] bytes) => false;

    /// <summary>Deletes cached remote thumbnails matching <paramref name="fileNamePrefix"/> that are not in <paramref name="keepFileNames"/>.</summary>
    void PruneByPrefix(string fileNamePrefix, IReadOnlySet<string> keepFileNames) { }

    /// <summary>Deletes a thumbnail Octopus made. Names that are not plain file names are ignored.</summary>
    void Delete(string? fileName);
}

public sealed class ProjectIconStore(IAppPaths paths) : IProjectIconStore
{
    /// <summary>Edge of the stored square: the 34 px square at up to 3x scale, with room to spare.</summary>
    public const int ThumbnailSize = 128;

    /// <summary>Larger source files are not decoded.</summary>
    public const long MaxSourceBytes = 50L * 1024 * 1024;

    /// <summary>Maximum byte size of a stored or remotely synced thumbnail file (matches <c>RemoteMethods.ProjectIconMaxBytes</c>).</summary>
    public const int MaxStoredBytes = 512 * 1024;

    /// <summary>Maximum width or height (in pixels) accepted for a remotely synced or stored thumbnail before full pixel decode.</summary>
    public const int MaxRemoteImageDimension = 1024;

    /// <summary>Maximum pixel count (width × height) accepted for a remotely synced or stored thumbnail before full decode (~4 MiB RGBA).</summary>
    public const long MaxRemoteImagePixels = 1024L * 1024L;

    /// <summary>Maximum decoded pixel count allowed when importing a local source image (~64M pixels).</summary>
    public const long MaxSourceDecodedPixels = 64L * 1024L * 1024L;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Bitmap?> _cache = new(StringComparer.Ordinal);

    public string Directory => Path.Combine(paths.DataDirectory, "project-icons");

    /// <summary>Deterministic, collision-free plain file name for caching a remote host's project thumbnail locally.</summary>
    public static string RemoteFileName(string hostId, string remoteImageKey)
    {
        var hostHash = HashPrefix(hostId, 12);
        var imageHash = HashPrefix(remoteImageKey, 16);
        return $"remote-{hostHash}-{imageHash}.png";
    }

    /// <summary>File name prefix shared by all locally cached thumbnails belonging to <paramref name="hostId"/>.</summary>
    public static string RemoteHostPrefix(string hostId) => $"remote-{HashPrefix(hostId, 12)}-";

    private static string HashPrefix(string value, int hexChars) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..hexChars];

    public Task<string?> ImportAsync(string projectId, string sourcePath) => Task.Run(() =>
    {
        try
        {
            var info = new FileInfo(sourcePath);
            if (!info.Exists || info.Length == 0 || info.Length > MaxSourceBytes)
            {
                return null;
            }
            using var thumbnail = MakeThumbnail(sourcePath, ThumbnailSize);
            if (thumbnail is null)
            {
                return null;
            }
            System.IO.Directory.CreateDirectory(Directory);
            // A new name on every change, so nothing shows a stale cached picture.
            var name = $"{SafeId(projectId)}-{Guid.NewGuid().ToString("N")[..8]}.png";
            var path = Path.Combine(Directory, name);
            using (var data = thumbnail.Encode(SKEncodedImageFormat.Png, 100))
            using (var file = File.Create(path))
            {
                data.SaveTo(file);
            }
            return name;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    });

    public Bitmap? Load(string? fileName)
    {
        if (!IsOwnName(fileName))
        {
            return null;
        }
        lock (_gate)
        {
            if (_cache.TryGetValue(fileName!, out var cached))
            {
                return cached;
            }
        }
        Bitmap? bitmap = null;
        try
        {
            var path = Path.Combine(Directory, fileName!);
            if (File.Exists(path) && HasSafeStoredDimensions(path))
            {
                using var stream = File.OpenRead(path);
                // The file is already small; decoding to the thumbnail size also bounds an edited or foreign file.
                bitmap = Bitmap.DecodeToWidth(stream, ThumbnailSize, BitmapInterpolationMode.HighQuality);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            bitmap = null;
        }
        lock (_gate)
        {
            if (_cache.TryGetValue(fileName!, out var existing))
            {
                if (!ReferenceEquals(existing, bitmap)) bitmap?.Dispose();
                return existing;
            }
            _cache[fileName!] = bitmap;
            return bitmap;
        }
    }

    public byte[]? ReadBytes(string? fileName)
    {
        if (!IsOwnName(fileName))
        {
            return null;
        }
        try
        {
            var path = Path.Combine(Directory, fileName!);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0 || info.Length > MaxStoredBytes)
            {
                return null;
            }
            return File.ReadAllBytes(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public bool Exists(string? fileName)
    {
        if (!IsOwnName(fileName))
        {
            return false;
        }
        try
        {
            var path = Path.Combine(Directory, fileName!);
            var info = new FileInfo(path);
            // A file left by an older vulnerable build is not a valid cache hit: otherwise Load rejects it forever
            // and sync never refetches a replacement.
            return info.Exists && info.Length is > 0 and <= MaxStoredBytes && HasSafeStoredDimensions(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public bool SaveBytes(string fileName, byte[] bytes)
    {
        if (!IsOwnName(fileName) || bytes is not { Length: > 0 and <= MaxStoredBytes })
        {
            return false;
        }
        string? tmp = null;
        try
        {
            byte[] sanitizedPng;
            using (var stream = new MemoryStream(bytes, writable: false))
            using (var codec = SKCodec.Create(stream))
            {
                if (codec is null || !HasSafeRemoteDimensions(codec.Info))
                {
                    return false;
                }
                using var thumbnail = MakeThumbnail(
                    codec,
                    ThumbnailSize,
                    maxSourceDimension: MaxRemoteImageDimension,
                    maxDecodedPixels: MaxRemoteImagePixels,
                    allowIncompleteInput: false);
                if (thumbnail is null)
                {
                    return false;
                }
                using var encoded = thumbnail.Encode(SKEncodedImageFormat.Png, 100);
                if (encoded is null || encoded.Size is <= 0 or > MaxStoredBytes)
                {
                    return false;
                }
                sanitizedPng = encoded.ToArray();
            }
            System.IO.Directory.CreateDirectory(Directory);
            var path = Path.Combine(Directory, fileName);
            tmp = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllBytes(tmp, sanitizedPng);
            File.Move(tmp, path, overwrite: true);
            tmp = null;
            lock (_gate)
            {
                if (_cache.Remove(fileName, out var old))
                {
                    old?.Dispose();
                }
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
        finally
        {
            if (tmp is not null)
            {
                try { File.Delete(tmp); } catch { }
            }
        }
    }

    public void PruneByPrefix(string fileNamePrefix, IReadOnlySet<string> keepFileNames)
    {
        if (string.IsNullOrWhiteSpace(fileNamePrefix)
            || !fileNamePrefix.StartsWith("remote-", StringComparison.Ordinal)
            || fileNamePrefix.Contains("..", StringComparison.Ordinal)
            || fileNamePrefix.Contains('/', StringComparison.Ordinal)
            || fileNamePrefix.Contains('\\', StringComparison.Ordinal))
        {
            return;
        }
        try
        {
            if (!System.IO.Directory.Exists(Directory))
            {
                return;
            }
            foreach (var file in System.IO.Directory.GetFiles(Directory, fileNamePrefix + "*"))
            {
                var name = Path.GetFileName(file);
                if (IsOwnName(name) && !keepFileNames.Contains(name))
                {
                    Delete(name);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void Delete(string? fileName)
    {
        if (!IsOwnName(fileName))
        {
            return;
        }
        lock (_gate)
        {
            if (_cache.Remove(fileName!, out var bitmap))
            {
                bitmap?.Dispose();
            }
        }
        try
        {
            File.Delete(Path.Combine(Directory, fileName!));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Decodes the image at the smallest size the codec offers that still covers <paramref name="size"/>, turns it
    /// upright (EXIF orientation of photos), and draws its centre square scaled to <paramref name="size"/>.
    /// </summary>
    public static SKImage? MakeThumbnail(string sourcePath, int size)
    {
        using var codec = SKCodec.Create(sourcePath);
        if (codec is null)
        {
            return null;
        }
        return MakeThumbnail(
            codec,
            size,
            maxSourceDimension: null,
            maxDecodedPixels: MaxSourceDecodedPixels,
            allowIncompleteInput: true);
    }

    private static bool HasSafeRemoteDimensions(SKImageInfo info) =>
        info.Width is > 0 and <= MaxRemoteImageDimension
        && info.Height is > 0 and <= MaxRemoteImageDimension
        && (long)info.Width * info.Height <= MaxRemoteImagePixels;

    private static bool HasSafeStoredDimensions(string path)
    {
        using var codec = SKCodec.Create(path);
        return codec is not null && HasSafeRemoteDimensions(codec.Info);
    }

    private static SKImage? MakeThumbnail(
        SKCodec codec,
        int size,
        int? maxSourceDimension,
        long maxDecodedPixels,
        bool allowIncompleteInput)
    {
        if (size <= 0 || codec.Info.Width <= 0 || codec.Info.Height <= 0)
        {
            return null;
        }
        if (maxSourceDimension is { } maxDim
            && (codec.Info.Width > maxDim
                || codec.Info.Height > maxDim
                || (long)codec.Info.Width * codec.Info.Height > maxDecodedPixels))
        {
            return null;
        }
        var origin = codec.EncodedOrigin;
        var shortSide = Math.Min(codec.Info.Width, codec.Info.Height);
        // Codecs (JPEG, WebP) decode at 1/2, 1/4, 1/8 directly: the full photo never sits in memory.
        var scale = Math.Min(1f, (float)size / shortSide);
        var dimensions = codec.GetScaledDimensions(scale);
        if (Math.Min(dimensions.Width, dimensions.Height) < size)
        {
            dimensions = codec.Info.Size;
        }
        if (dimensions.Width <= 0
            || dimensions.Height <= 0
            || (long)dimensions.Width * dimensions.Height > maxDecodedPixels)
        {
            return null;
        }
        var info = new SKImageInfo(dimensions.Width, dimensions.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var decoded = new SKBitmap(info);
        var result = codec.GetPixels(info, decoded.GetPixels());
        if (result != SKCodecResult.Success && (!allowIncompleteInput || result != SKCodecResult.IncompleteInput))
        {
            return null;
        }

        // Upright size: a rotated photo swaps width and height.
        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        float width = swap ? decoded.Height : decoded.Width;
        float height = swap ? decoded.Width : decoded.Height;
        var edge = Math.Min(width, height);
        var factor = size / edge;

        using var surface = SKSurface.Create(new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (surface is null)
        {
            return null;
        }
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        // Centre the upright image on the square, scaled so its short side fills it.
        canvas.Translate(size / 2f, size / 2f);
        canvas.Scale(factor);
        canvas.Translate(-width / 2f, -height / 2f);
        ApplyOrigin(canvas, origin, decoded.Width, decoded.Height);
        using var image = SKImage.FromBitmap(decoded);
        using var paint = new SKPaint { IsAntialias = true };
        canvas.DrawImage(image, new SKRect(0, 0, decoded.Width, decoded.Height), new SKSamplingOptions(SKCubicResampler.Mitchell), paint);
        canvas.Flush();
        return surface.Snapshot();
    }

    /// <summary>Maps the stored pixels (w × h) into upright space, per the EXIF orientation.</summary>
    private static void ApplyOrigin(SKCanvas canvas, SKEncodedOrigin origin, int w, int h)
    {
        switch (origin)
        {
            case SKEncodedOrigin.TopRight: canvas.Translate(w, 0); canvas.Scale(-1, 1); break;
            case SKEncodedOrigin.BottomRight: canvas.Translate(w, h); canvas.RotateDegrees(180); break;
            case SKEncodedOrigin.BottomLeft: canvas.Translate(0, h); canvas.Scale(1, -1); break;
            case SKEncodedOrigin.LeftTop: canvas.Scale(-1, 1); canvas.RotateDegrees(90); break;
            case SKEncodedOrigin.RightTop: canvas.Translate(h, 0); canvas.RotateDegrees(90); break;
            case SKEncodedOrigin.RightBottom: canvas.Translate(h, w); canvas.Scale(1, -1); canvas.RotateDegrees(90); break;
            case SKEncodedOrigin.LeftBottom: canvas.Translate(0, w); canvas.RotateDegrees(270); break;
        }
    }

    private static string SafeId(string id) => new([.. id.Where(char.IsAsciiLetterOrDigit).Take(32)]);

    /// <summary>A plain file name in the icon folder: nothing that climbs out of it.</summary>
    private static bool IsOwnName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name == Path.GetFileName(name) && !name.Contains("..", StringComparison.Ordinal);
}
