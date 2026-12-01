using System.Buffers.Binary;
using System.Text;
using Octopus.Acp.Protocol;
using Octopus.Plugins.Runtime;

namespace Octopus.App.Plugins;

/// <summary>
/// Validates and normalizes plugin-supplied draft text and attachments (images and context cards) before they
/// reach the composer. Pure managed header inspection keeps PNG/JPEG/WebP dimension checks fast and NativeAOT-safe.
/// </summary>
public static class SessionDraftValidator
{
    public const int MaxAttachmentsPerCall = 8;
    public const int MaxAttachmentsPerDraft = 8;
    public const int MaxImageBytes = 10 * 1024 * 1024;
    public const int MaxTotalDraftImageBytes = 32 * 1024 * 1024;
    public const long MaxImagePixels = 24_000_000;
    public const int MaxContextTextBytes = 256 * 1024;
    public const int MaxDraftTextBytes = 256 * 1024;
    public const int MaxLabelLength = 160;
    public const int MaxSourceLength = 512;
    public const int MaxBadgeLength = 32;

    public static string? ValidateDraftText(string? text)
    {
        if (text is null) return null;
        if (Encoding.UTF8.GetByteCount(text) > MaxDraftTextBytes)
        {
            throw new PluginApiException("TooLarge", $"Draft text exceeds the {MaxDraftTextBytes} byte limit.");
        }
        return text;
    }

    public static AcpPromptAttachment ValidateImageAttachment(
        byte[] bytes,
        string? declaredMimeType,
        string? label,
        string? contextText,
        string? contextSource,
        string? contextBadge)
    {
        if (bytes.Length == 0)
        {
            throw PluginApiException.Invalid("Image attachment is empty.");
        }
        if (bytes.Length > MaxImageBytes)
        {
            throw new PluginApiException("TooLarge", $"Image attachment ({bytes.Length} bytes) exceeds the {MaxImageBytes} byte limit.");
        }

        if (!TryInspectImage(bytes, out var detectedMime, out var width, out var height))
        {
            throw PluginApiException.Invalid("Image attachment must be a valid PNG, JPEG, or WebP image.");
        }

        if (!string.IsNullOrWhiteSpace(declaredMimeType)
            && !string.Equals(NormalizeMime(declaredMimeType), detectedMime, StringComparison.OrdinalIgnoreCase))
        {
            throw PluginApiException.Invalid($"Declared mimeType \"{declaredMimeType}\" does not match image header ({detectedMime}).");
        }

        var pixels = (long)width * height;
        if (width <= 0 || height <= 0 || pixels > MaxImagePixels)
        {
            throw new PluginApiException("TooLarge", $"Image dimensions ({width}x{height}) exceed the {MaxImagePixels:N0} pixel limit.");
        }

        var normalizedContext = ValidateOptionalContext(contextText);
        var normalizedSource = NormalizeShortText(contextSource, MaxSourceLength);
        var normalizedBadge = NormalizeShortText(contextBadge, MaxBadgeLength);
        var displayName = NormalizeShortText(label, MaxLabelLength) ?? DefaultImageLabel(detectedMime);

        return new AcpPromptAttachment
        {
            Kind = "image",
            Path = "",
            DisplayName = displayName,
            MimeType = detectedMime,
            Base64Data = Convert.ToBase64String(bytes),
            TextContent = normalizedContext,
            ContextSource = normalizedSource,
            ContextBadge = normalizedBadge,
        };
    }

    public static AcpPromptAttachment ValidateContextAttachment(
        string? label,
        string? text,
        string? source,
        string? mimeType,
        string? badge)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            throw PluginApiException.Invalid("Context attachment requires a non-empty \"label\".");
        }
        if (string.IsNullOrWhiteSpace(text))
        {
            throw PluginApiException.Invalid("Context attachment requires non-empty \"text\".");
        }
        var normalizedText = ValidateOptionalContext(text)!;
        var normalizedMime = string.IsNullOrWhiteSpace(mimeType) ? "text/plain" : mimeType.Trim();
        if (!normalizedMime.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(normalizedMime, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            throw PluginApiException.Invalid($"Unsupported context mimeType \"{normalizedMime}\"; use text/* or application/json.");
        }

        return new AcpPromptAttachment
        {
            Kind = "resource",
            Path = "",
            DisplayName = NormalizeShortText(label, MaxLabelLength)!,
            MimeType = normalizedMime,
            TextContent = normalizedText,
            ContextSource = NormalizeShortText(source, MaxSourceLength),
            ContextBadge = NormalizeShortText(badge, MaxBadgeLength),
        };
    }

    public static int EstimateDecodedImageBytes(AcpPromptAttachment attachment)
    {
        if (attachment.Kind != "image" || string.IsNullOrEmpty(attachment.Base64Data)) return 0;
        var len = attachment.Base64Data.Length;
        var padding = attachment.Base64Data.EndsWith("==", StringComparison.Ordinal) ? 2
            : attachment.Base64Data.EndsWith('=') ? 1 : 0;
        return Math.Max(0, (len / 4) * 3 - padding);
    }

    /// <summary>Inspects magic bytes and dimensions for PNG, JPEG, and WebP without decoding full pixel buffers.</summary>
    public static bool TryInspectImage(ReadOnlySpan<byte> data, out string mimeType, out int width, out int height)
    {
        mimeType = "";
        width = 0;
        height = 0;

        if (TryInspectPng(data, out width, out height))
        {
            mimeType = "image/png";
            return true;
        }
        if (TryInspectJpeg(data, out width, out height))
        {
            mimeType = "image/jpeg";
            return true;
        }
        if (TryInspectWebP(data, out width, out height))
        {
            mimeType = "image/webp";
            return true;
        }
        return false;
    }

    private static bool TryInspectPng(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (data.Length < 24) return false;
        if (data[0] != 0x89 || data[1] != 0x50 || data[2] != 0x4E || data[3] != 0x47
            || data[4] != 0x0D || data[5] != 0x0A || data[6] != 0x1A || data[7] != 0x0A)
        {
            return false;
        }
        if (data[12] != (byte)'I' || data[13] != (byte)'H' || data[14] != (byte)'D' || data[15] != (byte)'R')
        {
            return false;
        }
        var w = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(16, 4));
        var h = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(20, 4));
        if (w == 0 || h == 0 || w > int.MaxValue || h > int.MaxValue) return false;
        width = (int)w;
        height = (int)h;
        return true;
    }

    private static bool TryInspectJpeg(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8) return false;

        var pos = 2;
        while (pos + 1 < data.Length)
        {
            while (pos < data.Length && data[pos] != 0xFF) pos++;
            while (pos < data.Length && data[pos] == 0xFF) pos++;
            if (pos >= data.Length) return false;

            var marker = data[pos++];
            if (marker == 0xD9 || marker == 0xDA) return false; // EOI or SOS before SOF
            if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7)) continue; // standalone markers

            if (pos + 2 > data.Length) return false;
            var segLen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
            if (segLen < 2 || pos + segLen > data.Length) return false;

            if (IsJpegSofMarker(marker))
            {
                if (segLen < 7) return false;
                height = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 3, 2));
                width = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 5, 2));
                return width > 0 && height > 0;
            }

            pos += segLen;
        }
        return false;
    }

    private static bool IsJpegSofMarker(byte marker) => marker is
        0xC0 or 0xC1 or 0xC2 or 0xC3 or
        0xC5 or 0xC6 or 0xC7 or
        0xC9 or 0xCA or 0xCB or
        0xCD or 0xCE or 0xCF;

    private static bool TryInspectWebP(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (data.Length < 30) return false;
        if (data[0] != (byte)'R' || data[1] != (byte)'I' || data[2] != (byte)'F' || data[3] != (byte)'F'
            || data[8] != (byte)'W' || data[9] != (byte)'E' || data[10] != (byte)'B' || data[11] != (byte)'P')
        {
            return false;
        }

        var chunk = data.Slice(12, 4);
        if (chunk.SequenceEqual("VP8X"u8))
        {
            if (data.Length < 30) return false;
            width = 1 + (data[24] | (data[25] << 8) | (data[26] << 16));
            height = 1 + (data[27] | (data[28] << 8) | (data[29] << 16));
            return width > 0 && height > 0;
        }
        if (chunk.SequenceEqual("VP8 "u8))
        {
            if (data.Length < 30 || data[23] != 0x9D || data[24] != 0x01 || data[25] != 0x2A) return false;
            width = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(26, 2)) & 0x3FFF;
            height = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(28, 2)) & 0x3FFF;
            return width > 0 && height > 0;
        }
        if (chunk.SequenceEqual("VP8L"u8))
        {
            if (data.Length < 25 || data[20] != 0x2F) return false;
            var bits = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(21, 4));
            width = (int)(bits & 0x3FFF) + 1;
            height = (int)((bits >> 14) & 0x3FFF) + 1;
            return width > 0 && height > 0;
        }
        return false;
    }

    private static string? ValidateOptionalContext(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (Encoding.UTF8.GetByteCount(text) > MaxContextTextBytes)
        {
            throw new PluginApiException("TooLarge", $"Attachment context exceeds the {MaxContextTextBytes} byte limit.");
        }
        return text;
    }

    private static string? NormalizeShortText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private static string NormalizeMime(string mime) => mime.Trim().ToLowerInvariant() switch
    {
        "image/jpg" => "image/jpeg",
        var other => other,
    };

    private static string DefaultImageLabel(string mimeType) => mimeType switch
    {
        "image/jpeg" => "capture.jpg",
        "image/webp" => "capture.webp",
        _ => "capture.png",
    };
}
