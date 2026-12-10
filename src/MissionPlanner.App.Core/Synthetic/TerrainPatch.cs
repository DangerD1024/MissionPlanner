using GMap.NET.MapProviders;

namespace MissionPlanner.App.Core.Synthetic;

/// <summary>Detail levels of a terrain patch.</summary>
public sealed record PatchSpec(double Half, int GridSize, int DemZoom, int ImageryZoom, int MaxImageryTiles)
{
    /// <summary>±8 km, 100 m grid, coarse imagery: the horizon and the landscape around.</summary>
    public static readonly PatchSpec Far = new(8000, 161, 11, 14, 10);

    /// <summary>±1.2 km, 20 m grid, sharp imagery: what is under and near the vehicle.</summary>
    public static readonly PatchSpec Near = new(1200, 121, 13, 17, 12);

    /// <summary>Extends the horizon without increasing the mesh or DEM download budget.</summary>
    public static PatchSpec FarFor(double half) => Far with
    {
        Half = half,
        DemZoom = Far.DemZoom - Math.Max(0, (int)Math.Ceiling(Math.Log2(half / Far.Half))),
    };

    /// <summary>
    /// Tiles a side the near drape grows to at most (4096 px, 64 MiB): it is one texture, rebuilt every
    /// few hundred metres and uploaded on the render thread that every view and the stream share.
    /// </summary>
    public const int MaxNearImageryTiles = 16;

    /// <summary>Tiles a side that would keep the near imagery's zoom out to <paramref name="half"/> m.</summary>
    internal static int NearTilesWanted(double half) => (int)Math.Ceiling(Near.MaxImageryTiles * half / Near.Half);

    /// <summary>Hi-res preload radius: grows the sharp-imagery patch and budgets more tiles, up to
    /// <see cref="MaxNearImageryTiles"/> a side, so the imagery zoom is kept as far out as that allows;
    /// beyond it the zoom drops.</summary>
    /// <summary>The near patch reaches this far with its imagery zoom whole; a larger hi-res radius is the middle ring's.</summary>
    public static readonly double MaxNearHalf = Near.Half * MaxNearImageryTiles / Near.MaxImageryTiles;

    /// <summary>Tiles a side of the middle ring's drape at most (6144 px, 144 MiB): it is rebuilt far less often than the near one.</summary>
    public const int MaxMidImageryTiles = 24;

    /// <summary>
    /// The ring between the near patch and the landscape, out to a hi-res radius beyond <see cref="MaxNearHalf"/>:
    /// the sharpest imagery its texture holds over that width. The near patch stays as sharp as it was
    /// under it, so a larger radius never blurs the ground by the vehicle.
    /// </summary>
    public static PatchSpec MidFor(double half) => Near with
    {
        Half = half,
        GridSize = Far.GridSize,
        DemZoom = Near.DemZoom - Math.Clamp((int)Math.Ceiling(Math.Log2(half / (2 * MaxNearHalf))), 0, Near.DemZoom - Far.DemZoom),
        MaxImageryTiles = MaxMidImageryTiles,
    };

    public static PatchSpec NearFor(double half) => Near with
    {
        Half = half,
        MaxImageryTiles = Math.Clamp(NearTilesWanted(half), Near.MaxImageryTiles, MaxNearImageryTiles),
    };
}

/// <summary>
/// A square of terrain ready for the GPU, in its own local frame: interleaved vertices
/// (x east, y height MSL, z = −north, normal, u, v), triangle indices and the drape picture.
/// </summary>
public sealed class TerrainPatch
{
    public const int FloatsPerVertex = 8;

    public required LocalFrame Frame { get; init; }
    public required PatchSpec Spec { get; init; }
    public required float[] Vertices { get; init; }
    public required uint[] Indices { get; init; }
    public DrapeImage? Drape { get; init; }

    /// <summary>False if imagery was requested but some tiles failed, including a wholly missing drape.</summary>
    public bool ImageryComplete { get; private set; } = true;

    /// <summary>The map provider the drape came from (null: none); a different map choice rebuilds the patch.</summary>
    public GMapProvider? Provider { get; private set; }

    /// <summary>Whether real heights were found (false: a flat stand-in at the vehicle's ground level).</summary>
    public bool HasHeights { get; init; }

    /// <summary>The height at the frame's origin (centre of the patch).</summary>
    public float CentreHeight { get; init; }

    /// <summary>Builds a patch around a point; missing heights become <paramref name="fallbackHeight"/>.</summary>
    public static async Task<TerrainPatch> BuildAsync(TerrainSource terrain, GMapProvider? provider, double lat, double lng, PatchSpec spec,
        double fallbackHeight, CancellationToken cancel, DrapeImage? fallbackImagery = null)
    {
        var frame = new LocalFrame(lat, lng);
        var gridTask = terrain.GridAsync(frame, spec.Half, spec.GridSize, spec.DemZoom, cancel);
        var drapeTask = provider == null
            ? Task.FromResult<DrapeImage?>(null)
            : Synthetic.Drape.BuildAsync(provider, frame, spec.Half, spec.ImageryZoom, spec.MaxImageryTiles, cancel, fallback: fallbackImagery);
        var grid = await gridTask.ConfigureAwait(false);
        var drape = await drapeTask.ConfigureAwait(false);
        var patch = Build(frame, spec, grid, drape, fallbackHeight);
        patch.ImageryComplete = provider == null || drape is { Complete: true };
        patch.Provider = provider;
        return patch;
    }

    /// <summary>The mesh from a height grid (NaN = unknown) and a drape.</summary>
    public static TerrainPatch Build(LocalFrame frame, PatchSpec spec, float[] grid, DrapeImage? drape, double fallbackHeight)
    {
        var n = spec.GridSize;
        var known = grid.Count(h => !float.IsNaN(h));
        var fill = known > 0 ? (float)grid.Where(h => !float.IsNaN(h)).Average() : (float)fallbackHeight;
        if (known == 0)
            fill = (float)fallbackHeight;
        var heights = grid.Select(h => float.IsNaN(h) ? fill : h).ToArray();
        var step = 2 * spec.Half / (n - 1);

        var v = new float[n * n * FloatsPerVertex];
        for (var row = 0; row < n; row++)
        {
            for (var col = 0; col < n; col++)
            {
                var east = -spec.Half + col * step;
                var north = spec.Half - row * step;
                var hgt = heights[row * n + col];

                // normal from the neighbours' heights (central differences)
                var hl = heights[row * n + Math.Max(col - 1, 0)];
                var hr = heights[row * n + Math.Min(col + 1, n - 1)];
                var hu = heights[Math.Max(row - 1, 0) * n + col];
                var hd = heights[Math.Min(row + 1, n - 1) * n + col];
                var dx = (hr - hl) / (2 * step);
                var dzNorth = (hu - hd) / (2 * step);
                // surface y = h(x, z) with z = -north: normal ∝ (-dh/dx, 1, -dh/dz) = (-dx, 1, dzNorth)
                var len = (float)Math.Sqrt(dx * dx + 1 + dzNorth * dzNorth);

                float u = 0, tv = 0;
                if (drape != null)
                {
                    var (lat, lng) = frame.ToGeo(east, north);
                    (u, tv) = Synthetic.Drape.Uv(drape, lat, lng);
                }

                var i = (row * n + col) * FloatsPerVertex;
                v[i] = (float)east;
                v[i + 1] = hgt;
                v[i + 2] = (float)-north;
                v[i + 3] = (float)(-dx / len);
                v[i + 4] = 1 / len;
                v[i + 5] = (float)(dzNorth / len);
                v[i + 6] = u;
                v[i + 7] = tv;
            }
        }

        var idx = new uint[(n - 1) * (n - 1) * 6];
        var k = 0;
        for (var row = 0; row < n - 1; row++)
        {
            for (var col = 0; col < n - 1; col++)
            {
                var a = (uint)(row * n + col);
                var b = a + 1;
                var c = a + (uint)n;
                var d = c + 1;
                idx[k++] = a;
                idx[k++] = c;
                idx[k++] = b;
                idx[k++] = b;
                idx[k++] = c;
                idx[k++] = d;
            }
        }

        return new TerrainPatch
        {
            Frame = frame,
            Spec = spec,
            Vertices = v,
            Indices = idx,
            Drape = drape,
            ImageryComplete = drape?.Complete ?? true,
            HasHeights = known > 0,
            CentreHeight = heights[(n / 2) * n + n / 2],
        };
    }

    /// <summary>The height at a local point by bilinear interpolation of the grid; null outside the patch.</summary>
    public float? HeightAt(double east, double north)
    {
        var n = Spec.GridSize;
        var step = 2 * Spec.Half / (n - 1);
        var col = (east + Spec.Half) / step;
        var row = (Spec.Half - north) / step;
        if (col < 0 || row < 0 || col > n - 1 || row > n - 1)
            return null;
        var c0 = Math.Min((int)col, n - 2);
        var r0 = Math.Min((int)row, n - 2);
        var fc = (float)(col - c0);
        var fr = (float)(row - r0);
        float H(int r, int c) => Vertices[(r * n + c) * FloatsPerVertex + 1];
        var top = H(r0, c0) * (1 - fc) + H(r0, c0 + 1) * fc;
        var bottom = H(r0 + 1, c0) * (1 - fc) + H(r0 + 1, c0 + 1) * fc;
        return top * (1 - fr) + bottom * fr;
    }
}
