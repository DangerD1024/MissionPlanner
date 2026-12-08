using GeoidHeightsDotNet;
using MissionPlanner.App.Core.Synthetic.Cesium;

namespace MissionPlanner.App.Core.Synthetic;

/// <summary>The 3D data choice (free terrain, OSM buildings, Cesium ion) and the Cesium pass of the scene.</summary>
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

    /// <summary>Whether the free OpenStreetMap buildings pass should draw (the "Terrain + OpenStreetMap buildings" choice).</summary>
    public bool WantsOsmBuildings => Data.WantsOsmBuildings;

    /// <summary>
    /// A note about the 3D data for the view to show: Cesium loading, or why it is not used (no or invalid
    /// token, quota, offline: the free terrain is shown instead). Null when there is nothing to say.
    /// </summary>
    public string? DataStatus { get; private set; }

    /// <summary>The data providers to credit while their data is on screen (Google, Cesium, Bing…), or null.</summary>
    public string? DataAttribution { get; private set; }

    /// <summary>Folder of the short-lived tile cache (kept only as long as the servers' cache headers allow).</summary>
    public string? TileCacheDirectory { get; set; }

    /// <summary>Tests hand in a fake network.</summary>
    internal ITileFetcher? TileFetcher { get; set; }

    /// <summary>The Cesium pass for this frame (created, replaced or dropped as the settings say), or null.</summary>
    private CesiumLayer? UpdateCesium(VehiclePose p)
    {
        var data = Data;
        if (data.Source != ThreeDDataSource.Cesium)
        {
            if (_cesium != null || DataStatus != null || DataAttribution != null)
            {
                DisposeCesium();
                SetDataStatus(null, null);
            }

            return null;
        }

        if (_cesium != null && _cesium.Config != data)
            DisposeCesium();
        if (_cesium == null)
        {
            _cesium = new CesiumLayer(data, Imagery, TileCacheDirectory, TileFetcher);
            _cesium.Changed += () => SetDataStatus(_cesium?.Status, _cesium?.Attribution);
            SetDataStatus(_cesium.Status, null);
        }

        // geoid height: where mean sea level (the scene's heights) is above the ellipsoid (the tiles' heights)
        if (double.IsNaN(_geoid.Lat) || Math.Abs(_geoid.Lat - p.Lat) > 0.05 || Math.Abs(_geoid.Lng - p.Lng) > 0.05)
            _geoid = (p.Lat, p.Lng, GeoidHeights.undulation(p.Lat, p.Lng));
        return _cesium;
    }

    private void DrawCesium(GlContext gl, SceneRenderer.FrameSetup setup, VehiclePose p, int w, int h)
    {
        if (_cesium == null)
            return;
        try
        {
            _cesium.Draw(gl.Gl, setup, new SceneFrame(p.Lat, p.Lng, _geoid.N), w, h, SceneRenderer.FogColour, SceneRenderer.SunDirection);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // a broken pass must not take the whole view down: free terrain from now on
            Log.Error("3D Cesium", ex);
            SetDataStatus("Cesium: " + Secrets.Redact(ex.Message) + " — showing terrain only", null);
            DisposeCesium();
            Data = Data with { Source = ThreeDDataSource.TerrainOnly };
        }
    }

    private void SetDataStatus(string? status, string? attribution)
    {
        if (status == DataStatus && attribution == DataAttribution)
            return;
        DataStatus = status;
        DataAttribution = attribution;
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
