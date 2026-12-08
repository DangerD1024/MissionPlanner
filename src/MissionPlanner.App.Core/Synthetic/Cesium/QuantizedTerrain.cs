using System.Text;
using System.Text.Json;

namespace MissionPlanner.App.Core.Synthetic.Cesium;

/// <summary>Imagery for a terrain tile's rectangle (degrees), stitched into one picture; null: plain ground.</summary>
public delegate Task<DrapeImage?> TerrainImagery(GeoTileKey key, CancellationToken cancel);

/// <summary>
/// Quantized-mesh terrain (Cesium World Terrain): layer.json (tile URL template, version, extensions,
/// availability), the geographic quadtree refined by screen-space error, tiles decoded with
/// <see cref="QuantizedMeshTile"/> into meshes with skirts and the imagery draped on them. Children are added
/// when their parent has loaded and all four exist (from layer.json's ranges or the parent's metadata).
/// </summary>
public sealed class QuantizedTerrain : TileTree
{
    private readonly ITileResource _resource;
    private readonly TerrainImagery? _imagery;
    private readonly object _gate = new();
    private readonly List<(int Level, int StartX, int StartY, int EndX, int EndY)> _available = new();
    private string _template = "{z}/{x}/{y}.terrain?v={version}";
    private string _version = "1.0.0";
    private string _extensions = "";
    private int _maxLevel = 20;
    private int _knownLevels;

    public QuantizedTerrain(ITileResource resource, TerrainImagery? imagery)
    {
        _resource = resource;
        _imagery = imagery;
        MaxScreenSpaceError = 4;
    }

    /// <summary>Cesium's estimate of a level's geometric error (65 samples across a tile, 2 tiles at level 0).</summary>
    public static double LevelError(int level) => Wgs84.A * 2 * Math.PI * 0.25 / (65 * 2) / (1 << level);

    public string Accept => "application/vnd.quantized-mesh" + (_extensions.Length > 0 ? ";extensions=" + _extensions : "") +
                            ",application/octet-stream;q=0.9,*/*;q=0.01";

    public async Task LoadLayerAsync(CancellationToken cancel)
    {
        var url = _resource.Root;
        if (!url.AbsolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            url = TileUris.Resolve(url, "layer.json");
        var r = await _resource.GetAsync(url, "application/json", 1000, cancel).ConfigureAwait(false);
        if (!r.Ok)
            throw Tileset.Failure(r, url);
        ParseLayer(Encoding.UTF8.GetString(r.Body!), url);
    }

    private Uri _base = new("https://localhost/");

    public void ParseLayer(string json, Uri layerUrl)
    {
        _base = layerUrl;
        using var doc = JsonDocument.Parse(json);
        var l = doc.RootElement;
        if (l.TryGetProperty("tiles", out var tiles) && tiles.GetArrayLength() > 0)
            _template = tiles[0].GetString() ?? _template;
        if (l.TryGetProperty("version", out var v))
            _version = v.GetString() ?? _version;
        if (l.TryGetProperty("maxzoom", out var mz))
            _maxLevel = mz.GetInt32();
        if (l.TryGetProperty("extensions", out var ext))
        {
            // the water mask is not drawn: not asked for
            var wanted = ext.EnumerateArray().Select(e => e.GetString()).Where(e => e is "octvertexnormals" or "metadata").ToArray();
            _extensions = string.Join("-", wanted);
        }

        if (l.TryGetProperty("available", out var av))
        {
            var ranges = QuantizedMeshTile.ParseAvailability(av, 0);
            lock (_gate)
            {
                _available.AddRange(ranges);
                _knownLevels = av.GetArrayLength();
            }
        }

        var root = new TileNode { GeometricError = double.MaxValue, Sphere = new BoundingSphere(new D3(0, 0, 0), Wgs84.A) };
        foreach (var k in new[] { new GeoTileKey(0, 0, 0), new GeoTileKey(0, 1, 0) })
            root.Children.Add(NewTile(k, root, -500, 9000));
        Root = root;
    }

    private TileNode NewTile(GeoTileKey k, TileNode parent, double minH, double maxH)
    {
        var (w, s, e, n) = k.Rect;
        const double rad = Math.PI / 180;
        return new TileNode
        {
            Parent = parent,
            Depth = k.Level + 1,
            TerrainKey = k,
            GeometricError = LevelError(k.Level),
            Sphere = BoundingSphere.FromRegion(w * rad, s * rad, e * rad, n * rad, minH, maxH),
            Content = TileUrl(k),
            State = TileContentState.Unloaded,
        };
    }

    public Uri TileUrl(GeoTileKey k)
    {
        var rel = _template.Replace("{z}", k.Level.ToString()).Replace("{x}", k.X.ToString()).Replace("{y}", k.Y.ToString())
            .Replace("{version}", _version);
        var url = TileUris.Resolve(_base, rel);
        return _extensions.Length > 0 ? TileUris.WithQuery(url, "extensions", _extensions) : url;
    }

    /// <summary>Whether a tile exists: by the ranges known (layer.json, tile metadata); unknown levels are tried.</summary>
    public bool IsAvailable(GeoTileKey k)
    {
        if (k.Level > _maxLevel)
            return false;
        lock (_gate)
        {
            var levelKnown = false;
            foreach (var r in _available)
            {
                if (r.Level != k.Level)
                    continue;
                levelKnown = true;
                if (k.X >= r.StartX && k.X <= r.EndX && k.Y >= r.StartY && k.Y <= r.EndY)
                    return true;
            }

            return !levelKnown && k.Level >= _knownLevels && !_metadataLevels.Contains(k.Level);
        }
    }

    private readonly HashSet<int> _metadataLevels = new();

    protected override async Task<TileLoad> LoadContentAsync(TileNode tile, CancellationToken cancel)
    {
        var key = tile.TerrainKey!.Value;
        var imageryTask = _imagery?.Invoke(key, cancel) ?? Task.FromResult<DrapeImage?>(null);
        var r = await _resource.GetAsync(tile.Content!, Accept, tile.Priority, cancel).ConfigureAwait(false);
        if (!r.Ok)
            throw Tileset.Failure(r, tile.Content!);
        var q = QuantizedMeshTile.Decode(r.Body!);
        if (q.Metadata != null)
        {
            using var doc = JsonDocument.Parse(q.Metadata);
            if (doc.RootElement.TryGetProperty("available", out var av))
            {
                var ranges = QuantizedMeshTile.ParseAvailability(av, key.Level + 1);
                lock (_gate)
                {
                    // this tile's metadata covers its own subtree only: keep ranges, levels it describes are known there
                    _available.AddRange(ranges);
                    foreach (var rg in ranges)
                        _metadataLevels.Add(rg.Level);
                }
            }
        }

        DrapeImage? drape = null;
        try
        {
            drape = await imageryTask.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Debug("3D terrain imagery " + key + ": " + Secrets.Redact(ex.Message));
        }

        var mesh = q.ToMesh(key, drape, Math.Min(LevelError(key.Level) * 5, 2000));
        var children = new List<TileNode>();
        var kids = key.Children.ToArray();
        if (kids.All(IsAvailable))
        {
            foreach (var k in kids)
                children.Add(NewTile(k, tile, q.MinHeight - 50, q.MaxHeight + 50));
        }

        return new TileLoad { Meshes = new List<GeoMesh> { mesh }, Children = children, Sphere = q.Sphere.Radius > 0 ? q.Sphere : null };
    }
}
