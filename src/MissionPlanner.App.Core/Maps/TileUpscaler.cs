using System.Buffers;
using SkiaSharp;

namespace MissionPlanner.App.Core.Maps;

/// <summary>How a map tile is enlarged past the imagery's deepest zoom level.</summary>
public enum UpscaleQuality
{
    /// <summary>Catmull-Rom cubic and a light unsharp mask: a few milliseconds a tile.</summary>
    Fast,

    /// <summary>Lanczos-3 and a stronger unsharp mask that leaves flat areas (JPEG noise) alone: several times the work.</summary>
    High,

    /// <summary>
    /// AMD FidelityFX Super Resolution 1.0: EASU (edge-adaptive spatial upsampling: a direction-aware Lanczos-like
    /// kernel with deringing) then RCAS (robust contrast-adaptive sharpening). Ported to the CPU: a tile is enlarged
    /// once and kept, so it needs no GPU and runs everywhere.
    /// </summary>
    Fsr1,
}

/// <summary>
/// Enlarges part of a map tile into a whole tile, sharper than the screen's own bilinear stretch: separable
/// resampling (Catmull-Rom or Lanczos-3) then an unsharp mask. Works on premultiplied BGRA, the layout tiles are
/// drawn from, so translucent label layers stay correct. Pure CPU; run it off the UI thread and keep the result.
/// </summary>
public static class TileUpscaler
{
    // the working images (2-4 MB each) are lent and given back, not left to the garbage collector: a map
    // panned at a deep zoom makes several a second, and large-object churn stalls the UI thread
    private static readonly ArrayPool<float> Floats = ArrayPool<float>.Create(8 * 1024 * 1024, 16);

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
    /// <paramref name="side"/> source pixels, enlarged to <paramref name="outSize"/> x <paramref name="outSize"/>;
    /// written into <paramref name="into"/> when it is given (at least outSize² x 4 bytes), else a new array.
    /// </summary>
    public static byte[] Upscale(byte[] src, int width, int height, double x, double y, double side, int outSize, UpscaleQuality quality,
        byte[]? into = null)
    {
        if (src.Length < width * height * 4 || outSize <= 0 || side <= 0)
            throw new ArgumentException("bad tile or region");
        if (into != null && into.Length < outSize * outSize * 4)
            throw new ArgumentException("output buffer too small", nameof(into));
        if (quality == UpscaleQuality.Fsr1)
        {
            var easu = Easu(src, width, height, x, y, side / outSize, outSize);
            try
            {
                return Rcas(easu, outSize, Sharpness, into);
            }
            finally
            {
                Floats.Return(easu);
            }
        }

        Func<double, double> kernel = quality == UpscaleQuality.High ? Lanczos3 : CatmullRom;
        var support = quality == UpscaleQuality.High ? 3 : 2;
        var scale = side / outSize;

        // horizontal pass: only the source rows the vertical pass will read
        var rowFrom = Math.Max(0, (int)Math.Floor(y - support));
        var rowTo = Math.Min(height - 1, (int)Math.Ceiling(y + side + support));
        var rows = rowTo - rowFrom + 1;
        var columns = Weights(x, scale, outSize, width, kernel, support);
        var mid = Floats.Rent(rows * outSize * 4);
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
        var big = Floats.Rent(outSize * outSize * 4);
        Array.Clear(big, 0, outSize * outSize * 4);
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

        Floats.Return(mid);
        try
        {
            return quality == UpscaleQuality.High
                ? Sharpen(big, outSize, amount: 0.9f, radius: 2, threshold: 3f, into)
                : Sharpen(big, outSize, amount: 0.5f, radius: 1, threshold: 0f, into);
        }
        finally
        {
            Floats.Return(big);
        }
    }

    /// <summary>
    /// A tile with <paramref name="pad"/> pixels of its neighbours around it (NW, N, NE, W, E, SW, S, SE; null where a
    /// neighbour is not loaded: the tile's own edge is repeated there). Resampling then reads across tile edges as
    /// it does inside a tile, so enlarged parts on both sides of a boundary meet without a step.
    /// </summary>
    public static byte[] Pad(byte[] centre, IReadOnlyList<byte[]?> neighbours, int size, int pad, byte[]? into = null)
    {
        var full = size + 2 * pad;
        if (into != null && into.Length < full * full * 4)
            throw new ArgumentException("output buffer too small", nameof(into));
        var dst = into ?? new byte[full * full * 4];
        for (var y = 0; y < full; y++)
        {
            for (var x = 0; x < full; x++)
            {
                var gx = x - pad;
                var gy = y - pad;
                // which tile this pixel falls in (-1, 0, 1 each way)
                var tx = gx < 0 ? -1 : gx >= size ? 1 : 0;
                var ty = gy < 0 ? -1 : gy >= size ? 1 : 0;
                var src = centre;
                if (tx != 0 || ty != 0)
                {
                    var n = neighbours[(ty + 1) * 3 + (tx + 1) - ((ty + 1) * 3 + (tx + 1) > 4 ? 1 : 0)];
                    if (n != null && n.Length >= size * size * 4)
                    {
                        src = n;
                        gx -= tx * size;
                        gy -= ty * size;
                    }
                    else
                    {
                        gx = Math.Clamp(gx, 0, size - 1);
                        gy = Math.Clamp(gy, 0, size - 1);
                    }
                }

                Buffer.BlockCopy(src, (gy * size + gx) * 4, dst, (y * full + x) * 4, 4);
            }
        }

        return dst;
    }

    // ---- FSR 1.0 (AMD FidelityFX, MIT licence), after ffx_fsr1.h: EASU then RCAS ------------------------------

    /// <summary>RCAS sharpness: FSR's default 0.2 stops (exp2(-0.2)).</summary>
    private static readonly float Sharpness = MathF.Pow(2, -0.2f);

    /// <summary>
    /// EASU: for each output pixel, 12 source taps around it; the local edge direction and length from luma
    /// gradients of the 2x2 quad set an anisotropic Lanczos-2 approximation; the result is clamped to the 2x2
    /// quad's range (no ringing).
    /// </summary>
    private static float[] Easu(byte[] src, int width, int height, double x0, double y0, double scale, int outSize)
    {
        var dst = Floats.Rent(outSize * outSize * 4);
        // 12 taps around the quad: b c / e f g h / i j k l / n o
        ReadOnlySpan<int> tx = [0, 1, -1, 0, 1, 2, -1, 0, 1, 2, 0, 1];
        ReadOnlySpan<int> ty = [-1, -1, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2];
        Span<float> c = stackalloc float[12 * 4];
        Span<float> l = stackalloc float[12];
        // per source quad (enlarged many times over, it is shared by many output pixels): its 12 taps, the
        // edge terms of its 4 corners, and its range for deringing
        Span<float> corner = stackalloc float[4 * 3];
        Span<float> mn = stackalloc float[4];
        Span<float> mx = stackalloc float[4];
        int quadX = int.MinValue, quadY = int.MinValue;
        for (var oy = 0; oy < outSize; oy++)
        {
            var py = y0 + (oy + 0.5) * scale - 0.5;
            var fy = (int)Math.Floor(py);
            var ppy = (float)(py - fy);
            for (var ox = 0; ox < outSize; ox++)
            {
                var px = x0 + (ox + 0.5) * scale - 0.5;
                var fx = (int)Math.Floor(px);
                var ppx = (float)(px - fx);
                if (fx != quadX || fy != quadY)
                {
                    quadX = fx;
                    quadY = fy;
                    for (var t = 0; t < 12; t++)
                    {
                        var sx = Math.Clamp(fx + tx[t], 0, width - 1);
                        var sy = Math.Clamp(fy + ty[t], 0, height - 1);
                        var i = (sy * width + sx) * 4;
                        float b = src[i] / 255f, g = src[i + 1] / 255f, r = src[i + 2] / 255f, a = src[i + 3] / 255f;
                        c[t * 4] = b;
                        c[t * 4 + 1] = g;
                        c[t * 4 + 2] = r;
                        c[t * 4 + 3] = a;
                        l[t] = b * 0.5f + (r * 0.5f + g);
                    }

                    // tap indices: b0 c1 e2 f3 g4 h5 i6 j7 k8 l9 n10 o11
                    Corner(corner[..3], l[0], l[2], l[3], l[4], l[7]);
                    Corner(corner.Slice(3, 3), l[1], l[3], l[4], l[5], l[8]);
                    Corner(corner.Slice(6, 3), l[3], l[6], l[7], l[8], l[10]);
                    Corner(corner.Slice(9, 3), l[4], l[7], l[8], l[9], l[11]);
                    for (var ch = 0; ch < 4; ch++)
                    {
                        float f = c[3 * 4 + ch], g = c[4 * 4 + ch], j = c[7 * 4 + ch], k = c[8 * 4 + ch];
                        mn[ch] = MathF.Min(MathF.Min(f, g), MathF.Min(j, k));
                        mx[ch] = MathF.Max(MathF.Max(f, g), MathF.Max(j, k));
                    }
                }

                float w0 = (1 - ppx) * (1 - ppy), w1 = ppx * (1 - ppy), w2 = (1 - ppx) * ppy, w3 = ppx * ppy;
                var dirX = corner[0] * w0 + corner[3] * w1 + corner[6] * w2 + corner[9] * w3;
                var dirY = corner[1] * w0 + corner[4] * w1 + corner[7] * w2 + corner[10] * w3;
                var len = corner[2] * w0 + corner[5] * w1 + corner[8] * w2 + corner[11] * w3;

                var dirR = dirX * dirX + dirY * dirY;
                var zero = dirR < 1f / 32768f;
                dirR = zero ? 1 : 1 / MathF.Sqrt(dirR);
                dirX = zero ? 1 : dirX * dirR;
                dirY *= dirR;
                len *= 0.5f;
                len *= len;
                var stretch = (dirX * dirX + dirY * dirY) / MathF.Max(MathF.Abs(dirX), MathF.Abs(dirY));
                var len2X = 1 + (stretch - 1) * len;
                var len2Y = 1 - 0.5f * len;
                var lob = 0.5f + (1f / 4 - 0.04f - 0.5f) * len;
                var clp = 1 / lob;

                float aB = 0, aG = 0, aR = 0, aA = 0, aW = 0;
                for (var t = 0; t < 12; t++)
                {
                    var offX = tx[t] - ppx;
                    var offY = ty[t] - ppy;
                    var vX = (offX * dirX + offY * dirY) * len2X;
                    var vY = (offX * -dirY + offY * dirX) * len2Y;
                    var d2 = MathF.Min(vX * vX + vY * vY, clp);
                    var wB = 2f / 5 * d2 - 1;
                    var wA = lob * d2 - 1;
                    wB *= wB;
                    wA *= wA;
                    wB = 25f / 16 * wB - (25f / 16 - 1);
                    var w = wB * wA;
                    aB += c[t * 4] * w;
                    aG += c[t * 4 + 1] * w;
                    aR += c[t * 4 + 2] * w;
                    aA += c[t * 4 + 3] * w;
                    aW += w;
                }

                var o = (oy * outSize + ox) * 4;
                // deringing: within the 2x2 quad's range (f g j k)
                for (var ch = 0; ch < 4; ch++)
                {
                    var acc = ch switch { 0 => aB, 1 => aG, 2 => aR, _ => aA };
                    dst[o + ch] = Math.Clamp(aW == 0 ? c[3 * 4 + ch] : acc / aW, mn[ch], mx[ch]);
                }
            }
        }

        return dst;
    }

    /// <summary>
    /// One corner of the quad: its direction (luma gradient) and how much of an edge it is. EASU weights the 4
    /// corners bilinearly by where the output pixel lies, so these are worked out once per quad.
    /// </summary>
    private static void Corner(Span<float> into, float lA, float lB, float lC, float lD, float lE)
    {
        // horizontal: B left of C, D right; vertical: A above, E below
        var lenX = MathF.Max(MathF.Abs(lD - lC), MathF.Abs(lC - lB));
        var dX = lD - lB;
        lenX = lenX > 0 ? Math.Clamp(MathF.Abs(dX) / lenX, 0, 1) : 0;
        var lenY = MathF.Max(MathF.Abs(lE - lC), MathF.Abs(lC - lA));
        var dY = lE - lA;
        lenY = lenY > 0 ? Math.Clamp(MathF.Abs(dY) / lenY, 0, 1) : 0;
        into[0] = dX;
        into[1] = dY;
        into[2] = lenX * lenX + lenY * lenY;
    }

    /// <summary>
    /// RCAS: each pixel sharpened against its 4 neighbours with the largest lobe that keeps it inside their range
    /// (no clipping, no halos), scaled by <paramref name="sharpness"/>. Colour stays within alpha (premultiplied).
    /// </summary>
    private static byte[] Rcas(float[] img, int size, float sharpness, byte[]? into)
    {
        const float limit = 0.25f - 1f / 16;
        var dst = into ?? new byte[size * size * 4];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var e = (y * size + x) * 4;
                var b = (Math.Max(y - 1, 0) * size + x) * 4;
                var h = (Math.Min(y + 1, size - 1) * size + x) * 4;
                var d = (y * size + Math.Max(x - 1, 0)) * 4;
                var f = (y * size + Math.Min(x + 1, size - 1)) * 4;
                var lobe = 0f;
                for (var ch = 0; ch < 3; ch++)
                {
                    var mn4 = MathF.Min(MathF.Min(img[b + ch], img[d + ch]), MathF.Min(img[f + ch], img[h + ch]));
                    var mx4 = MathF.Max(MathF.Max(img[b + ch], img[d + ch]), MathF.Max(img[f + ch], img[h + ch]));
                    var hitMin = MathF.Min(mn4, img[e + ch]) / (4 * mx4 + 1e-6f);
                    var hitMax = (1 - MathF.Max(mx4, img[e + ch])) / (4 * mn4 - 4 - 1e-6f);
                    lobe = ch == 0 ? MathF.Max(-hitMin, hitMax) : MathF.Max(lobe, MathF.Max(-hitMin, hitMax));
                }

                lobe = MathF.Max(-limit, MathF.Min(lobe, 0)) * sharpness;
                var rcp = 1 / (4 * lobe + 1);
                var a = Math.Clamp(img[e + 3], 0f, 1f);
                for (var ch = 0; ch < 3; ch++)
                {
                    var v = (lobe * (img[b + ch] + img[d + ch] + img[f + ch] + img[h + ch]) + img[e + ch]) * rcp;
                    dst[e + ch] = (byte)Math.Clamp(MathF.Round(v * 255), 0, a * 255);
                }

                dst[e + 3] = (byte)MathF.Round(a * 255);
            }
        }

        return dst;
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
    private static byte[] Sharpen(float[] img, int size, float amount, int radius, float threshold, byte[]? into)
    {
        var n = size * size * 4;
        var once = BoxBlur(img, size, radius);
        var blurred = BoxBlur(once, size, radius);
        Floats.Return(once);
        var dst = into ?? new byte[n];
        for (var p = 0; p < n; p += 4)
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

        Floats.Return(blurred);
        return dst;
    }

    private static float[] BoxBlur(float[] img, int size, int radius)
    {
        var tmp = Floats.Rent(size * size * 4);
        var dst = Floats.Rent(size * size * 4);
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

        Floats.Return(tmp);
        return dst;
    }
}
