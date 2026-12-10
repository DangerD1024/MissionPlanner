using System.Collections.Concurrent;
using GMap.NET;
using GMap.NET.MapProviders;
using MissionPlanner.Maps;
using MissionPlanner.Utilities;

namespace MissionPlanner.App.Core.Maps;

/// <summary>
/// Tile access through the existing GMap.NET.Core providers and Mission Planner's file tile cache
/// (shared with the WinForms app: &lt;data dir&gt;/gmapcache/TileDBv3). Returns encoded image bytes;
/// decoding and drawing are the UI's job.
/// </summary>
public static class MapTiles
{
    private static readonly object InitLock = new();
    private static bool _initialized;

    /// <summary>
    /// Must run before anything touches <see cref="GMaps.Instance"/>: without an image proxy the
    /// GMaps static constructor goes looking for the WinForms assembly.
    /// </summary>
    public static void Initialize(string? cacheDirectory = null)
    {
        lock (InitLock)
        {
            if (_initialized)
                return;

            GMapProvider.TileImageProxy = TileBytesProxy.Instance;
            GMapProvider.UserAgent = Settings.Instance.UserAgent;

            // OpenStreetMap's servers answer "Access blocked" (HTTP 418) to applications that send
            // openstreetmap.org as the Referer, which GMap.NET's provider does: send none.
            GMapProviders.OpenStreetMap.RefererUrl = string.Empty;

            var cache = new MyImageCache();
            if (cacheDirectory != null)
                cache.CacheLocation = cacheDirectory;

            GMaps.Instance.PrimaryCache = cache;
            // GMap.NET writes downloaded tiles to the cache on one thread, one tile every 333 ms, and holds off for
            // seconds after every read (both meant for its SQLite cache): a screenful took 10 s or more to reach the
            // disk and kept missing it under steady use, so the same tiles were downloaded again next time. The
            // tile-per-file cache needs neither.
            GMaps.Instance.BoostCacheEngine = true;
            GMaps.Instance.CacheOnIdleRead = false;
            PurgeBlockedOsmTilesOnce(cache.CacheLocation);
            // Mission Planner's map access mode (server and cache, server only, cache only)
            GMaps.Instance.Mode = MapOptions.AccessMode;
            _initialized = true;
        }
    }

    /// <summary>Where tiles come from now (<see cref="MapOptions.AccessMode"/> at start).</summary>
    public static AccessMode AccessMode
    {
        get
        {
            Initialize();
            return GMaps.Instance.Mode;
        }
    }

    /// <summary>Raised (on the caller's thread) when <see cref="SetAccessMode"/> changed where tiles come from; maps fetch theirs again.</summary>
    public static event Action? AccessModeChanged;

    /// <summary>Switches where tiles come from at once, as Mission Planner's map cache box does.</summary>
    public static void SetAccessMode(AccessMode mode)
    {
        Initialize();
        if (GMaps.Instance.Mode == mode)
            return;
        GMaps.Instance.Mode = mode;
        AccessModeChanged?.Invoke();
    }

    /// <summary>
    /// Tiles fetched with the blocked Referer were cached as the "Access blocked" picture. Clear the
    /// OpenStreetMap folder of the shared tile cache once so they are downloaded again.
    /// </summary>
    private static void PurgeBlockedOsmTilesOnce(string cacheLocation)
    {
        const string key = "next_osm_cache_purged";
        try
        {
            if (Settings.Instance[key] == "1")
                return;
            var name = GMapProviders.OpenStreetMap.Name;
            foreach (var dir in new[]
                     {
                         Path.Combine(cacheLocation, "TileDBv3", GMapProvider.LanguageStr, name),
                         Path.Combine(cacheLocation, name),
                     })
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            Settings.Instance[key] = "1";
            Settings.Instance.Save();
        }
        catch (Exception)
        {
            // a cache that can't be cleared only means some tiles stay stale
        }
    }

    /// <summary>Built-in providers worth offering first; the full list is GMapProviders.List.</summary>
    public static IReadOnlyList<GMapProvider> CommonProviders { get; } =
    [
        GMapProviders.GoogleSatelliteMap,
        GMapProviders.GoogleHybridMap,
        GMapProviders.GoogleMap,
        GMapProviders.BingSatelliteMap,
        GMapProviders.BingHybridMap,
        GMapProviders.OpenStreetMap,
        EsriWorldImageryProvider.Instance,
        GMapProviders.ArcGIS_World_Topo_Map,
        .. LocalProviders,
    ];

    /// <summary>
    /// Maps made from the user's own files (TOOLS): "Custom" shows the tiles injected into the cache,
    /// "GeoTIFF Custom" draws loaded GeoTIFFs over satellite imagery. Last in <see cref="CommonProviders"/>.
    /// </summary>
    public static IReadOnlyList<GMapProvider> LocalProviders =>
    [
        Custom.Instance,
        GeoTiffImageryProvider.Instance,
    ];

    /// <summary>Raised on a worker thread when a provider request fails (HTTP error, throttling, non-image reply).</summary>
    public static event Action<GMapProvider, int, Exception>? TileFailed;

    private static readonly ConcurrentDictionary<Guid, Lazy<bool>> ProvidersInitialized = new();

    /// <summary>
    /// Runs the provider's one-time setup (the WinForms map control does this when a provider is
    /// selected). Google looks up the current imagery version here; its built-in one is stale and
    /// the server answers 404 without it. Bing fetches its tile URL metadata. A second caller waits
    /// for the first one's setup instead of going on without it.
    /// </summary>
    public static void PrepareProvider(GMapProvider provider)
    {
        foreach (var layer in provider.Overlays ?? [provider])
        {
            _ = ProvidersInitialized.GetOrAdd(layer.Id, id => new Lazy<bool>(() =>
            {
                try
                {
                    layer.OnInitialized();
                }
                catch (Exception)
                {
                    // offline: the built-in defaults stay
                }

                if (layer is GoogleMapProviderBase)
                    _ = GoogleVersions.RefreshOnceAsync();
                return true;
            })).Value;
        }
    }

    /// <summary>
    /// One map tile as its stacked layers (a hybrid map is imagery plus a labels layer).
    /// <see cref="Complete"/> is false when any layer failed, so the caller can retry later;
    /// <see cref="Error"/> then says why (HTTP status, timeout, not in the cache).
    /// </summary>
    public sealed record TileLayers(IReadOnlyList<byte[]> Layers, bool Complete, string? Error = null);

    /// <summary>
    /// Priority of requests that don't say (the 3D view's imagery): after the middle of the 2D map, before its
    /// edges' neighbours. Lower comes first; the 2D map passes each tile's distance in tiles from its middle.
    /// </summary>
    public const double DefaultPriority = 8;

    /// <summary>Priority of bulk downloads (prefetch): only when nothing on screen is waiting.</summary>
    public const double BackgroundPriority = 1000;

    /// <summary>
    /// Downloads in flight at once (over all providers). Each provider keeps one HttpClient, so connections are
    /// reused; the servers (Google mt0-3, Bing t0-3, ...) are shared out by tile, so this is 2-4 per host.
    /// </summary>
    public const int MaxDownloads = 8;

    /// <summary>Tiles from the disk cache at once, else downloaded through <see cref="Downloads"/> by priority.</summary>
    private static readonly TileFetcher Fetcher = CreateFetcher();

    /// <summary>The downloads waiting and running (tiles found in the cache never go through it).</summary>
    public static TileFetchQueue Downloads => Fetcher.Downloads;

    /// <summary>Counts and times of tile reads since start, for diagnostics (MP_LOG_TILES=1 prints them).</summary>
    public static TileLoadStats Stats => Fetcher.Stats;

    private static TileFetcher CreateFetcher()
    {
        var fetcher = new TileFetcher(new TileFetchQueue(MaxDownloads, TimeSpan.FromSeconds(20)), t => ReadCache(t.Provider, t.X, t.Y, t.Zoom),
            t =>
            {
                using var image = GMaps.Instance.GetImageFrom(t.Provider, new GPoint(t.X, t.Y), t.Zoom, out var error);
                return (image?.Data?.ToArray(), error);
            })
        {
            CacheOnly = () => GMaps.Instance.Mode == AccessMode.CacheOnly,
            // some providers do blocking HTTP in their setup, so it runs on the fetcher's pool thread, off the UI thread
            Prepare = t => PrepareProvider(t.Provider),
            BeforeDownload = async (t, cancel) =>
            {
                // Google's tiles need its current version (the built-in one answers 404): wait for the lookup, briefly
                if (t.Provider is not GoogleMapProviderBase)
                    return;
                try
                {
                    await GoogleVersions.RefreshOnceAsync().WaitAsync(TimeSpan.FromSeconds(5), cancel).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                }
            },
        };
        fetcher.Failed += (t, error) => TileFailed?.Invoke(t.Provider, t.Zoom, error);
        return fetcher;
    }

    public static Task<TileLayers> GetTileLayersAsync(GMapProvider provider, long x, long y, int zoom, CancellationToken cancel = default) =>
        GetTileLayersAsync(provider, x, y, zoom, DefaultPriority, cancel);

    /// <summary>All of a tile's layers, requested together (a hybrid tile is not two round trips one after the other).</summary>
    public static async Task<TileLayers> GetTileLayersAsync(GMapProvider provider, long x, long y, int zoom, double priority, CancellationToken cancel)
    {
        Initialize();
        var overlays = provider.Overlays ?? [provider];
        var results = await Task.WhenAll(overlays.Select(layer => Fetcher.FetchAsync(new TileRequest(layer, x, y, zoom), priority, cancel)))
            .ConfigureAwait(false);
        var layers = new List<byte[]>(overlays.Length);
        string? error = null;
        foreach (var (bytes, err) in results)
        {
            if (bytes != null && !IsNoDataPicture(provider, bytes))
                layers.Add(bytes);
            else
                error ??= err ?? "no tile";
        }

        return new TileLayers(layers, error == null, error);
    }

    /// <summary>
    /// Fetches one tile of a single provider (disk cache, then server). Returns null when the server has no tile
    /// or the request failed.
    /// </summary>
    public static Task<byte[]?> GetTileAsync(GMapProvider provider, long x, long y, int zoom, CancellationToken cancel = default) =>
        GetTileAsync(provider, x, y, zoom, DefaultPriority, cancel);

    /// <summary>As <see cref="GetTileAsync(GMapProvider,long,long,int,CancellationToken)"/>, downloaded in turn by <paramref name="priority"/> (lower first).</summary>
    public static async Task<byte[]?> GetTileAsync(GMapProvider provider, long x, long y, int zoom, double priority, CancellationToken cancel)
    {
        Initialize();
        var bytes = (await Fetcher.FetchAsync(new TileRequest(provider, x, y, zoom), priority, cancel).ConfigureAwait(false)).Bytes;
        return bytes != null && IsNoDataPicture(provider, bytes) ? null : bytes;
    }

    // ArcGIS's "Map data not yet available" tile: one 2521-byte JPEG, the same for every tile it lacks
    private const int ArcGisNoDataLength = 2521;
    private static readonly byte[] ArcGisNoDataMd5 = Convert.FromHexString("f27d9de7f80c13501f470595e327aa6d");

    /// <summary>
    /// Whether a tile is the provider's "no imagery this deep here" picture, sent (and cached) as if it were a
    /// tile. It counts as no tile: the 2D map keeps the level above enlarged, the 3D ground its coarser imagery.
    /// </summary>
    public static bool IsNoDataPicture(GMapProvider provider, byte[] bytes) =>
        bytes.Length == ArcGisNoDataLength &&
        provider.Name.StartsWith("ArcGIS", StringComparison.OrdinalIgnoreCase) &&
        System.Security.Cryptography.MD5.HashData(bytes).AsSpan().SequenceEqual(ArcGisNoDataMd5);

    /// <summary>The tile from the disk cache, or null (also when the map is set to server only).</summary>
    private static byte[]? ReadCache(GMapProvider provider, long x, long y, int zoom)
    {
        if (GMaps.Instance.Mode == AccessMode.ServerOnly || provider.BypassCache || GMaps.Instance.PrimaryCache is not { } cache)
            return null;
        try
        {
            using var image = cache.GetImageFromCache(provider.DbId, new GPoint(x, y), zoom);
            return image?.Data?.ToArray();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Holds the encoded bytes as they are. GMap sets <see cref="PureImage.Data"/> after
    /// <see cref="FromStream"/> returns; returning null rejects non-image responses (error pages).
    /// </summary>
    internal sealed class TileBytesProxy : PureImageProxy
    {
        public static readonly TileBytesProxy Instance = new();

        public override PureImage? FromStream(Stream stream)
        {
            Span<byte> head = stackalloc byte[12];
            var start = stream.CanSeek ? stream.Position : 0;
            var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            if (stream.CanSeek)
                stream.Position = start;

            return LooksLikeImage(head[..read]) ? new TileImage() : null;
        }

        public override bool Save(Stream stream, PureImage image)
        {
            if (image?.Data == null)
                return false;
            image.Data.Position = 0;
            image.Data.CopyTo(stream);
            return true;
        }

        internal static bool LooksLikeImage(ReadOnlySpan<byte> b) =>
            (b.Length >= 8 && b[0] == 0x89 && b[1] == (byte)'P' && b[2] == (byte)'N' && b[3] == (byte)'G') ||
            (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) ||
            (b.Length >= 6 && b[0] == (byte)'G' && b[1] == (byte)'I' && b[2] == (byte)'F') ||
            (b.Length >= 12 && b[0] == (byte)'R' && b[1] == (byte)'I' && b[2] == (byte)'F' && b[3] == (byte)'F' &&
             b[8] == (byte)'W' && b[9] == (byte)'E' && b[10] == (byte)'B' && b[11] == (byte)'P');
    }

    private sealed class TileImage : PureImage
    {
        public override void Dispose()
        {
            Data?.Dispose();
            Data = null;
        }
    }
}
