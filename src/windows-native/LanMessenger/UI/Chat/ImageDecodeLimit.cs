using Windows.Graphics.Imaging;

namespace LanMessenger.UI.Chat;

/// <summary>
/// How large a received picture may be decoded.
///
/// A picture's size is whatever its header claims, and the claim costs the
/// sender nothing: a 50 KB PNG can say 20,000 × 20,000, and many formats have to
/// be unpacked whole before they can be scaled down. Fixing the decoded width
/// alone also does little for a picture that is narrow and very tall. macOS
/// applies the same limits: see BoundedImage.swift.
/// </summary>
public static class ImageDecodeLimit
{
    /// Above every real camera and screen in ordinary use (108 megapixels).
    public const long MaxSourcePixels = 120_000_000;
    /// Twice the 280 a bubble's picture may measure, for high-DPI screens.
    public const int BubblePixels = 560;
    /// The reply chip is a 36 square cut from the middle of the picture, so its
    /// shorter side needs the detail.
    public const int ChipPixels = 144;
    /// Large enough that a 48-megapixel photo still opens at full detail.
    public const int PreviewPixels = 8192;

    /// <summary>
    /// What to give BitmapImage. At most one side is set, and XAML works out the
    /// other from the picture's shape; zero means "not set".
    /// </summary>
    public readonly record struct DecodeSize(int Width, int Height);

    /// <summary>
    /// The decode size that keeps the longer side to <paramref name="maxSide"/>,
    /// or null for a picture too large to open at all. A header we could not read
    /// is not a refusal: the decoder reports that failure itself.
    /// </summary>
    public static DecodeSize? For((int Width, int Height)? size, int maxSide)
    {
        if (size is not { } s) return new DecodeSize(maxSide, 0);
        if ((long)s.Width * s.Height > MaxSourcePixels) return null;
        return s.Height > s.Width ? new DecodeSize(0, maxSide) : new DecodeSize(maxSide, 0);
    }

    /// <summary>
    /// As <see cref="For"/>, but a picture that already fits is decoded as it is
    /// rather than blown up to the limit. For the preview window, which sizes
    /// itself from the result.
    /// </summary>
    public static DecodeSize? ForPreview((int Width, int Height)? size)
    {
        if (size is not { } s) return new DecodeSize(0, 0);
        return Math.Max(s.Width, s.Height) <= PreviewPixels && (long)s.Width * s.Height <= MaxSourcePixels
            ? new DecodeSize(0, 0)
            : For(size, PreviewPixels);
    }

    /// <summary>
    /// The size a file's header claims, without decoding any pixels. Asked of the
    /// codecs XAML itself decodes with, so there is no format this cannot read
    /// and XAML can. Null when it is not a picture. Never throws.
    /// </summary>
    public static async Task<(int Width, int Height)?> ReadSizeAsync(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            var canvas = ReadGifCanvas(file);
            file.Position = 0;
            var decoder = await BitmapDecoder.CreateAsync(file.AsRandomAccessStream());
            return (Math.Max(canvas.Width, (int)Math.Min(decoder.PixelWidth, int.MaxValue)),
                    Math.Max(canvas.Height, (int)Math.Min(decoder.PixelHeight, int.MaxValue)));
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// The decoder gives the size of a GIF's first frame, which may be one pixel
    /// on an enormous canvas. Zero for anything else.
    private static (int Width, int Height) ReadGifCanvas(Stream file)
    {
        var h = new byte[10];
        return file.ReadAtLeast(h, h.Length, throwOnEndOfStream: false) == h.Length
            && h.AsSpan(0, 4).SequenceEqual("GIF8"u8)
            ? (h[6] | h[7] << 8, h[8] | h[9] << 8)
            : (0, 0);
    }
}
