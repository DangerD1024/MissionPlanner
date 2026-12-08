namespace MissionPlanner.App.Core.Synthetic;

/// <summary>Buildings when the data comes from Cesium ion.</summary>
public enum CesiumBuildings
{
    /// <summary>Google Photorealistic 3D Tiles (ion asset 2275207): textured meshes of terrain, buildings and trees.</summary>
    Photorealistic,

    /// <summary>Cesium World Terrain with ion imagery and Cesium OSM Buildings (asset 96188).</summary>
    OsmBuildings,
}

/// <summary>
/// The 3D data settings the scene runs with: the one "3D data" choice (<see cref="ThreeDDataSource"/>, setting
/// <c>next_3d_data_source</c>) and, for Cesium, the user's own ion token and the buildings. The token stays in
/// the local settings file only.
/// </summary>
public sealed record ThreeDDataConfig(ThreeDDataSource Source, string? CesiumToken, CesiumBuildings Buildings)
{
    /// <summary>The 3D data choice (the same key as <c>HudVideoViewModel.DataSourceKey</c>).</summary>
    public const string SourceKey = "next_3d_data_source";

    /// <summary>The key an early build of the Cesium settings used for the choice; read once and moved over.</summary>
    public const string LegacySourceKey = "next_3d_data";

    public const string TokenKey = "next_3d_cesium_token";
    public const string BuildingsKey = "next_3d_cesium_buildings";

    public static readonly ThreeDDataConfig Default = new(ThreeDDataSource.TerrainOnly, null, CesiumBuildings.Photorealistic);

    /// <summary>Cesium is chosen and a token is set.</summary>
    public bool UsesCesium => Source == ThreeDDataSource.Cesium && !string.IsNullOrWhiteSpace(CesiumToken);

    public static ThreeDDataConfig Load(Func<string, string?> get) => new(
        ParseSource(get(SourceKey)) ?? ThreeDDataSource.TerrainOnly,
        get(TokenKey) is { Length: > 0 } t ? t.Trim() : null,
        Enum.TryParse<CesiumBuildings>(get(BuildingsKey), out var b) && Enum.IsDefined(b) ? b : CesiumBuildings.Photorealistic);

    /// <summary>A stored choice, including the early "TerrainOsmBuildings" spelling; null if unknown.</summary>
    public static ThreeDDataSource? ParseSource(string? value) =>
        value == "TerrainOsmBuildings" ? ThreeDDataSource.OsmBuildings
        : Enum.TryParse<ThreeDDataSource>(value, out var s) && Enum.IsDefined(s) ? s
        : null;

    /// <summary>Never prints the token.</summary>
    public override string ToString() => $"{Source}, buildings {Buildings}, token {(string.IsNullOrEmpty(CesiumToken) ? "none" : "set")}";
}
