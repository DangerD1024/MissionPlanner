using System.Collections.Concurrent;
using log4net;

namespace MissionPlanner.App.Core.Synthetic.Cesium;

public enum TileContentState
{
    /// <summary>Nothing to load (structure only).</summary>
    None,
    Unloaded,
    Loading,

    /// <summary>Decoded; drawable once <see cref="TileNode.Gpu"/> is set.</summary>
    Ready,
    Failed,
}

/// <summary>A tile of a 3D Tiles tileset or of the terrain quadtree.</summary>
public sealed class TileNode
{
    public TileNode? Parent { get; internal set; }
    public List<TileNode> Children { get; } = new();
    public BoundingSphere Sphere { get; internal set; }
    public double GeometricError { get; internal set; }
    public bool RefineAdd { get; internal set; }
    public D4 Transform { get; internal set; } = D4.Identity;
    public Uri? Content { get; internal set; }
    public int Depth { get; internal set; }

    /// <summary>Terrain tiles: their quadtree key.</summary>
    public GeoTileKey? TerrainKey { get; internal set; }

    public TileContentState State { get; internal set; } = TileContentState.None;

    /// <summary>Content was an external tileset (its root is now this tile's child).</summary>
    public bool IsExternalTileset { get; internal set; }

    /// <summary>Decoded meshes waiting for (or kept after) upload.</summary>
    public List<GeoMesh>? Meshes { get; internal set; }

    /// <summary>The renderer's handle once uploaded.</summary>
    public object? Gpu { get; set; }

    public long Bytes { get; internal set; }
    public int LastUsedFrame { get; internal set; } = -1;
    public string? Error { get; internal set; }
    internal double Priority;
    internal CancellationTokenSource? LoadCancel;
    internal double RetryAt;

    public bool HasContent => State != TileContentState.None;

    /// <summary>The content is a tileset of its own (Google's tree is made of them).</summary>
    public bool IsJsonContent => Content?.AbsolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Can be drawn now (or has nothing to draw).</summary>
    public bool Drawable => State == TileContentState.None || (State == TileContentState.Ready && (Gpu != null || Meshes is { Count: 0 }));

    public override string ToString() => TerrainKey?.ToString() ?? Content?.AbsolutePath ?? "tile";
}

/// <summary>What one view needs for tile selection.</summary>
public readonly record struct TileView(SceneFrame Frame, D3 EyeScene, Frustum Frustum, double SseFactor, double MaxDistance)
{
    /// <summary>
    /// For a projection made by <see cref="SceneCamera.Projection"/>: screen-space error = geometric error ·
    /// height / (2 · distance · tan(fov / 2)); M22 of the projection is ∓1 / tan(fov / 2).
    /// </summary>
    public static double Factor(System.Numerics.Matrix4x4 projection, int heightPx) => heightPx * Math.Abs(projection.M22) / 2;
}

/// <summary>What loading a tile's content gave.</summary>
public sealed class TileLoad
{
    public List<GeoMesh>? Meshes { get; init; }

    /// <summary>New children (an external tileset's root, terrain children found available).</summary>
    public List<TileNode>? Children { get; init; }

    /// <summary>A tighter bounding volume known now (terrain tile header).</summary>
    public BoundingSphere? Sphere { get; init; }

    public bool IsExternalTileset { get; init; }
}

/// <summary>A request answered with an error status the tree cannot fix by trying again (token, quota).</summary>
public sealed class TileFatalException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>
/// Level-of-detail selection over a tree of tiles, the way CesiumJS does it: a tile whose geometric error
/// looks bigger than <see cref="MaxScreenSpaceError"/> pixels is refined into its children (REPLACE: they
/// are drawn instead once all are ready, until then the tile itself; ADD: drawn as well); tiles outside the
/// frustum or beyond the drawing distance are skipped. Loads are started for the most urgent tiles
/// (largest error on screen first) up to a limit, decoded off the render thread, and applied at the
/// start of the next selection, so the tree is only changed on the render thread.
/// </summary>
public abstract class TileTree : IDisposable
{
    protected static readonly ILog Log = LogManager.GetLogger(typeof(TileTree));
    private readonly ConcurrentQueue<Action> _completed = new();
    private readonly HashSet<TileNode> _loading = new();
    private readonly HashSet<TileNode> _loaded = new();
    private readonly CancellationTokenSource _dispose = new();
    private readonly List<TileNode> _wanted = new();
    private int _frame;

    public TileNode? Root { get; protected set; }

    public double MaxScreenSpaceError { get; set; } = 16;

    /// <summary>Loads running at once at most.</summary>
    public int MaxLoading { get; set; } = 24;

    /// <summary>Set when a request failed in a way retrying cannot fix (bad token, quota): the layer falls back.</summary>
    public TileFatalException? Fatal { get; private set; }

    /// <summary>The latest non-fatal problem (offline, a broken tile), for the status line.</summary>
    public string? LastError { get; private set; }

    /// <summary>Tiles whose content is decoded and wanted on screen but not on the GPU yet.</summary>
    public List<TileNode> UploadWanted { get; } = new();

    /// <summary>Tiles holding content (for the cache budget).</summary>
    public IReadOnlyCollection<TileNode> Loaded => _loaded;

    /// <summary>Seconds on a steady clock (tests move it).</summary>
    public Func<double> Clock { get; set; } = () => Environment.TickCount64 / 1000.0;

    protected CancellationToken Disposing => _dispose.Token;

    protected abstract Task<TileLoad> LoadContentAsync(TileNode tile, CancellationToken cancel);

    /// <summary>Applies finished loads, then picks the tiles to draw for a view and starts the loads it needs.</summary>
    public List<TileNode> Select(in TileView view)
    {
        _frame++;
        while (_completed.TryDequeue(out var apply))
            apply();
        _wanted.Clear();
        UploadWanted.Clear();
        var draw = new List<TileNode>();
        if (Root != null)
            Visit(Root, view, draw);
        StartLoads();
        CancelStale();
        return draw;
    }

    /// <summary>Loads are running or waiting to be applied, or decoded tiles wait for the GPU: draw again soon.</summary>
    public bool Busy => _loading.Count > 0 || !_completed.IsEmpty || UploadWanted.Count > 0;

    /// <summary>The frame number of the latest selection.</summary>
    public int Frame => _frame;

    private double Sse(TileNode t, in TileView v, out double distance)
    {
        var c = v.Frame.ToScene(t.Sphere.Centre);
        distance = Math.Max((c - v.EyeScene).Length - t.Sphere.Radius, 0.5);
        return t.GeometricError * v.SseFactor / distance;
    }

    private bool Visible(TileNode t, in TileView v)
    {
        var c = v.Frame.ToScene(t.Sphere.Centre);
        if ((c - v.EyeScene).Length - t.Sphere.Radius > v.MaxDistance)
            return false;
        return v.Frustum.Intersects(new System.Numerics.Vector3((float)c.X, (float)c.Y, (float)c.Z), (float)t.Sphere.Radius);
    }

    /// <summary>True when the subtree drew everything it should (nothing missing for its parent to cover).</summary>
    private bool Visit(TileNode t, in TileView v, List<TileNode> draw)
    {
        t.LastUsedFrame = _frame;
        if (!Visible(t, v))
            return true;
        var sse = Sse(t, v, out _);
        t.Priority = sse;
        if (t.IsJsonContent && !t.IsExternalTileset)
        {
            // an external tileset: its root becomes this tile's child once loaded
            Want(t);
            return false;
        }

        // REPLACE: a child that can never load (404, broken data) would leave a hole, so the tile itself stays
        // the finest there (ADD: a broken child just adds nothing)
        var refine = t.Children.Count > 0 && (sse > MaxScreenSpaceError || t.IsExternalTileset) &&
                     (t.RefineAdd || !t.HasContent || t.IsExternalTileset || !t.Children.Any(IsBroken));
        if (!refine)
            return Ready(t, draw);

        if (t.RefineAdd)
        {
            var own = Ready(t, draw);
            var all = true;
            foreach (var c in t.Children)
                all &= Visit(c, v, draw);
            return own && all;
        }

        var mark = draw.Count;
        var complete = true;
        foreach (var c in t.Children)
            complete &= Visit(c, v, draw);
        if (complete)
            return true;
        if (t.HasContent && !t.IsExternalTileset)
        {
            if (t.Drawable)
            {
                // children not all there yet: the tile itself instead of a patchwork
                draw.RemoveRange(mark, draw.Count - mark);
                draw.Add(t);
                return true;
            }

            // loaded but never drawn yet (it was refined straight away): onto the GPU, so it can stand in
            // for its children until they are all there, instead of a hole down to a drawable ancestor
            if (t.State == TileContentState.Ready)
                UploadWanted.Add(t);
            else
                Want(t);
        }

        return false;
    }

    /// <summary>Failed for good (missing, broken): retrying will not help.</summary>
    private static bool IsBroken(TileNode t) => t.State == TileContentState.Failed && t.RetryAt <= 0;

    private bool Ready(TileNode t, List<TileNode> draw)
    {
        if (!t.HasContent || t.IsExternalTileset || IsBroken(t))
            return true;
        if (t.Drawable)
        {
            if (t.Meshes is { Count: > 0 })
                draw.Add(t);
            return true;
        }

        if (t.State == TileContentState.Ready)
            UploadWanted.Add(t);
        else
            Want(t);
        return false;
    }

    private void Want(TileNode t)
    {
        if (t.State is TileContentState.Unloaded || (t.State == TileContentState.Failed && t.RetryAt > 0 && Clock() >= t.RetryAt))
            _wanted.Add(t);
    }

    private void StartLoads()
    {
        var free = MaxLoading - _loading.Count;
        if (free <= 0 || _wanted.Count == 0)
            return;
        foreach (var t in _wanted.Distinct().OrderByDescending(t => t.Priority).Take(free))
            Start(t);
    }

    private void Start(TileNode t)
    {
        t.State = TileContentState.Loading;
        t.Error = null;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_dispose.Token);
        t.LoadCancel = cts;
        _loading.Add(t);
        _ = Task.Run(async () =>
        {
            TileLoad? result = null;
            Exception? error = null;
            try
            {
                result = await LoadContentAsync(t, cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                error = ex;
            }

            _completed.Enqueue(() => Finish(t, cts, result, error));
        });
    }

    private void Finish(TileNode t, CancellationTokenSource cts, TileLoad? result, Exception? error)
    {
        _loading.Remove(t);
        cts.Dispose();
        if (!ReferenceEquals(t.LoadCancel, cts))
            return;
        t.LoadCancel = null;
        if (error is OperationCanceledException || (error == null && result == null))
        {
            t.State = TileContentState.Unloaded;
            return;
        }

        if (error != null)
        {
            t.State = TileContentState.Failed;
            t.Error = Secrets.Redact(error.GetBaseException().Message);
            if (error is TileFatalException fatal)
            {
                Fatal = fatal;
            }
            else
            {
                LastError = t.Error;
                // offline or a server hiccup: try again later; a broken tile (404, bad data): never
                t.RetryAt = error is HttpRequestException or TimeoutException or IOException ? Clock() + 10 : 0;
            }

            Log.Debug("3D tile " + t + ": " + t.Error);
            return;
        }

        LastError = null;
        if (result!.Sphere is { } s)
            t.Sphere = s;
        if (result.Children is { Count: > 0 } kids)
        {
            foreach (var k in kids)
            {
                k.Parent = t;
                k.Depth = t.Depth + 1;
                t.Children.Add(k);
            }
        }

        t.IsExternalTileset = result.IsExternalTileset;
        t.Meshes = result.Meshes ?? new List<GeoMesh>();
        t.Bytes = t.Meshes.Sum(m => m.Bytes);
        t.State = TileContentState.Ready;
        if (t.Meshes.Count > 0)
            _loaded.Add(t);
    }

    /// <summary>Stops loads no view has wanted for a while (the camera moved on).</summary>
    private void CancelStale()
    {
        foreach (var t in _loading)
        {
            if (_frame - t.LastUsedFrame > 30)
                t.LoadCancel?.Cancel();
        }
    }

    /// <summary>Drops a tile's content (cache eviction); the caller frees its GPU side first.</summary>
    public void Unload(TileNode t)
    {
        t.Meshes = null;
        t.Gpu = null;
        t.Bytes = 0;
        t.State = TileContentState.Unloaded;
        _loaded.Remove(t);
    }



    public virtual void Dispose()
    {
        _dispose.Cancel();
        _dispose.Dispose();
    }

    /// <summary>A decoded tile no longer needs its CPU copy once on the GPU (keeps the vertex count for stats).</summary>
    public static void ReleaseCpu(TileNode t)
    {
        if (t.Meshes == null)
            return;
        foreach (var m in t.Meshes)
            m.Textures.Clear();
    }
}
