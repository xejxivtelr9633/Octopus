using Android.Graphics;
using Android.Media;
using Android.Util;

namespace Octopus.Mobile.Android;

/// <summary>Makes a picked photo small enough to send, with the system's decoders (they read HEIC too).</summary>
internal static class AndroidPhotoCodec
{
    private const string LogTag = "OctopusPhoto";
    private const int JpegQuality = 85;

    /// <summary>The picture upright, its longer side at most <paramref name="maxEdge"/>, on white, as a JPEG; null when it cannot be read.</summary>
    public static byte[]? Shrink(byte[] data, int maxEdge)
    {
        try
        {
            using var bounds = new BitmapFactory.Options { InJustDecodeBounds = true };
            BitmapFactory.DecodeByteArray(data, 0, data.Length, bounds);
            var edge = Math.Max(bounds.OutWidth, bounds.OutHeight);
            if (edge <= 0) return null;

            // Sampling while decoding keeps a 50 megapixel photo from taking 200 MB.
            var sample = 1;
            while (edge / (sample * 2) >= maxEdge) sample *= 2;
            using var options = new BitmapFactory.Options { InSampleSize = sample };
            using var decoded = BitmapFactory.DecodeByteArray(data, 0, data.Length, options);
            if (decoded is null) return null;

            try
            {
                return Encode(decoded, ReadOrientation(data), maxEdge);
            }
            finally
            {
                decoded.Recycle();
            }
        }
        catch (Exception e) when (e is Java.Lang.Throwable or IOException or ArgumentException)
        {
            Log.Warn(LogTag, $"Could not shrink the picture: {e.Message}");
            return null;
        }
    }

    private static byte[]? Encode(Bitmap source, int orientation, int maxEdge)
    {
        var scale = Math.Min(1f, (float)maxEdge / Math.Max(source.Width, source.Height));
        var width = Math.Max(1, (int)Math.Round(source.Width * scale));
        var height = Math.Max(1, (int)Math.Round(source.Height * scale));

        // Orientations 5 to 8 lie on their side.
        var (outWidth, outHeight) = orientation >= 5 ? (height, width) : (width, height);
        using var target = Bitmap.CreateBitmap(outWidth, outHeight, Bitmap.Config.Argb8888!);
        if (target is null) return null;

        try
        {
            using var matrix = new Matrix();
            matrix.PostScale((float)width / source.Width, (float)height / source.Height);
            matrix.PostTranslate(-width / 2f, -height / 2f);
            if (orientation is 2 or 4 or 5 or 7) matrix.PostScale(-1, 1);
            matrix.PostRotate(orientation switch
            {
                3 or 4 => 180,
                5 or 8 => 270,
                6 or 7 => 90,
                _ => 0,
            });
            matrix.PostTranslate(outWidth / 2f, outHeight / 2f);

            using var canvas = new Canvas(target);
            using var paint = new Paint(PaintFlags.FilterBitmap);

            // What is see-through in a PNG would turn black in a JPEG.
            canvas.DrawColor(Color.White);
            canvas.DrawBitmap(source, matrix, paint);

            using var output = new MemoryStream();
            return target.Compress(Bitmap.CompressFormat.Jpeg!, JpegQuality, output) ? output.ToArray() : null;
        }
        finally
        {
            target.Recycle();
        }
    }

    private static int ReadOrientation(byte[] data)
    {
        try
        {
            using var stream = new MemoryStream(data, writable: false);
            using var exif = new ExifInterface(stream);
            var value = exif.GetAttributeInt(ExifInterface.TagOrientation, 1);
            return value is >= 1 and <= 8 ? value : 1;
        }
        catch (Exception e) when (e is Java.Lang.Throwable or IOException)
        {
            // Pictures without EXIF are upright.
            return 1;
        }
    }
}
