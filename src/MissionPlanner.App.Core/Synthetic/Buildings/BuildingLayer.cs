using System.Collections.Concurrent;
using log4net;

namespace MissionPlanner.App.Core.Synthetic.Buildings;

/// <summary>
/// The buildings around the vehicle: which tiles are wanted (within <see cref="Distance"/>, nearest
/// first), their footprints from the <see cref="IBuildingSource"/>, and meshes standing on the drawn
/// terrain, built on a background task. The render thread calls <see cref="Update"/> each frame (cheap)
/// and uploads <see cref="Meshes"/> when <see cref="Version"/> changes.
/// </summary>
public sealed class BuildingLayer : IDisposable
{
    public const double DefaultDistance = 1500;
    public const double MinDistance = 300;
    public const double MaxDistance = 5000;

    /// <summary>Triangles per tile at most (a dense city centre tile has around 100 000).</summary>
    public const int MaxTrianglesPerTile = 400_000;

    private static readonly ILog Log = LogManager.GetLogger(typeof(BuildingLayer));
    private static readonly TimeSpan RetryFailedTile = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<(int X, int Y), BuildingTile> _footprints = new();
    private readonly ConcurrentDictionary<(int X, int Y), BuildingMesh> _meshes = new();
    private readonly ConcurrentDictionary<(int X, int Y), DateTime> _retryAt = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _stop = new();
    private Task? _worker;
    private Plan? _plan;
    private Plan? _planned;
    private int _version;
    private volatile bool _enabled = true;
    private double _distance = DefaultDistance;

    public BuildingLayer(IBuildingSource source) => Source = source;

    public IBuildingSource Source { get; }

    /// <summary>Show buildings (off: the meshes are dropped, nothing is fetched).</summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            Wake();
        }
    }

    /// <summary>Radius around the vehicle to show buildings in, metres.</summary>
    public double Distance
    {
        get => Volatile.Read(ref _distance);
        set
        {
            Volatile.Write(ref _distance, double.IsFinite(value) ? Math.Clamp(value, MinDistance, MaxDistance) : DefaultDistance);
            Wake();
        }
    }

    /// <summary>The meshes ready to draw, by tile.</summary>
    public IReadOnlyDictionary<(int X, int Y), BuildingMesh> Meshes => _meshes;

    /// <summary>Changes whenever <see cref="Meshes"/> does.</summary>
    public int Version => Volatile.Read(ref _version);

    /// <summary>Tiles whose footprints are loaded.</summary>
    public int LoadedTiles => _footprints.Count;

    private sealed record Plan(double Lat, double Lng, double Distance, bool Enabled, BuildingGround? Ground);

    /// <summary>
    /// Where the vehicle is and the ground buildings stand on (render thread, every frame). The
    /// <paramref name="limit"/> keeps buildings within the detailed terrain.
    /// </summary>
    public void Update(double lat, double lng, BuildingGround? ground, double limit = double.MaxValue)
    {
        var plan = new Plan(lat, lng, Math.Min(Distance, limit), Enabled, ground);
        var last = Volatile.Read(ref _planned);
        Volatile.Write(ref _plan, plan);
        if (last != null && last.Enabled == plan.Enabled && last.Distance == plan.Distance && ReferenceEquals(last.Ground?.Key, plan.Ground?.Key) &&
            new LocalFrame(last.Lat, last.Lng).ToLocal(lat, lng) is var (e, n) && e * e + n * n < 100 * 100)
            return;
        Volatile.Write(ref _planned, plan);
        _worker ??= Task.Run(Loop);
        Wake();
    }

    private void Wake()
    {
        try
        {
            if (_wake.CurrentCount == 0)
                _wake.Release();
        }
        catch (SemaphoreFullException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>Tiles at <paramref name="zoom"/> touching the circle, nearest first.</summary>
    public static List<(int X, int Y)> WantedTiles(double lat, double lng, double radius, int zoom)
    {
        var frame = new LocalFrame(lat, lng);
        var (north, west) = frame.ToGeo(-radius, radius);
        var (south, east) = frame.ToGeo(radius, -radius);
        var x0 = (int)Math.Floor(Tiles.X(west, zoom));
        var x1 = (int)Math.Floor(Tiles.X(east, zoom));
        var y0 = (int)Math.Floor(Tiles.Y(north, zoom));
        var y1 = (int)Math.Floor(Tiles.Y(south, zoom));
        var list = new List<((int, int) Key, double D)>();
        var max = 1 << zoom;
        for (var y = Math.Max(0, y0); y <= Math.Min(max - 1, y1); y++)
        {
            for (var x = x0; x <= x1; x++)
            {
                // the nearest point of the tile to the vehicle
                var tileNorth = Tiles.Lat(y, zoom);
                var tileSouth = Tiles.Lat(y + 1, zoom);
                var tileWest = Tiles.Lng(x, zoom);
                var tileEast = Tiles.Lng(x + 1, zoom);
                var (e, n) = frame.ToLocal(Math.Clamp(lat, tileSouth, tileNorth), Math.Clamp(lng, tileWest, tileEast));
                var d = Math.Sqrt(e * e + n * n);
                if (d <= radius)
                    list.Add(((((x % max) + max) % max, y), d));
            }
        }

        return list.OrderBy(t => t.D).Select(t => t.Key).ToList();
    }

    private async Task Loop()
    {
        var cancel = _stop.Token;
        while (!cancel.IsCancellationRequested)
        {
            try
            {
                await _wake.WaitAsync(TimeSpan.FromSeconds(5), cancel).ConfigureAwait(false);
                await Step(cancel).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Log.Warn("3D buildings", ex);
            }
        }
    }

    /// <summary>One round: drop what is out of range, then mesh (fetching first where needed) the nearest tiles.</summary>
    internal async Task Step(CancellationToken cancel)
    {
        var plan = Volatile.Read(ref _plan);
        if (plan == null)
            return;
        if (!plan.Enabled)
        {
            if (!_meshes.IsEmpty)
            {
                _meshes.Clear();
                Interlocked.Increment(ref _version);
            }

            return;
        }

        var zoom = Source.Zoom;
        var wanted = WantedTiles(plan.Lat, plan.Lng, plan.Distance, zoom);
        var tileSize = Tiles.MetresPerTile(plan.Lat, zoom);
        // a margin so a vehicle on a tile edge does not drop and reload it as it wobbles
        var keep = WantedTiles(plan.Lat, plan.Lng, plan.Distance + tileSize * 0.5, zoom).ToHashSet();
        foreach (var key in _meshes.Keys)
        {
            if (!keep.Contains(key) && _meshes.TryRemove(key, out _))
                Interlocked.Increment(ref _version);
        }

        // footprints are small: keep those of a wider area in memory, for coming back
        var memory = WantedTiles(plan.Lat, plan.Lng, plan.Distance * 3 + tileSize, zoom).ToHashSet();
        foreach (var key in _footprints.Keys)
        {
            if (!memory.Contains(key))
                _footprints.TryRemove(key, out _);
        }

        foreach (var key in wanted)
        {
            cancel.ThrowIfCancellationRequested();
            var current = Volatile.Read(ref _plan);
            if (current != plan && current != null && (current.Enabled != plan.Enabled || current.Distance != plan.Distance ||
                                                       !ReferenceEquals(current.Ground?.Key, plan.Ground?.Key)))
            {
                Wake();
                return; // re-plan
            }

            if (plan.Ground != null && _meshes.TryGetValue(key, out var m) && ReferenceEquals(m.GroundKey, plan.Ground.Key))
                continue;
            var fetched = false;
            if (!_footprints.TryGetValue(key, out var tile))
            {
                if (_retryAt.TryGetValue(key, out var at) && DateTime.UtcNow < at)
                    continue;
                tile = await Source.GetTileAsync(key.X, key.Y, cancel).ConfigureAwait(false);
                if (tile == null)
                {
                    _retryAt[key] = DateTime.UtcNow + RetryFailedTile;
                    continue;
                }

                _retryAt.TryRemove(key, out _);
                _footprints[key] = tile;
                fetched = true;
            }

            if (plan.Ground is { } ground)
            {
                _meshes[key] = BuildingMesher.Build(tile, ground, MaxTrianglesPerTile);
                Interlocked.Increment(ref _version);
            }

            if (fetched)
            {
                // the vehicle may have moved while waiting for the server: nearest first again
                Wake();
                return;
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _meshes.Clear();
    }
}
