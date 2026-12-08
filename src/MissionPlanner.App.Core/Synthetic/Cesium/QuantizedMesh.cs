using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace MissionPlanner.App.Core.Synthetic.Cesium;

/// <summary>A tile of the geographic (EPSG:4326, TMS) quadtree quantized-mesh terrain uses: 2×1 tiles at level 0, y from the south.</summary>
public readonly record struct GeoTileKey(int Level, int X, int Y)
{
    public static int TilesX(int level) => 2 << level;
    public static int TilesY(int level) => 1 << level;

    /// <summary>West, south, east, north in degrees.</summary>
    public (double West, double South, double East, double North) Rect
    {
        get
        {
            var size = 180.0 / (1 << Level);
            var west = -180 + X * size;
            var south = -90 + Y * size;
            return (west, south, west + size, south + size);
        }
    }

    public GeoTileKey Parent => new(Level - 1, X >> 1, Y >> 1);

    public IEnumerable<GeoTileKey> Children
    {
        get
        {
            for (var j = 0; j < 2; j++)
            for (var i = 0; i < 2; i++)
                yield return new GeoTileKey(Level + 1, X * 2 + i, Y * 2 + j);
        }
    }

    public override string ToString() => $"{Level}/{X}/{Y}";
}

/// <summary>
/// One decoded quantized-mesh-1.0 terrain tile (Cesium World Terrain): vertices quantized over the tile's
/// rectangle and height range (zig-zag delta coded), high-water-mark triangle indices, edge vertex lists and
/// the optional extensions (oct-encoded normals, water mask, metadata with child availability).
/// </summary>
public sealed class QuantizedMeshTile
{
    public const int MaxValue = 32767;

    public D3 Centre { get; private init; }
    public float MinHeight { get; private init; }
    public float MaxHeight { get; private init; }
    public BoundingSphere Sphere { get; private init; }
    public D3 HorizonOcclusionPoint { get; private init; }
    public ushort[] U { get; private init; } = Array.Empty<ushort>();
    public ushort[] V { get; private init; } = Array.Empty<ushort>();
    public ushort[] H { get; private init; } = Array.Empty<ushort>();
    public uint[] Indices { get; private init; } = Array.Empty<uint>();
    public uint[] West { get; private init; } = Array.Empty<uint>();
    public uint[] South { get; private init; } = Array.Empty<uint>();
    public uint[] East { get; private init; } = Array.Empty<uint>();
    public uint[] North { get; private init; } = Array.Empty<uint>();

    /// <summary>Unit normals in ECEF axes (extension 1), or null.</summary>
    public Vector3[]? Normals { get; private set; }

    /// <summary>1 byte (all land / all water) or 256×256 (extension 2), or null.</summary>
    public byte[]? WaterMask { get; private set; }

    /// <summary>Extension 4's JSON (its "available" lists the descendants that exist), or null.</summary>
    public string? Metadata { get; private set; }

    public int VertexCount => U.Length;

    public static int ZigZag(int v) => (v >> 1) ^ -(v & 1);

    public static QuantizedMeshTile Decode(byte[] b)
    {
        var pos = 0;
        double D() { var v = BinaryPrimitives.ReadDoubleLittleEndian(b.AsSpan(pos)); pos += 8; return v; }
        float F() { var v = BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(pos)); pos += 4; return v; }
        uint U32() { var v = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(pos)); pos += 4; return v; }

        var centre = new D3(D(), D(), D());
        var minH = F();
        var maxH = F();
        var sphere = new BoundingSphere(new D3(D(), D(), D()), D());
        var horizon = new D3(D(), D(), D());

        var n = (int)U32();
        if (n < 0 || pos + n * 6L > b.Length)
            throw new InvalidDataException("quantized-mesh: vertex count past the end");
        var u = new ushort[n];
        var v = new ushort[n];
        var h = new ushort[n];
        foreach (var arr in new[] { u, v, h })
        {
            var acc = 0;
            for (var i = 0; i < n; i++)
            {
                acc += ZigZag(BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(pos)));
                pos += 2;
                arr[i] = (ushort)acc;
            }
        }

        var wide = n > 65536;
        if (wide && pos % 4 != 0)
            pos += 4 - pos % 4;
        else if (pos % 2 != 0)
            pos++;
        uint Index()
        {
            if (wide)
                return U32();
            var x = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(pos));
            pos += 2;
            return x;
        }

        var triangles = (int)U32();
        var indices = new uint[triangles * 3];
        uint highest = 0;
        for (var i = 0; i < indices.Length; i++)
        {
            var code = Index();
            indices[i] = highest - code;
            if (code == 0)
                highest++;
        }

        uint[] Edge()
        {
            var count = (int)U32();
            var e = new uint[count];
            for (var i = 0; i < count; i++)
                e[i] = Index();
            return e;
        }

        var tile = new QuantizedMeshTile
        {
            Centre = centre,
            MinHeight = minH,
            MaxHeight = maxH,
            Sphere = sphere,
            HorizonOcclusionPoint = horizon,
            U = u,
            V = v,
            H = h,
            Indices = indices,
            West = Edge(),
            South = Edge(),
            East = Edge(),
            North = Edge(),
        };

        while (pos + 5 <= b.Length)
        {
            var id = b[pos++];
            var len = (int)U32();
            if (len < 0 || pos + len > b.Length)
                break;
            var ext = b.AsSpan(pos, len);
            pos += len;
            switch (id)
            {
                case 1:
                    var normals = new Vector3[n];
                    for (var i = 0; i < n && i * 2 + 1 < ext.Length; i++)
                        normals[i] = OctDecode(ext[i * 2], ext[i * 2 + 1]);
                    tile.Normals = normals;
                    break;
                case 2:
                    tile.WaterMask = ext.ToArray();
                    break;
                case 4:
                    if (ext.Length >= 4)
                    {
                        var jl = (int)BinaryPrimitives.ReadUInt32LittleEndian(ext);
                        if (jl > 0 && 4 + jl <= ext.Length)
                            tile.Metadata = Encoding.UTF8.GetString(ext.Slice(4, jl));
                    }

                    break;
            }
        }

        return tile;
    }

    /// <summary>Oct-encoded unit vector (two bytes, 0..255 per axis) back to a normal.</summary>
    public static Vector3 OctDecode(byte xb, byte yb)
    {
        var x = xb / 255f * 2 - 1;
        var y = yb / 255f * 2 - 1;
        var z = 1 - Math.Abs(x) - Math.Abs(y);
        if (z < 0)
        {
            var ox = x;
            x = (1 - Math.Abs(y)) * (ox >= 0 ? 1 : -1);
            y = (1 - Math.Abs(ox)) * (y >= 0 ? 1 : -1);
        }

        return Vector3.Normalize(new Vector3(x, y, z));
    }

    /// <summary>Latitude, longitude (degrees) and ellipsoid height of vertex <paramref name="i"/> on a tile rectangle.</summary>
    public (double Lat, double Lng, double Height) Geodetic(int i, (double West, double South, double East, double North) rect) =>
        (rect.South + V[i] / (double)MaxValue * (rect.North - rect.South),
            rect.West + U[i] / (double)MaxValue * (rect.East - rect.West),
            MinHeight + H[i] / (double)MaxValue * (MaxHeight - MinHeight));

    /// <summary>
    /// The tile as a mesh around its header centre, with skirts hanging <paramref name="skirt"/> metres down
    /// from every edge (they hide the cracks between neighbours of different detail) and texture
    /// coordinates on <paramref name="drape"/> when given.
    /// </summary>
    public GeoMesh ToMesh(GeoTileKey key, DrapeImage? drape, double skirt)
    {
        var rect = key.Rect;
        var n = VertexCount;
        var edges = new[] { West, South, East, North };
        var total = n + edges.Sum(e => e.Length);
        var pos = new D3[total];
        var nor = new Vector3[total];
        var uv = new Vector2[total];
        var geo = new (double Lat, double Lng, double H)[n];
        for (var i = 0; i < n; i++)
        {
            geo[i] = Geodetic(i, rect);
            pos[i] = Wgs84.ToEcef(geo[i].Lat, geo[i].Lng, geo[i].H);
            uv[i] = drape != null ? ToVector(Drape.Uv(drape, geo[i].Lat, geo[i].Lng)) : new Vector2(U[i] / (float)MaxValue, 1 - V[i] / (float)MaxValue);
        }

        var normals = Normals;
        var computed = normals == null ? GeoMesh.ComputeNormals(pos.Take(n).ToArray(), Centre, Indices) : null;
        for (var i = 0; i < n; i++)
            nor[i] = normals?[i] ?? computed![i];

        var idx = new List<uint>(Indices.Length + edges.Sum(e => e.Length) * 6);
        idx.AddRange(Indices);
        var next = n;
        foreach (var edge in edges)
        {
            // edge vertices sorted along the edge so consecutive ones form the skirt's quads
            var sorted = edge.OrderBy(e => U[e] + (uint)V[e]).ToArray();
            var first = next;
            foreach (var e in sorted)
            {
                var g = geo[e];
                pos[next] = Wgs84.ToEcef(g.Lat, g.Lng, g.H - skirt);
                nor[next] = nor[e];
                uv[next] = uv[e];
                next++;
            }

            for (var k = 0; k + 1 < sorted.Length; k++)
            {
                uint a = sorted[k], b = sorted[k + 1], c = (uint)(first + k), d = (uint)(first + k + 1);
                // both windings: back faces are not culled anyway
                idx.Add(a);
                idx.Add(c);
                idx.Add(b);
                idx.Add(b);
                idx.Add(c);
                idx.Add(d);
            }
        }

        var textures = drape != null ? new List<MeshTexture> { new(drape.Rgba, drape.Width, drape.Height) } : null;
        return GeoMesh.Build(Centre, pos, nor, uv, idx.ToArray(), textures: textures);
    }

    private static Vector2 ToVector((float U, float V) t) => new(t.U, t.V);

    /// <summary>
    /// Child tiles listed as available in a layer.json "available" level or a tile's metadata: ranges of
    /// {startX, startY, endX, endY} per level, starting at <paramref name="firstLevel"/>.
    /// </summary>
    public static List<(int Level, int StartX, int StartY, int EndX, int EndY)> ParseAvailability(System.Text.Json.JsonElement available, int firstLevel)
    {
        var list = new List<(int, int, int, int, int)>();
        if (available.ValueKind != System.Text.Json.JsonValueKind.Array)
            return list;
        var level = firstLevel;
        foreach (var lvl in available.EnumerateArray())
        {
            if (lvl.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var r in lvl.EnumerateArray())
                {
                    list.Add((level, r.GetProperty("startX").GetInt32(), r.GetProperty("startY").GetInt32(),
                        r.GetProperty("endX").GetInt32(), r.GetProperty("endY").GetInt32()));
                }
            }

            level++;
        }

        return list;
    }
}
