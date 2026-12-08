using System.Text;
using System.Text.Json;
using GMap.NET.MapProviders;
using log4net;
using MissionPlanner.App.Core.Maps;
using StbImageSharp;

namespace MissionPlanner.App.Core.Synthetic.Cesium;

/// <summary>One Web Mercator tile's image bytes (x, y, zoom; most urgent first), null when the source has none.</summary>
public delegate Task<byte[]?> MercatorTileFetch(long x, long y, int zoom, double priority, CancellationToken cancel);

/// <summary>
/// ion's default imagery (asset 2, Bing Maps Aerial): the endpoint is external ("BING", a Bing key and URL
/// from ion); Bing's imagery metadata gives the tile URL template (quadkeys). Tiles are Web Mercator; they are
/// draped on the geographic terrain tiles by <see cref="GeoImagery"/>.
/// </summary>
public sealed class BingImagery
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(BingImagery));
    private readonly ITileFetcher _fetcher;
    private readonly string _template;
    private readonly string[] _subdomains;
    private int _requested, _failed;

    internal BingImagery(ITileFetcher fetcher, string template, string[] subdomains, IReadOnlyList<string> attributions, int maxZoom = 21)
    {
        _fetcher = fetcher;
        // n=z: a tile Bing has no imagery for is a 404, not its "no imagery" picture (the next source or a coarser tile is used then)
        _template = template.Contains("n=z", StringComparison.Ordinal) ? template : template + (template.Contains('?') ? "&" : "?") + "n=z";
        _subdomains = subdomains.Length > 0 ? subdomains : new[] { "t0" };
        Attributions = attributions;
        MaxZoom = maxZoom;
    }

    public IReadOnlyList<string> Attributions { get; }

    /// <summary>The deepest zoom Bing's metadata names (zoomMax), 21 when it does not say.</summary>
    public int MaxZoom { get; }

    /// <summary>Tiles asked for and tiles Bing did not give (diagnostics).</summary>
    public (int Requested, int Failed) Counts => (_requested, _failed);

    /// <summary>Null when ion's asset 2 is not a Bing one (the map's imagery is used then).</summary>
    public static async Task<BingImagery?> OpenAsync(IonClient ion, ITileFetcher fetcher, CancellationToken cancel)
    {
        var e = await ion.EndpointAsync(IonAssets.BingAerial, cancel).ConfigureAwait(false);
        if (!string.Equals(e.ExternalType, "BING", StringComparison.OrdinalIgnoreCase) || !e.Options.TryGetValue("key", out var key))
            return null;
        Secrets.Register(key);
        var baseUrl = e.Options.GetValueOrDefault("url", "https://dev.virtualearth.net").TrimEnd('/');
        var style = e.Options.GetValueOrDefault("mapStyle", "Aerial");
        var meta = new Uri($"{baseUrl}/REST/v1/Imagery/Metadata/{Uri.EscapeDataString(style)}?incl=ImageryProviders&uriScheme=https&key={Uri.EscapeDataString(key)}");
        var r = await fetcher.GetAsync(new TileRequest(meta, null, "application/json", 900), cancel).ConfigureAwait(false);
        if (!r.Ok)
        {
            Log.Info("3D: Bing imagery metadata: " + Secrets.Redact(r.Error ?? "HTTP " + r.Status));
            return null;
        }

        using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(r.Body!));
        var res = doc.RootElement.GetProperty("resourceSets")[0].GetProperty("resources")[0];
        var template = res.GetProperty("imageUrl").GetString();
        if (string.IsNullOrEmpty(template))
            return null;
        var subs = res.TryGetProperty("imageUrlSubdomains", out var s) ? s.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() : Array.Empty<string>();
        var maxZoom = res.TryGetProperty("zoomMax", out var zm) && zm.TryGetInt32(out var z) ? z : 21;
        // ion's Bing credit is mostly a logo picture: name the provider in words as well
        var attributions = e.Attributions.Any(a => a.Contains("Microsoft", StringComparison.OrdinalIgnoreCase))
            ? e.Attributions
            : e.Attributions.Append("Bing Maps © Microsoft").ToList();
        return new BingImagery(fetcher, template, subs, attributions, maxZoom);
    }

    public static string QuadKey(long x, long y, int zoom)
    {
        var sb = new StringBuilder(zoom);
        for (var i = zoom; i > 0; i--)
        {
            var digit = 0;
            var mask = 1L << (i - 1);
            if ((x & mask) != 0)
                digit++;
            if ((y & mask) != 0)
                digit += 2;
            sb.Append((char)('0' + digit));
        }

        return sb.ToString();
    }

    /// <summary>The URL of one tile.</summary>
    public Uri TileUrl(long x, long y, int zoom) =>
        new(_template.Replace("{quadkey}", QuadKey(x, y, zoom)).Replace("{subdomain}", _subdomains[(int)((x + y) % _subdomains.Length)])
            .Replace("{culture}", "en-US"));

    /// <summary>One tile's bytes (a <see cref="MercatorTileFetch"/>); null past Bing's deepest zoom or when it has none.</summary>
    public async Task<byte[]?> FetchAsync(long x, long y, int zoom, double priority, CancellationToken cancel)
    {
        if (zoom > MaxZoom)
            return null;
        Interlocked.Increment(ref _requested);
        var r = await _fetcher.GetAsync(new TileRequest(TileUrl(x, y, zoom), null, "image/*", priority), cancel).ConfigureAwait(false);
        if (r.Ok)
            return r.Body;
        Interlocked.Increment(ref _failed);
        Log.Debug($"3D: Bing tile {zoom}/{x}/{y}: {Secrets.Redact(r.Error ?? "HTTP " + r.Status)}");
        return null;
    }
}

/// <summary>A geographic rectangle's cover by Web Mercator tiles at one zoom (columns x0.., rows y0.. from the north).</summary>
public readonly record struct MercatorCover(int Zoom, int X0, int Y0, int TilesX, int TilesY);

/// <summary>
/// Web Mercator imagery (Bing, the map's provider) on geographic (EPSG:4326) terrain tiles: the Mercator tiles
/// overlapping a terrain tile's longitude/latitude rectangle, stitched into one opaque texture, and texture
/// coordinates from latitude through the Mercator projection (<see cref="Drape.Uv"/>), so the picture lands
/// where the 2D map shows it. Tiles a source lacks come from the next source, else from a coarser tile
/// enlarged: the texture never has holes (a transparent texel would cut a hole in the ground).
/// </summary>
public static class GeoImagery
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(GeoImagery));
    private const double MaxLat = 85.05112878;

    /// <summary>
    /// The Mercator tiles covering <paramref name="rect"/> (west, south, east, north in degrees) at
    /// <paramref name="zoom"/>, the zoom dropping until at most <paramref name="maxTiles"/> per side. A
    /// rectangle edge on a tile boundary does not pull in the next tile.
    /// </summary>
    public static MercatorCover Cover((double West, double South, double East, double North) rect, int zoom, int maxTiles)
    {
        var north = Math.Clamp(rect.North, -MaxLat, MaxLat);
        var south = Math.Clamp(rect.South, -MaxLat, MaxLat);
        while (true)
        {
            var last = (1 << zoom) - 1;
            const double eps = 1e-9;
            var x0 = Math.Clamp((int)Math.Floor(Tiles.X(rect.West, zoom) + eps), 0, last);
            var x1 = Math.Clamp((int)Math.Ceiling(Tiles.X(rect.East, zoom) - eps) - 1, x0, last);
            var y0 = Math.Clamp((int)Math.Floor(Tiles.Y(north, zoom) + eps), 0, last);
            var y1 = Math.Clamp((int)Math.Ceiling(Tiles.Y(south, zoom) - eps) - 1, y0, last);
            var cover = new MercatorCover(zoom, x0, y0, x1 - x0 + 1, y1 - y0 + 1);
            if ((cover.TilesX <= maxTiles && cover.TilesY <= maxTiles) || zoom <= 0)
                return cover;
            zoom--;
        }
    }

    /// <summary>
    /// The texture for <paramref name="rect"/>: each tile from the first source that has it, else a coarser tile
    /// of the same sources enlarged (up to <paramref name="coarser"/> zooms up), else the average colour of the
    /// rest. Null when no source gave anything.
    /// </summary>
    public static async Task<DrapeImage?> BuildAsync((double West, double South, double East, double North) rect, int zoom, int maxTiles,
        IReadOnlyList<MercatorTileFetch> sources, double priority, CancellationToken cancel, int coarser = 4)
    {
        var c = Cover(rect, zoom, maxTiles);
        const int size = Tiles.Size;
        var w = c.TilesX * size;
        var h = c.TilesY * size;
        var rgba = new byte[w * h * 4];
        var decoded = new Dictionary<(int Z, long X, long Y), Task<ImageResult?>>();
        var gate = new object();

        // one decoded tile per (z, x, y) for this texture: siblings share their coarser parent
        Task<ImageResult?> Get(int z, long x, long y)
        {
            lock (gate)
            {
                if (!decoded.TryGetValue((z, x, y), out var t))
                    decoded[(z, x, y)] = t = FetchAsync(sources, x, y, z, priority, cancel);
                return t;
            }
        }

        var missing = 0;
        var jobs = new List<Task>();
        for (var j = 0; j < c.TilesY; j++)
        {
            for (var i = 0; i < c.TilesX; i++)
            {
                var (ci, cj) = (i, j);
                jobs.Add(Task.Run(async () =>
                {
                    long x = c.X0 + ci, y = c.Y0 + cj;
                    for (var d = 0; d <= coarser && d <= c.Zoom; d++)
                    {
                        var img = await Get(c.Zoom - d, x >> d, y >> d).ConfigureAwait(false);
                        if (img == null)
                            continue;
                        // the part of the coarser tile this tile is, enlarged
                        var part = (double)img.Width / (1 << d);
                        var sx = (x & ((1L << d) - 1)) * part;
                        var sy = (y & ((1L << d) - 1)) * part * img.Height / img.Width;
                        Blit(img, sx, sy, part, part * img.Height / img.Width, rgba, w, ci * size, cj * size, size);
                        return;
                    }

                    Interlocked.Increment(ref missing);
                }, cancel));
            }
        }

        await Task.WhenAll(jobs).ConfigureAwait(false);
        var tiles = c.TilesX * c.TilesY;
        if (missing == tiles)
            return null;
        if (missing > 0)
            FillGaps(rgba);
        return new DrapeImage(rgba, w, h, c.Zoom, c.X0, c.Y0, c.TilesX, c.TilesY) { Complete = missing == 0 };
    }

    private static async Task<ImageResult?> FetchAsync(IReadOnlyList<MercatorTileFetch> sources, long x, long y, int z, double priority,
        CancellationToken cancel)
    {
        foreach (var source in sources)
        {
            byte[]? bytes;
            try
            {
                bytes = await source(x, y, z, priority, cancel).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Debug($"3D imagery tile {z}/{x}/{y}: {Secrets.Redact(ex.Message)}");
                continue;
            }

            if (bytes == null || bytes.Length == 0)
                continue;
            try
            {
                var img = ImageResult.FromMemory(bytes, ColorComponents.RedGreenBlueAlpha);
                if (img.Width > 0 && img.Height > 0)
                    return img;
            }
            catch (Exception)
            {
                // not a picture (an error page): the next source
            }
        }

        return null;
    }

    /// <summary>Source rectangle (sx, sy, sw, sh in source pixels) into a size×size block of the texture, bilinear, opaque.</summary>
    private static void Blit(ImageResult src, double sx, double sy, double sw, double sh, byte[] dst, int dstWidth, int dx, int dy, int size)
    {
        var data = src.Data;
        int W = src.Width, H = src.Height;
        for (var y = 0; y < size; y++)
        {
            var fy = Math.Clamp(sy + (y + 0.5) * sh / size - 0.5, 0, H - 1);
            var y0 = (int)fy;
            var y1 = Math.Min(y0 + 1, H - 1);
            var ty = fy - y0;
            for (var x = 0; x < size; x++)
            {
                var fx = Math.Clamp(sx + (x + 0.5) * sw / size - 0.5, 0, W - 1);
                var x0 = (int)fx;
                var x1 = Math.Min(x0 + 1, W - 1);
                var tx = fx - x0;
                var o = ((dy + y) * dstWidth + dx + x) * 4;
                for (var k = 0; k < 3; k++)
                {
                    var a = data[(y0 * W + x0) * 4 + k] * (1 - tx) + data[(y0 * W + x1) * 4 + k] * tx;
                    var b = data[(y1 * W + x0) * 4 + k] * (1 - tx) + data[(y1 * W + x1) * 4 + k] * tx;
                    dst[o + k] = (byte)Math.Round(a * (1 - ty) + b * ty);
                }

                dst[o + 3] = 255;
            }
        }
    }

    /// <summary>Gives the texels no tile covered the average colour of the rest (opaque: no holes in the ground).</summary>
    private static void FillGaps(byte[] rgba)
    {
        long r = 0, g = 0, b = 0, n = 0;
        for (var i = 0; i < rgba.Length; i += 4)
        {
            if (rgba[i + 3] == 0)
                continue;
            r += rgba[i];
            g += rgba[i + 1];
            b += rgba[i + 2];
            n++;
        }

        if (n == 0)
            return;
        for (var i = 0; i < rgba.Length; i += 4)
        {
            if (rgba[i + 3] != 0)
                continue;
            rgba[i] = (byte)(r / n);
            rgba[i + 1] = (byte)(g / n);
            rgba[i + 2] = (byte)(b / n);
            rgba[i + 3] = 255;
        }
    }
}

/// <summary>
/// Imagery for terrain tiles: ion's Bing first, the map's own provider (its tile cache) for any tile Bing does
/// not give. A tile with finer terrain below gets imagery two zooms deeper than its level (about one texel
/// per pixel where it is drawn), the deepest terrain three (it is drawn close up).
/// </summary>
public sealed class TerrainDrape
{
    public const int MaxZoom = 19;
    private readonly Func<GMapProvider?> _mapProvider;
    private readonly BingImagery? _bing;
    private readonly Func<GMapProvider, long, long, int, CancellationToken, Task<byte[]?>> _mapFetch;

    public TerrainDrape(Func<GMapProvider?> mapProvider, BingImagery? bing,
        Func<GMapProvider, long, long, int, CancellationToken, Task<byte[]?>>? mapFetch = null)
    {
        _mapProvider = mapProvider;
        _bing = bing;
        _mapFetch = mapFetch ?? MapTiles.GetTileAsync;
    }

    /// <summary>The zoom wanted and the most tiles per side for a terrain tile.</summary>
    public static (int Zoom, int MaxTiles) ZoomFor(TerrainImageryRequest r) =>
        r.Deepest ? (Math.Min(r.Key.Level + 3, MaxZoom), 8) : (Math.Min(r.Key.Level + 2, MaxZoom), 4);

    public IReadOnlyList<MercatorTileFetch> Sources()
    {
        var list = new List<MercatorTileFetch>();
        if (_bing != null)
            list.Add(_bing.FetchAsync);
        var provider = _mapProvider();
        if (provider != null && provider != GMapProviders.EmptyProvider)
            list.Add((x, y, z, _, cancel) => _mapFetch(provider, x, y, z, cancel));
        return list;
    }

    public Task<DrapeImage?> ForTileAsync(TerrainImageryRequest r, CancellationToken cancel)
    {
        var sources = Sources();
        if (sources.Count == 0)
            return Task.FromResult<DrapeImage?>(null);
        var (zoom, maxTiles) = ZoomFor(r);
        return GeoImagery.BuildAsync(r.Key.Rect, zoom, maxTiles, sources, r.Priority, cancel);
    }
}
