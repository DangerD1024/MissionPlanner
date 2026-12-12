using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using GMap.NET;
using GMap.NET.MapProviders;
using MissionPlanner.App.Core.Maps;

namespace MissionPlanner.App.Controls;

/// <summary>Screen geometry of the current map view, handed to layers while they draw.</summary>
public sealed class MapViewport
{
    internal MapViewport(PureProjection projection, int zoom, double originX, double originY, Size size)
    {
        Projection = projection;
        Zoom = zoom;
        OriginX = originX;
        OriginY = originY;
        Size = size;
    }

    public PureProjection Projection { get; }

    public int Zoom { get; }

    public double OriginX { get; }

    public double OriginY { get; }

    public Size Size { get; }

    public Point ToScreen(double lat, double lng)
    {
        var p = Projection.FromLatLngToPixel(lat, lng, Zoom);
        return new Point(p.X - OriginX, p.Y - OriginY);
    }

    public Point ToScreen(PointLatLng p) => ToScreen(p.Lat, p.Lng);

    public PointLatLng ToLatLng(Point screen) =>
        Projection.FromPixelToLatLng((long)Math.Round(screen.X + OriginX), (long)Math.Round(screen.Y + OriginY), Zoom);

    /// <summary>Metres per screen pixel at a latitude.</summary>
    public double MetersPerPixel(double lat) => Projection.GetGroundResolution(Zoom, lat);
}

/// <summary>Something drawn over the tiles. Layers run on the UI thread only.</summary>
public abstract class MapLayer
{
    public bool IsVisible { get; set; } = true;

    public abstract void Render(DrawingContext ctx, MapViewport vp);

    /// <summary>The draggable item under a point, if any.</summary>
    public virtual object? HitTest(Point screen, MapViewport vp) => null;
}

public sealed class MapPointerEventArgs(PointLatLng position, Point screen, object? hit, KeyModifiers modifiers) : EventArgs
{
    public PointLatLng Position { get; } = position;

    public Point Screen { get; } = screen;

    /// <summary>The layer item under the pointer, if any.</summary>
    public object? Hit { get; } = hit;

    public KeyModifiers Modifiers { get; } = modifiers;
}

public sealed class MapDragEventArgs(object item, PointLatLng position) : EventArgs
{
    public object Item { get; } = item;

    public PointLatLng Position { get; } = position;
}

/// <summary>
/// Slippy map over GMap.NET.Core providers and Mission Planner's tile cache, with drawable layers.
/// Tiles download and decode off the UI thread; everything else (layers included) is drawn and
/// changed on the UI thread only, so overlays can never race the renderer.
/// </summary>
public sealed class MapView : Control
{
    public static readonly StyledProperty<GMapProvider?> ProviderProperty =
        AvaloniaProperty.Register<MapView, GMapProvider?>(nameof(Provider));

    public static readonly StyledProperty<double> CenterLatProperty =
        AvaloniaProperty.Register<MapView, double>(nameof(CenterLat), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<double> CenterLngProperty =
        AvaloniaProperty.Register<MapView, double>(nameof(CenterLng), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<int> ZoomProperty =
        AvaloniaProperty.Register<MapView, int>(nameof(Zoom), 15, defaultBindingMode: BindingMode.TwoWay);

    private const int MaxCachedTiles = 500;
    private const double ClickSlop = 4;

    private static readonly IBrush Background = new SolidColorBrush(Color.Parse("#1b1f24"));

    /// <summary>Waits before re-requesting an incomplete tile; after the last one it stays as it is.</summary>
    private static readonly TimeSpan[] RetryDelays =
        [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(60)];

    private readonly Dictionary<TileKey, TileEntry> _tiles = new();
    private CancellationTokenSource _loads = new();

    // enlarged tiles past the imagery's deepest level, resampled and sharpened once off the UI thread
    private const int MaxEnhancedTiles = 300;
    private static readonly SemaphoreSlim EnhanceSlots = new(Math.Max(1, Environment.ProcessorCount / 2));
    private readonly Dictionary<EnhancedKey, EnhancedEntry> _enhanced = new();
    private static int _enhanceFailureLogged;
    // while the map is dragged, pinched or zoom-animated only one part is sharpened at a time (the rest show the
    // screen's stretch until then), so the work and its memory traffic do not slow the frames down
    private int _enhancing;
    private bool _enhanceDeferred;

    // MP_TILE_DEBUG=1: each enlarged tile says which source tile and part it shows, and how (E sharpened, F stretch)
    private static readonly bool TileDebug = Environment.GetEnvironmentVariable("MP_TILE_DEBUG") == "1";
    private List<(Rect Dest, string Text)>? _debugLabels;

    private static void DebugLabel(DrawingContext ctx, Rect dest, string text)
    {
        var ft = new FormattedText(text, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            Typeface.Default, 11, Brushes.Yellow);
        ctx.DrawRectangle(Brushes.Black, null, new Rect(dest.X + 2, dest.Y + 2, ft.Width + 4, ft.Height + 2));
        ctx.DrawText(ft, new Point(dest.X + 4, dest.Y + 3));
        ctx.DrawRectangle(null, new Pen(Brushes.Yellow, 1), dest);
    }
    private long _frame;

    private Point? _pressAt;
    private Point _lastPress = new(double.NaN, double.NaN);
    private bool _panning;
    private object? _dragItem;
    private GPoint _dragCenterPx;
    private MapViewport? _lastViewport;

    // two-finger pinch on a touch screen: the fingers down, and the spread and zoom when it began
    private readonly Dictionary<long, Point> _touches = new();
    private bool _pinching;
    private Point _pinchLastMid;

    // smooth zoom: the drawn map scaled about an anchor between whole zoom levels (a pinch in progress, or the
    // animation after a zoom step), eased back to 1
    private const double ZoomAnimationMs = 200;
    private double _visualScale = 1;
    private Point _scaleAnchor;
    private double _animFrom = 1;
    private DateTime _animStart;
    private bool _animating;
    private bool _zoomFromGesture;
    private Point? _nextZoomAnchor;
    private double _pinchStartSpread;
    private int _pinchStartZoom;

    public static readonly StyledProperty<bool> ShowLoadIndicatorProperty =
        AvaloniaProperty.Register<MapView, bool>(nameof(ShowLoadIndicator), true);

    public static readonly StyledProperty<Thickness> LoadIndicatorMarginProperty =
        AvaloniaProperty.Register<MapView, Thickness>(nameof(LoadIndicatorMargin), new Thickness(0, 0, 10, 10));

    // the loading badge: requests out (ring prefetch not counted), tiles in view that failed, the last error
    private readonly TileLoadIndicator _indicator;
    private int _pendingLoads;
    private int _failedInView;
    private string? _newError;
    private bool _activitySyncPosted;

    // tiles one ring outside the view, fetched at a low priority once the view itself has loaded (panning finds them ready)
    private const double RingPriority = 50;

    static MapView()
    {
        AffectsRender<MapView>(ProviderProperty, CenterLatProperty, CenterLngProperty, ZoomProperty);
        ClipToBoundsProperty.OverrideDefaultValue<MapView>(true);
        FocusableProperty.OverrideDefaultValue<MapView>(true);
    }

    public MapView()
    {
        Layers.CollectionChanged += (_, _) => InvalidateVisual();
        _indicator = new TileLoadIndicator
        {
            Activity = TileActivity,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom,
            Margin = LoadIndicatorMargin,
        };
        VisualChildren.Add(_indicator);
        LogicalChildren.Add(_indicator);
    }

    /// <summary>What this map is fetching (the badge in its corner shows it).</summary>
    public TileLoadActivity TileActivity { get; } = new();

    /// <summary>False when the view shows <see cref="TileActivity"/> itself (a map that is turned would turn its badge).</summary>
    public bool ShowLoadIndicator
    {
        get => GetValue(ShowLoadIndicatorProperty);
        set => SetValue(ShowLoadIndicatorProperty, value);
    }

    /// <summary>Where the badge sits in the bottom-right corner (raise it above the view's own overlays there).</summary>
    public Thickness LoadIndicatorMargin
    {
        get => GetValue(LoadIndicatorMarginProperty);
        set => SetValue(LoadIndicatorMarginProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _indicator.Measure(availableSize);
        // the map takes whatever room it is given; the badge does not size it
        return default;
    }

    public GMapProvider? Provider
    {
        get => GetValue(ProviderProperty);
        set => SetValue(ProviderProperty, value);
    }

    public double CenterLat
    {
        get => GetValue(CenterLatProperty);
        set => SetValue(CenterLatProperty, value);
    }

    public double CenterLng
    {
        get => GetValue(CenterLngProperty);
        set => SetValue(CenterLngProperty, value);
    }

    public int Zoom
    {
        get => GetValue(ZoomProperty);
        set => SetValue(ZoomProperty, value);
    }

    public AvaloniaList<MapLayer> Layers { get; } = new();

    /// <summary>Left click without dragging.</summary>
    public event EventHandler<MapPointerEventArgs>? MapClick;

    public event EventHandler<MapPointerEventArgs>? MapDoubleClick;

    /// <summary>Right click; the view decides what menu to show.</summary>
    public event EventHandler<MapPointerEventArgs>? MapContextRequested;

    /// <summary>Pointer position over the map, for coordinate readouts.</summary>
    public event EventHandler<PointLatLng>? PointerPositionChanged;

    public event EventHandler<MapDragEventArgs>? ItemDragged;

    public event EventHandler<MapDragEventArgs>? ItemDragCompleted;

    /// <summary>Raised when the user pans by hand, so auto-follow can step aside.</summary>
    public event EventHandler? UserPanned;

    public MapViewport? Viewport => _lastViewport;

    public void CenterOn(double lat, double lng)
    {
        SetCurrentValue(CenterLatProperty, Math.Clamp(lat, -85.05, 85.05));
        SetCurrentValue(CenterLngProperty, lng);
    }

    /// <summary>Centres and zooms so all points fit.</summary>
    public void ZoomToFit(IReadOnlyList<PointLatLng> points, int maxZoom = 18)
    {
        var provider = Provider;
        if (provider == null || points.Count == 0 || Bounds.Width < 10)
            return;
        if (points.Count == 1)
        {
            CenterOn(points[0].Lat, points[0].Lng);
            return;
        }

        var minLat = points.Min(p => p.Lat);
        var maxLat = points.Max(p => p.Lat);
        var minLng = points.Min(p => p.Lng);
        var maxLng = points.Max(p => p.Lng);
        var zoom = Math.Min(maxZoom, MapZoom.MaxFor(provider));
        for (; zoom > 2; zoom--)
        {
            var a = provider.Projection.FromLatLngToPixel(maxLat, minLng, zoom);
            var b = provider.Projection.FromLatLngToPixel(minLat, maxLng, zoom);
            if (b.X - a.X < Bounds.Width * 0.85 && b.Y - a.Y < Bounds.Height * 0.85)
                break;
        }

        SetCurrentValue(ZoomProperty, zoom);
        CenterOn((minLat + maxLat) / 2, (minLng + maxLng) / 2);
    }

    public override void Render(DrawingContext context)
    {
        var size = Bounds.Size;
        context.FillRectangle(Background, new Rect(size));

        var provider = Provider;
        if (provider == null || size.Width <= 0 || size.Height <= 0)
            return;

        var proj = provider.Projection;
        var zoom = Zoom;
        var tw = (double)proj.TileSize.Width;
        var th = (double)proj.TileSize.Height;
        var maxTile = proj.GetTileMatrixMaxXY(zoom);

        // whole-pixel origin: fractional tile positions leave hairline seams between tiles
        var center = proj.FromLatLngToPixel(CenterLat, CenterLng, zoom);
        var originX = Math.Floor(center.X - size.Width / 2);
        var originY = Math.Floor(center.Y - size.Height / 2);
        var vp = new MapViewport(proj, zoom, originX, originY, size);
        _lastViewport = vp;

        // while scaled (smooth zoom) the area shown is the screen seen through the inverse scale about the anchor
        var s = _visualScale;
        var visLeft = _scaleAnchor.X - _scaleAnchor.X / s;
        var visTop = _scaleAnchor.Y - _scaleAnchor.Y / s;
        var visRight = visLeft + size.Width / s;
        var visBottom = visTop + size.Height / s;
        using var scaled = s != 1
            ? context.PushTransform(Matrix.CreateTranslation(-_scaleAnchor.X, -_scaleAnchor.Y) * Matrix.CreateScale(s, s) *
                                    Matrix.CreateTranslation(_scaleAnchor.X, _scaleAnchor.Y))
            : default(DrawingContext.PushedState?);

        var minTx = (long)Math.Floor((originX + visLeft) / tw);
        var maxTx = (long)Math.Floor((originX + visRight) / tw);
        var minTy = Math.Max(0, (long)Math.Floor((originY + visTop) / th));
        var maxTy = Math.Min(maxTile.Height, (long)Math.Floor((originY + visBottom) / th));

        // past the provider's deepest level, each tile is a part of a deeper-level tile, enlarged
        var tileZoom = Math.Min(zoom, MapZoom.TileMax(provider));
        var shift = zoom - tileZoom;
        var parts = 1L << shift;

        _frame++;
        // tiles are requested from the middle of what is shown outwards, each at its distance from the middle (in
        // tiles) as its download priority, so the middle loads first however many are waiting
        var midX = (originX + (visLeft + visRight) / 2) / tw;
        var midY = (originY + (visTop + visBottom) / 2) / th;
        _order.Clear();
        for (var ty = minTy; ty <= maxTy; ty++)
        {
            for (var tx = minTx; tx <= maxTx; tx++)
                _order.Add((tx, ty, Math.Sqrt((tx + 0.5 - midX) * (tx + 0.5 - midX) + (ty + 0.5 - midY) * (ty + 0.5 - midY))));
        }

        _order.Sort((a, b) => a.Distance.CompareTo(b.Distance));
        var viewLoading = false;
        var failedInView = 0;
        foreach (var (tx, ty, distance) in _order)
        {
            // wrap around the antimeridian
            var wx = Mod(tx, maxTile.Width + 1);
            var entry = GetOrRequest(provider, new TileKey(provider.DbId, tileZoom, wx >> shift, ty >> shift), distance);
            viewLoading |= entry.Loading;
            // each failed tile once (past the deepest level several display tiles share one)
            if (!entry.Loading && !entry.Complete && entry.Attempts > 0 && entry.FailCountedFrame != _frame)
            {
                entry.FailCountedFrame = _frame;
                failedInView++;
            }
            // a half-pixel overlap hides seams left by display scaling
            var dest = new Rect(tx * tw - originX, ty * th - originY, tw + 0.5, th + 0.5);
            if (entry.Layers.Length == 0)
            {
                // not loaded yet: what is cached instead of a blank square — a lower level enlarged (after
                // zooming in), with the tiles of the deeper levels just seen shrunk over it (after zooming out)
                DrawFromLowerLevel(context, provider, zoom, tileZoom - 1, wx, ty, dest);
                if (shift == 0)
                    DrawFromHigherLevels(context, provider, zoom, wx, ty, dest);
                continue;
            }

            if (shift == 0)
            {
                foreach (var layer in entry.Layers)
                    context.DrawImage(layer, dest);
                continue;
            }

            var parent = new TileKey(provider.DbId, tileZoom, wx >> shift, ty >> shift);
            var sharpLayers = Enhanced(provider, parent, entry, shift, Mod(wx, parts), Mod(ty, parts), distance);
            if (TileDebug)
                (_debugLabels ??= new()).Add((dest, $"P{parent.X % 1000},{parent.Y % 1000} s{Mod(wx, parts)},{Mod(ty, parts)} {(sharpLayers != null ? "E" : "F")}"));
            if (sharpLayers is { } sharp)
            {
                // the whole bitmap, given in its pixels (Avalonia reads the source rectangle as pixels)
                foreach (var layer in sharp)
                    context.DrawImage(layer, new Rect(0, 0, layer.PixelSize.Width, layer.PixelSize.Height), dest);
                continue;
            }

            // until the sharpened copy is ready: the screen's own smooth stretch
            using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.HighQuality }))
            {
                foreach (var layer in entry.Layers)
                {
                    // the source rectangle is in the bitmap's pixels, not its DIP size (a tile that says 72 dpi)
                    var pw = (double)layer.PixelSize.Width / parts;
                    var ph = (double)layer.PixelSize.Height / parts;
                    var source = new Rect(Mod(wx, parts) * pw, Mod(ty, parts) * ph, pw, ph);
                    context.DrawImage(layer, source, dest);
                }
            }
        }

        // once the view has all it can get, the ring just outside it, so a pan finds those tiles ready
        if (!viewLoading && shift == 0 && s == 1 && !_pinching)
        {
            for (var ty = Math.Max(0, minTy - 1); ty <= Math.Min(maxTile.Height, maxTy + 1); ty++)
            {
                for (var tx = minTx - 1; tx <= maxTx + 1; tx++)
                {
                    if (tx >= minTx && tx <= maxTx && ty >= minTy && ty <= maxTy)
                        continue;
                    var distance = Math.Sqrt((tx + 0.5 - midX) * (tx + 0.5 - midX) + (ty + 0.5 - midY) * (ty + 0.5 - midY));
                    GetOrRequest(provider, new TileKey(provider.DbId, tileZoom, Mod(tx, maxTile.Width + 1), ty), RingPriority + distance,
                        background: true);
                }
            }
        }

        if (_debugLabels != null)
        {
            foreach (var (r, text) in _debugLabels)
                DebugLabel(context, r, text);
            _debugLabels.Clear();
        }

        foreach (var layer in Layers)
        {
            if (layer.IsVisible)
                layer.Render(context, vp);
        }

        CancelStaleLoads();
        if (failedInView != _failedInView)
        {
            _failedInView = failedInView;
            ScheduleActivitySync();
        }

        Evict();
    }

    private readonly List<(long X, long Y, double Distance)> _order = new();

    /// <summary>
    /// Downloads still queued for tiles this frame did not draw (panned or zoomed away) are dropped, so the tiles now
    /// in view do not wait behind them. One already downloading finishes (and lands in the disk cache).
    /// </summary>
    private void CancelStaleLoads()
    {
        foreach (var entry in _tiles.Values)
        {
            if (entry.Loading && entry.LastUsed != _frame && entry.Cancel is { IsCancellationRequested: false } cts)
                cts.Cancel();
        }
    }

    /// <summary>Hands the counts to <see cref="TileActivity"/> once things settle (never while drawing).</summary>
    private void ScheduleActivitySync()
    {
        if (_activitySyncPosted)
            return;
        _activitySyncPosted = true;
        Dispatcher.UIThread.Post(() =>
        {
            _activitySyncPosted = false;
            var error = _newError;
            _newError = null;
            TileActivity.Report(_pendingLoads, _failedInView, error);
            if (TileActivity.NextExpiry() is { } expiry)
                DispatcherTimer.RunOnce(TileActivity.Update, expiry + TimeSpan.FromMilliseconds(50));
        }, DispatcherPriority.Background);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == ShowLoadIndicatorProperty)
            _indicator.IsVisible = ShowLoadIndicator;
        else if (change.Property == LoadIndicatorMarginProperty)
            _indicator.Margin = LoadIndicatorMargin;
        else if (change.Property == IsVisibleProperty && !IsVisible)
            CancelPendingLoads(); // hidden (DATA showing only 3D): its queued downloads are not wanted now

        if (change.Property == ProviderProperty && Provider is { } selected)
        {
            // start the provider's version/metadata lookup before the first tiles are requested
            Task.Run(() => MapTiles.PrepareProvider(selected));
        }

        if (change.Property == ZoomProperty && !_zoomFromGesture && change.OldValue is int oldZoom && change.NewValue is int newZoom &&
            ClampZoom(newZoom) == newZoom)
        {
            // a step from the buttons, the wheel or the view model: ease into it (about the cursor for the wheel)
            AnimateZoomStep(newZoom - oldZoom, _nextZoomAnchor ?? new Point(Bounds.Width / 2, Bounds.Height / 2));
        }

        _nextZoomAnchor = null;

        if (change.Property == ZoomProperty || change.Property == ProviderProperty)
        {
            // downloads queued for the old view are no longer wanted
            CancelPendingLoads();
            var clamped = ClampZoom(Zoom);
            if (clamped != Zoom)
                SetCurrentValue(ZoomProperty, clamped);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var provider = Provider;
        var vp = _lastViewport;
        if (provider == null || vp == null)
            return;

        var point = e.GetCurrentPoint(this);
        var pos = point.Position;

        if (e.Pointer.Type == PointerType.Touch)
        {
            _touches[e.Pointer.Id] = pos;
            if (_touches.Count >= 2)
            {
                // a second finger: stop panning or dragging and zoom with the spread instead
                StartPinch();
                e.Pointer.Capture(this);
                e.Handled = true;
                return;
            }
        }

        if (point.Properties.IsRightButtonPressed)
        {
            MapContextRequested?.Invoke(this, new MapPointerEventArgs(vp.ToLatLng(pos), pos, HitTestLayers(pos, vp), e.KeyModifiers));
            e.Handled = true;
            return;
        }

        if (!point.Properties.IsLeftButtonPressed)
            return;

        // a quick second click elsewhere is a new click, not a double-click
        var nearLast = Math.Abs(pos.X - _lastPress.X) + Math.Abs(pos.Y - _lastPress.Y) <= ClickSlop * 2;
        _lastPress = pos;
        if (e.ClickCount == 2 && nearLast)
        {
            MapDoubleClick?.Invoke(this, new MapPointerEventArgs(vp.ToLatLng(pos), pos, HitTestLayers(pos, vp), e.KeyModifiers));
            e.Handled = true;
            return;
        }

        _pressAt = pos;
        _panning = false;
        _dragItem = HitTestLayers(pos, vp);
        _dragCenterPx = provider.Projection.FromLatLngToPixel(CenterLat, CenterLng, Zoom);
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var provider = Provider;
        var vp = _lastViewport;
        if (provider == null || vp == null)
            return;

        var pos = e.GetPosition(this);
        if (e.Pointer.Type == PointerType.Touch && _touches.ContainsKey(e.Pointer.Id))
        {
            _touches[e.Pointer.Id] = pos;
            if (_pinching)
            {
                Pinch();
                e.Handled = true;
                return;
            }
        }

        PointerPositionChanged?.Invoke(this, vp.ToLatLng(pos));

        if (_pressAt is not { } start)
            return;

        var delta = pos - start;
        if (!_panning && Math.Abs(delta.X) + Math.Abs(delta.Y) < ClickSlop)
            return;
        _panning = true;

        if (_dragItem != null)
        {
            ItemDragged?.Invoke(this, new MapDragEventArgs(_dragItem, vp.ToLatLng(pos)));
            InvalidateVisual();
        }
        else
        {
            var px = new GPoint(_dragCenterPx.X - (long)Math.Round(delta.X), _dragCenterPx.Y - (long)Math.Round(delta.Y));
            SetCenter(provider.Projection.FromPixelToLatLng(px, Zoom));
            UserPanned?.Invoke(this, EventArgs.Empty);
        }

        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.Pointer.Type == PointerType.Touch && _touches.Remove(e.Pointer.Id) && _pinching)
        {
            // the pinch ends with its fingers; a finger left down neither pans nor clicks
            if (_touches.Count < 2)
                EndPinch();
            e.Pointer.Capture(null);
            e.Handled = true;
            return;
        }

        if (_pressAt == null)
            return;

        var vp = _lastViewport;
        var pos = e.GetPosition(this);
        if (vp != null)
        {
            if (!_panning)
                MapClick?.Invoke(this, new MapPointerEventArgs(vp.ToLatLng(pos), pos, _dragItem, e.KeyModifiers));
            else if (_dragItem != null)
                ItemDragCompleted?.Invoke(this, new MapDragEventArgs(_dragItem, vp.ToLatLng(pos)));
        }

        _pressAt = null;
        _dragItem = null;
        _panning = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        // a touch cancelled by the system (a gesture, the app going to the background)
        if (_touches.Remove(e.Pointer.Id) && _touches.Count < 2 && _pinching)
            EndPinch();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var provider = Provider;
        if (provider == null || e.Delta.Y == 0)
            return;

        var at = e.GetPosition(this);
        _nextZoomAnchor = at;
        if (ZoomAbout(at, Zoom + Math.Sign(e.Delta.Y)))
            e.Handled = true;
        _nextZoomAnchor = null;
    }

    /// <summary>Changes the zoom keeping the map point under <paramref name="at"/> where it is.</summary>
    private bool ZoomAbout(Point at, int zoom)
    {
        var provider = Provider;
        if (provider == null)
            return false;
        var oldZoom = Zoom;
        var newZoom = ClampZoom(zoom);
        if (newZoom == oldZoom)
            return false;

        // keep the point under the cursor fixed while zooming
        var proj = provider.Projection;
        var offset = at - new Point(Bounds.Width / 2, Bounds.Height / 2);
        var centerPx = proj.FromLatLngToPixel(CenterLat, CenterLng, oldZoom);
        var cursor = proj.FromPixelToLatLng(new GPoint(centerPx.X + (long)offset.X, centerPx.Y + (long)offset.Y), oldZoom);
        var cursorPx = proj.FromLatLngToPixel(cursor, newZoom);
        var newCenter = proj.FromPixelToLatLng(new GPoint(cursorPx.X - (long)offset.X, cursorPx.Y - (long)offset.Y), newZoom);

        SetCurrentValue(ZoomProperty, newZoom);
        SetCenter(newCenter);
        return true;
    }

    private (Point Mid, double Spread) TouchSpread()
    {
        var pts = _touches.Values.Take(2).ToArray();
        var mid = new Point((pts[0].X + pts[1].X) / 2, (pts[0].Y + pts[1].Y) / 2);
        var d = pts[0] - pts[1];
        return (mid, Math.Sqrt(d.X * d.X + d.Y * d.Y));
    }

    private void StartPinch()
    {
        _pinching = true;
        _pressAt = null;
        _dragItem = null;
        _panning = false;
        var (mid, spread) = TouchSpread();
        _pinchStartSpread = Math.Max(1, spread) / _visualScale;
        _pinchStartZoom = Zoom;
        _pinchLastMid = mid;
        _animating = false;
    }

    /// <summary>
    /// The map follows the fingers: the zoom changes continuously (one level for each doubling of the distance
    /// between them), shown by scaling the drawn map between whole levels, and moving both fingers pans it.
    /// </summary>
    private void Pinch()
    {
        if (_touches.Count < 2 || Provider is not { } provider)
            return;
        var (mid, spread) = TouchSpread();

        // pan by the fingers' middle point, in the map's own pixels at the current scale
        var move = mid - _pinchLastMid;
        _pinchLastMid = mid;
        if (move.X != 0 || move.Y != 0)
        {
            var c = provider.Projection.FromLatLngToPixel(CenterLat, CenterLng, Zoom);
            SetCenter(provider.Projection.FromPixelToLatLng(
                new GPoint(c.X - (long)Math.Round(move.X / _visualScale), c.Y - (long)Math.Round(move.Y / _visualScale)), Zoom));
        }

        var wanted = _pinchStartZoom + Math.Log2(Math.Max(1, spread) / _pinchStartSpread);
        var level = ClampZoom((int)Math.Round(wanted));
        if (level != Zoom)
        {
            _zoomFromGesture = true;
            try
            {
                ZoomAbout(mid, level);
            }
            finally
            {
                _zoomFromGesture = false;
            }
        }

        // what is left between whole levels is drawn as a scale (limited past the deepest / widest level)
        _visualScale = Math.Clamp(Math.Pow(2, wanted - level), 0.5, 2);
        _scaleAnchor = mid;
        InvalidateVisual();
        UserPanned?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The pinch ended: settle on the nearest whole level.</summary>
    private void EndPinch()
    {
        _pinching = false;
        if (_visualScale == 1 || TopLevel.GetTopLevel(this) is not { } top)
            return;
        var levels = (int)Math.Round(Math.Log2(_visualScale));
        if (levels != 0 && ClampZoom(Zoom + levels) != Zoom)
        {
            _zoomFromGesture = true;
            try
            {
                ZoomAbout(_scaleAnchor, Zoom + levels);
            }
            finally
            {
                _zoomFromGesture = false;
            }

            _visualScale *= Math.Pow(2, -levels);
        }

        _animFrom = _visualScale;
        _animStart = DateTime.UtcNow;
        if (!_animating)
        {
            _animating = true;
            top.RequestAnimationFrame(AnimationFrame);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        MapTiles.AccessModeChanged += OnAccessModeChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        MapTiles.AccessModeChanged -= OnAccessModeChanged;
        DropTiles();
    }

    /// <summary>Map settings switched between server and cache: fetch the tiles again (a missing one may now load).</summary>
    private void OnAccessModeChanged() => Dispatcher.UIThread.Post(ReloadTiles);

    /// <summary>Forgets the tiles shown so far and fetches them again (the provider's imagery changed).</summary>
    public void ReloadTiles()
    {
        DropTiles();
        InvalidateVisual();
    }

    private void DropTiles()
    {
        CancelPendingLoads();
        foreach (var entry in _tiles.Values)
            entry.DisposeLayers();
        _tiles.Clear();
    }

    private object? HitTestLayers(Point pos, MapViewport vp)
    {
        // topmost layer first
        for (var i = Layers.Count - 1; i >= 0; i--)
        {
            if (Layers[i].IsVisible && Layers[i].HitTest(pos, vp) is { } hit)
                return hit;
        }

        return null;
    }

    private void SetCenter(PointLatLng p)
    {
        SetCurrentValue(CenterLatProperty, Math.Clamp(p.Lat, -85.05, 85.05));
        SetCurrentValue(CenterLngProperty, p.Lng);
    }

    private int ClampZoom(int zoom)
    {
        var provider = Provider;
        var min = Math.Max(2, provider?.MinZoom ?? 2);
        var max = MapZoom.MaxFor(provider);
        return Math.Clamp(zoom, min, Math.Max(min, max));
    }

    /// <summary>
    /// The enlarged, sharpened copy of part (<paramref name="sx"/>, <paramref name="sy"/>) of a deepest-level tile,
    /// or null while it is made (it is started here once the tile has loaded). A part on the tile's edge also
    /// reads a few pixels of the neighbouring tile, so parts on both sides of a tile boundary meet without a step;
    /// it is made again once a neighbour that was missing has loaded.
    /// </summary>
    private Bitmap[]? Enhanced(GMapProvider provider, TileKey parent, TileEntry entry, int shift, long sx, long sy, double priority)
    {
        var quality = MapOptions.UpscaleQuality;
        var key = new EnhancedKey(parent, shift, sx, sy, quality);
        var parts = 1L << shift;

        // the neighbours this part touches (NW, N, NE, W, E, SW, S, SE), requested like visible tiles
        var neighbours = new TileEntry?[8];
        var maxXY = provider.Projection.GetTileMatrixMaxXY(parent.Zoom);
        for (int dy = -1, n = 0; dy <= 1; dy++)
        {
            for (var dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dy == 0)
                    continue;
                var touches = (dx == 0 || (dx < 0 ? sx == 0 : sx == parts - 1)) && (dy == 0 || (dy < 0 ? sy == 0 : sy == parts - 1));
                var ny = parent.Y + dy;
                if (touches && ny >= 0 && ny <= maxXY.Height)
                {
                    var nkey = parent with { X = Mod(parent.X + dx, maxXY.Width + 1), Y = ny };
                    neighbours[n] = GetOrRequest(provider, nkey, priority + 1);
                }

                n++;
            }
        }

        var sources = new byte[][]?[9];
        sources[0] = entry.Loading ? null : entry.Encoded;
        for (var i = 0; i < 8; i++)
            sources[i + 1] = neighbours[i] is { Loading: false, Encoded.Length: > 0 } nb ? nb.Encoded : null;

        if (_enhanced.TryGetValue(key, out var e))
        {
            e.LastUsed = _frame;
            // made from these very tiles (one that failed is not retried until a tile changes)
            if (e.Pending || (e.Sources != null && e.Sources.AsSpan().SequenceEqual(sources, ReferenceComparer)))
                return e.Layers;
        }

        if (entry.Encoded.Length == 0 || entry.Loading)
            return null;
        if ((_panning || _pinching || _animating) && _enhancing > 0)
        {
            _enhanceDeferred = true;
            return e?.Layers;
        }

        e ??= new EnhancedEntry();
        _enhanced[key] = e;
        e.Pending = true;
        e.LastUsed = _frame;
        _enhancing++;
        var scaling = Math.Clamp(TopLevel.GetTopLevel(this)?.RenderScaling ?? 1, 1, 2);
        var centreEntry = entry;
        _ = Task.Run(async () =>
        {
            var made = new List<Bitmap>();
            await EnhanceSlots.WaitAsync().ConfigureAwait(false);
            try
            {
                var centre = Decoded(centreEntry, sources[0]!);
                var around = new (byte[] Pixels, int Size)?[]?[8];
                for (var i = 0; i < 8; i++)
                    around[i] = neighbours[i] is { } nb && sources[i + 1] is { } nbytes ? Decoded(nb, nbytes) : null;

                for (var layer = 0; layer < centre.Length; layer++)
                {
                    if (centre[layer] is not { } c)
                        continue;
                    var (pixels, w) = c;
                    var near = new byte[]?[8];
                    for (var i = 0; i < 8; i++)
                        near[i] = around[i] is { } a && layer < a.Length && a[layer] is { } nl && nl.Size == w ? nl.Pixels : null;

                    const int pad = 4;
                    var side = (double)w / parts;
                    var outSize = (int)Math.Round(w * scaling);
                    // lent buffers: the bitmap copies the pixels, so nothing large is left for the garbage collector
                    var padded = System.Buffers.ArrayPool<byte>.Shared.Rent((w + 2 * pad) * (w + 2 * pad) * 4);
                    var big = System.Buffers.ArrayPool<byte>.Shared.Rent(outSize * outSize * 4);
                    try
                    {
                        TileUpscaler.Pad(pixels, near, w, pad, padded);
                        // tiles are square: the part is side x side source pixels
                        TileUpscaler.Upscale(padded, w + 2 * pad, w + 2 * pad, pad + sx * side, pad + sy * side, side, outSize, quality, big);
                        var pin = System.Runtime.InteropServices.GCHandle.Alloc(big, System.Runtime.InteropServices.GCHandleType.Pinned);
                        try
                        {
                            made.Add(new Bitmap(Avalonia.Platform.PixelFormats.Bgra8888, Avalonia.Platform.AlphaFormat.Premul,
                                pin.AddrOfPinnedObject(), new PixelSize(outSize, outSize), new Vector(96, 96), outSize * 4));
                        }
                        finally
                        {
                            pin.Free();
                        }
                    }
                    finally
                    {
                        System.Buffers.ArrayPool<byte>.Shared.Return(padded);
                        System.Buffers.ArrayPool<byte>.Shared.Return(big);
                    }
                }
            }
            catch (Exception ex)
            {
                // once per run is enough to see why (it is not retried for that tile)
                if (Interlocked.Exchange(ref _enhanceFailureLogged, 1) == 0)
                    log4net.LogManager.GetLogger(typeof(MapView)).Warn($"map tile sharpening failed ({key})", ex);
                made.ForEach(b => b.Dispose());
                made.Clear();
            }
            finally
            {
                EnhanceSlots.Release();
            }

            Dispatcher.UIThread.Post(() =>
            {
                e.Pending = false;
                _enhancing--;
                if (_enhanceDeferred)
                {
                    // the next part waiting for its turn
                    _enhanceDeferred = false;
                    InvalidateVisual();
                }

                // made from these tiles, even when nothing came of it (not tried again every frame)
                e.Sources = sources;
                if (!_enhanced.TryGetValue(key, out var current) || !ReferenceEquals(current, e) || made.Count == 0)
                {
                    made.ForEach(b => b.Dispose());
                    return;
                }

                e.DisposeLayers();
                e.Layers = made.ToArray();
                InvalidateVisual();
            });
        });
        return e.Layers;
    }

    private static readonly ReferenceEqualityComparer ReferenceComparer = ReferenceEqualityComparer.Instance;

    /// <summary>A tile's layers decoded to premultiplied BGRA, once per downloaded copy (shared by its parts).</summary>
    private static (byte[] Pixels, int Size)?[] Decoded(TileEntry entry, byte[][] encoded)
    {
        lock (entry)
        {
            if (entry.Decoded != null && ReferenceEquals(entry.DecodedFrom, encoded))
                return entry.Decoded;
            var result = new (byte[] Pixels, int Size)?[encoded.Length];
            for (var i = 0; i < encoded.Length; i++)
            {
                if (TileUpscaler.Decode(encoded[i]) is { } d && d.Width == d.Height)
                    result[i] = (d.Pixels, d.Width);
            }

            entry.Decoded = result;
            entry.DecodedFrom = encoded;
            return result;
        }
    }

    /// <summary>
    /// The nearest cached tile at <paramref name="fromLevel"/> or below (up to 6 levels) that covers display tile
    /// (<paramref name="wx"/>, <paramref name="ty"/>) at <paramref name="zoom"/>, its part drawn enlarged into
    /// <paramref name="dest"/>. Nothing is requested: it only fills the gap until the right tile arrives.
    /// </summary>
    private void DrawFromLowerLevel(DrawingContext context, GMapProvider provider, int zoom, int fromLevel, long wx, long ty, Rect dest)
    {
        for (var level = fromLevel; level >= Math.Max(0, fromLevel - 6); level--)
        {
            var up = zoom - level;
            if (up <= 0 || up > 30)
                continue;
            if (!_tiles.TryGetValue(new TileKey(provider.DbId, level, wx >> up, ty >> up), out var cached) || cached.Layers.Length == 0)
                continue;
            cached.LastUsed = _frame;
            var parts = 1L << up;
            using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.HighQuality }))
            {
                foreach (var layer in cached.Layers)
                {
                    var pw = (double)layer.PixelSize.Width / parts;
                    var ph = (double)layer.PixelSize.Height / parts;
                    context.DrawImage(layer, new Rect(Mod(wx, parts) * pw, Mod(ty, parts) * ph, pw, ph), dest);
                }
            }

            return;
        }
    }

    /// <summary>
    /// The cached tiles one and two levels deeper that cover display tile (<paramref name="wx"/>, <paramref name="ty"/>),
    /// each shrunk into its place in <paramref name="dest"/> (the view just zoomed out from). Nothing is requested.
    /// </summary>
    private void DrawFromHigherLevels(DrawingContext context, GMapProvider provider, int zoom, long wx, long ty, Rect dest)
    {
        var deepest = MapZoom.TileMax(provider);
        for (var down = 1; down <= 2 && zoom + down <= deepest; down++)
        {
            var n = 1L << down;
            var w = dest.Width / n;
            var h = dest.Height / n;
            for (long cy = 0; cy < n; cy++)
            {
                for (long cx = 0; cx < n; cx++)
                {
                    if (!_tiles.TryGetValue(new TileKey(provider.DbId, zoom + down, wx * n + cx, ty * n + cy), out var child) ||
                        child.Layers.Length == 0)
                        continue;
                    child.LastUsed = _frame;
                    var r = new Rect(dest.X + cx * w, dest.Y + cy * h, w + 0.5, h + 0.5);
                    foreach (var layer in child.Layers)
                        context.DrawImage(layer, new Rect(0, 0, layer.PixelSize.Width, layer.PixelSize.Height), r);
                }
            }
        }
    }

    /// <summary>Zoom changed by <paramref name="levels"/> (positive: in): the old picture eases into the new one.</summary>
    private void AnimateZoomStep(int levels, Point anchor)
    {
        if (levels == 0 || Math.Abs(levels) > 4 || TopLevel.GetTopLevel(this) is not { } top)
            return;
        // what was on screen, expressed at the new level, then eased to the real size
        _animFrom = Math.Clamp(_visualScale * Math.Pow(2, -levels), 1.0 / 16, 16);
        _visualScale = _animFrom;
        _scaleAnchor = anchor;
        _animStart = DateTime.UtcNow;
        if (_animating)
            return;
        _animating = true;
        top.RequestAnimationFrame(AnimationFrame);
    }

    private void AnimationFrame(TimeSpan _)
    {
        if (!_animating)
            return;
        var t = Math.Clamp((DateTime.UtcNow - _animStart).TotalMilliseconds / ZoomAnimationMs, 0, 1);
        var eased = 1 - Math.Pow(1 - t, 3);
        // geometric between the start and 1, so the speed looks even whatever the direction
        _visualScale = t >= 1 ? 1 : Math.Pow(_animFrom, 1 - eased);
        InvalidateVisual();
        if (t >= 1 || _pinching)
        {
            _animating = false;
            if (!_pinching)
                _visualScale = 1;
            return;
        }

        TopLevel.GetTopLevel(this)?.RequestAnimationFrame(AnimationFrame);
    }

    /// <param name="priority">Download order (lower first): the tile's distance in tiles from the middle of the view.</param>
    /// <param name="background">Fetched ahead (the ring outside the view): not counted on the loading badge.</param>
    private TileEntry GetOrRequest(GMapProvider provider, TileKey key, double priority, bool background = false)
    {
        if (!_tiles.TryGetValue(key, out var entry))
        {
            entry = new TileEntry();
            _tiles[key] = entry;
            StartLoad(provider, key, entry, priority, background);
        }
        else if (!entry.Loading && !entry.Complete && entry.Attempts <= RetryDelays.Length &&
                 DateTime.UtcNow >= entry.RetryAt)
        {
            StartLoad(provider, key, entry, priority, background);
        }

        entry.LastUsed = _frame;
        return entry;
    }

    private void StartLoad(GMapProvider provider, TileKey key, TileEntry entry, double priority, bool background)
    {
        entry.Loading = true;
        entry.Attempts++;
        entry.Counted = !background;
        entry.Cancel = CancellationTokenSource.CreateLinkedTokenSource(_loads.Token);
        if (entry.Counted)
        {
            _pendingLoads++;
            ScheduleActivitySync();
        }

        _ = LoadAsync(provider, key, entry, priority, entry.Cancel);
    }

    private async Task LoadAsync(GMapProvider provider, TileKey key, TileEntry entry, double priority, CancellationTokenSource cts)
    {
        var bitmaps = new List<Bitmap>();
        var encoded = new List<byte[]>();
        var complete = false;
        var cancelled = false;
        string? error = null;
        try
        {
            var tile = await MapTiles.GetTileLayersAsync(provider, key.X, key.Y, key.Zoom, priority, cts.Token).ConfigureAwait(false);
            // decoded here, on a pool thread, not on the UI thread
            foreach (var bytes in tile.Layers)
            {
                using var stream = new MemoryStream(bytes, writable: false);
                bitmaps.Add(new Bitmap(stream));
                encoded.Add(bytes);
            }

            complete = tile.Complete;
            error = tile.Error;
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        catch (Exception ex)
        {
            // a bad tile must not take the map down; it is retried later
            System.Diagnostics.Trace.WriteLine($"tile {key} failed: {ex.Message}");
            error = ex.Message;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(entry.Cancel, cts))
                entry.Cancel = null;
            cts.Dispose();
            if (entry.Counted)
            {
                entry.Counted = false;
                _pendingLoads--;
                if (!cancelled && !complete)
                    _newError = error ?? "no tile";
                ScheduleActivitySync();
            }

            if (!_tiles.TryGetValue(key, out var current) || !ReferenceEquals(current, entry))
            {
                bitmaps.ForEach(b => b.Dispose());
                return;
            }

            if (cancelled)
            {
                // forget it so it is requested again if it comes back into view
                bitmaps.ForEach(b => b.Dispose());
                entry.DisposeLayers();
                _tiles.Remove(key);
                return;
            }

            // keep what an earlier attempt drew if this one got fewer layers
            if (bitmaps.Count >= entry.Layers.Length)
            {
                entry.DisposeLayers();
                entry.Layers = bitmaps.ToArray();
                entry.Encoded = encoded.ToArray();
            }
            else
            {
                bitmaps.ForEach(b => b.Dispose());
            }

            entry.Loading = false;
            entry.Complete = complete;
            if (!complete && entry.Attempts <= RetryDelays.Length)
            {
                var delay = RetryDelays[entry.Attempts - 1];
                entry.RetryAt = DateTime.UtcNow + delay;
                // a render is what re-requests visible tiles
                DispatcherTimer.RunOnce(InvalidateVisual, delay);
            }

            InvalidateVisual();
        });
    }

    private void CancelPendingLoads()
    {
        _loads.Cancel();
        _loads.Dispose();
        _loads = new CancellationTokenSource();
    }

    private void Evict()
    {
        if (_enhanced.Count > MaxEnhancedTiles)
        {
            foreach (var (key, e) in _enhanced.Where(kv => kv.Value.LastUsed != _frame && !kv.Value.Pending)
                         .OrderBy(kv => kv.Value.LastUsed).Take(_enhanced.Count - MaxEnhancedTiles * 3 / 4).ToList())
            {
                e.DisposeLayers();
                _enhanced.Remove(key);
            }
        }

        if (_tiles.Count <= MaxCachedTiles)
            return;

        var victims = _tiles
            .Where(kv => kv.Value.LastUsed != _frame && !kv.Value.Loading)
            .OrderBy(kv => kv.Value.LastUsed)
            .Take(_tiles.Count - MaxCachedTiles * 3 / 4)
            .ToList();

        foreach (var (key, entry) in victims)
        {
            entry.DisposeLayers();
            _tiles.Remove(key);
        }
    }

    private static long Mod(long a, long n) => ((a % n) + n) % n;

    private readonly record struct TileKey(int ProviderId, int Zoom, long X, long Y);

    private readonly record struct EnhancedKey(TileKey Parent, int Shift, long X, long Y, UpscaleQuality Quality);

    private sealed class EnhancedEntry
    {
        public Bitmap[]? Layers;
        /// <summary>The tile and its neighbours' bytes it was made from (a reloaded or newly loaded one makes it again).</summary>
        public byte[][]?[]? Sources;
        public bool Pending;
        public long LastUsed;

        public void DisposeLayers()
        {
            if (Layers == null)
                return;
            foreach (var layer in Layers)
                layer.Dispose();
            Layers = null;
        }
    }

    private sealed class TileEntry
    {
        /// <summary>Bottom to top; a hybrid map has imagery then labels.</summary>
        public Bitmap[] Layers = [];
        /// <summary>The tile as downloaded, for an enlarged sharper copy at deeper zooms.</summary>
        public byte[][] Encoded = [];
        /// <summary>Its layers decoded (for the enlarged copies), and the bytes they came from.</summary>
        public (byte[] Pixels, int Size)?[]? Decoded;
        public byte[][]? DecodedFrom;
        public bool Loading;
        public bool Complete;
        /// <summary>Its request is counted on the loading badge (not a ring tile fetched ahead).</summary>
        public bool Counted;
        /// <summary>Drops its request if it is still queued when the tile leaves the view.</summary>
        public CancellationTokenSource? Cancel;
        public long FailCountedFrame;
        public int Attempts;
        public DateTime RetryAt;
        public long LastUsed;

        public void DisposeLayers()
        {
            foreach (var layer in Layers)
                layer.Dispose();
            Layers = [];
        }
    }
}
