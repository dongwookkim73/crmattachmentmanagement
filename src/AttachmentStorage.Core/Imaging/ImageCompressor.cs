using AttachmentStorage.Core.Configuration;
using SkiaSharp;

namespace AttachmentStorage.Core.Imaging;

public sealed record CompressionResult(byte[] Content, string ContentType, bool Compressed, string? Note);

public interface IImageCompressor
{
    CompressionResult Compress(byte[] content, string mimeType, string fileName);
}

/// <summary>
/// Shrinks large images before upload. SkiaSharp (MIT licence) is used instead of ImageSharp because
/// ImageSharp needs a paid licence for companies above USD 1M revenue.
/// Strategy: apply EXIF rotation, downscale to MaxDimension, then lower quality step by step until
/// the file is at or below TargetRatio of the original (or MinQuality is reached).
/// </summary>
public sealed class ImageCompressor : IImageCompressor
{
    private const int QualityStep = 7;
    private readonly CompressionOptions _options;

    public ImageCompressor(CompressionOptions options)
    {
        _options = options;
    }

    public CompressionResult Compress(byte[] content, string mimeType, string fileName)
    {
        if (!_options.Enabled || content.LongLength <= _options.ThresholdBytes)
        {
            return Unchanged(content, mimeType, null);
        }

        var format = DetectFormat(mimeType, fileName);
        if (format is null)
        {
            return Unchanged(content, mimeType, null);
        }

        using var codec = SKCodec.Create(new MemoryStream(content));
        if (codec is null)
        {
            return Unchanged(content, mimeType, "not decodable");
        }

        using var decoded = SKBitmap.Decode(codec);
        if (decoded is null)
        {
            return Unchanged(content, mimeType, "not decodable");
        }

        using var oriented = ApplyOrientation(decoded, codec.EncodedOrigin);
        using var resized = Resize(oriented, _options.MaxDimension);

        var outputFormat = format.Value;
        if (outputFormat == SKEncodedImageFormat.Png && _options.ConvertOpaquePngToJpeg && IsOpaque(resized))
        {
            outputFormat = SKEncodedImageFormat.Jpeg;
        }

        var target = (long)(content.LongLength * _options.TargetRatio);
        byte[]? best = null;

        if (outputFormat == SKEncodedImageFormat.Png)
        {
            // PNG is lossless: the only lever is the resize above.
            best = Encode(resized, SKEncodedImageFormat.Png, 100);
        }
        else
        {
            for (var quality = _options.StartQuality; quality >= _options.MinQuality; quality -= QualityStep)
            {
                best = Encode(resized, outputFormat, quality);
                if (best.LongLength <= target)
                {
                    break;
                }
            }
        }

        if (best is null || best.LongLength >= content.LongLength)
        {
            return Unchanged(content, mimeType, "compression did not reduce size");
        }

        var note = best.LongLength > target ? $"reached {best.LongLength * 100 / content.LongLength}% (target {(int)(_options.TargetRatio * 100)}%)" : null;
        return new CompressionResult(best, ContentTypeOf(outputFormat), true, note);
    }

    internal static SKEncodedImageFormat? DetectFormat(string mimeType, string fileName)
    {
        var mt = (mimeType ?? string.Empty).ToLowerInvariant();
        var ext = Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
        if (mt is "image/jpeg" or "image/jpg" or "image/pjpeg" || ext is ".jpg" or ".jpeg" or ".jfif")
        {
            return SKEncodedImageFormat.Jpeg;
        }

        if (mt == "image/png" || ext == ".png")
        {
            return SKEncodedImageFormat.Png;
        }

        if (mt == "image/webp" || ext == ".webp")
        {
            return SKEncodedImageFormat.Webp;
        }

        // GIF (animation), HEIC, TIFF, BMP and anything else are stored as they are.
        return null;
    }

    private static CompressionResult Unchanged(byte[] content, string mimeType, string? note) =>
        new(content, string.IsNullOrWhiteSpace(mimeType) ? "application/octet-stream" : mimeType, false, note);

    private static string ContentTypeOf(SKEncodedImageFormat format) => format switch
    {
        SKEncodedImageFormat.Jpeg => "image/jpeg",
        SKEncodedImageFormat.Png => "image/png",
        SKEncodedImageFormat.Webp => "image/webp",
        _ => "application/octet-stream",
    };

    private static byte[] Encode(SKBitmap bitmap, SKEncodedImageFormat format, int quality)
    {
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, quality);
        return data.ToArray();
    }

    private static SKBitmap Resize(SKBitmap source, int maxDimension)
    {
        var longest = Math.Max(source.Width, source.Height);
        if (maxDimension <= 0 || longest <= maxDimension)
        {
            return source.Copy();
        }

        var scale = (double)maxDimension / longest;
        var info = new SKImageInfo(
            Math.Max(1, (int)Math.Round(source.Width * scale)),
            Math.Max(1, (int)Math.Round(source.Height * scale)),
            source.ColorType,
            source.AlphaType);
        return source.Resize(info, new SKSamplingOptions(SKCubicResampler.Mitchell)) ?? source.Copy();
    }

    private static bool IsOpaque(SKBitmap bitmap)
    {
        if (bitmap.AlphaType == SKAlphaType.Opaque)
        {
            return true;
        }

        // Sample every 4th pixel row/column; good enough to spot transparency.
        for (var y = 0; y < bitmap.Height; y += 4)
        {
            for (var x = 0; x < bitmap.Width; x += 4)
            {
                if (bitmap.GetPixel(x, y).Alpha != 255)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>Re-encoding drops EXIF, so the rotation from the camera must be baked into the pixels.</summary>
    internal static SKBitmap ApplyOrientation(SKBitmap source, SKEncodedOrigin origin)
    {
        if (origin is SKEncodedOrigin.TopLeft or SKEncodedOrigin.Default)
        {
            return source.Copy();
        }

        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var width = swap ? source.Height : source.Width;
        var height = swap ? source.Width : source.Height;
        var result = new SKBitmap(new SKImageInfo(width, height, source.ColorType, source.AlphaType));
        using var canvas = new SKCanvas(result);

        switch (origin)
        {
            case SKEncodedOrigin.TopRight: // mirror horizontal
                canvas.Scale(-1, 1, width / 2f, 0);
                break;
            case SKEncodedOrigin.BottomRight: // rotate 180
                canvas.RotateDegrees(180, width / 2f, height / 2f);
                break;
            case SKEncodedOrigin.BottomLeft: // mirror vertical
                canvas.Scale(1, -1, 0, height / 2f);
                break;
            case SKEncodedOrigin.LeftTop: // mirror horizontal + rotate 270
                canvas.Translate(0, 0);
                canvas.Scale(1, -1, 0, height / 2f);
                canvas.Translate(0, height);
                canvas.RotateDegrees(-90);
                break;
            case SKEncodedOrigin.RightTop: // rotate 90
                canvas.Translate(width, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.RightBottom: // mirror horizontal + rotate 90
                canvas.Scale(1, -1, 0, height / 2f);
                canvas.Translate(width, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.LeftBottom: // rotate 270
                canvas.Translate(0, height);
                canvas.RotateDegrees(270);
                break;
        }

        canvas.DrawBitmap(source, 0, 0);
        canvas.Flush();
        return result;
    }
}
