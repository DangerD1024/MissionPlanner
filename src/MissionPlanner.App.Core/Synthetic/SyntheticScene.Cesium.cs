using GeoidHeightsDotNet;
using MissionPlanner.App.Core.Synthetic.Cesium;

namespace MissionPlanner.App.Core.Synthetic;

/// <summary>
/// The Cesium pass of the scene (3D data › Cesium). Its credits reach the views as each frame's
/// <see cref="SyntheticView.FrameAttribution"/>, like the OpenStreetMap buildings' credit.
/// </summary>
public sealed partial class SyntheticScene
{
    private ThreeDDataConfig _data = ThreeDDataConfig.Default;
    private CesiumLayer? _cesium;
    private (double Lat, double Lng, double N) _geoid = (double.NaN, double.NaN, 0);

    /// <summary>What the world is drawn with (3D view settings › 3D data); applied on the next frame.</summary>
    public ThreeDDataConfig Data
    {
        get => Volatile.Read(ref _data);
        set => Volatile.Write(ref _data, value ?? ThreeDDataConfig.Default);
    }

    /// <summary>
    /// A note about the 3D data for the view to show: Cesium loading, or why it is not used (no or invalid
    /// token, quota, offline: the free terrain is shown instead). Null when there is nothing to say.
    /// </summary>
    public string? DataStatus { get; private set; }

    /// <summary>Folder of the short-lived tile cache (kept only as long as the servers' cache headers allow).</summary>
    public string? TileCacheDirectory { get; set; }

    /// <summary>The Cesium pass is still opening or streaming tiles (tests wait for it).</summary>
    internal bool CesiumBusy => _cesium?.Busy == true;

    /// <summary>Tests hand in a fake network.</summary>
    internal ITileFetcher? TileFetcher { get; set; }

    /// <summary>The Cesium pass for this frame (created, replaced or dropped as the settings say), or null.</summary>
    private CesiumLayer? UpdateCesium(VehiclePose p)
    {
        var data = Data;
        if (data.Source != ThreeDDataSource.Cesium)
        {
            if (_cesium != null || DataStatus != null)
            {
                DisposeCesium();
                SetDataStatus(null);
            }

            return null;
        }

        if (_cesium != null && _cesium.Config != data)
            DisposeCesium();
        if (_cesium == null)
        {
            _cesium = new CesiumLayer(data, Imagery, TileCacheDirectory, TileFetcher);
            _cesium.Changed += () => SetDataStatus(_cesium?.Status);
            SetDataStatus(_cesium.Status);
        }

        // geoid height: where mean sea level (the scene's heights) is above the ellipsoid (the tiles' heights)
        if (double.IsNaN(_geoid.Lat) || Math.Abs(_geoid.Lat - p.Lat) > 0.05 || Math.Abs(_geoid.Lng - p.Lng) > 0.05)
            _geoid = (p.Lat, p.Lng, GeoidHeights.undulation(p.Lat, p.Lng));
        return _cesium;
    }

    private void DrawCesium(GlContext gl, SceneRenderer renderer, SceneRenderer.FrameSetup setup, VehiclePose p, int w, int h)
    {
        if (_cesium == null)
            return;
        try
        {
            _cesium.Draw(gl.Gl, renderer, setup, new SceneFrame(p.Lat, p.Lng, _geoid.N), w, h);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // a broken pass must not take the whole view down: free terrain from now on
            Log.Error("3D Cesium", ex);
            SetDataStatus("Cesium: " + Secrets.Redact(ex.Message) + " — showing terrain only");
            DisposeCesium();
            Data = Data with { Source = ThreeDDataSource.TerrainOnly };
        }
    }

    private void SetDataStatus(string? status)
    {
        if (status == DataStatus)
            return;
        DataStatus = status;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void DisposeCesium()
    {
        var c = _cesium;
        _cesium = null;
        c?.Dispose();
    }

    /// <summary>
    /// Checks a Cesium ion token against the ion API (each asset the view uses): whether ion accepts it and a
    /// line per asset (OK, invalid token, scope, asset not in the account).
    /// </summary>
    public static async Task<(bool TokenOk, IReadOnlyList<string> Lines)> TestCesiumTokenAsync(string token, CancellationToken cancel,
        ITileFetcher? fetcher = null)
    {
        if (string.IsNullOrWhiteSpace(token))
            return (false, new[] { "No token entered." });
        using var own = fetcher == null ? new HttpTileFetcher() : null;
        try
        {
            return await new IonClient(token, fetcher ?? own!).TestAsync(cancel).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, new[] { Secrets.Redact(ex.Message) });
        }
    }
}
