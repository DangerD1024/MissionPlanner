using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MissionPlanner.App.Core.Synthetic;

namespace MissionPlanner.App.Core.ViewModels.Video;

/// <summary>A choice in the 3D data list.</summary>
public sealed record ThreeDDataChoice(ThreeDDataSource Source, string Label);

/// <summary>
/// 3D view settings › 3D data: terrain only, terrain + OpenStreetMap buildings, or Cesium (with the user's own
/// Cesium ion token, tested against the ion API). The source applies at once; the token when tested or when
/// the dialog closes; Cancel restores both.
/// </summary>
public sealed partial class FpvCameraViewModel
{
    public const string IonTokensUrl = "https://ion.cesium.com/tokens";
    public const string IonSignUpUrl = "https://ion.cesium.com/signup";
    public const string IonAssetDepotUrl = "https://ion.cesium.com/assetdepot";
    public const string IonPricingUrl = "https://cesium.com/platform/cesium-ion/pricing/";

    private ThreeDDataConfig _originalData = ThreeDDataConfig.Default;
    private bool _dataReady;

    public IReadOnlyList<ThreeDDataChoice> DataChoices { get; } = new[]
    {
        new ThreeDDataChoice(ThreeDDataSource.TerrainOnly, "Terrain only"),
        new ThreeDDataChoice(ThreeDDataSource.TerrainOsmBuildings, "Terrain + OpenStreetMap buildings"),
        new ThreeDDataChoice(ThreeDDataSource.Cesium, "Cesium (everything, own ion token)"),
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCesium))]
    private ThreeDDataChoice? _selectedData;

    public bool IsCesium => SelectedData?.Source == ThreeDDataSource.Cesium;

    /// <summary>The user's Cesium ion access token (shown masked).</summary>
    [ObservableProperty]
    private string _cesiumToken = "";

    /// <summary>Buildings from Cesium: Google Photorealistic 3D Tiles (else Cesium World Terrain + OSM Buildings).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CesiumOsm))]
    private bool _cesiumPhotorealistic = true;

    public bool CesiumOsm
    {
        get => !CesiumPhotorealistic;
        set => CesiumPhotorealistic = !value;
    }

    /// <summary>The token test's answer, a line per asset.</summary>
    [ObservableProperty]
    private string _tokenTestText = "";

    [ObservableProperty]
    private bool _testingToken;

    /// <summary>Data credits required while Cesium / Google data is shown (also drawn in the 3D view).</summary>
    public string CesiumAttributionText =>
        "Credits shown in the 3D view while the data is on screen: Cesium (Cesium World Terrain, Cesium OSM Buildings © OpenStreetMap contributors), " +
        "Google with the data providers named by the tiles (Photorealistic 3D Tiles), Microsoft Bing (imagery).";

    private void InitThreeDData()
    {
        _originalData = _owner.ThreeDData;
        _selectedData = DataChoices.First(c => c.Source == _originalData.Source);
        _cesiumToken = _originalData.CesiumToken ?? "";
        _cesiumPhotorealistic = _originalData.Buildings == CesiumBuildings.Photorealistic;
        _dataReady = true;
    }

    private ThreeDDataConfig EditedData => new(SelectedData?.Source ?? ThreeDDataSource.TerrainOnly,
        string.IsNullOrWhiteSpace(CesiumToken) ? null : CesiumToken.Trim(),
        CesiumPhotorealistic ? CesiumBuildings.Photorealistic : CesiumBuildings.OsmBuildings);

    /// <summary>Source and buildings apply at once; the token as it was saved (until tested or the dialog closes).</summary>
    private void ApplyDataChoice()
    {
        if (!_dataReady)
            return;
        _owner.SetThreeDData(EditedData with { CesiumToken = _owner.ThreeDData.CesiumToken });
    }

    partial void OnSelectedDataChanged(ThreeDDataChoice? value) => ApplyDataChoice();

    partial void OnCesiumPhotorealisticChanged(bool value) => ApplyDataChoice();

    partial void OnCesiumTokenChanged(string value) => TokenTestText = "";

    private void ApplyThreeDDataOnClose()
    {
        if (_dataReady)
            _owner.SetThreeDData(EditedData);
    }

    private void RestoreThreeDData() => _owner.SetThreeDData(_originalData);

    /// <summary>Checks the token with ion (each asset the view uses) and, when ion accepts it, uses it.</summary>
    [RelayCommand]
    private async Task TestTokenAsync()
    {
        if (TestingToken)
            return;
        TestingToken = true;
        TokenTestText = "Asking Cesium ion…";
        try
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var (ok, lines) = await SyntheticScene.TestCesiumTokenAsync(CesiumToken, cancel.Token);
            TokenTestText = (ok ? "Token accepted by Cesium ion." : "Token not usable.") + Environment.NewLine + string.Join(Environment.NewLine, lines);
            if (ok)
                _owner.SetThreeDData(EditedData);
        }
        catch (OperationCanceledException)
        {
            TokenTestText = "Cesium ion did not answer in time.";
        }
        finally
        {
            TestingToken = false;
        }
    }

    /// <summary>Opens a help link (ion sign-up, tokens page, Asset Depot) in the browser.</summary>
    [RelayCommand]
    private void OpenLink(string? url)
    {
        if (string.IsNullOrEmpty(url) || !url.StartsWith("https://", StringComparison.Ordinal))
            return;
        try
        {
            using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            TokenTestText = "Could not open the browser: " + url;
        }
    }
}
