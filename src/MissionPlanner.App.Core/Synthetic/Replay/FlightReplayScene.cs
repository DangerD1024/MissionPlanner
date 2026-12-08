using System.Numerics;
using GMap.NET.MapProviders;
using log4net;
using MissionPlanner.App.Core.Localization;
using MissionPlanner.App.Core.Maps;
using MissionPlanner.App.Core.Services;
using MissionPlanner.App.Core.Synthetic.Buildings;
using MissionPlanner.App.Core.Video;
using MissionPlanner.App.Core.ViewModels.Logs;
using Settings = MissionPlanner.Utilities.Settings;

namespace MissionPlanner.App.Core.Synthetic.Replay;

/// <summary>
/// The log reviewer's 3D view (like plot.ardupilot.org's): a whole flight over terrain with the map's
/// imagery, its path as a line coloured by flight mode with a see-through curtain to the ground, the
/// mission, and the vehicle model at the cursor time. The scene is centred on the flight (not on the
/// vehicle, as the live view is); the camera orbits a target that can follow the vehicle. Rendered off
/// screen on its own thread, and only when something changed; frames land in <see cref="Frames"/>.
/// Reuses the live view's <see cref="SceneRenderer"/> for sky, terrain, buildings and the model, and
/// draws its overlays over that frame with <see cref="OverlayRenderer"/>.
/// </summary>
public sealed class FlightReplayScene : IDisposable
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(FlightReplayScene));
    private const int MaxWidth = 2560, MaxHeight = 1600;
    private const double DetailWindow = 20; // seconds each side of the cursor drawn in full
    private const double ImageryRetry = 5;
    private const string ThreadName = "log-3d-view";

    private readonly object _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private Thread? _thread;
    private volatile bool _stop;
    private int _framesToRender;

    // state set from the UI thread
    private FlightTrack? _track;
    private int _trackVersion;
    private double _cursorTime;
    private bool _follow = true;
    private ReplayCamera _camera = new();
    private int _width, _height;

    // picking: what the last frame drew and how
    private (Vector3[] Points, double[] Times, Matrix4x4 Vp, int W, int H)? _pick;

    public FlightReplayScene(TerrainSource terrain, Func<GMapProvider?> imagery, BuildingLayer? buildings = null, ThreeDDataConfig? cesium = null)
    {
        Terrain = terrain;
        Imagery = imagery;
        Buildings = buildings;
        Cesium = cesium is { UsesCesium: true } ? cesium : null;
    }

    /// <summary>Cesium data to draw (the 3D data choice is Cesium with a token), or null.</summary>
    public ThreeDDataConfig? Cesium { get; }

    /// <summary>Folder of the short-lived tile cache shared with the live view.</summary>
    public string? TileCacheDirectory { get; init; }

    /// <summary>
    /// A scene with the app's 3D settings: the map's imagery provider, and OpenStreetMap buildings when
    /// the 3D data selector says so, or Cesium's data with the user's token. Shares the live view's
    /// terrain tiles in memory.
    /// </summary>
    public static FlightReplayScene FromSettings(AppServices? services)
    {
        var data = Settings.GetDataDirectory();
        var terrain = services != null ? SyntheticScene.For(services).Terrain : new TerrainSource(Path.Combine(data, "terrain-rgb"));
        BuildingLayer? buildings = null;
        if (DataSource == ThreeDDataSource.OsmBuildings)
        {
            var endpoint = Settings.Instance[ViewModels.Video.HudVideoViewModel.OverpassKey];
            var km = double.TryParse(Settings.Instance[ViewModels.Video.HudVideoViewModel.BuildingsKmKey], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : BuildingLayer.DefaultDistance / 1000;
            buildings = new BuildingLayer(new OverpassBuildingSource(Path.Combine(data, "buildings-osm"), string.IsNullOrEmpty(endpoint) ? null : endpoint))
            {
                Distance = km * 1000,
            };
        }

        var cesium = DataSource == ThreeDDataSource.Cesium ? ThreeDDataConfig.Load(k => Settings.Instance[k]) : null;
        // the map's provider as chosen now (the Flight Data map stores it under MapType), so switching the
        // map while the log is open redraps the ground
        return new FlightReplayScene(terrain, MapProvider, buildings, cesium)
        {
            TileCacheDirectory = Path.Combine(data, "3d-tiles-cache"),
        };
    }

    /// <summary>The map provider the user has chosen (Flight Data's map, else the planner's).</summary>
    public static GMapProvider? MapProvider()
    {
        var providers = MapTiles.CommonProviders;
        return providers.FirstOrDefault(p => p.Name == Settings.Instance["MapType"])
               ?? providers.FirstOrDefault(p => p.Name == Settings.Instance[ViewModels.ConfigScreens.PlannerSettingsViewModel.MapProviderKey])
               ?? providers.FirstOrDefault();
    }

    /// <summary>The 3D data selector's choice (3D view settings).</summary>
    public static ThreeDDataSource DataSource =>
        Enum.TryParse<ThreeDDataSource>(Settings.Instance[ViewModels.Video.HudVideoViewModel.DataSourceKey], out var v) && Enum.IsDefined(v)
            ? v
            : ThreeDDataSource.TerrainOnly;

    public TerrainSource Terrain { get; }

    public Func<GMapProvider?> Imagery { get; }

    public BuildingLayer? Buildings { get; }

    public VideoFrameBuffer Frames { get; } = new();

    /// <summary>Raised on the render thread when a frame is in <see cref="Frames"/>.</summary>
    public event EventHandler? FrameArrived;

    /// <summary>Why the view cannot draw (no OpenGL 3.3), or null.</summary>
    public string? Error { get; private set; }

    /// <summary>Terrain still loading, or null.</summary>
    public string? Status { get; private set; }

    /// <summary>The data credit of the newest frame (OpenStreetMap while buildings are drawn), or null.</summary>
    public string? Attribution { get; private set; }

    /// <summary>The camera follows the vehicle at the cursor (its target moves with it).</summary>
    public bool Follow
    {
        get => Volatile.Read(ref _follow);
        set
        {
            Volatile.Write(ref _follow, value);
            Invalidate();
        }
    }

    public ReplayCamera Camera
    {
        get
        {
            lock (_gate)
                return _camera;
        }
        set
        {
            lock (_gate)
                _camera = value;
            Invalidate();
        }
    }

    /// <summary>Changes the camera from its current state (UI thread; the render thread may move its target).</summary>
    public void UpdateCamera(Func<ReplayCamera, ReplayCamera> change)
    {
        lock (_gate)
            _camera = change(_camera);
        Invalidate();
    }

    public double CursorTime
    {
        get => Volatile.Read(ref _cursorTime);
        set
        {
            if (Volatile.Read(ref _cursorTime) == value)
                return;
            Volatile.Write(ref _cursorTime, value);
            Invalidate();
        }
    }

    /// <summary>Pixel size to render at; 0 renders nothing.</summary>
    public void Resize(int width, int height)
    {
        lock (_gate)
        {
            _width = Math.Min(width, MaxWidth);
            _height = Math.Min(height, MaxHeight);
        }

        Invalidate();
    }

    /// <summary>The flight to show (null: none). The camera is fitted to it.</summary>
    public void SetTrack(FlightTrack? track)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_track, track))
                return;
            _track = track;
            _trackVersion++;
            _pick = null;
        }

        Invalidate();
    }

    /// <summary>Puts the camera back over the whole flight.</summary>
    public void FitTrack()
    {
        lock (_gate)
            _fitRequested = true;
        Invalidate();
    }

    private bool _fitRequested;

    /// <summary>The log time of the path under pixel (x, y) of the last frame, or null.</summary>
    public double? Pick(float x, float y, float maxPixels = 10)
    {
        (Vector3[] Points, double[] Times, Matrix4x4 Vp, int W, int H)? pick;
        lock (_gate)
            pick = _pick;
        if (pick is not { } p)
            return null;
        return TrackPicker.Pick(p.Points, p.Times, p.Vp, p.W, p.H, x, y, maxPixels);
    }

    /// <summary>Starts the render thread (if not running).</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_thread != null)
                return;
            _stop = false;
            _thread = new Thread(Run) { IsBackground = true, Name = ThreadName };
            _thread.Start();
        }

        Invalidate();
    }

    /// <summary>Asks for a new frame (two: the readback is one frame behind).</summary>
    public void Invalidate()
    {
        Volatile.Write(ref _framesToRender, 2);
        _wake.Set();
    }

    // ---- render thread -----------------------------------------------------------------------

    private SceneRenderer? _renderer;
    private GlContext? _gl;
    private Cesium.CesiumLayer? _cesium;
    private OverlayRenderer? _pathOverlay, _cursorOverlay;
    private SceneRenderer.GpuPatch? _far, _near;
    private Task<TerrainPatch>? _farBuild, _nearBuild;
    private double _farRetryAt, _nearRetryAt;
    private int _farTries, _nearTries;
    private readonly DetailImagery _detail = new();
    private SceneRenderer.GpuDetail? _gpuDetail;
    private GMapProvider? _provider;
    private double _providerCheckedAt = double.NegativeInfinity;

    /// <summary>Within this camera distance the sharpest imagery is fetched around the camera's target.</summary>
    private const double DetailCameraDistance = 1500;
    private CancellationTokenSource _builds = new();
    private int _shownVersion = -1;
    private Task<PreparedTrack>? _preparing;
    private PreparedTrack? _prepared;
    private (double From, double To) _window = (double.NaN, double.NaN);
    private bool _pathDirty;
    private float _altOffset;
    private float _fallbackGround;
    private readonly Dictionary<(int X, int Y), SceneRenderer.GpuBuildings> _gpuBuildings = new();
    private int _buildingsVersion = -1;
    private BuildingGround? _buildingGround;
    private Vector3[] _drawnPoints = [];
    private double[] _drawnTimes = [];

    private void Run()
    {
        GlContext? gl = null;
        OffscreenTarget? target = null;
        try
        {
            gl = GlContext.Create();
            _gl = gl;
            _renderer = new SceneRenderer(gl.Gl);
            if (Cesium != null)
                _cesium = new Cesium.CesiumLayer(Cesium, Imagery, TileCacheDirectory);
            _pathOverlay = new OverlayRenderer(gl.Gl);
            _cursorOverlay = new OverlayRenderer(gl.Gl);
            Error = null;
            var lastPoll = 0.0;
            while (!_stop)
            {
                var now = _clock.Elapsed.TotalSeconds;
                var changed = Poll(now);
                if (now - lastPoll > 0.25)
                {
                    lastPoll = now;
                    changed |= PollBuildings();
                }

                // Cesium tiles arrive over time: keep drawing while they stream
                if (changed || _cesium?.Busy == true)
                    Volatile.Write(ref _framesToRender, 2);

                int w, h;
                lock (_gate)
                    (w, h) = (_width, _height);
                if (Volatile.Read(ref _framesToRender) > 0 && w >= 16 && h >= 16)
                {
                    Interlocked.Decrement(ref _framesToRender);
                    if (target == null || target.Width != w || target.Height != h)
                    {
                        target?.Dispose();
                        target = new OffscreenTarget(gl.Gl, w, h);
                        Volatile.Write(ref _framesToRender, 2);
                    }

                    RenderFrame(target, w, h);
                    Thread.Sleep(4);
                }
                else
                {
                    _wake.WaitOne(_farBuild != null || _nearBuild != null || _preparing != null || _detail.Busy ? 30 : 100);
                }
            }
        }
        catch (Exception ex)
        {
            Error = ex is InvalidOperationException ? ex.Message : "3D view failed: " + ex.Message;
            Log.Error("log 3D view", ex);
            FrameArrived?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            try
            {
                target?.Dispose();
                FreeTerrain();
                foreach (var g in _gpuBuildings.Values)
                    _renderer?.Free(g);
                _gpuBuildings.Clear();
                _cesium?.Dispose();
                _cesium = null;
                _pathOverlay?.Dispose();
                _cursorOverlay?.Dispose();
                _renderer?.Dispose();
            }
            catch (Exception)
            {
                // the context may already be gone
            }

            gl?.Dispose();
            lock (_gate)
                _thread = null;
        }
    }

    private void FreeTerrain()
    {
        _builds.Cancel();
        _builds = new CancellationTokenSource();
        _farBuild = _nearBuild = null;
        _renderer?.Free(_far);
        _renderer?.Free(_near);
        _far = _near = null;
        _farTries = _nearTries = 0;
        _renderer?.Free(_gpuDetail);
        _gpuDetail = null;
        _detail.Reset();
    }

    /// <summary>Picks up a new track, finished terrain and prepared paths; true when the picture changes.</summary>
    private bool Poll(double now)
    {
        FlightTrack? track;
        int version;
        lock (_gate)
            (track, version) = (_track, _trackVersion);

        var changed = false;
        if (version != _shownVersion)
        {
            _shownVersion = version;
            FreeTerrain();
            _prepared = null;
            _preparing = track is { HasPosition: true } t ? Task.Run(() => new PreparedTrack(t)) : null;
            Status = _preparing != null ? L.Tr("Loading terrain…") : null;
            changed = true;
        }

        if (_preparing is { IsCompleted: true } done)
        {
            _preparing = null;
            if (done.IsCompletedSuccessfully)
            {
                _prepared = done.Result;
                StartTerrain(_prepared);
                lock (_gate)
                    _fitRequested = true;
            }
            else
            {
                Log.Warn("log 3D view: " + done.Exception?.GetBaseException().Message);
            }

            changed = true;
        }

        if (_prepared is not { } prepared)
            return changed;

        if (_farBuild is { IsCompleted: true })
            _farRetryAt = now + ImageryRetry;
        if (_nearBuild is { IsCompleted: true })
            _nearRetryAt = now + ImageryRetry;
        var far = Swap(_far, ref _farBuild);
        var near = Swap(_near, ref _nearBuild);
        if (!ReferenceEquals(far, _far) || !ReferenceEquals(near, _near))
        {
            _far = far;
            _near = near;
            UpdateAltitudeOffset(prepared);
            _pathDirty = true;
            changed = true;
        }

        // the map's provider changed: drape the ground with the new one (the old stays until it is ready)
        if (now - _providerCheckedAt > 0.5)
        {
            _providerCheckedAt = now;
            _provider = Imagery();
            if (_far != null && _farBuild == null && !ReferenceEquals(_far.Patch.Provider, _provider))
            {
                _farTries = 0;
                _farBuild = Build(prepared, _far.Patch.Spec, null);
            }

            if (_near != null && _nearBuild == null && !ReferenceEquals(_near.Patch.Provider, _provider))
            {
                _nearTries = 0;
                _nearBuild = Build(prepared, _near.Patch.Spec, null);
            }
        }

        // imagery that did not all come: try again a few times
        if (_far != null && _farBuild == null && !_far.Patch.ImageryComplete && now >= _farRetryAt && _farTries < 6)
        {
            _farTries++;
            _farBuild = Build(prepared, _far.Patch.Spec, _far.Patch.Drape);
        }

        if (_near != null && _nearBuild == null && !_near.Patch.ImageryComplete && now >= _nearRetryAt && _nearTries < 6)
        {
            _nearTries++;
            _nearBuild = Build(prepared, _near.Patch.Spec, _near.Patch.Drape);
        }

        // the sharpest imagery around what the camera looks at, when it is close enough to tell
        ReplayCamera camera;
        lock (_gate)
            camera = _camera;
        if (camera.Distance < DetailCameraDistance && _cesium?.ReplacesTerrain != true)
        {
            var (lat, lng) = prepared.Frame.ToGeo(camera.Target.X, -camera.Target.Z);
            changed |= _detail.Update(_provider, lat, lng, now, _builds.Token);
        }
        else
        {
            changed |= _detail.Update(_detail.Current?.Provider, _detail.Current?.Frame.Lat ?? 0, _detail.Current?.Frame.Lng ?? 0, now, _builds.Token);
        }

        if (!ReferenceEquals(_gpuDetail?.Drape, _detail.Current))
        {
            _renderer!.Free(_gpuDetail);
            _gpuDetail = _detail.Current is { } dd ? _renderer.Upload(dd) : null;
            changed = true;
        }

        var status = _near == null && _far == null ? L.Tr("Loading terrain…") : null;
        if (status != Status)
        {
            Status = status;
            changed = true;
        }

        return changed;
    }

    private void StartTerrain(PreparedTrack t)
    {
        var radius = t.Track.Radius;
        _fallbackGround = (float)(t.Track.Home?.Alt ?? (t.Track.AltitudeReference == FlightAltitudeReference.Amsl ? t.Track.AltitudeRange.Min - 1 : 0));
        _altOffset = 0;
        _nearBuild = Build(t, PatchSpec.NearFor(Math.Clamp(radius + 500, 800, SyntheticScene.MaxHighres)), null);
        _farBuild = Build(t, PatchSpec.FarFor(Math.Clamp(radius * 3 + 4000, 8000, SyntheticScene.MaxDrawDistance)), null);
        _pathDirty = true;
    }

    private Task<TerrainPatch> Build(PreparedTrack t, PatchSpec spec, DrapeImage? previous)
    {
        var provider = Imagery();
        var cancel = _builds.Token;
        var fallback = _fallbackGround;
        return Task.Run(() => TerrainPatch.BuildAsync(Terrain, provider, t.Frame.Lat, t.Frame.Lng, spec, fallback, cancel, previous), cancel);
    }

    private SceneRenderer.GpuPatch? Swap(SceneRenderer.GpuPatch? current, ref Task<TerrainPatch>? build)
    {
        if (build is not { IsCompleted: true } done)
            return current;
        build = null;
        if (!done.IsCompletedSuccessfully)
        {
            if (!done.IsCanceled)
                Log.Warn("log 3D terrain: " + done.Exception?.GetBaseException().Message);
            return current;
        }

        _renderer!.Free(current);
        return _renderer.Upload(done.Result);
    }

    /// <summary>A track above home (no altitude above sea level in the log) stands on the ground at home.</summary>
    private void UpdateAltitudeOffset(PreparedTrack t)
    {
        if (t.Track.AltitudeReference != FlightAltitudeReference.RelativeToHome)
        {
            _altOffset = 0;
            return;
        }

        var first = t.Track.Positions[0];
        _altOffset = GroundAt(first.Lat, first.Lng) ?? 0;
        _fallbackGround = _altOffset;
    }

    /// <summary>Ground height from the finest patch that covers the point, else from loaded tiles.</summary>
    private float? GroundAt(double lat, double lng)
    {
        foreach (var g in new[] { _near, _far })
        {
            if (g == null || !g.Patch.HasHeights)
                continue;
            var (e, n) = g.Patch.Frame.ToLocal(lat, lng);
            if (g.Patch.HeightAt(e, n) is { } h)
                return h;
        }

        return Terrain.HeightAt(lat, lng, PatchSpec.Near.DemZoom);
    }

    private float GroundAt(Vector3 local)
    {
        if (_prepared is not { } t)
            return 0;
        var (lat, lng) = t.Frame.ToGeo(local.X, -local.Z);
        return GroundAt(lat, lng) ?? _fallbackGround;
    }

    private void RenderFrame(OffscreenTarget target, int w, int h)
    {
        var renderer = _renderer!;
        var t = _prepared;
        var cursor = CursorTime;
        var state = t?.Track.StateAt(cursor);

        // the path: rebuilt when the ground arrives or the cursor leaves the detailed stretch
        if (t != null && (_pathDirty || double.IsNaN(_window.From) || cursor < _window.From + DetailWindow * 0.25 ||
                          cursor > _window.To - DetailWindow * 0.25))
        {
            _pathDirty = false;
            _window = (cursor - DetailWindow, cursor + DetailWindow);
            var indices = TrackThinner.WithDetail(t.BaseIndices, t.Times, _window.From, _window.To);
            var (geometry, pts, times) = ReplayContent.Path(t, indices, GroundAt, _altOffset, _fallbackGround);
            _pathOverlay!.Upload(geometry);
            _drawnPoints = pts;
            _drawnTimes = times;
        }
        else if (t == null)
        {
            _pathOverlay!.Upload(new OverlayGeometry());
            _drawnPoints = [];
            _drawnTimes = [];
        }

        Vector3? vehicle = state is { } s && t != null ? t.Local(s.Lat, s.Lng, s.Alt + _altOffset) : null;

        ReplayCamera camera;
        lock (_gate)
        {
            if (_fitRequested && t != null)
            {
                _fitRequested = false;
                var mid = (float)((t.Track.AltitudeRange.Min + t.Track.AltitudeRange.Max) / 2 + _altOffset);
                var fit = ReplayCamera.Fit(new Vector3(0, mid, 0), t.Track.Radius);
                _camera = _camera with { Target = fit.Target, Distance = fit.Distance };
            }

            if (Follow && vehicle is { } v)
                _camera = _camera with { Target = v };
            camera = _camera;
        }

        var view = camera.View();
        var eye = camera.Eye;
        var groundAtEye = GroundAt(eye);
        if (eye.Y < groundAtEye + 3)
        {
            // never under the hill
            eye.Y = groundAtEye + 3;
            view = Matrix4x4.CreateLookAt(eye, camera.Target, Vector3.UnitY);
        }

        var projection = camera.Projection((float)w / h);
        Matrix4x4? model = null;
        if (vehicle is { } at && state is { } st)
        {
            // big enough to see from afar, never smaller than life size
            var scale = (float)Math.Max(t!.Track.Shape == VehicleShape.Plane ? 2.2 : 1.6, Vector3.Distance(eye, at) * 0.03);
            model = Matrix4x4.CreateScale(scale) * SceneCamera.BodyToWorld(st.Roll, st.Pitch, st.Yaw) * Matrix4x4.CreateTranslation(at);
            _cursorOverlay!.Upload(ReplayContent.Cursor(at, GroundAt(at)));
        }
        else
        {
            _cursorOverlay!.Upload(new OverlayGeometry());
        }

        var far = _far?.Patch.Spec.Half ?? 8000;
        var setup = new SceneRenderer.FrameSetup(view, projection, eye,
            (float)Math.Max(far * 1.6, camera.Distance * 4), model != null ? t!.Track.Shape : null, model ?? Matrix4x4.Identity);
        var patches = new List<(SceneRenderer.GpuPatch, Vector3)>();
        foreach (var g in new[] { _far, _near })
        {
            if (g != null && t != null && _cesium?.ReplacesTerrain != true)
            {
                var (e, n) = t.Frame.ToLocal(g.Patch.Frame.Lat, g.Patch.Frame.Lng);
                patches.Add((g, new Vector3((float)e, 0, (float)-n)));
            }
        }

        target.Bind();
        Action<SceneRenderer.FrameSetup>? tiles = _cesium != null && t != null
            ? s => _cesium.Draw(_gl!.Gl, renderer, s, new Cesium.SceneFrame(t.Frame.Lat, t.Frame.Lng, Geoid(t.Frame.Lat, t.Frame.Lng)), w, h)
            : null;
        (SceneRenderer.GpuDetail, Vector3)? detail = null;
        if (_gpuDetail != null && t != null && _cesium?.ReplacesTerrain != true)
        {
            var (de, dn) = t.Frame.ToLocal(_gpuDetail.Drape.Frame.Lat, _gpuDetail.Drape.Frame.Lng);
            detail = (_gpuDetail, new Vector3((float)de, 0, (float)-dn));
        }

        var drawn = renderer.Draw(setup, patches, w, h, BuildingDraw(t, camera), tiles, detail);
        var vp = view * projection;
        _pathOverlay!.Draw(vp, w, h);
        _cursorOverlay.Draw(vp, w, h);
        Attribution = drawn > 0 ? Buildings?.Source.Attribution : _cesium?.Attribution;
        if (_cesium?.Status is { } cesiumStatus && Status == null)
            Status = cesiumStatus;

        lock (_gate)
            _pick = (_drawnPoints, _drawnTimes, vp, w, h);

        if (target.Read())
        {
            Frames.Write(target.Pixels, w, h, w * 4);
            FrameArrived?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Hands the camera's target to the building layer; uploads and frees its meshes. True when they changed.</summary>
    private (double Lat, double Lng, double N) _geoid = (double.NaN, double.NaN, 0);

    /// <summary>Geoid height at the flight (the tiles are on the ellipsoid, the scene on mean sea level).</summary>
    private double Geoid(double lat, double lng)
    {
        if (_geoid.Lat != lat || _geoid.Lng != lng)
            _geoid = (lat, lng, GeoidHeightsDotNet.GeoidHeights.undulation(lat, lng));
        return _geoid.N;
    }

    private bool PollBuildings()
    {
        var layer = Buildings;
        if (layer == null || _prepared is not { } t || _near == null || _renderer == null)
            return false;

        var near = _near.Patch;
        if (!ReferenceEquals(_buildingGround?.Key, near))
        {
            var far = _far?.Patch;
            var terrain = Terrain;
            _buildingGround = new BuildingGround
            {
                Key = near,
                Drape = near.Drape,
                HeightAt = (lat, lng) =>
                {
                    var (e, n) = near.Frame.ToLocal(lat, lng);
                    if (near.HeightAt(e, n) is { } h)
                        return h;
                    if (far != null && far.Frame.ToLocal(lat, lng) is var (fe, fn) && far.HeightAt(fe, fn) is { } fh)
                        return fh;
                    return terrain.HeightAt(lat, lng, PatchSpec.Near.DemZoom);
                },
            };
        }

        var target = Camera.Target;
        var (lat, lng) = t.Frame.ToGeo(target.X, -target.Z);
        layer.Update(lat, lng, _buildingGround, near.Spec.Half);

        var version = layer.Version;
        if (version == _buildingsVersion)
            return false;
        var meshes = layer.Meshes;
        foreach (var key in _gpuBuildings.Keys.ToArray())
        {
            if (!meshes.ContainsKey(key))
            {
                _renderer.Free(_gpuBuildings[key]);
                _gpuBuildings.Remove(key);
            }
        }

        foreach (var (key, mesh) in meshes)
        {
            if (_gpuBuildings.TryGetValue(key, out var g) && ReferenceEquals(g.Mesh, mesh))
                continue;
            _renderer.Free(g);
            _gpuBuildings[key] = _renderer.Upload(mesh);
        }

        _buildingsVersion = version;
        return true;
    }

    private SceneRenderer.BuildingDraw BuildingDraw(PreparedTrack? t, ReplayCamera camera)
    {
        if (t == null || _gpuBuildings.Count == 0 || Buildings is not { Enabled: true })
            return default;
        var tiles = new List<(SceneRenderer.GpuBuildings, Vector3)>(_gpuBuildings.Count);
        foreach (var g in _gpuBuildings.Values)
        {
            var (e, n) = t.Frame.ToLocal(g.Mesh.Frame.Lat, g.Mesh.Frame.Lng);
            tiles.Add((g, new Vector3((float)e, 0, (float)-n)));
        }

        // the buildings fade with distance from the scene's origin (the flight's centre)
        return new SceneRenderer.BuildingDraw(tiles, _near, (float)(_near?.Patch.Spec.Half ?? 2000) * 1.3f);
    }

    public void Dispose()
    {
        _stop = true;
        _wake.Set();
        Buildings?.Dispose();
    }
}
