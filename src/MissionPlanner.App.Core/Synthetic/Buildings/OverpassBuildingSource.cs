using System.Globalization;
using System.IO.Compression;
using System.Net;
using log4net;

namespace MissionPlanner.App.Core.Synthetic.Buildings;

/// <summary>An Overpass server's answer: HTTP status (0: no answer), the body, and a Retry-After it asked for.</summary>
public readonly record struct OverpassResponse(int Status, string? Body, TimeSpan? RetryAfter = null);

/// <summary>
/// OpenStreetMap buildings through the Overpass API, one small tile (zoom 15, under a kilometre
/// square) per query, following the Overpass usage policy: a tile is asked for once and kept on disk
/// for <see cref="Expiry"/>, one request at a time with a pause between, and on "too many requests"
/// or a gateway timeout the source waits (doubling, up to <see cref="MaxBackoff"/>, or as long as the
/// server's Retry-After says) and serves only what it has on disk meanwhile.
/// </summary>
public sealed class OverpassBuildingSource : IBuildingSource
{
    public const string DefaultEndpoint = "https://overpass-api.de/api/interpreter";
    public const int TileZoom = 15;

    /// <summary>Public Overpass instances offered in the settings (any other URL can be typed in).</summary>
    public static readonly IReadOnlyList<string> Mirrors =
    [
        DefaultEndpoint,
        "https://lz4.overpass-api.de/api/interpreter",
        "https://z.overpass-api.de/api/interpreter",
        "https://overpass.private.coffee/api/interpreter",
        "https://overpass.kumi.systems/api/interpreter",
        "https://maps.mail.ru/osm/tools/overpass/api/interpreter",
    ];

    public static readonly TimeSpan Expiry = TimeSpan.FromDays(30);
    public static readonly TimeSpan FirstBackoff = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(10);

    private static readonly ILog Log = LogManager.GetLogger(typeof(OverpassBuildingSource));
    private static readonly Lazy<HttpClient> Http = new(() =>
    {
        var http = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromSeconds(60),
        };
        // the application, nothing about the user
        http.DefaultRequestHeaders.UserAgent.ParseAdd("MissionPlanner/3 (3D view buildings; +https://github.com/ArduPilot/MissionPlanner)");
        return http;
    });

    private readonly string _cacheDir;
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);
    private string _endpoint = DefaultEndpoint;
    private DateTime _nextRequest = DateTime.MinValue;
    private int _failures;

    public OverpassBuildingSource(string cacheDir, string? endpoint = null)
    {
        _cacheDir = cacheDir;
        Endpoint = endpoint ?? DefaultEndpoint;
    }

    public int Zoom => TileZoom;

    public string Attribution => "© OpenStreetMap contributors";

    /// <summary>The Overpass interpreter URL (blank or invalid: the default).</summary>
    public string Endpoint
    {
        get => Volatile.Read(ref _endpoint);
        set
        {
            var url = Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? u.ToString() : DefaultEndpoint;
            if (Interlocked.Exchange(ref _endpoint, url) != url)
            {
                // another server: no reason to keep waiting out the old one's backoff
                lock (_oneAtATime)
                {
                    _failures = 0;
                    BackoffUntil = DateTime.MinValue;
                }
            }
        }
    }

    /// <summary>Tests replace the network: (endpoint, query) → response.</summary>
    public Func<string, string, CancellationToken, Task<OverpassResponse>>? Download { get; set; }

    /// <summary>The time (tests move it on).</summary>
    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>Pause between two requests.</summary>
    public TimeSpan MinInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>No request before this (after "too many requests", a gateway timeout or no answer).</summary>
    public DateTime BackoffUntil { get; private set; } = DateTime.MinValue;

    /// <summary>Requests sent to the server so far.</summary>
    public int Requests => Volatile.Read(ref _requests);

    private int _requests;

    public string CacheFile(int x, int y) => Path.Combine(_cacheDir, TileZoom.ToString(CultureInfo.InvariantCulture),
        x.ToString(CultureInfo.InvariantCulture), y.ToString(CultureInfo.InvariantCulture) + ".bin");

    public async Task<BuildingTile?> GetTileAsync(int x, int y, CancellationToken cancel)
    {
        var file = CacheFile(x, y);
        BuildingTile? stale = null;
        if (File.Exists(file))
        {
            stale = BuildingCache.Read(file, TileZoom, x, y);
            if (stale != null && Clock() - File.GetLastWriteTimeUtc(file) < Expiry)
                return stale;
        }

        await _oneAtATime.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            if (Clock() < BackoffUntil)
                return stale;
            var wait = _nextRequest - Clock();
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, cancel).ConfigureAwait(false);

            var query = Query(x, y);
            var endpoint = Endpoint;
            Interlocked.Increment(ref _requests);
            OverpassResponse response;
            try
            {
                response = Download != null
                    ? await Download(endpoint, query, cancel).ConfigureAwait(false)
                    : await FetchAsync(endpoint, query, cancel).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancel.IsCancellationRequested)
            {
                Log.Warn($"buildings {TileZoom}/{x}/{y}: {ex.Message}");
                response = new OverpassResponse(0, null);
            }

            _nextRequest = Clock() + MinInterval;
            if (response.Status != 200 || response.Body == null)
            {
                Failed(response);
                return stale;
            }

            List<BuildingFootprint> buildings;
            try
            {
                buildings = OverpassParser.Parse(response.Body, (TileZoom, x, y));
            }
            catch (Exception ex) when (ex is OverpassException or System.Text.Json.JsonException)
            {
                // a timeout or memory error comes back as 200 with a remark: the server is busy
                Log.Warn($"buildings {TileZoom}/{x}/{y}: {ex.Message}");
                Failed(new OverpassResponse(504, null));
                return stale;
            }

            _failures = 0;
            var tile = new BuildingTile(TileZoom, x, y, buildings);
            try
            {
                BuildingCache.Write(file, tile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"buildings cache {file}: {ex.Message}");
            }

            return tile;
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    private void Failed(OverpassResponse response)
    {
        _failures++;
        var backoff = TimeSpan.FromTicks(Math.Min(MaxBackoff.Ticks, FirstBackoff.Ticks << Math.Min(_failures - 1, 20)));
        if (response.RetryAfter is { } asked && asked > backoff)
            backoff = asked < TimeSpan.FromHours(1) ? asked : TimeSpan.FromHours(1);
        BackoffUntil = Clock() + backoff;
        Log.Info($"buildings: Overpass answered {(response.Status == 0 ? "nothing" : response.Status.ToString(CultureInfo.InvariantCulture))}, " +
                 $"waiting {backoff.TotalSeconds:0} s");
    }

    /// <summary>The query for one tile: buildings and building parts, ways and multipolygons, with their geometry.</summary>
    public static string Query(int x, int y)
    {
        var north = Tiles.Lat(y, TileZoom);
        var south = Tiles.Lat(y + 1, TileZoom);
        var west = Tiles.Lng(x, TileZoom);
        var east = Tiles.Lng(x + 1, TileZoom);
        var bbox = string.Format(CultureInfo.InvariantCulture, "{0:0.#######},{1:0.#######},{2:0.#######},{3:0.#######}", south, west, north, east);
        return "[out:json][timeout:25];(" +
               $"way[\"building\"]({bbox});" +
               $"way[\"building:part\"]({bbox});" +
               $"relation[\"building\"][\"type\"=\"multipolygon\"]({bbox});" +
               $"relation[\"building:part\"][\"type\"=\"multipolygon\"]({bbox});" +
               ");out geom qt;";
    }

    private static async Task<OverpassResponse> FetchAsync(string endpoint, string query, CancellationToken cancel)
    {
        using var content = new FormUrlEncodedContent([new KeyValuePair<string, string>("data", query)]);
        using var response = await Http.Value.PostAsync(endpoint, content, cancel).ConfigureAwait(false);
        var retry = response.Headers.RetryAfter is { } ra
            ? ra.Delta ?? (ra.Date is { } d ? d - DateTimeOffset.UtcNow : null)
            : null;
        var body = response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false) : null;
        return new OverpassResponse((int)response.StatusCode, body, retry);
    }
}

/// <summary>
/// The on-disk form of a building tile: gzip of a small binary (points as 1e-7 degree integers, like
/// OSM itself), a few kilobytes for a city tile where the Overpass JSON is a megabyte.
/// </summary>
public static class BuildingCache
{
    private const int Magic = 0x3142504D; // "MPB1"

    public static void Write(string file, BuildingTile tile)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var fs = File.Create(tmp))
        using (var gz = new GZipStream(fs, CompressionLevel.Optimal))
        using (var w = new BinaryWriter(gz))
        {
            w.Write(Magic);
            w.Write(tile.Buildings.Count);
            foreach (var b in tile.Buildings)
            {
                w.Write(b.Id);
                w.Write(b.Height);
                w.Write(b.MinHeight);
                w.Write((byte)((b.IsPart ? 1 : 0) | (b.WallColour != null ? 2 : 0) | (b.RoofColour != null ? 4 : 0)));
                w.Write(b.WallColour ?? 0);
                w.Write(b.RoofColour ?? 0);
                w.Write(b.Rings.Length);
                foreach (var ring in b.Rings)
                {
                    w.Write(ring.Length);
                    foreach (var p in ring)
                    {
                        w.Write((int)Math.Round(p.Lat * 1e7));
                        w.Write((int)Math.Round(p.Lng * 1e7));
                    }
                }
            }
        }

        File.Move(tmp, file, overwrite: true);
    }

    /// <summary>The tile in a cache file, or null if it is unreadable.</summary>
    public static BuildingTile? Read(string file, int zoom, int x, int y)
    {
        try
        {
            using var fs = File.OpenRead(file);
            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            using var r = new BinaryReader(gz);
            if (r.ReadInt32() != Magic)
                return null;
            var n = r.ReadInt32();
            var list = new List<BuildingFootprint>(Math.Clamp(n, 0, 100_000));
            for (var i = 0; i < n; i++)
            {
                var id = r.ReadInt64();
                var height = r.ReadSingle();
                var min = r.ReadSingle();
                var flags = r.ReadByte();
                var wall = r.ReadUInt32();
                var roof = r.ReadUInt32();
                var rings = new GeoPoint[r.ReadInt32()][];
                for (var k = 0; k < rings.Length; k++)
                {
                    var pts = new GeoPoint[r.ReadInt32()];
                    for (var j = 0; j < pts.Length; j++)
                        pts[j] = new GeoPoint(r.ReadInt32() / 1e7, r.ReadInt32() / 1e7);
                    rings[k] = pts;
                }

                list.Add(new BuildingFootprint
                {
                    Id = id,
                    Height = height,
                    MinHeight = min,
                    IsPart = (flags & 1) != 0,
                    WallColour = (flags & 2) != 0 ? wall : null,
                    RoofColour = (flags & 4) != 0 ? roof : null,
                    Rings = rings,
                });
            }

            return new BuildingTile(zoom, x, y, list);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException or UnauthorizedAccessException or OverflowException)
        {
            return null;
        }
    }
}
