using MissionPlanner.App.Core.Localization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MissionPlanner.App.Core.Synthetic;

namespace MissionPlanner.App.Core.ViewModels.Video;

/// <summary>
/// 3D view settings › 3D data › Cesium: the user's own Cesium ion token (tested against the ion API) and the
/// buildings. The choice itself is <see cref="DataSource"/>; the buildings apply at once, the token when tested
/// or when the dialog closes; Cancel restores both.
/// </summary>
public sealed partial class FpvCameraViewModel
{
    public const string IonTokensUrl = "https://ion.cesium.com/tokens";
    public const string IonSignUpUrl = "https://ion.cesium.com/signup";
    public const string IonAssetDepotUrl = "https://ion.cesium.com/assetdepot";
    public const string IonPricingUrl = "https://cesium.com/platform/cesium-ion/pricing/";

    private ThreeDDataConfig _originalData = ThreeDDataConfig.Default;
    private bool _dataReady;

    /// <summary>The Cesium token, test and help apply (the 3D data choice is Cesium).</summary>
    public bool IsCesium => DataSource == ThreeDDataSource.Cesium;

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
        L.Tr("Credits shown in the 3D view while the data is on screen: Cesium (Cesium World Terrain, Cesium OSM Buildings © OpenStreetMap contributors), Google with the data providers named by the tiles (Photorealistic 3D Tiles), Microsoft Bing (imagery).");

    private void InitThreeDData()
    {
        _originalData = _owner.ThreeDData;
        _cesiumToken = _originalData.CesiumToken ?? "";
        _cesiumPhotorealistic = _originalData.Buildings == CesiumBuildings.Photorealistic;
        _dataReady = true;
    }

    private ThreeDDataConfig EditedData => new(DataSource,
        string.IsNullOrWhiteSpace(CesiumToken) ? null : CesiumToken.Trim(),
        CesiumPhotorealistic ? CesiumBuildings.Photorealistic : CesiumBuildings.OsmBuildings);

    /// <summary>The buildings apply at once; the token as it was saved (until tested or the dialog closes).</summary>
    private void ApplyDataChoice()
    {
        if (!_dataReady)
            return;
        _owner.SetThreeDData(EditedData with { CesiumToken = _owner.ThreeDData.CesiumToken });
    }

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
        TokenTestText = L.Tr("Asking Cesium ion…");
        try
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var (ok, lines) = await SyntheticScene.TestCesiumTokenAsync(CesiumToken, cancel.Token);
            TokenTestText = (ok ? L.Tr("Token accepted by Cesium ion.") : L.Tr("Token not usable.")) + Environment.NewLine + string.Join(Environment.NewLine, lines);
            if (ok)
                _owner.SetThreeDData(EditedData);
        }
        catch (OperationCanceledException)
        {
            TokenTestText = L.Tr("Cesium ion did not answer in time.");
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
            TokenTestText = L.Tr("Could not open the browser") + ": " + url;
        }
    }
}
