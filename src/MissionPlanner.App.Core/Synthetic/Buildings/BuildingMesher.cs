using System.Numerics;

namespace MissionPlanner.App.Core.Synthetic.Buildings;

/// <summary>
/// The ground buildings stand on: heights (metres MSL) of the terrain as the 3D view draws it, and the
/// satellite picture over it to tint roofs with. <see cref="Key"/> changes whenever the drawn terrain
/// does (a new near patch), so meshes are rebuilt to stand on it.
/// </summary>
public sealed class BuildingGround
{
    public required object Key { get; init; }
    public required Func<double, double, float?> HeightAt { get; init; }
    public DrapeImage? Drape { get; init; }
}

/// <summary>
/// The buildings of one tile ready for the GPU, in the tile's own local frame (x east, y metres MSL,
/// z = −north): interleaved position, normal, roof texture coordinate (−1 on walls) and colour.
/// </summary>
public sealed class BuildingMesh
{
    public const int FloatsPerVertex = 11;

    public required (int X, int Y) Tile { get; init; }
    public required LocalFrame Frame { get; init; }
    public required float[] Vertices { get; init; }
    public required uint[] Indices { get; init; }

    /// <summary>Centre and radius of a sphere holding the mesh, in the tile frame (for culling).</summary>
    public Vector3 Centre { get; init; }

    public float Radius { get; init; }

    /// <summary>The ground (and drape) the mesh was built on.</summary>
    public object? GroundKey { get; init; }

    public DrapeImage? Drape { get; init; }

    public int Buildings { get; init; }

    public int Triangles => Indices.Length / 3;
}

/// <summary>Turns footprints into extruded meshes: walls, a flat roof, an underside for raised parts.</summary>
public static class BuildingMesher
{
    /// <summary>Walls go this far below the lowest ground under a building, so slopes never show a gap.</summary>
    public const float Bury = 1;

    /// <summary>Default wall colours (neutral render, concrete, sandstone, brick-grey) and roof colours.</summary>
    private static readonly Vector3[] WallPalette =
    [
        new(0.80f, 0.78f, 0.74f), new(0.74f, 0.72f, 0.69f), new(0.83f, 0.79f, 0.70f), new(0.70f, 0.67f, 0.64f),
        new(0.86f, 0.84f, 0.80f),
    ];

    private static readonly Vector3[] RoofPalette =
    [
        new(0.58f, 0.56f, 0.54f), new(0.52f, 0.50f, 0.49f), new(0.62f, 0.49f, 0.43f), new(0.48f, 0.47f, 0.47f),
    ];

    /// <summary>
    /// A tile's mesh around the tile's centre. Buildings without ground under them yet are left out;
    /// the triangle count stops at <paramref name="maxTriangles"/> (biggest buildings first).
    /// </summary>
    public static BuildingMesh Build(BuildingTile tile, BuildingGround ground, int maxTriangles = 400_000)
    {
        var frame = new LocalFrame(Tiles.Lat(tile.Y + 0.5, tile.Zoom), Tiles.Lng(tile.X + 0.5, tile.Zoom));
        var v = new List<float>(tile.Buildings.Count * 120);
        var idx = new List<uint>(tile.Buildings.Count * 60);
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        var count = 0;
        foreach (var b in tile.Buildings)
        {
            if (idx.Count / 3 >= maxTriangles)
                break;
            if (Add(b, frame, ground, v, idx, ref min, ref max))
                count++;
        }

        var centre = count > 0 ? (min + max) / 2 : Vector3.Zero;
        return new BuildingMesh
        {
            Tile = (tile.X, tile.Y),
            Frame = frame,
            Vertices = v.ToArray(),
            Indices = idx.ToArray(),
            Centre = centre,
            Radius = count > 0 ? (max - min).Length() / 2 : 0,
            GroundKey = ground.Key,
            Drape = ground.Drape,
            Buildings = count,
        };
    }

    /// <summary>Adds one footprint; false when it was skipped (degenerate, or no ground known).</summary>
    public static bool Add(BuildingFootprint b, LocalFrame frame, BuildingGround ground, List<float> v, List<uint> idx,
        ref Vector3 min, ref Vector3 max)
    {
        // rings in local metres (x east, y north), outline counter-clockwise, holes clockwise
        var rings = new List<double[]>();
        for (var r = 0; r < b.Rings.Length; r++)
        {
            var ring = Clean(b.Rings[r], frame);
            if (ring == null)
            {
                if (r == 0)
                    return false;
                continue;
            }

            var area = Earcut.SignedArea(ring, 0, ring.Length);
            if (r == 0 && Math.Abs(area) < 2 * 1.0)
                return false; // under a square metre
            if ((r == 0) != (area > 0))
                Reverse(ring);
            rings.Add(ring);
        }

        // stands on the lowest ground under the outline (and its middle), so it never floats
        float? lowest = null;
        foreach (var p in b.Rings[0])
            lowest = Lower(lowest, ground.HeightAt(p.Lat, p.Lng));
        var (clat, clng) = OverpassParser.Centre(b.Rings[0]);
        lowest = Lower(lowest, ground.HeightAt(clat, clng));
        if (lowest is not { } groundHeight)
            return false;

        var top = groundHeight + b.Height;
        var bottom = b.MinHeight > 0 ? groundHeight + b.MinHeight : groundHeight - Bury;
        var hash = (uint)(b.Id ^ (b.Id >> 29)) * 2654435761u;
        var wall = b.WallColour is { } wc ? Rgb(wc) : WallPalette[hash % WallPalette.Length];
        var roof = b.RoofColour is { } rc ? Rgb(rc) : RoofPalette[(hash >> 8) % RoofPalette.Length];

        // walls: a quad per edge with its own outward normal (flat shading)
        foreach (var ring in rings)
        {
            var n = ring.Length / 2;
            for (var i = 0; i < n; i++)
            {
                var j = (i + 1) % n;
                double ax = ring[i * 2], ay = ring[i * 2 + 1], bx = ring[j * 2], by = ring[j * 2 + 1];
                var dx = bx - ax;
                var dy = by - ay;
                var len = Math.Sqrt(dx * dx + dy * dy);
                if (len < 1e-3)
                    continue;
                // right of the direction of travel: outward for a counter-clockwise outline, into a courtyard for a clockwise hole
                var nx = (float)(dy / len);
                var nNorth = (float)(-dx / len);
                var normal = new Vector3(nx, 0, -nNorth);
                var start = (uint)(v.Count / BuildingMesh.FloatsPerVertex);
                Vertex(v, ax, bottom, ay, normal, -1, -1, wall, ref min, ref max);
                Vertex(v, bx, bottom, by, normal, -1, -1, wall, ref min, ref max);
                Vertex(v, bx, top, by, normal, -1, -1, wall, ref min, ref max);
                Vertex(v, ax, top, ay, normal, -1, -1, wall, ref min, ref max);
                idx.AddRange([start, start + 1, start + 2, start, start + 2, start + 3]);
            }
        }

        // flat roof (and an underside when the part is raised above the ground)
        var flat = new List<double>();
        var holeStarts = new List<int>();
        foreach (var ring in rings)
        {
            if (flat.Count > 0)
                holeStarts.Add(flat.Count / 2);
            flat.AddRange(ring);
        }

        var tris = Earcut.Triangulate(flat, holeStarts);
        if (tris.Count == 0)
            return true;
        AddCap(v, idx, flat, tris, top, Vector3.UnitY, roof, frame, ground.Drape, flipped: false, ref min, ref max);
        if (b.MinHeight > 0)
            AddCap(v, idx, flat, tris, bottom, -Vector3.UnitY, wall * 0.8f, frame, null, flipped: true, ref min, ref max);
        return true;
    }

    private static void AddCap(List<float> v, List<uint> idx, List<double> flat, List<int> tris, float y, Vector3 normal, Vector3 colour,
        LocalFrame frame, DrapeImage? drape, bool flipped, ref Vector3 min, ref Vector3 max)
    {
        var start = (uint)(v.Count / BuildingMesh.FloatsPerVertex);
        for (var i = 0; i < flat.Count / 2; i++)
        {
            float u = -1, tv = -1;
            if (drape != null)
            {
                var (lat, lng) = frame.ToGeo(flat[i * 2], flat[i * 2 + 1]);
                (u, tv) = Drape.Uv(drape, lat, lng);
            }

            Vertex(v, flat[i * 2], y, flat[i * 2 + 1], normal, u, tv, colour, ref min, ref max);
        }

        for (var t = 0; t < tris.Count; t += 3)
        {
            idx.Add(start + (uint)tris[t]);
            idx.Add(start + (uint)(flipped ? tris[t + 2] : tris[t + 1]));
            idx.Add(start + (uint)(flipped ? tris[t + 1] : tris[t + 2]));
        }
    }

    private static void Vertex(List<float> v, double east, float y, double north, Vector3 n, float u, float tv, Vector3 c, ref Vector3 min, ref Vector3 max)
    {
        var p = new Vector3((float)east, y, (float)-north);
        min = Vector3.Min(min, p);
        max = Vector3.Max(max, p);
        v.Add(p.X);
        v.Add(p.Y);
        v.Add(p.Z);
        v.Add(n.X);
        v.Add(n.Y);
        v.Add(n.Z);
        v.Add(u);
        v.Add(tv);
        v.Add(c.X);
        v.Add(c.Y);
        v.Add(c.Z);
    }

    /// <summary>A ring in local metres as x,y pairs, repeated and collinear-duplicate points removed; null if under 3 points.</summary>
    private static double[]? Clean(GeoPoint[] ring, LocalFrame frame)
    {
        var pts = new List<double>(ring.Length * 2);
        foreach (var p in ring)
        {
            var (e, n) = frame.ToLocal(p.Lat, p.Lng);
            var c = pts.Count;
            if (c >= 2 && Math.Abs(pts[c - 2] - e) < 0.01 && Math.Abs(pts[c - 1] - n) < 0.01)
                continue;
            pts.Add(e);
            pts.Add(n);
        }

        // an explicitly closed ring
        while (pts.Count >= 4 && Math.Abs(pts[0] - pts[^2]) < 0.01 && Math.Abs(pts[1] - pts[^1]) < 0.01)
            pts.RemoveRange(pts.Count - 2, 2);
        return pts.Count >= 6 ? pts.ToArray() : null;
    }

    private static void Reverse(double[] ring)
    {
        var n = ring.Length / 2;
        for (var i = 0; i < n / 2; i++)
        {
            var j = n - 1 - i;
            (ring[i * 2], ring[j * 2]) = (ring[j * 2], ring[i * 2]);
            (ring[i * 2 + 1], ring[j * 2 + 1]) = (ring[j * 2 + 1], ring[i * 2 + 1]);
        }
    }

    private static float? Lower(float? a, float? b) => a is { } x ? b is { } y ? Math.Min(x, y) : x : b;

    private static Vector3 Rgb(uint rgb) => new(((rgb >> 16) & 0xff) / 255f, ((rgb >> 8) & 0xff) / 255f, (rgb & 0xff) / 255f);
}
