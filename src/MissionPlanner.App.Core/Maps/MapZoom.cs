using GMap.NET.MapProviders;

namespace MissionPlanner.App.Core.Maps;

/// <summary>
/// How far the maps zoom. Imagery stops at the provider's deepest level (about 20 for most); like
/// Mission Planner, the map goes on to 24 by enlarging the deepest tiles, so a rover or a copter flying
/// in a small room (optical flow, wheel encoders) still has a track you can see.
/// </summary>
public static class MapZoom
{
    public const int Max = 24;

    /// <summary>The deepest zoom the provider has tiles for.</summary>
    public static int TileMax(GMapProvider? provider) => Math.Min(provider?.MaxZoom ?? 20, Max);

    /// <summary>The zoom the map can show with this provider (deeper ones too, when it has fewer levels).</summary>
    public static int MaxFor(GMapProvider? provider) => Math.Max(Max, TileMax(provider));
}
