using AwAUI.Imaging;
using AwAUI.Platform;
using Octopus.App.Files.Images;
using Octopus.Mobile.Localization;
using Octopus.Remote.Protocol;
using ImageFormat = Octopus.App.Files.Images.ImageFormat;

namespace Octopus.Mobile.Conversations;

/// <summary>A file the person chose on the phone: its name and its bytes as they are.</summary>
public sealed record PickedFile(string Name, byte[] Data);

public sealed class AttachmentTooLargeException() : IOException("The file is too large.");

/// <summary>Picks files with the system's pickers and readies pictures for the host.</summary>
internal static class ConversationAttachments
{
    /// <summary>A camera photo may be larger than the host takes, because it is made smaller before it goes out.</summary>
    internal const long MaxImageReadBytes = 64L * 1024 * 1024;

    /// <summary>A picture no larger than this goes as it is: a screenshot stays sharp.</summary>
    internal const long KeepBytes = 1_500_000;
    internal const int KeepEdge = 2560;

    /// <summary>The longer side of a picture that had to be made smaller: enough for an agent to read a screenshot.</summary>
    internal const int MaxEdge = 2048;

    public static async Task<PickedFile?> PickImageAsync(CancellationToken cancellationToken)
    {
        if (MobileHost.PickPhotoAsync is { } pickPhoto) return await pickPhoto(cancellationToken).ConfigureAwait(false);

        var images = new FilePickerFileType(MobileLangResources.Get(MobileLangResourceKind.ConversationAttachImage));
        images.MimeTypes.Add("image/*");
        images.AppleUniformTypeIdentifiers.Add("public.image");
        foreach (var pattern in (string[])["*.png", "*.jpg", "*.jpeg", "*.gif", "*.webp", "*.heic"]) images.Patterns.Add(pattern);

        var options = new FilePickerOptions { Title = images.Name };
        options.FileTypes.Add(images);
        return await PickAsync(options, MaxImageReadBytes, cancellationToken).ConfigureAwait(false);
    }

    public static Task<PickedFile?> PickFileAsync(CancellationToken cancellationToken) =>
        PickAsync(
            new FilePickerOptions { Title = MobileLangResources.Get(MobileLangResourceKind.ConversationAttachFile) },
            MaxImageReadBytes,
            cancellationToken);

    private static async Task<PickedFile?> PickAsync(FilePickerOptions options, long limit, CancellationToken cancellationToken)
    {
        if (MobileHost.PlatformBridge?.Platform?.StorageProvider is not { IsSupported: true } storage)
        {
            throw new NotSupportedException(MobileLangResources.Get(MobileLangResourceKind.PhotoPickerOpenFailed));
        }

        if (await storage.OpenFileAsync(options).ConfigureAwait(false) is not { } file) return null;

        await using var stream = await file.OpenReadAsync().ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            // Providers may not know the size up front, so the limit is checked while reading.
            if (buffer.Length + read > limit) throw new AttachmentTooLargeException();
            buffer.Write(chunk, 0, read);
        }

        return new PickedFile(Path.GetFileName(file.Name) is { Length: > 0 } name ? name : "file", buffer.ToArray());
    }

    public static bool IsImage(PickedFile file) =>
        ImageProbe.Sniff(file.Data) is not (null or ImageFormat.Svg) || IsImageName(file.Name);

    public static bool IsImageName(string name) =>
        Path.GetExtension(name).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".heic" or ".heif";

    /// <summary>What to upload. Throws when the file cannot be read by the host's agent or stays larger than the host takes.</summary>
    public static PickedFile Prepare(PickedFile picked, bool isImage)
    {
        var ready = isImage ? PrepareImage(picked) : picked;
        if (ready.Data.Length > RemoteMethods.UploadMaxBytes) throw new AttachmentTooLargeException();
        return ready;
    }

    private static PickedFile PrepareImage(PickedFile picked)
    {
        var info = ImageProbe.TryRead(picked.Data);
        var hostReadsIt = info?.Format is ImageFormat.Png or ImageFormat.Jpeg or ImageFormat.Gif or ImageFormat.WebP;

        // Shrinking a GIF would stop it moving.
        if (hostReadsIt && info!.Format == ImageFormat.Gif) return picked;
        if (hostReadsIt && picked.Data.Length <= KeepBytes && Math.Max(info!.Width, info.Height) <= KeepEdge && IsUpright(picked.Data, info.Format)) return picked;

        // Decoding a camera photo needs the platform's codecs: they read HEIC and scale while decoding.
        if (MobileHost.ShrinkImage?.Invoke(picked.Data, MaxEdge) is { Length: > 0 } jpeg)
        {
            return new PickedFile(Path.ChangeExtension(picked.Name, ".jpg"), jpeg);
        }

        if (hostReadsIt) return picked;
        throw new InvalidDataException("The picture cannot be read.");
    }

    private static bool IsUpright(byte[] data, ImageFormat format)
    {
        if (format != ImageFormat.Jpeg) return true;
        try
        {
            return JpegCodec.ReadInfo(data).Orientation <= 1;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or NotSupportedException or FormatException or ArgumentException)
        {
            return true;
        }
    }
}
