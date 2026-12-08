using MissionPlanner.App.Core.Synthetic;

namespace MissionPlanner.App.Core.ViewModels.Video;

/// <summary>
/// Cesium settings of the 3D data choice (<see cref="DataSource"/>): the user's own Cesium ion token and the
/// buildings, kept in the local settings file and handed to the scene with the choice. The token is never logged.
/// </summary>
public sealed partial class HudVideoViewModel
{
    private void InitThreeDData()
    {
        // an early build stored the choice under another key: move it over once
        if (_store.Get(DataSourceKey) == null && ThreeDDataConfig.ParseSource(_store.Get(ThreeDDataConfig.LegacySourceKey)) is { } legacy)
        {
            _store.Set(DataSourceKey, legacy.ToString());
            _store.Set(ThreeDDataConfig.LegacySourceKey, null);
            _store.Save();
        }

        var scene = SyntheticScene.For(Services);
        scene.TileCacheDirectory ??= Path.Combine(MissionPlanner.Utilities.Settings.GetDataDirectory(), "3d-tiles-cache");
        ApplyThreeDData();
    }

    /// <summary>The saved 3D data settings (the choice and the Cesium ones).</summary>
    public ThreeDDataConfig ThreeDData => ThreeDDataConfig.Load(_store.Get);

    /// <summary>Hands the 3D data settings to the scene (it switches on its next frame).</summary>
    private void ApplyThreeDData() => SyntheticScene.For(Services).Data = ThreeDData;

    /// <summary>Saves and applies new 3D data settings.</summary>
    public void SetThreeDData(ThreeDDataConfig config)
    {
        _store.Set(ThreeDDataConfig.TokenKey, string.IsNullOrWhiteSpace(config.CesiumToken) ? null : config.CesiumToken.Trim());
        _store.Set(ThreeDDataConfig.BuildingsKey, config.Buildings.ToString());
        _store.Save();
        if (DataSource != config.Source)
            DataSource = config.Source; // saves, switches the OSM buildings and applies
        else
            ApplyThreeDData();
        OnPropertyChanged(nameof(ThreeDData));
    }
}
