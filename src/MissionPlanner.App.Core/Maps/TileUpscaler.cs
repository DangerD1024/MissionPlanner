using SkiaSharp;

namespace MissionPlanner.App.Core.Maps;

/// <summary>How a map tile is enlarged past the imagery's deepest zoom level.</summary>
public enum UpscaleQuality
{
    /// <summary>Catmull-Rom cubic and a light unsharp mask: a few milliseconds a tile.</summary>
    Fast,

    /// <summary>Lanczos-3 and a stronger unsharp mask that leaves flat areas (JPEG noise) alone: several times the work.</summary>
    High,
}

/// <summary>
/// Enlarges part of a map tile into a whole tile, sharper than the screen's own bilinear stretch: separable
/// resampling (Catmull-Rom or Lanczos-3) then an unsharp mask. Works on premultiplied BGRA, the layout tiles are
/// drawn from, so translucent label layers stay correct. Pure CPU; run it off the UI thread and keep the result.
/// </summary>
public static class TileUpscaler
{
    /// <summary>Decodes a tile (PNG / JPEG / WebP) to premultiplied BGRA; null if it is not an image.</summary>
    public static (byte[] Pixels, int Width, int Height)? Decode(byte[] encoded)
    {
        using var codec = SKCodec.Create(new SKMemoryStream(encoded));
        if (codec == null)
            return null;
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        var pixels = new byte[info.BytesSize];
        unsafe
        {
            fixed (byte* p = pixels)
            {
                var result = codec.GetPixels(info, (IntPtr)p);
                if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
                    return null;
            }
        }

        return (pixels, info.Width, info.Height);
    }

    /// <summary>
    /// The square part of <paramref name="src"/> at (<paramref name="x"/>, <paramref name="y"/>) of side
    /// <paramref name="side"/> source pixels, enlarged to <paramref name="outSize"/> x <paramref name="outSize"/>.
    /// </summary>
    public static byte[] Upscale(byte[] src, int width, int height, double x, double y, double side, int outSize, UpscaleQuality quality)
    {
        if (src.Length < width * height * 4 || outSize <= 0 || side <= 0)
            throw new ArgumentException("bad tile or region");
        Func<double, double> kernel = quality == UpscaleQuality.High ? Lanczos3 : CatmullRom;
        var support = quality == UpscaleQuality.High ? 3 : 2;
        var scale = side / outSize;

        // horizontal pass: only the source rows the vertical pass will read
        var rowFrom = Math.Max(0, (int)Math.Floor(y - support));
        var rowTo = Math.Min(height - 1, (int)Math.Ceiling(y + side + support));
        var rows = rowTo - rowFrom + 1;
        var columns = Weights(x, scale, outSize, width, kernel, support);
        var mid = new float[rows * outSize * 4];
        for (var r = 0; r < rows; r++)
        {
            var srcRow = (rowFrom + r) * width * 4;
            var midRow = r * outSize * 4;
            for (var o = 0; o < outSize; o++)
            {
                var (first, w) = columns[o];
                float b = 0, g = 0, rr = 0, a = 0;
                for (var k = 0; k < w.Length; k++)
                {
                    var s = srcRow + (first + k) * 4;
                    var wk = w[k];
                    b += src[s] * wk;
                    g += src[s + 1] * wk;
                    rr += src[s + 2] * wk;
                    a += src[s + 3] * wk;
                }

                var m = midRow + o * 4;
                mid[m] = b;
                mid[m + 1] = g;
                mid[m + 2] = rr;
                mid[m + 3] = a;
            }
        }

        // vertical pass
        var lines = Weights(y, scale, outSize, height, kernel, support);
        var big = new float[outSize * outSize * 4];
        for (var o = 0; o < outSize; o++)
        {
            var (first, w) = lines[o];
            var dstRow = o * outSize * 4;
            for (var k = 0; k < w.Length; k++)
            {
                var midRow = (first + k - rowFrom) * outSize * 4;
                var wk = w[k];
                for (var i = 0; i < outSize * 4; i++)
                    big[dstRow + i] += mid[midRow + i] * wk;
            }
        }

        return quality == UpscaleQuality.High
            ? Sharpen(big, outSize, amount: 0.9f, radius: 2, threshold: 3f)
            : Sharpen(big, outSize, amount: 0.5f, radius: 1, threshold: 0f);
    }

    /// <summary>For each output pixel, the first source pixel and the normalised weights (edges clamped).</summary>
    private static (int First, float[] Weights)[] Weights(double start, double scale, int outSize, int limit,
        Func<double, double> kernel, int support)
    {
        var result = new (int, float[])[outSize];
        for (var o = 0; o < outSize; o++)
        {
            // centre of the output pixel in source pixel coordinates (pixel centres at +0.5)
            var centre = start + (o + 0.5) * scale - 0.5;
            var first = (int)Math.Floor(centre) - support + 1;
            var w = new float[support * 2];
            double sum = 0;
            for (var k = 0; k < w.Length; k++)
            {
                var v = kernel(centre - (first + k));
                w[k] = (float)v;
                sum += v;
            }

            // clamp taps that fall off the tile onto its edge pixels
            var lo = Math.Clamp(first, 0, limit - 1);
            var hi = Math.Clamp(first + w.Length - 1, 0, limit - 1);
            var folded = new float[hi - lo + 1];
            for (var k = 0; k < w.Length; k++)
                folded[Math.Clamp(first + k, 0, limit - 1) - lo] += (float)(w[k] / sum);
            result[o] = (lo, folded);
        }

        return result;
    }

    private static double CatmullRom(double x)
    {
        x = Math.Abs(x);
        return x < 1 ? 1.5 * x * x * x - 2.5 * x * x + 1
            : x < 2 ? -0.5 * x * x * x + 2.5 * x * x - 4 * x + 2
            : 0;
    }

    private static double Lanczos3(double x)
    {
        x = Math.Abs(x);
        if (x < 1e-9)
            return 1;
        if (x >= 3)
            return 0;
        var px = Math.PI * x;
        return 3 * Math.Sin(px) * Math.Sin(px / 3) / (px * px);
    }

    /// <summary>
    /// Unsharp mask (box blur of the given radius, run twice ≈ Gaussian), then rounding to bytes with colour kept
    /// within alpha (premultiplied). With a threshold, differences smaller than it are left alone.
    /// </summary>
    private static byte[] Sharpen(float[] img, int size, float amount, int radius, float threshold)
    {
        var blurred = BoxBlur(BoxBlur(img, size, radius), size, radius);
        var dst = new byte[img.Length];
        for (var p = 0; p < img.Length; p += 4)
        {
            var a = Math.Clamp(img[p + 3], 0f, 255f);
            for (var c = 0; c < 3; c++)
            {
                var v = img[p + c];
                var d = v - blurred[p + c];
                if (Math.Abs(d) > threshold)
                    v += amount * d;
                dst[p + c] = (byte)Math.Clamp(MathF.Round(v), 0f, a);
            }

            dst[p + 3] = (byte)MathF.Round(a);
        }

        return dst;
    }

    private static float[] BoxBlur(float[] img, int size, int radius)
    {
        var tmp = new float[img.Length];
        var dst = new float[img.Length];
        var n = 2 * radius + 1;
        // rows then columns, edges clamped
        for (var yy = 0; yy < size; yy++)
        {
            for (var xx = 0; xx < size; xx++)
            {
                for (var c = 0; c < 4; c++)
                {
                    float s = 0;
                    for (var k = -radius; k <= radius; k++)
                        s += img[(yy * size + Math.Clamp(xx + k, 0, size - 1)) * 4 + c];
                    tmp[(yy * size + xx) * 4 + c] = s / n;
                }
            }
        }

        for (var yy = 0; yy < size; yy++)
        {
            for (var xx = 0; xx < size; xx++)
            {
                for (var c = 0; c < 4; c++)
                {
                    float s = 0;
                    for (var k = -radius; k <= radius; k++)
                        s += tmp[(Math.Clamp(yy + k, 0, size - 1) * size + xx) * 4 + c];
                    dst[(yy * size + xx) * 4 + c] = s / n;
                }
            }
        }

        return dst;
    }
}
