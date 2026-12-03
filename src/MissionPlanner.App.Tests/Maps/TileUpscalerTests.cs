using MissionPlanner.App.Core.Maps;
using SkiaSharp;

namespace MissionPlanner.App.Tests.Maps;

/// <summary>Map tiles enlarged past the imagery's deepest zoom level: resampled and sharpened.</summary>
[TestClass]
public class TileUpscalerTests
{
    /// <summary>A 256 px tile in four quadrants: blue, green / red, white (BGRA, opaque).</summary>
    private static byte[] Quadrants(int size = 256)
    {
        var px = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var i = (y * size + x) * 4;
                (byte b, byte g, byte r) = (x < size / 2, y < size / 2) switch
                {
                    (true, true) => ((byte)255, (byte)0, (byte)0),
                    (false, true) => ((byte)0, (byte)255, (byte)0),
                    (true, false) => ((byte)0, (byte)0, (byte)255),
                    _ => ((byte)255, (byte)255, (byte)255),
                };
                px[i] = b;
                px[i + 1] = g;
                px[i + 2] = r;
                px[i + 3] = 255;
            }
        }

        return px;
    }

    private static (byte B, byte G, byte R, byte A) At(byte[] px, int size, int x, int y)
    {
        var i = (y * size + x) * 4;
        return (px[i], px[i + 1], px[i + 2], px[i + 3]);
    }

    [TestMethod]
    [DataRow(UpscaleQuality.Fast)]
    [DataRow(UpscaleQuality.High)]
    public void EnlargesTheAskedPartOfTheTile(UpscaleQuality quality)
    {
        var src = Quadrants();
        // zoom 2 levels past the imagery: the part at (0, 3) of 4x4, the tile's bottom left corner (red)
        var red = TileUpscaler.Upscale(src, 256, 256, 0, 3 * 64, 64, 256, quality);
        Assert.AreEqual(((byte)0, (byte)0, (byte)255, (byte)255), At(red, 256, 128, 128), "a flat area stays flat");
        Assert.AreEqual(((byte)0, (byte)0, (byte)255, (byte)255), At(red, 256, 0, 255), "edges clamp to the tile, no dark rim");

        var corner = TileUpscaler.Upscale(src, 256, 256, 96, 96, 64, 256, quality);
        Assert.AreEqual(((byte)255, (byte)0, (byte)0, (byte)255), At(corner, 256, 20, 20), "top left of the part: blue");
        Assert.AreEqual(((byte)255, (byte)255, (byte)255, (byte)255), At(corner, 256, 236, 236), "bottom right: white");
    }

    [TestMethod]
    public void EdgesStaySharperThanAPlainStretch()
    {
        var src = Quadrants();
        // a part across the blue / green edge, enlarged 8 times: the edge is at output x = 128
        var big = TileUpscaler.Upscale(src, 256, 256, 112, 0, 32, 256, UpscaleQuality.Fast);
        // a bilinear stretch blends over a whole source pixel (8 output pixels each side); this stays within ~2 source px
        Assert.IsGreaterThan(240, (int)At(big, 256, 112, 64).B, "blue 2 source px left of the edge");
        Assert.IsLessThan(15, (int)At(big, 256, 144, 64).B, "green 2 source px right of the edge");
    }

    [TestMethod]
    [DataRow(UpscaleQuality.Fast)]
    [DataRow(UpscaleQuality.High)]
    public void TranslucentLabelsStayPremultiplied(UpscaleQuality quality)
    {
        // a label layer: white text pixels over transparency (premultiplied: colour <= alpha)
        var px = new byte[64 * 64 * 4];
        for (var y = 20; y < 24; y++)
        for (var x = 0; x < 64; x++)
            px[(y * 64 + x) * 4 + 0] = px[(y * 64 + x) * 4 + 1] = px[(y * 64 + x) * 4 + 2] = px[(y * 64 + x) * 4 + 3] = 255;
        var big = TileUpscaler.Upscale(px, 64, 64, 0, 0, 32, 128, quality);
        for (var i = 0; i < big.Length; i += 4)
        {
            Assert.IsLessThanOrEqualTo(big[i + 3], big[i], $"pixel {i / 4}: colour within alpha");
            Assert.IsLessThanOrEqualTo(big[i + 3], big[i + 2]);
        }

        Assert.AreEqual(0, (int)At(big, 128, 64, 8).A, "far from the text: transparent");
    }

    [TestMethod]
    public void DecodesTileImagesToPremultipliedBgra()
    {
        using var bitmap = new SKBitmap(new SKImageInfo(4, 4, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        bitmap.Erase(new SKColor(255, 0, 0, 128));
        using var data = SKImage.FromBitmap(bitmap).Encode(SKEncodedImageFormat.Png, 100);
        var decoded = TileUpscaler.Decode(data.ToArray());
        Assert.IsNotNull(decoded);
        Assert.AreEqual(4, decoded.Value.Width);
        var (b, g, r, a) = At(decoded.Value.Pixels, 4, 1, 1);
        Assert.AreEqual(((byte)0, (byte)0, (byte)128, (byte)128), (b, g, r, a), "red at half alpha, premultiplied");
        Assert.IsNull(TileUpscaler.Decode([1, 2, 3, 4]), "not an image");
    }

    [TestMethod]
    public void FastIsCheapEnoughForEveryVisibleTile()
    {
        var src = Quadrants();
        TileUpscaler.Upscale(src, 256, 256, 0, 0, 64, 256, UpscaleQuality.Fast);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 10; i++)
            TileUpscaler.Upscale(src, 256, 256, 64, 64, 64, 256, UpscaleQuality.Fast);
        // generous: a debug build on a slow test machine
        Assert.IsLessThan(150, clock.ElapsedMilliseconds / 10, "ms per tile");
    }
}
