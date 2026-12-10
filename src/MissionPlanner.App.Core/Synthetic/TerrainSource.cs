using System.Collections.Concurrent;
using GMap.NET.MapProviders;
using log4net;
using MissionPlanner.App.Core.Maps;
using StbImageSharp;

namespace MissionPlanner.App.Core.Synthetic;

/// <summary>
/// Ground heights from AWS Terrarium tiles (free, worldwide, PNG-encoded metres; the source ArduDeck
/// uses), downloaded once into the data folder and decoded in managed code.
/// </summary>
public sealed class TerrainSource
{
    public const string UrlTemplate = "https://s3.amazonaws.com/elevation-tiles-prod/terrarium/{0}/{1}/{2}.png";
    private static readonly ILog Log = LogManager.GetLogger(typeof(TerrainSource));
    private static readonly HttpClient Http = CreateHttp();

    private readonly string _cacheDir;
    private readonly ConcurrentDictionary<(int Z, int X, int Y), float[]?> _tiles = new();
    private readonly SemaphoreSlim _downloads = new(4);

    public TerrainSource(string cacheDir) => _cacheDir = cacheDir;

    /// <summary>Tests replace the network (bytes of a Terrarium PNG, or null when there is none).</summary>
    public Func<int, int, int, CancellationToken, Task<byte[]?>>? Download { get; set; }

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("MissionPlanner/3");
        return http;
    }

    /// <summary>A tile's 256×256 heights (row 0 north), from memory, disk or the network; null if unavailable.</summary>
    public async Task<float[]?> GetTileAsync(int z, int x, int y, CancellationToken cancel)
    {
        var n = 1 << z;
        x = ((x % n) + n) % n;
        if (y < 0 || y >= n)
            return null;
        if (_tiles.TryGetValue((z, x, y), out var cached))
            return cached;

        var file = Path.Combine(_cacheDir, z.ToString(), x.ToString(), y + ".png");
        byte[]? png = null;
        if (File.Exists(file))
        {
            png = await File.ReadAllBytesAsync(file, cancel).ConfigureAwait(false);
        }
        else
        {
            await _downloads.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                png = Download != null ? await Download(z, x, y, cancel).ConfigureAwait(false) : await FetchAsync(z, x, y, cancel).ConfigureAwait(false);
                if (png != null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    await File.WriteAllBytesAsync(file, png, cancel).ConfigureAwait(false);
                }
            }
            finally
            {
                _downloads.Release();
            }
        }

        var heights = png == null ? null : Decode(png);
        // a failed download is not remembered: the next rebuild tries again
        if (heights != null)
            _tiles[(z, x, y)] = heights;
        return heights;
    }

    private static async Task<byte[]?> FetchAsync(int z, int x, int y, CancellationToken cancel)
    {
        try
        {
            using var response = await Http.GetAsync(string.Format(UrlTemplate, z, x, y), cancel).ConfigureAwait(false);
            return response.IsSuccessStatusCode ? await response.Content.ReadAsByteArrayAsync(cancel).ConfigureAwait(false) : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancel.IsCancellationRequested)
        {
            Log.Warn($"terrain tile {z}/{x}/{y}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Lowest height kept, in metres. No dry land is lower (the Dead Sea shore is at -430 m); deeper
    /// values are sea floor, where the sea surface is what the view should show, or faults in the
    /// data: over the sea the tiles have an 8-pixel V up to 12.7 km deep along the prime meridian.
    /// They become unknown (NaN), and the patch fills them from the heights around.
    /// </summary>
    public const float LowestHeight = -450;

    /// <summary>Decodes a Terrarium PNG into 256×256 heights (NaN below <see cref="LowestHeight"/>).</summary>
    public static float[]? Decode(byte[] png)
    {
        try
        {
            var img = ImageResult.FromMemory(png, ColorComponents.RedGreenBlue);
            if (img.Width != Tiles.Size || img.Height != Tiles.Size)
                return null;
            var h = new float[Tiles.Size * Tiles.Size];
            var d = img.Data;
            for (var i = 0; i < h.Length; i++)
            {
                var m = Tiles.Terrarium(d[i * 3], d[i * 3 + 1], d[i * 3 + 2]);
                h[i] = m < LowestHeight ? float.NaN : m;
            }
            return h;
        }
        catch (Exception ex)
        {
            Log.Warn("terrain tile decode: " + ex.Message);
            return null;
        }
    }

    /// <summary>The height at a point from tiles already in memory (bilinear); null if not loaded yet.</summary>
    public float? HeightAt(double lat, double lng, int zoom)
    {
        var fx = Tiles.X(lng, zoom);
        var fy = Tiles.Y(lat, zoom);
        var tx = (int)Math.Floor(fx);
        var ty = (int)Math.Floor(fy);
        if (!_tiles.TryGetValue((zoom, tx, ty), out var tile) || tile == null)
            return null;
        var h = Sample(tile, (fx - tx) * Tiles.Size, (fy - ty) * Tiles.Size);
        return float.IsNaN(h) ? null : h;
    }

    private static float Sample(float[] tile, double px, double py)
    {
        px = Math.Clamp(px - 0.5, 0, Tiles.Size - 1.001);
        py = Math.Clamp(py - 0.5, 0, Tiles.Size - 1.001);
        var x0 = (int)px;
        var y0 = (int)py;
        var x1 = Math.Min(x0 + 1, Tiles.Size - 1);
        var y1 = Math.Min(y0 + 1, Tiles.Size - 1);
        var fx = (float)(px - x0);
        var fy = (float)(py - y0);
        var a = tile[y0 * Tiles.Size + x0] * (1 - fx) + tile[y0 * Tiles.Size + x1] * fx;
        var b = tile[y1 * Tiles.Size + x0] * (1 - fx) + tile[y1 * Tiles.Size + x1] * fx;
        return a * (1 - fy) + b * fy;
    }

    /// <summary>
    /// An n×n grid of heights over ±<paramref name="half"/> metres around the frame's origin (row 0
    /// north, column 0 west). Missing tiles leave NaN.
    /// </summary>
    public async Task<float[]> GridAsync(LocalFrame frame, double half, int n, int zoom, CancellationToken cancel)
    {
        var grid = new float[n * n];
        var step = 2 * half / (n - 1);

        // the tiles the grid covers, fetched in parallel
        var (northLat, westLng) = frame.ToGeo(-half, half);
        var (southLat, eastLng) = frame.ToGeo(half, -half);
        var tx0 = (int)Math.Floor(Tiles.X(westLng, zoom));
        var tx1 = (int)Math.Floor(Tiles.X(eastLng, zoom));
        var ty0 = (int)Math.Floor(Tiles.Y(northLat, zoom));
        var ty1 = (int)Math.Floor(Tiles.Y(southLat, zoom));
        var jobs = new List<Task<float[]?>>();
        var keys = new List<(int X, int Y)>();
        for (var ty = ty0; ty <= ty1; ty++)
        {
            for (var tx = tx0; tx <= tx1; tx++)
            {
                keys.Add((tx, ty));
                jobs.Add(GetTileAsync(zoom, tx, ty, cancel));
            }
        }

        var tiles = await Task.WhenAll(jobs).ConfigureAwait(false);
        var map = new Dictionary<(int, int), float[]?>();
        for (var i = 0; i < keys.Count; i++)
            map[keys[i]] = tiles[i];

        for (var row = 0; row < n; row++)
        {
            for (var col = 0; col < n; col++)
            {
                var (lat, lng) = frame.ToGeo(-half + col * step, half - row * step);
                var fx = Tiles.X(lng, zoom);
                var fy = Tiles.Y(lat, zoom);
                var tx = (int)Math.Floor(fx);
                var ty = (int)Math.Floor(fy);
                grid[row * n + col] = map.TryGetValue((tx, ty), out var tile) && tile != null
                    ? Sample(tile, (fx - tx) * Tiles.Size, (fy - ty) * Tiles.Size)
                    : float.NaN;
            }
        }

        return grid;
    }
}

/// <summary>An RGBA picture covering a Mercator tile rectangle (the satellite drape).</summary>
public sealed record DrapeImage(byte[] Rgba, int Width, int Height, int Zoom, int TileX0, int TileY0, int TilesX, int TilesY)
{
    /// <summary>False while any requested tile is missing; the scene retries incomplete imagery.</summary>
    public bool Complete { get; init; } = true;

    /// <summary>How many tiles of this zoom were fetched (the rest is older imagery or transparent).</summary>
    public int LoadedTiles { get; init; } = int.MaxValue;
}

/// <summary>Stitches map tiles (the map's provider, through its cache) into one texture.</summary>
public static class Drape
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(Drape));

    /// <summary>The tiles over ±<paramref name="half"/> m, at most <paramref name="maxTiles"/> per side (the zoom drops to fit).</summary>
    public static async Task<DrapeImage?> BuildAsync(GMapProvider provider, LocalFrame frame, double half, int zoom, int maxTiles,
        CancellationToken cancel, Func<GMapProvider, long, long, int, CancellationToken, Task<byte[]?>>? fetch = null,
        DrapeImage? fallback = null)
    {
        (zoom, var tx0, var ty0, var nx, var ny) = Fit(frame, half, zoom, maxTiles);

        var w = nx * Tiles.Size;
        var h = ny * Tiles.Size;
        var rgba = new byte[w * h * 4];
        // Missing tiles stay transparent: the renderer keeps the coarser imagery underneath.
        // Keep already displayed imagery when recentering or changing zoom/drawing distance.
        var reused = false;
        if (fallback != null)
        {
            var scale = Math.Pow(2, fallback.Zoom - zoom);
            var originX = (tx0 * scale - fallback.TileX0) * Tiles.Size;
            var originY = (ty0 * scale - fallback.TileY0) * Tiles.Size;
            for (var y = 0; y < h; y++)
            {
                cancel.ThrowIfCancellationRequested();
                var sy = (int)Math.Floor(originY + (y + 0.5) * scale);
                if (sy < 0 || sy >= fallback.Height)
                    continue;
                for (var x = 0; x < w; x++)
                {
                    var sx = (int)Math.Floor(originX + (x + 0.5) * scale);
                    if (sx < 0 || sx >= fallback.Width)
                        continue;
                    var src = (sy * fallback.Width + sx) * 4;
                    if (fallback.Rgba[src + 3] == 0)
                        continue;
                    var dst = (y * w + x) * 4;
                    rgba[dst] = fallback.Rgba[src];
                    rgba[dst + 1] = fallback.Rgba[src + 1];
                    rgba[dst + 2] = fallback.Rgba[src + 2];
                    rgba[dst + 3] = fallback.Rgba[src + 3];
                    reused = true;
                }
            }
        }

        var jobs = new List<Task<(int I, int J, byte[]? Rgba, ulong Key)>>();
        for (var j = 0; j < ny; j++)
        {
            for (var i = 0; i < nx; i++)
            {
                var (ci, cj) = (i, j);
                jobs.Add(Task.Run(async () =>
                {
                    try
                    {
                        var (tile, key) = await TileRgbaAsync(provider, tx0 + ci, ty0 + cj, zoom, fetch, cancel).ConfigureAwait(false);
                        return (ci, cj, tile, key);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log.Warn($"drape tile {zoom}/{tx0 + ci}/{ty0 + cj}: {ex.Message}");
                        return (ci, cj, (byte[]?)null, 0UL);
                    }
                }, cancel));
            }
        }

        var tiles = await Task.WhenAll(jobs).ConfigureAwait(false);

        // "Map data not yet available": where it has nothing this deep, ArcGIS sends the same picture for
        // every tile instead of an error. Such tiles are missing ones, so the coarser imagery stays and the
        // detail drape tries a level up; two different places never give the same file otherwise.
        var placeholders = 0;
        if (SendsPlaceholders(provider))
        {
            // (open sea can repeat too, but that is one flat colour, and a placeholder has writing on it)
            foreach (var same in tiles.Where(t => t.Rgba != null).GroupBy(t => t.Key).Where(g => g.Count() > 1 && !IsFlat(g.First().Rgba!)))
                Placeholders.TryAdd((provider.DbId, same.Key), 0);
        }

        var loaded = 0;
        foreach (var (ci, cj, tile, key) in tiles)
        {
            if (tile == null)
                continue;
            if (Placeholders.ContainsKey((provider.DbId, key)))
            {
                placeholders++;
                continue;
            }

            loaded++;
            for (var y = 0; y < Tiles.Size; y++)
                Buffer.BlockCopy(tile, y * Tiles.Size * 4, rgba, ((cj * Tiles.Size + y) * w + ci * Tiles.Size) * 4, Tiles.Size * 4);
        }

        if (placeholders > 0)
            Log.Info($"drape: {provider.Name} has no imagery at zoom {zoom} for {placeholders} of {nx * ny} tiles here");
        return loaded > 0 || reused
            ? new DrapeImage(rgba, w, h, zoom, tx0, ty0, nx, ny) { Complete = loaded == nx * ny, LoadedTiles = loaded }
            : null;
    }

    /// <summary>The "no data here" pictures met so far, by provider and content, so a single one is known too.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(int Provider, ulong Key), byte> Placeholders = new();

    /// <summary>Providers that answer a tile they do not have with a picture saying so (ArcGIS).</summary>
    internal static bool SendsPlaceholders(GMapProvider provider) =>
        provider.Name.StartsWith("ArcGIS", StringComparison.OrdinalIgnoreCase);

    private static bool IsFlat(byte[] rgba)
    {
        for (var i = 4; i < rgba.Length; i += 4)
        {
            if (rgba[i] != rgba[0] || rgba[i + 1] != rgba[1] || rgba[i + 2] != rgba[2])
                return false;
        }

        return true;
    }

    // FNV-1a over the file as it came: the same file is the same picture
    private static ulong ContentKey(byte[] bytes)
    {
        var h = 14695981039346656037UL;
        foreach (var b in bytes)
            h = (h ^ b) * 1099511628211UL;
        return h ^ (ulong)bytes.Length;
    }

    /// <summary>
    /// One tile as 256×256 RGBA with a key of its content (of its bottom layer), or null when it did not come. Without a test <paramref name="fetch"/>, the
    /// provider's layers are stacked as the 2D map stacks them (a hybrid map such as Google's is a
    /// satellite layer plus a transparent labels layer: the labels alone would leave the ground bare);
    /// any missing layer makes the tile missing, so it is retried.
    /// </summary>
    private static async Task<(byte[]? Rgba, ulong Key)> TileRgbaAsync(GMapProvider provider, long x, long y, int zoom,
        Func<GMapProvider, long, long, int, CancellationToken, Task<byte[]?>>? fetch, CancellationToken cancel)
    {
        IReadOnlyList<byte[]> layers;
        if (fetch != null)
        {
            var bytes = await fetch(provider, x, y, zoom, cancel).ConfigureAwait(false);
            if (bytes == null)
                return (null, 0);
            layers = [bytes];
        }
        else
        {
            var stack = await MapTiles.GetTileLayersAsync(provider, x, y, zoom, cancel).ConfigureAwait(false);
            if (!stack.Complete || stack.Layers.Count == 0)
                return (null, 0);
            layers = stack.Layers;
        }

        byte[]? rgba = null;
        foreach (var bytes in layers)
        {
            ImageResult img;
            try
            {
                img = ImageResult.FromMemory(bytes, ColorComponents.RedGreenBlueAlpha);
            }
            catch (Exception)
            {
                return (null, 0);
            }

            if (img.Width != Tiles.Size || img.Height != Tiles.Size)
                return (null, 0);
            if (rgba == null)
            {
                rgba = img.Data;
                continue;
            }

            Over(rgba, img.Data);
        }

        return (rgba, ContentKey(layers[0]));
    }

    /// <summary>Draws <paramref name="top"/> over <paramref name="bottom"/> (straight alpha), in place.</summary>
    internal static void Over(byte[] bottom, byte[] top)
    {
        for (var i = 0; i < bottom.Length; i += 4)
        {
            var a = top[i + 3];
            if (a == 0)
                continue;
            if (a == 255)
            {
                bottom[i] = top[i];
                bottom[i + 1] = top[i + 1];
                bottom[i + 2] = top[i + 2];
                bottom[i + 3] = 255;
                continue;
            }

            var ba = bottom[i + 3] * (255 - a) / 255;
            var oa = a + ba;
            for (var c = 0; c < 3; c++)
                bottom[i + c] = (byte)((top[i + c] * a + bottom[i + c] * ba) / oa);
            bottom[i + 3] = (byte)oa;
        }
    }

    /// <summary>
    /// The zoom (at most <paramref name="zoom"/>) and tile rectangle covering ±<paramref name="half"/> m
    /// around the frame's origin with at most <paramref name="maxTiles"/> tiles per side.
    /// </summary>
    public static (int Zoom, int TileX0, int TileY0, int TilesX, int TilesY) Fit(LocalFrame frame, double half, int zoom, int maxTiles)
    {
        var (northLat, westLng) = frame.ToGeo(-half, half);
        var (southLat, eastLng) = frame.ToGeo(half, -half);
        while (true)
        {
            var tx0 = (int)Math.Floor(Tiles.X(westLng, zoom));
            var ty0 = (int)Math.Floor(Tiles.Y(northLat, zoom));
            var nx = (int)Math.Floor(Tiles.X(eastLng, zoom)) - tx0 + 1;
            var ny = (int)Math.Floor(Tiles.Y(southLat, zoom)) - ty0 + 1;
            if ((nx <= maxTiles && ny <= maxTiles) || zoom <= 1)
                return (zoom, tx0, ty0, nx, ny);
            zoom--;
        }
    }

    /// <summary>Ground size of one drape pixel at a latitude, metres.</summary>
    public static double MetresPerPixel(double lat, int zoom) =>
        2 * Math.PI * 6378137 * Math.Cos(lat * Math.PI / 180) / ((1L << zoom) * Tiles.Size);

    /// <summary>Texture coordinate of a point on the drape.</summary>
    public static (float U, float V) Uv(DrapeImage d, double lat, double lng) =>
        ((float)((Tiles.X(lng, d.Zoom) - d.TileX0) / d.TilesX), (float)((Tiles.Y(lat, d.Zoom) - d.TileY0) / d.TilesY));
}
