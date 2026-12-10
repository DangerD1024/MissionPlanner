using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using GMap.NET.MapProviders;
using log4net;
using MissionPlanner.App.Core.Services;
using MissionPlanner.App.Core.Synthetic.Buildings;
using MissionPlanner.App.Core.Video;

namespace MissionPlanner.App.Core.Synthetic;

public enum SyntheticViewKind
{
    /// <summary>From the vehicle (behind the HUD): attitude moves the horizon.</summary>
    FirstPerson,

    /// <summary>Third person, following the vehicle: the horizon stays level, the model turns; orbit with the mouse.</summary>
    Chase,
}

/// <summary>
/// One picture of the 3D scene at its own size, rendered off screen at up to 60 fps; frames land in
/// <see cref="Frames"/> like decoded video. Get one from <see cref="SyntheticScene.Acquire"/> and
/// dispose it when no longer shown.
/// </summary>
public sealed class SyntheticView : IFrameSource, IDisposable
{
    private readonly SyntheticScene _scene;

    internal SyntheticView(SyntheticScene scene, SyntheticViewKind kind)
    {
        _scene = scene;
        Kind = kind;
    }

    public SyntheticViewKind Kind { get; }

    public VideoFrameBuffer Frames { get; } = new();

    public event EventHandler? FrameArrived;

    /// <summary>Pixel size to render at (capped at 1920×1080); 0 renders nothing.</summary>
    public int Width { get; set; }

    public int Height { get; set; }

    /// <summary>
    /// Minimum time between Draw/Read for this view. Zero = every scene tick (up to 60 fps).
    /// The HUD stream sets this to 1/Fps so a 30 fps export does not force a full 1080p
    /// render+readback sixty times a second while the on-screen chase view stays at 60.
    /// </summary>
    public TimeSpan MinFrameInterval { get; set; }

    internal long LastDrawTicks;

    /// <summary>What the last draw was made from, and how many draws in a row that has been the same.</summary>
    internal int LastDrawKey;
    internal int SameDraws;

    /// <summary>First person: how far below the middle the horizon sits (the HUD draws it 8·scale px low).</summary>
    public float CentreDownFraction { get; set; }

    /// <summary>First person: horizontal field of view in degrees; null matches the HUD's pitch ladder.</summary>
    public double? HorizontalFov { get; set; }

    /// <summary>First person: camera tilted up on the frame, degrees (FPV uptilt).</summary>
    public double CameraTilt { get; set; }

    /// <summary>
    /// First person: when set, the camera tilt for a frame rendered at the given time (seconds on the
    /// scene's clock), asked on the render thread for every frame, so a tilt that follows a servo can
    /// glide between its readings at frame rate. NaN falls back to <see cref="CameraTilt"/>.
    /// </summary>
    public Func<double, double>? TiltAt { get; set; }

    /// <summary>
    /// Chase: compass direction the camera looks along (it sits behind); NaN follows the vehicle's
    /// heading (smoothly), staying behind it as it turns.
    /// </summary>
    public double OrbitHeading { get; set; } = double.NaN;

    /// <summary>Chase: the heading the camera looked along in the last frame (to start an orbit from).</summary>
    public double ShownHeading { get; internal set; } = double.NaN;

    /// <summary>Chase: degrees above the vehicle (5–85).</summary>
    public double OrbitElevation { get; set; } = 18;

    /// <summary>Chase: metres from the vehicle.</summary>
    public double Distance { get; set; } = 12;

    internal OffscreenTarget? Target { get; set; }

    /// <summary>
    /// The attitude (roll, pitch, yaw) the newest frame was drawn with, so the HUD can draw its ladder
    /// from the same values and the two never slide against each other.
    /// </summary>
    public (double Roll, double Pitch, double Yaw)? FrameAttitude { get; private set; }

    /// <summary>First person: the camera tilt the newest frame was drawn with, for the HUD's ladder.</summary>
    public double? FrameCameraTilt { get; private set; }

    // attitude and tilt of the frame being read back (one behind, like the pixels)
    private (double, double, double)? _pendingAttitude;
    private double? _pendingTilt;

    /// <summary>
    /// The data credit to show over the newest frame ("© OpenStreetMap contributors" while buildings are
    /// drawn in it), or null.
    /// </summary>
    public string? FrameAttribution { get; private set; }

    /// <summary>The imagery provider's own copyright line, else its name ("Imagery: …").</summary>
    internal static string? ImageryCredit(GMapProvider? provider)
    {
        if (provider == null)
            return null;
        var c = provider.Copyright?.Trim();
        return string.IsNullOrEmpty(c) ? "Imagery: " + provider.Name : c;
    }

    internal static string? JoinCredits(params string?[] parts)
    {
        var s = string.Join(" · ", parts.Where(x => !string.IsNullOrWhiteSpace(x)));
        return s.Length == 0 ? null : s;
    }

    internal void Publish(byte[]? bgra, int w, int h, (double, double, double) attitudeOfThisRender, double tiltOfThisRender = 0,
        string? attribution = null)
    {
        FrameAttribution = attribution;
        // the pixels are one frame behind the render (asynchronous readback): so are the attitude and tilt
        FrameAttitude = _pendingAttitude ?? attitudeOfThisRender;
        _pendingAttitude = attitudeOfThisRender;
        FrameCameraTilt = _pendingTilt ?? tiltOfThisRender;
        _pendingTilt = tiltOfThisRender;
        if (bgra == null)
            return; // the first frame is still on its way
        Frames.Write(bgra, w, h, w * 4);
        FrameArrived?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Puts the chase camera back behind the vehicle at the default height and distance.</summary>
    public void ResetOrbit()
    {
        OrbitHeading = double.NaN;
        OrbitElevation = 18;
        Distance = 12;
    }

    public void Dispose() => _scene.Release(this);
}

/// <summary>
/// The 3D view of the vehicle over terrain (one per app): AWS Terrarium heights with the map's
/// satellite imagery draped on them, the vehicle model, sky and haze — ArduDeck's synthetic vision
/// in C#. Rendered with OpenGL 3.3 off screen on its own thread, so it serves the HUD (first person),
/// the map's 3D panel (chase) and the stream alike, whichever window they are in.
/// </summary>
public sealed partial class SyntheticScene
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(SyntheticScene));
    private static readonly ConditionalWeakTable<AppServices, SyntheticScene> Instances = new();
    private const int Fps = 60;
    private const int MaxWidth = 1920;
    private const int MaxHeight = 1080;
    public const double DefaultDrawDistance = 8000;
    public const double MinDrawDistance = 2000;
    public const double MaxDrawDistance = 32000;
    public const double DefaultHighres = 1200;
    public const double MinHighres = 500;
    public const double MaxHighres = 8000;
    private const double NearRebuild = 400; // m from the near patch's centre
    private const double ImageryRetry = 5; // seconds between retries, including while stationary

    private readonly object _gate = new();
    private readonly List<SyntheticView> _views = new();
    private readonly PoseTracker _tracker = new();
    private readonly AltitudeDatum _datum = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private Thread? _thread;
    private volatile bool _stop;
    /// <summary>Consecutive Run() crashes; reset once a run has drawn a frame. Caps restart backoff.</summary>
    private int _crashBackoff;

    public SyntheticScene(TerrainSource terrain, BuildingLayer? buildings = null)
    {
        Terrain = terrain;
        Buildings = buildings;
    }

    public static SyntheticScene For(AppServices services) =>
        Instances.GetValue(services, _ =>
        {
            var data = MissionPlanner.Utilities.Settings.GetDataDirectory();
            return new SyntheticScene(new TerrainSource(Path.Combine(data, "terrain-rgb")),
                // off until the 3D settings choose "Terrain + OpenStreetMap buildings"
                new BuildingLayer(new OverpassBuildingSource(Path.Combine(data, "buildings-osm"))) { Enabled = false })
            {
                Atmosphere = new SceneAtmosphere(new OpenMeteoWeather(Path.Combine(data, "weather"))),
            };
        });

    public TerrainSource Terrain { get; }

    /// <summary>3D buildings around the vehicle (OpenStreetMap), or null for none.</summary>
    public BuildingLayer? Buildings { get; }

    /// <summary>Time of day, sun, sky, clouds and weather (off until the app loads its settings: fixed daylight).</summary>
    public SceneAtmosphere Atmosphere { get; init; } = new();

    private double _drawDistance = DefaultDrawDistance;

    /// <summary>Terrain drawing distance in metres, shared by the HUD, chase view and stream.</summary>
    public double DrawDistance
    {
        get => Volatile.Read(ref _drawDistance);
        set => Volatile.Write(ref _drawDistance, double.IsFinite(value)
            ? Math.Clamp(value, MinDrawDistance, MaxDrawDistance) : DefaultDrawDistance);
    }

    private double _highres = DefaultHighres;

    /// <summary>Hi-res preload radius in metres: the sharp-imagery patch grows to this half-size
    /// so hi-res map tiles are preloaded around the vehicle out to this distance.</summary>
    public double HighresDistance
    {
        get => Volatile.Read(ref _highres);
        set => Volatile.Write(ref _highres, double.IsFinite(value)
            ? Math.Clamp(value, MinHighres, MaxHighres) : DefaultHighres);
    }

    /// <summary>
    /// Whether the map provider's deepest tiles (about 0.25 m a pixel) are laid over ±300 m around the
    /// vehicle, so the ground close to the camera is as sharp as the 2D map (on by default).
    /// </summary>
    public bool SharpDetail { get; set; } = true;

    /// <summary>Which map tiles to drape (the map's provider); null draws plain ground.</summary>
    public Func<GMapProvider?> Imagery { get; set; } = () => null;

    /// <summary>Why the 3D view cannot run (no OpenGL 3.3), or null.</summary>
    public string? Error { get; private set; }

    /// <summary>"OpenGL 4.6 / …" once running.</summary>
    public string? Renderer { get; private set; }

    /// <summary>Raised (on the render thread) when <see cref="Error"/> changes.</summary>
    public event EventHandler? StateChanged;

    /// <summary>Whether any view is open (the caller then feeds <see cref="UpdatePose"/>).</summary>
    public bool IsActive
    {
        get
        {
            lock (_gate)
                return _views.Count > 0;
        }
    }

    public SyntheticView Acquire(SyntheticViewKind kind)
    {
        var view = new SyntheticView(this, kind);
        lock (_gate)
        {
            _views.Add(view);
            if (_thread == null)
            {
                _stop = false;
                _thread = new Thread(Run) { IsBackground = true, Name = "3d-view" };
                _thread.Start();
            }
        }

        return view;
    }

    internal void Release(SyntheticView view)
    {
        lock (_gate)
            _views.Remove(view);
    }

    /// <summary>A full telemetry sample (any thread).</summary>
    public void UpdatePose(VehiclePose pose) => _tracker.Add(pose, _clock.Elapsed.TotalSeconds);

    /// <summary>An ATTITUDE message as it arrives (reader thread), degrees.</summary>
    public void UpdateAttitude(double roll, double pitch, double yaw)
    {
        Interlocked.Increment(ref _attitudeSamples);
        _tracker.AddAttitude(roll, pitch, yaw, _clock.Elapsed.TotalSeconds);
    }

    private int _attitudeSamples;
    private int _frames;
    private double _statsSince;

    /// <summary>Frames rendered per second (all views together count once) over the last second or so.</summary>
    public double RenderFps { get; private set; }

    /// <summary>Attitude samples per second received from the vehicle.</summary>
    public double AttitudeRate { get; private set; }

    private void CountFrame(double now)
    {
        _frames++;
        if (now - _statsSince < 1)
            return;
        var dt = now - _statsSince;
        RenderFps = _frames / dt;
        AttitudeRate = Interlocked.Exchange(ref _attitudeSamples, 0) / dt;
        _frames = 0;
        _statsSince = now;
    }

    /// <summary>A GLOBAL_POSITION_INT message as it arrives (reader thread).</summary>
    public void UpdatePosition(VehiclePose pose) => _tracker.AddPosition(pose, _clock.Elapsed.TotalSeconds);

    /// <summary>Armed, vehicle shape and home ground (UI thread, now and then).</summary>
    public void UpdateState(bool armed, VehicleShape shape, double groundGuessMsl) => _tracker.SetState(armed, shape, groundGuessMsl);

    /// <summary>Whether the tracker has had a sample.</summary>
    public bool HasPose => _tracker.Latest != null;

    // ---- render thread -----------------------------------------------------------------------

    private SceneRenderer.GpuPatch? _far, _near, _mid;
    private Task<TerrainPatch>? _farBuild, _nearBuild, _midBuild;

    /// <summary>The ring between the near patch and the landscape, when the hi-res radius is past the near patch's reach.</summary>
    internal TerrainPatch? ShownMid => _mid?.Patch;
    private readonly DetailImagery _detail = new();
    private SceneRenderer.GpuDetail? _gpuDetail;

    /// <summary>What textures the ground now (render thread's view; for diagnostics and tests).</summary>
    internal (TerrainPatch? Near, TerrainPatch? Far, DetailDrape? Detail) Shown => (_near?.Patch, _far?.Patch, _gpuDetail?.Drape);

    private double _farRetryAt, _nearRetryAt, _midRetryAt;
    private CancellationTokenSource _builds = new();
    private readonly Dictionary<(int X, int Y), SceneRenderer.GpuBuildings> _gpuBuildings = new();
    private int _buildingsVersion = -1;
    private BuildingGround? _buildingGround;
    private const int BuildingUploadsPerFrame = 2;

    private void Run()
    {
        GlContext? gl = null;
        SceneRenderer? renderer = null;
        var crashed = false;
        // Windows sleeps in 15.6 ms steps unless asked for 1 ms: 60 fps needs the finer timer
        var fineTimer = OperatingSystem.IsWindows() && TimeBeginPeriod(1) == 0;
        try
        {
            gl = GlContext.Create();
            renderer = new SceneRenderer(gl.Gl);
            Renderer = gl.Description;
            Error = null;
            Log.Info("3D view: " + Renderer);
            StateChanged?.Invoke(this, EventArgs.Empty);

            var period = TimeSpan.FromSeconds(1.0 / Fps);
            while (!_stop)
            {
                var started = _clock.Elapsed;
                SyntheticView[] views;
                lock (_gate)
                {
                    views = _views.ToArray();
                    if (views.Length == 0)
                        break;
                }

                if (RenderFrame(gl, renderer, views))
                    _crashBackoff = 0;
                var wait = period - (_clock.Elapsed - started);
                if (wait > TimeSpan.Zero)
                    Thread.Sleep(wait);
            }
        }
        catch (Exception ex)
        {
            crashed = true;
            Error = ex is InvalidOperationException ? ex.Message : "3D view failed: " + ex.Message;
            Log.Error("3D view", ex);
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            try
            {
                lock (_gate)
                {
                    foreach (var v in _views)
                    {
                        v.Target?.Dispose();
                        v.Target = null;
                    }
                }

                DisposeCesium();
                renderer?.Free(_far);
                renderer?.Free(_near);
                renderer?.Free(_mid);
                _far = _near = _mid = null;
                renderer?.Free(_gpuDetail);
                _gpuDetail = null;
                _detail.Reset();
                foreach (var g in _gpuBuildings.Values)
                    renderer?.Free(g);
                _gpuBuildings.Clear();
                _buildingsVersion = -1;
                _buildingGround = null;
                _builds.Cancel();
                _builds = new CancellationTokenSource();
                _farBuild = _nearBuild = _midBuild = null;
                renderer?.Dispose();
            }
            catch (Exception)
            {
                // the context may already be gone
            }

            gl?.Dispose();
            if (fineTimer)
                TimeEndPeriod(1);

            // _thread names this run until here, so Acquire cannot start a second one while the shared
            // state above is torn down. Views still open (after a crash, or acquired meanwhile) get a
            // new run; after a crash with a growing pause, so a GL failure cannot spin the CPU.
            var delayMs = 0;
            if (crashed)
            {
                lock (_gate)
                {
                    if (!_stop && _views.Count > 0)
                    {
                        _crashBackoff = Math.Min(_crashBackoff + 1, 4);
                        delayMs = 500 << (_crashBackoff - 1);
                    }
                }
            }

            if (delayMs > 0)
            {
                Log.Warn($"3D view: restarting in {delayMs} ms (backoff {_crashBackoff})");
                Thread.Sleep(delayMs);
            }

            lock (_gate)
            {
                if (!_stop && _views.Count > 0)
                {
                    _thread = new Thread(Run) { IsBackground = true, Name = "3d-view" };
                    _thread.Start();
                }
                else
                {
                    _thread = null;
                }
            }
        }
    }

    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint ms);

    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint ms);

    /// <summary>Draws the views; false when there was no pose to draw from yet.</summary>
    private bool RenderFrame(GlContext gl, SceneRenderer renderer, SyntheticView[] views)
    {
        var now = _clock.Elapsed.TotalSeconds;
        var pose = _tracker.At(now);
        if (pose is not { } p)
            return false;
        CountFrame(now);

        UpdateTerrain(renderer, p);
        // the sharpest imagery around the vehicle (what the chase camera looks at, the ground under the HUD)
        if (_detail.Update(SharpDetail ? Imagery() : null, p.Lat, p.Lng, now, _builds.Token))
        {
            renderer.Free(_gpuDetail);
            _gpuDetail = _detail.Current is { } dd ? renderer.Upload(dd) : null;
        }

        // the ground under the vehicle and the altitude to draw at
        var ground = GroundAt(p.Lat, p.Lng);
        _datum.Update(p, ground, 0.3);
        var alt = p.HasPosition ? _datum.EyeAltitude(p.AltMsl, ground, 0.3) : (ground ?? p.GroundGuessMsl) + 30;
        var vehicle = new Vector3(0, (float)alt, 0);
        var drawDistance = (float)DrawDistance;
        var clipDistance = drawDistance * 3;
        var fogRange = drawDistance * 1.125f;
        var environment = Atmosphere.Evaluate(p.Lat, p.Lng, p.GroundGuessMsl, now);

        var patches = new List<(SceneRenderer.GpuPatch, Vector3)>();
        var cesium = UpdateCesium(p);
        foreach (var g in new[] { _far, _mid, _near })
        {
            if (g == null || cesium?.ReplacesTerrain == true)
                continue;
            var (e, n) = new LocalFrame(p.Lat, p.Lng).ToLocal(g.Patch.Frame.Lat, g.Patch.Frame.Lng);
            patches.Add((g, new Vector3((float)e, 0, (float)-n)));
        }

        var buildings = UpdateBuildings(renderer, p);
        (SceneRenderer.GpuDetail, Vector3)? detail = null;
        if (_gpuDetail != null && cesium?.ReplacesTerrain != true)
        {
            var (de, dn) = new LocalFrame(p.Lat, p.Lng).ToLocal(_gpuDetail.Drape.Frame.Lat, _gpuDetail.Drape.Frame.Lng);
            detail = (_gpuDetail, new Vector3((float)de, 0, (float)-dn));
        }

        foreach (var view in views)
        {
            var w = Math.Min(view.Width, MaxWidth);
            var h = Math.Min(view.Height, MaxHeight);
            if (w < 16 || h < 16)
                continue;
            // Stream export often wants 30 fps while the scene ticks at 60 — skip Draw/Read.
            if (view.MinFrameInterval > TimeSpan.Zero && view.LastDrawTicks != 0)
            {
                var since = Stopwatch.GetElapsedTime(view.LastDrawTicks);
                // half a tick of slack: the stamp is taken after the draw, so the tick that is due comes a
                // little short of the interval, and waiting for the next one made 30 fps into 20
                if (since < view.MinFrameInterval - TimeSpan.FromSeconds(0.5 / Fps))
                    continue;
            }

            // Nothing moved and nothing new arrived: the picture would be the one already shown, so it is not
            // drawn and read back again (that, sixty times a second for each view, was the idle CPU load).
            // A few identical draws first, as the read-back runs a frame behind; one a second after that,
            // for what changes slowly (the sun). Not for the stream's view, whose reader expects every frame,
            // nor while Cesium streams tiles or the weather is moving.
            var still = view.MinFrameInterval == TimeSpan.Zero && cesium == null &&
                        (environment.CloudQuality == CloudQuality.Off || environment.CloudCover <= 0) &&
                        environment.Precipitation == PrecipitationKind.None;
            var key = DrawKey(view, p, w, h, now, buildings, detail?.Item1);
            if (still && key == view.LastDrawKey && view.Target is { } t && t.Width == w && t.Height == h)
            {
                if (++view.SameDraws > IdleDraws && Stopwatch.GetElapsedTime(view.LastDrawTicks) < IdleRefresh)
                    continue;
            }
            else
            {
                view.SameDraws = 0;
            }

            view.LastDrawKey = key;

            if (view.Target == null || view.Target.Width != w || view.Target.Height != h)
            {
                view.Target?.Dispose();
                view.Target = new OffscreenTarget(gl.Gl, w, h);
            }

            SceneRenderer.FrameSetup setup;
            var tilt = 0.0;
            if (view.Kind == SyntheticViewKind.FirstPerson)
            {
                // never inside the hill: at least 2 m above the ground
                var eye = ground is { } gr ? vehicle with { Y = Math.Max(vehicle.Y, (float)gr + 2) } : vehicle;
                var vfov = view.HorizontalFov is { } hf ? SceneCamera.VerticalFromHorizontal(hf, (double)w / h) : SceneCamera.HudVerticalFov;
                // a servo-driven tilt is eased here, for this frame's time
                tilt = view.TiltAt?.Invoke(now) is { } eased && double.IsFinite(eased) ? eased : view.CameraTilt;
                setup = new SceneRenderer.FrameSetup(
                    SceneCamera.FirstPerson(eye, p.Roll, p.Pitch, p.Yaw, tilt),
                    SceneCamera.Projection(vfov, (float)w / h, 1f, clipDistance, view.CentreDownFraction),
                    eye, fogRange, null, Matrix4x4.Identity, environment);
            }
            else
            {
                // following: swing round behind the vehicle over about a second
                var heading = view.OrbitHeading;
                if (double.IsNaN(heading))
                {
                    heading = double.IsNaN(view.ShownHeading)
                        ? p.Yaw
                        : PoseTracker.Norm360(view.ShownHeading + PoseTracker.WrapDeg(p.Yaw - view.ShownHeading) * 0.06);
                }

                view.ShownHeading = heading;
                var scale = p.Shape == VehicleShape.Plane ? 2.2f : 1.6f;
                var model = Matrix4x4.CreateScale(scale) * SceneCamera.BodyToWorld(p.Roll, p.Pitch, p.Yaw) *
                            Matrix4x4.CreateTranslation(vehicle);
                var cam = SceneCamera.ChasePosition(vehicle, heading, view.OrbitElevation, view.Distance);
                // keep the camera above the ground
                if (GroundAt(cam, p) is { } cg && cam.Y < cg + 1.5f)
                    cam.Y = cg + 1.5f;
                setup = new SceneRenderer.FrameSetup(
                    Matrix4x4.CreateLookAt(cam, vehicle, Vector3.UnitY),
                    SceneCamera.Projection(60 * MathF.PI / 180, (float)w / h, 0.3f, clipDistance),
                    cam, fogRange, p.Shape, model, environment);
            }

            view.Target.Bind();
            var drawn = renderer.Draw(setup, patches, w, h, buildings, cesium == null ? null : s => DrawCesium(gl, renderer, s, p, w, h), detail);
            // the credits the data on screen requires: Cesium / Google, or the map imagery draped on the
            // terrain plus the OpenStreetMap buildings when any are drawn
            var credit = cesium?.Attribution ?? SyntheticView.JoinCredits(SyntheticView.ImageryCredit(Imagery()), drawn > 0 ? Buildings?.Source.Attribution : null);
            view.LastDrawTicks = Stopwatch.GetTimestamp();
            if (view.Target.Read())
                view.Publish(view.Target.Pixels, w, h, (p.Roll, p.Pitch, p.Yaw), tilt, credit);
            else
                view.Publish(null, w, h, (p.Roll, p.Pitch, p.Yaw), tilt, credit);
        }

        return true;
    }

    private const int IdleDraws = 3;
    private static readonly TimeSpan IdleRefresh = TimeSpan.FromSeconds(1);

    /// <summary>Everything a view's picture is made from, as one number: equal keys, equal pictures.</summary>
    private int DrawKey(SyntheticView view, VehiclePose p, int w, int h, double now, in SceneRenderer.BuildingDraw buildings,
        SceneRenderer.GpuDetail? detail)
    {
        static long Q(double v, double step) => double.IsFinite(v) ? (long)Math.Round(v / step) : long.MinValue;
        static int Ref(object? o) => o == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);
        var k = new HashCode();
        k.Add(w);
        k.Add(h);
        k.Add(Q(p.Lat, 1e-7));
        k.Add(Q(p.Lng, 1e-7));
        k.Add(Q(p.AltMsl, 0.02));
        k.Add(Q(p.Roll, 0.02));
        k.Add(Q(p.Pitch, 0.02));
        k.Add(Q(p.Yaw, 0.02));
        k.Add(p.Shape);
        k.Add(p.HasPosition);
        k.Add(Q(p.GroundGuessMsl, 0.1));
        k.Add(Ref(_far));
        k.Add(Ref(_mid));
        k.Add(Ref(_near));
        k.Add(Ref(detail));
        k.Add(Buildings?.Version ?? 0);
        k.Add(Buildings?.Enabled ?? false);
        k.Add(_gpuBuildings.Count);
        k.Add(buildings.Tiles?.Count ?? 0);
        k.Add(DrawDistance);
        k.Add(Ref(Imagery()));
        k.Add(view.Kind);
        if (view.Kind == SyntheticViewKind.FirstPerson)
        {
            k.Add(Q(view.TiltAt?.Invoke(now) ?? view.CameraTilt, 0.02));
            k.Add(view.HorizontalFov ?? 0);
            k.Add(view.CentreDownFraction);
        }
        else
        {
            k.Add(Q(view.OrbitHeading, 0.01));
            k.Add(Q(view.ShownHeading, 0.02));
            k.Add(Q(view.OrbitElevation, 0.01));
            k.Add(Q(view.Distance, 0.01));
        }

        return k.ToHashCode();
    }

    /// <summary>
    /// Hands the vehicle's place and the drawn ground to the building layer, uploads its new meshes
    /// (a couple per frame, so arriving tiles never stall a frame) and frees the ones it dropped.
    /// </summary>
    private SceneRenderer.BuildingDraw UpdateBuildings(SceneRenderer renderer, VehiclePose p)
    {
        var layer = Buildings;
        if (layer == null)
            return default;

        // the ground is the near patch as drawn (finer than the DEM tiles), then the far patch
        var near = _near?.Patch;
        if (near != null && !ReferenceEquals(_buildingGround?.Key, near))
        {
            var far = (_mid ?? _far)?.Patch;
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

        // within the detailed terrain only: further out the coarse heights would float or bury them
        var limit = (_mid?.Patch ?? near)?.Spec.Half ?? HighresDistance;
        layer.Update(p.Lat, p.Lng, _buildingGround, limit);

        var version = layer.Version;
        if (version != _buildingsVersion)
        {
            var meshes = layer.Meshes;
            var pending = false;
            foreach (var key in _gpuBuildings.Keys.ToArray())
            {
                if (!meshes.ContainsKey(key))
                {
                    renderer.Free(_gpuBuildings[key]);
                    _gpuBuildings.Remove(key);
                }
            }

            var uploads = 0;
            foreach (var (key, mesh) in meshes)
            {
                if (_gpuBuildings.TryGetValue(key, out var g) && ReferenceEquals(g.Mesh, mesh))
                    continue;
                if (uploads++ >= BuildingUploadsPerFrame)
                {
                    pending = true;
                    break;
                }

                renderer.Free(g);
                _gpuBuildings[key] = renderer.Upload(mesh);
            }

            if (!pending)
                _buildingsVersion = version;
        }

        if (_gpuBuildings.Count == 0 || !layer.Enabled)
            return default;
        var here = new LocalFrame(p.Lat, p.Lng);
        var tiles = new List<(SceneRenderer.GpuBuildings, Vector3)>(_gpuBuildings.Count);
        foreach (var g in _gpuBuildings.Values)
        {
            var (e, n) = here.ToLocal(g.Mesh.Frame.Lat, g.Mesh.Frame.Lng);
            tiles.Add((g, new Vector3((float)e, 0, (float)-n)));
        }

        return new SceneRenderer.BuildingDraw(tiles, _near, (float)Math.Min(layer.Distance, limit));
    }

    private float? GroundAt(Vector3 local, VehiclePose p)
    {
        var (lat, lng) = new LocalFrame(p.Lat, p.Lng).ToGeo(local.X, -local.Z);
        return GroundAt(lat, lng);
    }

    /// <summary>Ground height from the finest patch that covers the point, else from loaded tiles.</summary>
    private float? GroundAt(double lat, double lng)
    {
        foreach (var g in new[] { _near, _mid, _far })
        {
            if (g == null || !g.Patch.HasHeights)
                continue;
            var (e, n) = g.Patch.Frame.ToLocal(lat, lng);
            if (g.Patch.HeightAt(e, n) is { } h)
                return h;
        }

        return Terrain.HeightAt(lat, lng, PatchSpec.Near.DemZoom);
    }

    private void UpdateTerrain(SceneRenderer renderer, VehiclePose p)
    {
        var now = _clock.Elapsed.TotalSeconds;
        if (_farBuild is { IsCompleted: true })
            _farRetryAt = now + ImageryRetry;
        if (_nearBuild is { IsCompleted: true })
            _nearRetryAt = now + ImageryRetry;
        _far = Swap(renderer, _far, ref _farBuild);
        _near = Swap(renderer, _near, ref _nearBuild);
        if (_midBuild is { IsCompleted: true })
            _midRetryAt = now + ImageryRetry;
        _mid = Swap(renderer, _mid, ref _midBuild);

        var fallback = p.HasPosition ? p.GroundGuessMsl : p.AltMsl;
        var drawDistance = DrawDistance;
        // a new map choice: the drapes follow it (the old pictures stay until the new ones are ready)
        var provider = Imagery();
        if (_farBuild == null && (NeedsRebuild(_far, p, drawDistance * 0.375, now >= _farRetryAt) || _far?.Patch.Spec.Half != drawDistance ||
                                  !ReferenceEquals(_far?.Patch.Provider, provider)))
            _farBuild = Build(provider, p, PatchSpec.FarFor(drawDistance), fallback, _far);
        // the near patch never grows past what keeps its imagery zoom: a larger hi-res radius is a ring
        // around it with its own texture, so asking for more further out does not blur the ground close by
        var highres = HighresDistance;
        var nearHalf = Math.Min(highres, PatchSpec.MaxNearHalf);
        if (_nearBuild == null && (NeedsRebuild(_near, p, NearRebuild, now >= _nearRetryAt) || _near?.Patch.Spec.Half != nearHalf ||
                                   !ReferenceEquals(_near?.Patch.Provider, provider)))
            _nearBuild = Build(provider, p, PatchSpec.NearFor(nearHalf), fallback, _near);

        if (highres <= PatchSpec.MaxNearHalf)
        {
            if (_midBuild == null && _mid != null)
            {
                renderer.Free(_mid);
                _mid = null;
            }
        }
        else if (_midBuild == null && (NeedsRebuild(_mid, p, highres * MidRebuild, now >= _midRetryAt) || _mid?.Patch.Spec.Half != highres ||
                                       !ReferenceEquals(_mid?.Patch.Provider, provider)))
        {
            _midBuild = Build(provider, p, PatchSpec.MidFor(highres), fallback, _mid);
        }
    }

    private const double MidRebuild = 0.25; // of the ring's half-size from its centre

    private static bool NeedsRebuild(SceneRenderer.GpuPatch? g, VehiclePose p, double distance, bool retryImagery)
    {
        if (g == null)
            return true;
        var (e, n) = g.Patch.Frame.ToLocal(p.Lat, p.Lng);
        return Math.Sqrt(e * e + n * n) > distance || (retryImagery && !g.Patch.ImageryComplete);
    }

    private Task<TerrainPatch> Build(GMapProvider? provider, VehiclePose p, PatchSpec spec, double fallback, SceneRenderer.GpuPatch? current)
    {
        var cancel = _builds.Token;
        // keep what is shown while new tiles come (the near patch's own, whatever its hi-res radius), but
        // never another provider's picture
        TerrainPatch? Same(SceneRenderer.GpuPatch? g) => g != null && ReferenceEquals(g.Patch.Provider, provider) ? g.Patch : null;
        var imagery = (Same(current) ?? Same(_far))?.Drape;
        return Task.Run(() => TerrainPatch.BuildAsync(Terrain, provider, p.Lat, p.Lng, spec, fallback, cancel, imagery), cancel);
    }

    private static SceneRenderer.GpuPatch? Swap(SceneRenderer renderer, SceneRenderer.GpuPatch? current, ref Task<TerrainPatch>? build)
    {
        if (build is not { IsCompleted: true } done)
            return current;
        build = null;
        if (!done.IsCompletedSuccessfully)
        {
            Log.Warn("3D terrain: " + done.Exception?.GetBaseException().Message);
            return current;
        }

        renderer.Free(current);
        return renderer.Upload(done.Result);
    }
}
