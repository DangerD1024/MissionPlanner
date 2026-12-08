using GMap.NET.MapProviders;
using log4net;
using MissionPlanner.App.Core.Maps;

namespace MissionPlanner.App.Core.Synthetic;

/// <summary>
/// The sharpest imagery, around the point the camera looks at: the map provider's deepest tiles
/// (about 0.25 m a pixel, as the 2D map shows them close up) over a small square. The shader lays it
/// over the terrain patches, so it needs no mesh of its own. Its texture coordinates are linear in
/// east/north metres from <see cref="Frame"/> (Mercator's stretch over a few hundred metres is a few
/// centimetres).
/// </summary>
public sealed class DetailDrape
{
    public DetailDrape(DrapeImage image, LocalFrame frame, double half, GMapProvider? provider)
    {
        Image = image;
        Frame = frame;
        Half = half;
        Provider = provider;
        var (u0, v0) = Drape.Uv(image, frame.Lat, frame.Lng);
        var (eLat, eLng) = frame.ToGeo(half, 0);
        var (nLat, nLng) = frame.ToGeo(0, half);
        U0 = u0;
        V0 = v0;
        DuDe = (Drape.Uv(image, eLat, eLng).U - u0) / (float)half;
        DvDn = (Drape.Uv(image, nLat, nLng).V - v0) / (float)half;
    }

    public DrapeImage Image { get; }

    public LocalFrame Frame { get; }

    public double Half { get; }

    public GMapProvider? Provider { get; }

    /// <summary>Texture coordinate at the frame's origin and its change per metre east and north.</summary>
    public float U0 { get; }

    public float V0 { get; }

    public float DuDe { get; }

    public float DvDn { get; }

    /// <summary>The texture coordinate at <paramref name="east"/>/<paramref name="north"/> metres from the frame's origin.</summary>
    public (float U, float V) Uv(double east, double north) => (U0 + (float)east * DuDe, V0 + (float)north * DvDn);
}

/// <summary>
/// Keeps a <see cref="DetailDrape"/> around a moving point (the vehicle, or the replay camera's
/// target): rebuilt in the background when the point has moved <see cref="RecentreFraction"/> of the
/// half-size away, or the map provider changes; the old one stays drawn until the new one is ready
/// and lends it the pixels they share. Not thread-safe: one render thread calls <see cref="Update"/>.
/// </summary>
public sealed class DetailImagery
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(DetailImagery));

    /// <summary>±300 m: what a chase or first-person camera sees close up.</summary>
    public const double DefaultHalf = 300;

    /// <summary>12×12 tiles at most (a 3072² texture, ~50 MB with its mipmaps).</summary>
    public const int DefaultMaxTiles = 12;

    /// <summary>Deeper than this the providers mostly have no imagery.</summary>
    public const int MaxZoom = 20;

    /// <summary>Recentre after moving this fraction of the half-size (hysteresis: 120 m of 300).</summary>
    public const double RecentreFraction = 0.4;

    private const double Retry = 5;

    private Task<DetailDrape?>? _build;
    private double _retryAt;
    private (GMapProvider? Provider, int Zoom) _cap;
    private int _lastZoom;

    public double Half { get; init; } = DefaultHalf;

    public int MaxTiles { get; init; } = DefaultMaxTiles;

    /// <summary>Tests replace the tile source (encoded bytes, or null when a tile is missing).</summary>
    public Func<GMapProvider, long, long, int, CancellationToken, Task<byte[]?>>? Fetch { get; init; }

    /// <summary>The drape to draw (null until the first one is ready).</summary>
    public DetailDrape? Current { get; private set; }

    /// <summary>Whether a build is under way.</summary>
    public bool Busy => _build != null;

    /// <summary>
    /// The zoom of the detail drape at a latitude: the provider's deepest tiles (at most
    /// <see cref="MaxZoom"/>), less what keeps ±<paramref name="half"/> m within <paramref name="maxTiles"/> tiles a side.
    /// </summary>
    public static int ZoomFor(double lat, int providerMax, double half = DefaultHalf, int maxTiles = DefaultMaxTiles) =>
        Drape.Fit(new LocalFrame(lat, 0.0001), half, Math.Min(providerMax, MaxZoom), maxTiles).Zoom;

    /// <summary>Whether a drape centred on <paramref name="current"/>'s frame should move to the point.</summary>
    public static bool NeedsRecentre(DetailDrape? current, double lat, double lng, double fraction = RecentreFraction)
    {
        if (current == null)
            return true;
        var (e, n) = current.Frame.ToLocal(lat, lng);
        return Math.Sqrt(e * e + n * n) > current.Half * fraction;
    }

    /// <summary>
    /// Takes a finished build and starts the next one when needed. True when <see cref="Current"/>
    /// changed (the caller uploads it).
    /// </summary>
    public bool Update(GMapProvider? provider, double lat, double lng, double now, CancellationToken cancel)
    {
        var changed = false;
        if (_build is { IsCompleted: true } done)
        {
            _build = null;
            _retryAt = now + Retry;
            if (done.IsCompletedSuccessfully && done.Result is { } d)
            {
                Current = d;
                changed = true;
                // most of the deepest tiles missing (the provider has none there): one level up next time
                var tiles = d.Image.TilesX * d.Image.TilesY;
                if (d.Image.LoadedTiles < tiles / 2 && d.Image.Zoom > PatchSpec.Near.ImageryZoom + 1)
                {
                    _cap = (provider, d.Image.Zoom - 1);
                    Log.Info($"3D detail imagery: {d.Image.LoadedTiles}/{tiles} tiles at zoom {d.Image.Zoom}, trying {d.Image.Zoom - 1}");
                }
            }
            else if (done.Exception != null)
            {
                Log.Warn("3D detail imagery: " + done.Exception.GetBaseException().Message);
            }
            else if (done.IsCompletedSuccessfully && _lastZoom > PatchSpec.Near.ImageryZoom + 1)
            {
                // not one tile: the provider may have none this deep here
                _cap = (provider, _lastZoom - 1);
            }
        }

        if (provider == null)
        {
            if (Current != null)
            {
                Current = null;
                changed = true;
            }

            return changed;
        }

        if (_build != null)
            return changed;
        var sameProvider = ReferenceEquals(Current?.Provider, provider);
        if (!ReferenceEquals(_cap.Provider, provider))
            _cap = (provider, MaxZoom);
        var wanted = ZoomFor(lat, Math.Min(MapZoom.TileMax(provider), _cap.Zoom), Half, MaxTiles);
        var stale = Current == null
            ? now >= _retryAt
            : !sameProvider || NeedsRecentre(Current, lat, lng) ||
              (now >= _retryAt && (!Current.Image.Complete || Current.Image.Zoom > wanted));
        if (!stale)
            return changed;
        _lastZoom = wanted;

        var fallback = sameProvider ? Current!.Image : null;
        var half = Half;
        var maxTiles = MaxTiles;
        var fetch = Fetch;
        var maxZoom = Math.Min(MapZoom.TileMax(provider), _cap.Zoom);
        _build = Task.Run(async () =>
        {
            var frame = new LocalFrame(lat, lng);
            var image = await Drape.BuildAsync(provider, frame, half, Math.Min(maxZoom, MaxZoom), maxTiles, cancel, fetch, fallback)
                .ConfigureAwait(false);
            return image == null ? null : new DetailDrape(image, frame, half, provider);
        }, cancel);
        return changed;
    }

    /// <summary>Forgets the drape and any build (a new flight, or the view closed).</summary>
    public void Reset()
    {
        _build = null;
        Current = null;
        _retryAt = 0;
    }
}
