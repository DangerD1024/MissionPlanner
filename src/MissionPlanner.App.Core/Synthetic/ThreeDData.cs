namespace MissionPlanner.App.Core.Synthetic;

/// <summary>What the 3D view draws the world with (3D view settings › 3D data).</summary>
public enum ThreeDDataSource
{
    /// <summary>AWS Terrarium terrain with the map's satellite imagery draped on it (free, the default).</summary>
    TerrainOnly,

    /// <summary>The same terrain plus extruded OpenStreetMap buildings (free; drawn by the buildings pass).</summary>
    TerrainOsmBuildings,

    /// <summary>Everything from Cesium ion with the user's own token: Cesium World Terrain and buildings.</summary>
    Cesium,
}

/// <summary>Buildings when the data comes from Cesium ion.</summary>
public enum CesiumBuildings
{
    /// <summary>Google Photorealistic 3D Tiles (ion asset 2275207): textured meshes of terrain, buildings and trees.</summary>
    Photorealistic,

    /// <summary>Cesium World Terrain with ion imagery and Cesium OSM Buildings (asset 96188).</summary>
    OsmBuildings,
}

/// <summary>The 3D data settings the scene runs with (the token stays in the local settings file only).</summary>
public sealed record ThreeDDataConfig(ThreeDDataSource Source, string? CesiumToken, CesiumBuildings Buildings)
{
    public const string SourceKey = "next_3d_data";
    public const string TokenKey = "next_3d_cesium_token";
    public const string BuildingsKey = "next_3d_cesium_buildings";

    public static readonly ThreeDDataConfig Default = new(ThreeDDataSource.TerrainOnly, null, CesiumBuildings.Photorealistic);

    /// <summary>Cesium is chosen and a token is set.</summary>
    public bool UsesCesium => Source == ThreeDDataSource.Cesium && !string.IsNullOrWhiteSpace(CesiumToken);

    /// <summary>The free OpenStreetMap buildings pass should draw (hook for the buildings renderer).</summary>
    public bool WantsOsmBuildings => Source == ThreeDDataSource.TerrainOsmBuildings;

    public static ThreeDDataConfig Load(Func<string, string?> get) => new(
        Enum.TryParse<ThreeDDataSource>(get(SourceKey), out var s) ? s : ThreeDDataSource.TerrainOnly,
        get(TokenKey) is { Length: > 0 } t ? t.Trim() : null,
        Enum.TryParse<CesiumBuildings>(get(BuildingsKey), out var b) ? b : CesiumBuildings.Photorealistic);

    /// <summary>Never prints the token.</summary>
    public override string ToString() => $"{Source}, buildings {Buildings}, token {(string.IsNullOrEmpty(CesiumToken) ? "none" : "set")}";
}
