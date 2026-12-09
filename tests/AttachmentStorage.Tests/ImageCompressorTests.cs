using AttachmentStorage.Core.Configuration;
using AttachmentStorage.Core.Imaging;
using SkiaSharp;

namespace AttachmentStorage.Tests;

public class ImageCompressorTests
{
    private static byte[] NoisyImage(int width, int height, SKEncodedImageFormat format, int quality = 100, bool alpha = false)
    {
        var random = new Random(42);
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, alpha ? SKAlphaType.Unpremul : SKAlphaType.Opaque));
        // Smooth gradient plus noise: behaves like a photo (hard to compress, but responds to quality).
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var n = random.Next(-40, 40);
                bitmap.SetPixel(x, y, new SKColor(
                    (byte)Math.Clamp(x * 255 / width + n, 0, 255),
                    (byte)Math.Clamp(y * 255 / height + n, 0, 255),
                    (byte)Math.Clamp(128 + n, 0, 255),
                    alpha ? (byte)(x % 2 == 0 ? 128 : 255) : (byte)255));
            }
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, quality);
        return data.ToArray();
    }

    [Fact]
    public void Large_jpeg_is_compressed_to_about_20_percent()
    {
        var input = NoisyImage(2400, 1800, SKEncodedImageFormat.Jpeg);
        Assert.True(input.Length > 2 * 1024 * 1024, $"test image is only {input.Length} bytes");

        var result = new ImageCompressor(new CompressionOptions()).Compress(input, "image/jpeg", "photo.jpg");

        Assert.True(result.Compressed);
        Assert.Equal("image/jpeg", result.ContentType);
        Assert.True(result.Content.Length <= input.Length * 0.25, $"{result.Content.Length} vs {input.Length}");
        using var decoded = SKBitmap.Decode(result.Content);
        Assert.Equal(2400, decoded.Width);
    }

    [Fact]
    public void Resizes_to_max_dimension()
    {
        var input = NoisyImage(1600, 1200, SKEncodedImageFormat.Jpeg);
        var options = new CompressionOptions { ThresholdBytes = 1000, MaxDimension = 800 };

        var result = new ImageCompressor(options).Compress(input, "image/jpeg", "photo.jpg");

        using var decoded = SKBitmap.Decode(result.Content);
        Assert.Equal(800, decoded.Width);
        Assert.Equal(600, decoded.Height);
    }

    [Fact]
    public void Small_images_are_left_alone()
    {
        var input = NoisyImage(200, 200, SKEncodedImageFormat.Jpeg);
        var result = new ImageCompressor(new CompressionOptions()).Compress(input, "image/jpeg", "small.jpg");
        Assert.False(result.Compressed);
        Assert.Same(input, result.Content);
    }

    [Fact]
    public void Non_images_are_left_alone()
    {
        var input = new byte[3 * 1024 * 1024];
        new Random(1).NextBytes(input);
        var result = new ImageCompressor(new CompressionOptions()).Compress(input, "application/pdf", "contract.pdf");
        Assert.False(result.Compressed);
        Assert.Equal("application/pdf", result.ContentType);
    }

    [Fact]
    public void Disabled_compression_changes_nothing()
    {
        var input = NoisyImage(2400, 1800, SKEncodedImageFormat.Jpeg);
        var result = new ImageCompressor(new CompressionOptions { Enabled = false }).Compress(input, "image/jpeg", "photo.jpg");
        Assert.False(result.Compressed);
    }

    [Fact]
    public void Transparent_png_stays_png_even_when_conversion_is_on()
    {
        var input = NoisyImage(1200, 900, SKEncodedImageFormat.Png, alpha: true);
        var options = new CompressionOptions { ThresholdBytes = 1000, MaxDimension = 600, ConvertOpaquePngToJpeg = true };
        var result = new ImageCompressor(options).Compress(input, "image/png", "logo.png");
        Assert.True(result.Compressed);
        Assert.Equal("image/png", result.ContentType);
    }

    [Fact]
    public void Opaque_png_becomes_jpeg_when_conversion_is_on()
    {
        var input = NoisyImage(1200, 900, SKEncodedImageFormat.Png);
        var options = new CompressionOptions { ThresholdBytes = 1000, ConvertOpaquePngToJpeg = true };
        var result = new ImageCompressor(options).Compress(input, "image/png", "scan.png");
        Assert.True(result.Compressed);
        Assert.Equal("image/jpeg", result.ContentType);
    }

    // Expected position of stored pixel (x, y) in the displayed image, per EXIF orientation.
    public static TheoryData<SKEncodedOrigin> Origins => new()
    {
        SKEncodedOrigin.TopLeft, SKEncodedOrigin.TopRight, SKEncodedOrigin.BottomRight, SKEncodedOrigin.BottomLeft,
        SKEncodedOrigin.LeftTop, SKEncodedOrigin.RightTop, SKEncodedOrigin.RightBottom, SKEncodedOrigin.LeftBottom,
    };

    [Theory]
    [MemberData(nameof(Origins))]
    public void Exif_orientation_is_applied(SKEncodedOrigin origin)
    {
        const int w = 3, h = 2;
        using var source = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Opaque));
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                source.SetPixel(x, y, new SKColor((byte)(x * 80), (byte)(y * 80), 7));
            }
        }

        using var result = ImageCompressor.ApplyOrientation(source, origin);

        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var (dx, dy) = origin switch
                {
                    SKEncodedOrigin.TopLeft => (x, y),
                    SKEncodedOrigin.TopRight => (w - 1 - x, y),
                    SKEncodedOrigin.BottomRight => (w - 1 - x, h - 1 - y),
                    SKEncodedOrigin.BottomLeft => (x, h - 1 - y),
                    SKEncodedOrigin.LeftTop => (y, x),
                    SKEncodedOrigin.RightTop => (h - 1 - y, x),
                    SKEncodedOrigin.RightBottom => (h - 1 - y, w - 1 - x),
                    SKEncodedOrigin.LeftBottom => (y, w - 1 - x),
                    _ => throw new InvalidOperationException(),
                };
                Assert.Equal(source.GetPixel(x, y), result.GetPixel(dx, dy));
            }
        }
    }
}
