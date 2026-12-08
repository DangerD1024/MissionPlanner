using System.Text;
using System.Text.Json;

namespace MissionPlanner.App.Core.Synthetic.Cesium;

/// <summary>
/// A 3D Tiles 1.0 / 1.1 tileset (Google Photorealistic 3D Tiles, Cesium OSM Buildings) read through an
/// <see cref="ITileResource"/>: tileset.json and the external tilesets it points to, bounding volumes
/// (box, region, sphere) through the accumulated tile transforms, REPLACE / ADD refinement, and b3dm / glb /
/// cmpt content decoded on worker threads. Content URLs resolve against the tileset that names them and keep
/// its query parameters (Google's session token).
/// </summary>
public sealed class Tileset : TileTree
{
    private readonly ITileResource _resource;

    public Tileset(ITileResource resource) => _resource = resource;

    public ITileResource Resource => _resource;

    /// <summary>glTF up axis of the content (asset.gltfUpAxis; Y unless the tileset says Z).</summary>
    public bool YUp { get; private set; } = true;

    /// <summary>Loads the root tileset.json; throws <see cref="TileFatalException"/> for an authorisation or quota answer.</summary>
    public async Task LoadRootAsync(CancellationToken cancel)
    {
        var r = await _resource.GetAsync(_resource.Root, "application/json", 1000, cancel).ConfigureAwait(false);
        if (!r.Ok)
            throw Failure(r, _resource.Root);
        Root = Parse(Encoding.UTF8.GetString(r.Body!), _resource.Root, D4.Identity, null, 0, root: true);
    }

    internal static Exception Failure(TileResponse r, Uri url) => r.Status switch
    {
        401 or 403 or 402 or 429 => new TileFatalException(r.Status, r.Error ?? $"HTTP {r.Status}"),
        0 => new HttpRequestException(r.Error ?? "no connection"),
        _ => new InvalidDataException($"{r.Error ?? "HTTP " + r.Status} for {Secrets.Redact(url)}"),
    };

    /// <summary>Parses a tileset JSON into a tree under <paramref name="parentTransform"/>.</summary>
    public TileNode Parse(string json, Uri baseUri, D4 parentTransform, TileNode? parent, int depth, bool root = false)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        if (root && r.TryGetProperty("asset", out var asset) && asset.TryGetProperty("gltfUpAxis", out var up))
            YUp = !string.Equals(up.GetString(), "Z", StringComparison.OrdinalIgnoreCase);
        return Node(r.GetProperty("root"), baseUri, parentTransform, parent, depth, parent?.RefineAdd ?? false);
    }

    private static TileNode Node(JsonElement e, Uri baseUri, D4 parentTransform, TileNode? parent, int depth, bool inheritedAdd)
    {
        var transform = e.TryGetProperty("transform", out var tr)
            ? parentTransform * D4.FromColumnMajor(tr.EnumerateArray().Select(x => x.GetDouble()).ToArray())
            : parentTransform;
        var t = new TileNode
        {
            Parent = parent,
            Depth = depth,
            Transform = transform,
            GeometricError = e.TryGetProperty("geometricError", out var ge) ? ge.GetDouble() : 0,
            RefineAdd = e.TryGetProperty("refine", out var rf) ? string.Equals(rf.GetString(), "ADD", StringComparison.OrdinalIgnoreCase) : inheritedAdd,
            Sphere = Volume(e.GetProperty("boundingVolume"), transform),
        };
        if (e.TryGetProperty("content", out var content))
        {
            var uri = content.TryGetProperty("uri", out var u) ? u.GetString() : content.TryGetProperty("url", out var u0) ? u0.GetString() : null;
            if (!string.IsNullOrEmpty(uri))
            {
                t.Content = TileUris.Resolve(baseUri, uri);
                t.State = TileContentState.Unloaded;
            }
        }

        if (e.TryGetProperty("children", out var children))
        {
            foreach (var c in children.EnumerateArray())
                t.Children.Add(Node(c, baseUri, transform, t, depth + 1, t.RefineAdd));
        }

        return t;
    }

    public static BoundingSphere Volume(JsonElement bv, D4 transform)
    {
        double[] A(JsonElement x) => x.EnumerateArray().Select(v => v.GetDouble()).ToArray();
        if (bv.TryGetProperty("region", out var region))
        {
            var r = A(region);
            return BoundingSphere.FromRegion(r[0], r[1], r[2], r[3], r[4], r[5]);
        }

        if (bv.TryGetProperty("box", out var box))
            return BoundingSphere.FromBox(A(box), transform);
        if (bv.TryGetProperty("sphere", out var sphere))
            return BoundingSphere.FromSphere(A(sphere), transform);
        throw new InvalidDataException("tile without a bounding volume");
    }

    /// <summary>The data providers named by the content drawn (glTF asset.copyright), most frequent first.</summary>
    public static string Copyrights(IEnumerable<TileNode> drawn)
    {
        var counts = new Dictionary<string, int>();
        foreach (var t in drawn)
        {
            if (t.Meshes == null)
                continue;
            foreach (var m in t.Meshes)
            {
                if (string.IsNullOrWhiteSpace(m.Copyright))
                    continue;
                foreach (var part in m.Copyright.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    counts[part] = counts.GetValueOrDefault(part) + 1;
            }
        }

        return string.Join("; ", counts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).Select(kv => kv.Key));
    }

    protected override async Task<TileLoad> LoadContentAsync(TileNode tile, CancellationToken cancel)
    {
        var url = tile.Content!;
        var r = await _resource.GetAsync(url, null, tile.Priority, cancel).ConfigureAwait(false);
        if (!r.Ok)
            throw Failure(r, url);
        var body = r.Body!;
        if (body.Length > 0 && body[0] == (byte)'{')
        {
            // an external tileset: its root hangs under this tile, its content resolves against its own URL
            var child = Parse(Encoding.UTF8.GetString(body), url, tile.Transform, tile, tile.Depth + 1);
            return new TileLoad { Children = new List<TileNode> { child }, IsExternalTileset = true, Meshes = new List<GeoMesh>() };
        }

        var meshes = GltfReader.ReadContent(body, tile.Transform, YUp);
        return new TileLoad { Meshes = meshes.Where(m => m.Indices.Length > 0).ToList() };
    }
}
