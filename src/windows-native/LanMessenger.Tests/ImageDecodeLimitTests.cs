using System.Buffers.Binary;
using System.IO.Compression;
using LanMessenger.UI.Chat;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LanMessenger.Tests;

// A picture's size is whatever its sender wrote in the header, and decoding it
// costs memory for every pixel claimed. Mirrors BoundedImageTests.swift. That a
// refused or broken picture becomes a file bubble is XAML and is not covered.
[TestClass]
public class ImageDecodeLimitTests
{
    private string _dir = "";

    [TestInitialize]
    public void Setup() => _dir = Directory.CreateTempSubdirectory("image-limit-").FullName;

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_dir, recursive: true);

    [TestMethod]
    public void TheLongerSideIsTheOneThatIsLimited()
    {
        Assert.AreEqual(new ImageDecodeLimit.DecodeSize(560, 0), ImageDecodeLimit.For((4000, 3000), 560));
        Assert.AreEqual(new ImageDecodeLimit.DecodeSize(0, 560), ImageDecodeLimit.For((3000, 4000), 560));
        // Limiting the width of this one would hardly reduce it.
        Assert.AreEqual(new ImageDecodeLimit.DecodeSize(0, 560), ImageDecodeLimit.For((600, 60_000), 560));
    }

    [TestMethod]
    public void AnAbsurdSizeIsRefused()
    {
        Assert.IsNotNull(ImageDecodeLimit.For((8064, 6048), 560));    // 48 megapixels
        Assert.IsNotNull(ImageDecodeLimit.For((12_000, 9000), 560));  // 108 megapixels
        Assert.IsNull(ImageDecodeLimit.For((20_000, 20_000), 560));
        Assert.IsNull(ImageDecodeLimit.ForPreview((20_000, 20_000)));
        // Two edges as long as a PNG can state: the product must not overflow.
        Assert.IsNull(ImageDecodeLimit.For((int.MaxValue, int.MaxValue), 560));
        Assert.IsNull(ImageDecodeLimit.ForPreview((int.MaxValue, int.MaxValue)));
    }

    [TestMethod]
    public void ThePreviewLeavesAnOrdinaryPictureAlone()
    {
        var natural = new ImageDecodeLimit.DecodeSize(0, 0);
        Assert.AreEqual(natural, ImageDecodeLimit.ForPreview((8064, 6048)));
        Assert.AreEqual(new ImageDecodeLimit.DecodeSize(8192, 0), ImageDecodeLimit.ForPreview((20_000, 3000)));
        Assert.AreEqual(new ImageDecodeLimit.DecodeSize(0, 8192), ImageDecodeLimit.ForPreview((100, 60_000)));
    }

    // The decoder is left to try, and to report that it could not.
    [TestMethod]
    public async Task AnUnreadableHeaderIsNotARefusal()
    {
        Assert.AreEqual(new ImageDecodeLimit.DecodeSize(560, 0), ImageDecodeLimit.For(null, 560));
        Assert.AreEqual(new ImageDecodeLimit.DecodeSize(0, 0), ImageDecodeLimit.ForPreview(null));

        Assert.IsNull(await ImageDecodeLimit.ReadSizeAsync(Path.Combine(_dir, "missing.png")));
        Assert.IsNull(await ImageDecodeLimit.ReadSizeAsync(Save("notes.png", "not a picture"u8.ToArray())));
        Assert.IsNull(await ImageDecodeLimit.ReadSizeAsync(Save("empty.png", [])));
    }

    [TestMethod]
    public async Task ASmallFileWithAHugeClaimIsRefused()
    {
        var bomb = BlankPng(12_000);
        Assert.IsTrue(bomb.Length < 50_000, "the point is how little the claim costs to send");
        var size = await ImageDecodeLimit.ReadSizeAsync(Save("bomb.png", bomb));
        Assert.AreEqual((12_000, 12_000), size);
        Assert.IsNull(ImageDecodeLimit.For(size, ImageDecodeLimit.BubblePixels));
    }

    // One pixel on a canvas of 40,000 × 40,000. The decoder reports the pixel.
    [TestMethod]
    public async Task AGifIsMeasuredByItsCanvas()
    {
        byte[] gif =
        [
            .. "GIF89a"u8, 0x40, 0x9C, 0x40, 0x9C, 0x80, 0, 0,   // canvas, then two colours
            0, 0, 0, 0xFF, 0xFF, 0xFF,
            0x2C, 0, 0, 0, 0, 1, 0, 1, 0, 0,                     // a 1 × 1 frame
            2, 2, 0x44, 1, 0, 0x3B,
        ];
        var size = await ImageDecodeLimit.ReadSizeAsync(Save("canvas.gif", gif));
        Assert.AreEqual((40_000, 40_000), size);
    }

    private string Save(string name, byte[] bytes)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    /// A square, all-black PNG at 1 bit per pixel: valid, and almost free to
    /// store at any size.
    private static byte[] BlankPng(int side)
    {
        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, side);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), side);
        header[8] = 1;   // bits per pixel; the rest is greyscale, no interlacing
        Chunk("IHDR", header);

        using var pixels = new MemoryStream();
        using (var zlib = new ZLibStream(pixels, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            var row = new byte[1 + (side + 7) / 8];   // a filter byte, then the bits
            for (var y = 0; y < side; y++) zlib.Write(row);
        }
        Chunk("IDAT", pixels.ToArray());
        Chunk("IEND", []);
        return png.ToArray();

        void Chunk(string name, byte[] body)
        {
            var word = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(word, body.Length);
            png.Write(word);
            byte[] named = [.. System.Text.Encoding.ASCII.GetBytes(name), .. body];
            png.Write(named);
            BinaryPrimitives.WriteUInt32BigEndian(word, Crc32(named));
            png.Write(word);
        }

        static uint Crc32(byte[] data)
        {
            var crc = uint.MaxValue;
            foreach (var b in data)
            {
                crc ^= b;
                for (var i = 0; i < 8; i++) crc = (crc & 1) == 1 ? crc >> 1 ^ 0xEDB88320 : crc >> 1;
            }
            return ~crc;
        }
    }
}
