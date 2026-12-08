using MissionPlanner.App.Core.Synthetic;

namespace MissionPlanner.App.Core.ViewModels.Video;

/// <summary>
/// The 3D data choice (terrain only, terrain + OpenStreetMap buildings, Cesium ion) and the user's own Cesium
/// ion token, kept in the local settings file and handed to the scene. The token is never logged.
/// </summary>
public sealed partial class HudVideoViewModel
{
    private void InitThreeDData()
    {
        var scene = SyntheticScene.For(Services);
        scene.TileCacheDirectory ??= Path.Combine(MissionPlanner.Utilities.Settings.GetDataDirectory(), "3d-tiles-cache");
        scene.Data = ThreeDData;
    }

    /// <summary>The saved 3D data settings.</summary>
    public ThreeDDataConfig ThreeDData => ThreeDDataConfig.Load(_store.Get);

    /// <summary>Saves and applies new 3D data settings (the scene switches on its next frame).</summary>
    public void SetThreeDData(ThreeDDataConfig config)
    {
        _store.Set(ThreeDDataConfig.SourceKey, config.Source.ToString());
        _store.Set(ThreeDDataConfig.TokenKey, string.IsNullOrWhiteSpace(config.CesiumToken) ? null : config.CesiumToken.Trim());
        _store.Set(ThreeDDataConfig.BuildingsKey, config.Buildings.ToString());
        _store.Save();
        SyntheticScene.For(Services).Data = ThreeDData;
        OnPropertyChanged(nameof(ThreeDData));
    }
}
