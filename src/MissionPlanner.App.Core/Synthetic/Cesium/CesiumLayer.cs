using System.Numerics;
using GMap.NET.MapProviders;
using log4net;
using Silk.NET.OpenGL;

namespace MissionPlanner.App.Core.Synthetic.Cesium;

/// <summary>
/// Cesium ion data in the 3D view (render thread): opens the assets with the user's token (Google
/// Photorealistic 3D Tiles, or Cesium World Terrain with ion imagery and Cesium OSM Buildings), selects and
/// streams tiles per view, uploads them within a per-frame budget, keeps the GPU cache under a budget (least
/// recently used out first) and draws them. Any failure that retrying cannot fix (no or bad token, asset
/// not in the account, quota) or no connection at start gives a status message and <see cref="Active"/>
/// false: the scene draws its free terrain instead.
/// </summary>
internal sealed class CesiumLayer : IDisposable
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(CesiumLayer));
    private const long GpuBudget = 768L << 20;
    private const int UploadsPerFrame = 6;
    private const double OfflineRetry = 30;

    private readonly ThreeDDataConfig _config;
    private readonly Func<GMapProvider?> _mapProvider;
    private readonly ITileFetcher _fetcher;
    private readonly bool _ownsFetcher;
    private readonly CancellationTokenSource _cancel = new();
    private readonly Dictionary<TileNode, List<GeoMeshRenderer.GpuMesh>> _gpu = new();
    private GeoMeshRenderer? _renderer;
    private Task? _open;
    private double _retryAt;
    private long _gpuBytes;
    private volatile Tileset? _tiles;
    private volatile QuantizedTerrain? _terrain;
    private IReadOnlyList<string> _ionAttributions = Array.Empty<string>();
    private bool _drewTerrain;

    public CesiumLayer(ThreeDDataConfig config, Func<GMapProvider?> mapProvider, string? cacheDir, ITileFetcher? fetcher = null)
    {
        _config = config;
        _mapProvider = mapProvider;
        _ownsFetcher = fetcher == null;
        _fetcher = fetcher ?? new HttpTileFetcher(cacheDir: cacheDir);
    }

    public ThreeDDataConfig Config => _config;

    /// <summary>Why Cesium data is not shown (the view shows the free terrain meanwhile), or a loading note; null when all is well.</summary>
    public string? Status { get; private set; } = "Cesium ion: connecting…";

    /// <summary>The attribution line the data's terms require while it is on screen.</summary>
    public string? Attribution { get; private set; }

    /// <summary>Failed for good (until the settings change).</summary>
    public bool Failed { get; private set; }

    /// <summary>Draws the ground itself (photorealistic tiles or Cesium terrain), so the free terrain is not drawn.</summary>
    public bool ReplacesTerrain => !Failed && _drewTerrain;

    /// <summary>Still opening or streaming tiles (a view that draws only on change should draw again).</summary>
    public bool Busy => !Failed && (_open is not { IsCompleted: true } || _tiles?.Busy == true || _terrain?.Busy == true);

    /// <summary>Raised (render thread) when <see cref="Status"/> or <see cref="Attribution"/> changed.</summary>
    public event Action? Changed;

    private double Now => Environment.TickCount64 / 1000.0;

    /// <summary>Opens the data the first time (and again after being offline).</summary>
    private void EnsureOpen()
    {
        if (Failed || (_open != null && !_open.IsCompleted))
            return;
        if (_open is { IsCompleted: true } done)
        {
            if (done.IsCompletedSuccessfully || Now < _retryAt)
                return;
        }

        _open = Task.Run(() => OpenAsync(_cancel.Token));
    }

    private async Task OpenAsync(CancellationToken cancel)
    {
        try
        {
            var ion = new IonClient(_config.CesiumToken ?? "", _fetcher);
            if (_config.Buildings == CesiumBuildings.Photorealistic)
            {
                var res = await IonResource.OpenAsync(ion, _fetcher, IonAssets.GooglePhotorealistic, cancel).ConfigureAwait(false);
                var tiles = new Tileset(res) { MaxScreenSpaceError = 16 };
                await tiles.LoadRootAsync(cancel).ConfigureAwait(false);
                _ionAttributions = res.Attributions;
                _tiles = tiles;
            }
            else
            {
                var terrainRes = await IonResource.OpenAsync(ion, _fetcher, IonAssets.WorldTerrain, cancel).ConfigureAwait(false);
                BingImagery? bing = null;
                try
                {
                    bing = await BingImagery.OpenAsync(ion, _fetcher, cancel).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // the map's imagery instead
                    Log.Info("3D: ion imagery unavailable, using the map's: " + Secrets.Redact(ex.Message));
                }

                var drape = new TerrainDrape(_mapProvider, bing);
                var terrain = new QuantizedTerrain(terrainRes, drape.ForTileAsync);
                await terrain.LoadLayerAsync(cancel).ConfigureAwait(false);
                var attributions = new List<string>(terrainRes.Attributions);
                if (bing != null)
                    attributions.AddRange(bing.Attributions);
                try
                {
                    var osm = await IonResource.OpenAsync(ion, _fetcher, IonAssets.OsmBuildings, cancel).ConfigureAwait(false);
                    var tiles = new Tileset(osm) { MaxScreenSpaceError = 16 };
                    await tiles.LoadRootAsync(cancel).ConfigureAwait(false);
                    attributions.AddRange(osm.Attributions);
                    _tiles = tiles;
                }
                catch (IonException ex) when (ex.Failure is IonFailure.AssetNotFound or IonFailure.Forbidden)
                {
                    // terrain without buildings is still worth showing: say why they are missing
                    Status = ex.Message;
                }

                _ionAttributions = attributions.Distinct().ToList();
                _terrain = terrain;
            }

            if (Status?.StartsWith("Cesium ion: connecting", StringComparison.Ordinal) == true)
                Status = null;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    private void Fail(Exception ex)
    {
        var offline = ex is IonException { Failure: IonFailure.Offline } or HttpRequestException;
        var reason = Secrets.Redact(ex.Message);
        if (offline)
        {
            _retryAt = Now + OfflineRetry;
            Status = "Cesium ion: no connection — showing terrain only, trying again";
        }
        else
        {
            Failed = true;
            Attribution = null;
            Status = reason + " — showing terrain only. Check the Cesium ion token in 3D view settings.";
        }

        Log.Warn("3D Cesium: " + reason);
    }

    /// <summary>Selects, loads and draws for one view, between the scene's terrain and the vehicle.</summary>
    public void Draw(GL gl, SceneRenderer scene, in SceneRenderer.FrameSetup f, SceneFrame frame, int width, int height)
    {
        if (_config.CesiumToken is not { Length: > 0 })
        {
            if (!Failed)
            {
                Failed = true;
                Status = "Cesium: no ion access token — showing terrain only. Add your token in 3D view settings.";
                Changed?.Invoke();
            }

            return;
        }

        EnsureOpen();
        if (Failed)
        {
            Notify();
            return;
        }

        _renderer ??= new GeoMeshRenderer(gl, scene.Program);
        var vp = f.View * f.Projection;
        var view = new TileView(frame, new D3(f.Eye.X, f.Eye.Y, f.Eye.Z), new Frustum(vp), TileView.Factor(f.Projection, height), f.FogRange * 2.5);
        var drawList = new List<GeoMeshRenderer.GpuMesh>();
        var uploads = 0;
        string? copyright = null;
        foreach (var tree in new TileTree?[] { _terrain, _tiles })
        {
            if (tree == null)
                continue;
            if (tree.Fatal is { } fatal)
            {
                Fail(new IonException(IonException.Classify(fatal.Status), "Cesium ion: " + fatal.Message));
                Notify();
                return;
            }

            var selected = tree.Select(view);
            foreach (var t in tree.UploadWanted.OrderByDescending(t => t.Priority))
            {
                if (uploads >= UploadsPerFrame)
                    break;
                Upload(t);
                uploads++;
            }

            foreach (var t in selected)
            {
                if (_gpu.TryGetValue(t, out var meshes))
                    drawList.AddRange(meshes);
            }

            if (tree == _terrain || _config.Buildings == CesiumBuildings.Photorealistic)
                _drewTerrain |= selected.Count > 0;
            if (tree == _tiles && _config.Buildings == CesiumBuildings.Photorealistic)
                copyright = Tileset.Copyrights(selected);
            if (tree.LastError is { } err && Status == null)
                Status = "Cesium: " + err;
            else if (tree.LastError == null && Status?.StartsWith("Cesium: ", StringComparison.Ordinal) == true)
                Status = null;
        }

        _renderer.Draw(drawList, f, frame);
        Evict();

        var attribution = string.Join(" · ", _ionAttributions);
        if (_config.Buildings == CesiumBuildings.Photorealistic)
            attribution = "Google" + (string.IsNullOrEmpty(copyright) ? "" : " · " + copyright) + (attribution.Length > 0 ? " · " + attribution : "");
        Attribution = attribution.Length > 0 ? attribution : null;
        Notify();
    }

    private (string?, string?) _shown;

    /// <summary>Tells the scene when the status (also set by the opening task) or the credits changed since last said.</summary>
    private void Notify()
    {
        if (_shown == (Status, Attribution))
            return;
        _shown = (Status, Attribution);
        Changed?.Invoke();
    }

    private void Upload(TileNode t)
    {
        if (_gpu.ContainsKey(t) || t.Meshes == null)
            return;
        var list = t.Meshes.Select(m => _renderer!.Upload(m)).ToList();
        _gpu[t] = list;
        t.Gpu = list;
        _gpuBytes += list.Sum(g => g.Bytes);
        // the textures live on the GPU now
        TileTree.ReleaseCpu(t);
    }

    /// <summary>Least recently used tiles out until the GPU cache fits its budget (never one drawn just now).</summary>
    private void Evict()
    {
        if (_gpuBytes <= GpuBudget)
            return;
        foreach (var tree in new TileTree?[] { _tiles, _terrain })
        {
            if (tree == null)
                continue;
            foreach (var t in tree.Loaded.Where(t => t.LastUsedFrame < tree.Frame - 2).OrderBy(t => t.LastUsedFrame).ToList())
            {
                if (_gpuBytes <= GpuBudget * 0.85)
                    return;
                if (_gpu.Remove(t, out var list))
                {
                    foreach (var g in list)
                    {
                        _renderer!.Free(g);
                        _gpuBytes -= g.Bytes;
                    }
                }

                tree.Unload(t);
            }
        }
    }

    public void Dispose()
    {
        _cancel.Cancel();
        foreach (var list in _gpu.Values)
        {
            foreach (var g in list)
                _renderer?.Free(g);
        }

        _gpu.Clear();
        _renderer?.Dispose();
        _tiles?.Dispose();
        _terrain?.Dispose();
        if (_ownsFetcher && _fetcher is IDisposable d)
            d.Dispose();
    }
}
