namespace MissionPlanner.App.Core.Synthetic;

/// <summary>What the 3D view draws (3D view settings › 3D data; setting <c>next_3d_data_source</c>).</summary>
public enum ThreeDDataSource
{
    /// <summary>Terrain heights with the map's imagery draped on them (the default).</summary>
    TerrainOnly,

    /// <summary>Terrain plus 3D buildings from OpenStreetMap (Overpass API).</summary>
    OsmBuildings,

    /// <summary>Cesium 3D tiles (terrain, imagery and buildings from Cesium).</summary>
    Cesium,
}
