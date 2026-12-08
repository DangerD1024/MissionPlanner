namespace MissionPlanner.App.Core.Synthetic.Buildings;

/// <summary>A point of a footprint, degrees.</summary>
public readonly record struct GeoPoint(double Lat, double Lng);

/// <summary>
/// One extruded shape: a building, or a part of one (OSM <c>building:part</c>), as a polygon with
/// holes between <see cref="MinHeight"/> and <see cref="Height"/> metres above its ground.
/// </summary>
public sealed class BuildingFootprint
{
    /// <summary>The OSM id of the way or relation (relations negative), for a stable colour.</summary>
    public long Id { get; init; }

    /// <summary>Ring 0 is the outline, the others are courtyards (holes); rings are open (no repeated first point).</summary>
    public required GeoPoint[][] Rings { get; init; }

    /// <summary>Top of the walls (the flat roof), metres above the ground.</summary>
    public float Height { get; init; }

    /// <summary>Bottom of the walls, metres above the ground (0: on the ground; a bridge or an upper part above it).</summary>
    public float MinHeight { get; init; }

    /// <summary>A <c>building:part</c> (the outline of the whole building is then not drawn).</summary>
    public bool IsPart { get; init; }

    /// <summary>Wall and roof colour from <c>building:colour</c> / <c>roof:colour</c>, 0xRRGGBB, or null.</summary>
    public uint? WallColour { get; init; }

    public uint? RoofColour { get; init; }
}

/// <summary>The buildings of one slippy-map tile (each building is in the tile that holds its centre).</summary>
public sealed record BuildingTile(int Zoom, int X, int Y, IReadOnlyList<BuildingFootprint> Buildings);

/// <summary>
/// Where building footprints come from, per slippy-map tile at <see cref="Zoom"/>. OpenStreetMap through
/// the Overpass API today; vector tiles or Overture could be another.
/// </summary>
public interface IBuildingSource
{
    /// <summary>The tile zoom the source serves (a tile is a few hundred metres to a kilometre wide).</summary>
    int Zoom { get; }

    /// <summary>The credit the data's licence asks for, shown in the 3D view while buildings are drawn.</summary>
    string Attribution { get; }

    /// <summary>A tile's buildings (empty: none there), or null when not available now (try again later).</summary>
    Task<BuildingTile?> GetTileAsync(int x, int y, CancellationToken cancel);
}
