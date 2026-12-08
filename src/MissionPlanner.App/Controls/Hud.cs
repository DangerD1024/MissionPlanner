using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using MissionPlanner.App.Core.ViewModels.FlightData;
using MissionPlanner.App.Core.ViewModels.Video;

namespace MissionPlanner.App.Controls;

/// <summary>
/// Primary flight display. Draws from a <see cref="HudModel"/>; the owner calls
/// <see cref="Refresh"/> after updating it. Pure Avalonia drawing (Skia underneath), no OpenGL.
/// With a <see cref="VideoFrame"/> set, the video replaces the sky and ground and the overlays
/// are drawn on top of it, as in Mission Planner.
/// </summary>
public sealed class Hud : Control
{
    public static readonly StyledProperty<HudModel?> ModelProperty =
        AvaloniaProperty.Register<Hud, HudModel?>(nameof(Model));

    /// <summary>Video frame drawn behind the overlays (instead of sky and ground); null for none.</summary>
    public static readonly StyledProperty<IImage?> VideoFrameProperty =
        AvaloniaProperty.Register<Hud, IImage?>(nameof(VideoFrame));

    public static readonly StyledProperty<VideoAspect> VideoAspectProperty =
        AvaloniaProperty.Register<Hud, VideoAspect>(nameof(VideoAspect));

    /// <summary>Video state line ("Connecting video…", "No video", errors), drawn top left; empty for none.</summary>
    public static readonly StyledProperty<string?> VideoStatusProperty =
        AvaloniaProperty.Register<Hud, string?>(nameof(VideoStatus));

    /// <summary>False draws only the picture behind the overlays (video / 3D, or sky and ground): a stream without OSD.</summary>
    /// <summary>Data credit of the picture behind the HUD (the 3D view's map data), drawn bottom right; null for none.</summary>
    public static readonly StyledProperty<string?> AttributionProperty =
        AvaloniaProperty.Register<Hud, string?>(nameof(Attribution));

    public static readonly StyledProperty<bool> ShowOverlayProperty =
        AvaloniaProperty.Register<Hud, bool>(nameof(ShowOverlay), true);

    private static readonly Typeface Face = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);
    private static readonly Typeface FaceBold = new(FontFamily.Default, FontStyle.Normal, FontWeight.Bold);

    private static readonly IBrush Sky = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops = { new GradientStop(Color.Parse("#1f5f9e"), 0), new GradientStop(Color.Parse("#6fb3e6"), 1) },
    };

    private static readonly IBrush Ground = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops = { new GradientStop(Color.Parse("#7c9a33"), 0), new GradientStop(Color.Parse("#4b621c"), 1) },
    };

    private static string _groundKey = "";
    private static IBrush _ground = Ground;

    /// <summary>The ground: the standard green, or the HUD options colour shaded the same way.</summary>
    private static IBrush GroundBrush(string color)
    {
        if (color == _groundKey)
            return _ground;
        _groundKey = color;
        if (color.Length == 0 || !Color.TryParse(color, out var c))
        {
            _ground = Ground;
        }
        else
        {
            var dark = Color.FromRgb((byte)(c.R * 0.62), (byte)(c.G * 0.62), (byte)(c.B * 0.62));
            _ground = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(c, 0), new GradientStop(dark, 1) },
            };
        }

        return _ground;
    }

    private static readonly IBrush White = Brushes.White;
    private static readonly IBrush Shadow = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0));
    private static readonly IBrush TapeBg = new SolidColorBrush(Color.FromArgb(110, 10, 14, 18));
    private static readonly IBrush BoxBg = new SolidColorBrush(Color.FromArgb(230, 12, 15, 19));
    private static readonly IBrush Red = new SolidColorBrush(Color.Parse("#ff4d4d"));
    private static readonly IBrush Amber = new SolidColorBrush(Color.Parse("#ffb020"));
    private static readonly IBrush Green = new SolidColorBrush(Color.Parse("#7ddc3a"));
    private static readonly IBrush Magenta = new SolidColorBrush(Color.Parse("#ff5cd6"));
    private static readonly IBrush Yellow = new SolidColorBrush(Color.Parse("#ffd21f"));
    private static readonly IPen WhitePen = new Pen(Brushes.White, 1.6);
    private static readonly IPen WhiteThin = new Pen(Brushes.White, 1);
    private static readonly IPen ShadowPen = new Pen(new SolidColorBrush(Color.FromArgb(120, 0, 0, 0)), 3.2);
    private static readonly IPen AircraftPen = new Pen(Yellow, 4, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static readonly IPen AircraftShadow = new Pen(new SolidColorBrush(Color.FromArgb(160, 0, 0, 0)), 7, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static readonly IPen MagentaPen = new Pen(Magenta, 2);
    private static readonly IBrush VideoBars = Brushes.Black;

    static Hud()
    {
        AffectsRender<Hud>(ModelProperty, VideoFrameProperty, VideoAspectProperty, VideoStatusProperty, ShowOverlayProperty, AttributionProperty);
        ClipToBoundsProperty.OverrideDefaultValue<Hud>(true);
    }

    public HudModel? Model
    {
        get => GetValue(ModelProperty);
        set => SetValue(ModelProperty, value);
    }

    public IImage? VideoFrame
    {
        get => GetValue(VideoFrameProperty);
        set => SetValue(VideoFrameProperty, value);
    }

    public VideoAspect VideoAspect
    {
        get => GetValue(VideoAspectProperty);
        set => SetValue(VideoAspectProperty, value);
    }

    public string? VideoStatus
    {
        get => GetValue(VideoStatusProperty);
        set => SetValue(VideoStatusProperty, value);
    }

    /// <summary>Data credit of the picture (the 3D view's "© OpenStreetMap contributors"), drawn small at the bottom right.</summary>
    public string? Attribution
    {
        get => GetValue(AttributionProperty);
        set => SetValue(AttributionProperty, value);
    }

    public bool ShowOverlay
    {
        get => GetValue(ShowOverlayProperty);
        set => SetValue(ShowOverlayProperty, value);
    }

    private long _drawnVersion = -1;

    /// <summary>
    /// Roll, pitch and yaw to draw instead of the model's: the attitude the 3D picture behind was
    /// rendered with, so the ladder and the 3D horizon move together (null: the model's).
    /// </summary>
    public (double Roll, double Pitch, double Yaw)? AttitudeOverride { get; set; }

    /// <summary>
    /// The camera behind the HUD (vertical field of view, upward tilt, degrees) when it is not the
    /// HUD's own (h/50 px per degree, level): the ladder is then placed by perspective so it stays on
    /// the 3D horizon at any field of view. Null: the classic ladder.
    /// </summary>
    public (double VerticalFov, double Tilt)? Camera { get; set; }

    /// <summary>Redraws if the model changed since the last frame.</summary>
    public void Refresh()
    {
        if ((Model is { } m && m.Version != _drawnVersion) || HudLayout.Version != _layoutDrawn)
            InvalidateVisual();
    }

    private Hotspots _hotspots;

    /// <summary>Where the clickable labels were last drawn.</summary>
    private readonly record struct Hotspots(Rect Ekf, Rect Vibe, Rect Prearm);

    /// <summary>A click on EKF, Vibe or "Not Ready to Arm" ("ekf", "vibe", "prearm"), as Mission Planner opens their windows.</summary>
    public event EventHandler<string>? ItemClicked;

    /// <summary>This HUD can be edited when HUD editing is on (DATA and the HUD window; not the stream's).</summary>
    public bool AllowEditing { get; set; }

    /// <summary>Opens the telemetry value list (HUD options), for "Add element › Telemetry value…".</summary>
    public Action? OpenValuePicker { get; set; }

    private bool Editing => AllowEditing && HudLayout.Editable;

    // where each element was drawn in the last frame: dragging, the edit frames and the backgrounds
    private readonly Dictionary<string, Rect> _rects = new();
    private string? _selected;
    private (string Id, Point Start, double Dx, double Dy)? _drag;
    private long _layoutDrawn = -1;

    public Hud()
    {
        AddHandler(ContextRequestedEvent, OnContextRequested, Avalonia.Interactivity.RoutingStrategies.Bubble);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        HudLayout.Changed += OnLayoutChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        HudLayout.Changed -= OnLayoutChanged;
    }

    private void OnLayoutChanged(object? sender, EventArgs e) => Avalonia.Threading.Dispatcher.UIThread.Post(InvalidateVisual);

    /// <summary>The element under a point, topmost first (not the horizon, which fills the HUD).</summary>
    private HudElement? HitTest(Point p)
    {
        foreach (var e in HudLayout.Elements.Reverse())
        {
            if (e.Visible && e.IsMovable && _rects.TryGetValue(e.Id, out var r) && r.Width > 0 && r.Inflate(4).Contains(p))
                return e;
        }

        return null;
    }

    protected override void OnPointerPressed(Avalonia.Input.PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var pt = e.GetCurrentPoint(this);
        var p = pt.Position;
        if (Editing)
        {
            var hit = HitTest(p);
            _selected = hit?.Id;
            if (pt.Properties.IsLeftButtonPressed && hit != null)
            {
                _drag = (hit.Id, p, hit.Dx, hit.Dy);
                e.Pointer.Capture(this);
                e.Handled = true;
            }

            InvalidateVisual();
            return;
        }

        if (!pt.Properties.IsLeftButtonPressed)
            return;
        var item = _hotspots.Ekf.Inflate(4).Contains(p) ? "ekf"
            : _hotspots.Vibe.Inflate(4).Contains(p) ? "vibe"
            : _hotspots.Prearm.Inflate(4).Contains(p) ? "prearm"
            : null;
        if (item == null || ItemClicked == null)
            return;
        ItemClicked(this, item);
        e.Handled = true;
    }

    protected override void OnPointerMoved(Avalonia.Input.PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_drag is not { } d)
        {
            if (Editing)
                Cursor = HitTest(e.GetPosition(this)) != null ? new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.SizeAll) : null;
            return;
        }

        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w < 1 || h < 1)
            return;
        var p = e.GetPosition(this);
        var dx = d.Dx + (p.X - d.Start.X) / w;
        var dy = d.Dy + (p.Y - d.Start.Y) / h;
        // snaps back into its stock place
        if (Math.Abs(dx * w) < 6)
            dx = 0;
        if (Math.Abs(dy * h) < 6)
            dy = 0;
        HudLayout.Update(d.Id, x => x with { Dx = dx, Dy = dy }, save: false);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerReleased(Avalonia.Input.PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_drag == null)
            return;
        _drag = null;
        e.Pointer.Capture(null);
        HudLayout.SaveNow();
        e.Handled = true;
    }

    private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (!Editing)
            return;
        var p = e.TryGetPosition(this, out var at) ? at : new Point(Bounds.Width / 2, Bounds.Height / 2);
        var hit = HitTest(p);
        _selected = hit?.Id;
        InvalidateVisual();
        HudEditMenu.Create(this, hit, OpenValuePicker).Open(this);
        e.Handled = true;
    }

    public override void Render(DrawingContext ctx)
    {
        var m = Model ?? new HudModel();
        _drawnVersion = m.Version;
        _layoutDrawn = HudLayout.Version;
        if (AttitudeOverride is { } a)
            m = m.WithAttitude(a.Roll, a.Pitch, a.Yaw);

        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w < 50 || h < 50)
            return;

        var scale = Math.Clamp(Math.Min(w / 480, h / 360), 0.6, 2.2);
        var cx = w / 2;
        var cy = h / 2 + 8 * scale;
        var ppd = h / 50; // pixels per degree of pitch

        var video = VideoFrame;
        var hasVideo = video != null && DrawVideo(ctx, video, VideoAspect, w, h);

        if (!ShowOverlay)
        {
            // the picture alone: video / 3D, or the sky and ground following the attitude
            if (!hasVideo)
                DrawHorizon(ctx, m, w, h, cx, cy, ppd, scale, Camera, sky: true, lines: false);
            else
                DrawAttribution(ctx, Attribution, w, h, scale);
            return;
        }

        var layout = HudLayout.Elements;
        var horizon = layout.FirstOrDefault(x => x.Kind == HudElementKind.Horizon);
        if (horizon is not { Visible: true } && !hasVideo)
            DrawHorizon(ctx, m, w, h, cx, cy, ppd, scale, Camera, sky: true, lines: false); // the sky stays without its lines

        var f = new Frame(m, w, h, cx, cy, scale, Editing);
        var hot = new Hotspots();
        var values = 0;
        foreach (var e in layout)
        {
            var valueIndex = e.Kind == HudElementKind.Value ? values++ : -1;
            if (!e.Visible)
            {
                _rects.Remove(e.Id);
                continue;
            }

            var fg = BrushOf(e.Color);
            if (e.Kind == HudElementKind.Horizon)
            {
                using (ctx.PushOpacity(e.Opacity))
                    DrawHorizon(ctx, m, w, h, cx, cy, ppd, scale, Camera, sky: !hasVideo, fg: fg);
                _rects[e.Id] = new Rect(0, 0, w, h);
                continue;
            }

            var anchor = Anchor(e.Kind, valueIndex, f);
            var transform = Matrix.CreateTranslation(-anchor.X, -anchor.Y) * Matrix.CreateScale(e.Size, e.Size) *
                            Matrix.CreateTranslation(anchor.X + e.Dx * w, anchor.Y + e.Dy * h);
            if (e.Background && _rects.TryGetValue(e.Id, out var last) && last.Width > 0)
                ctx.FillRectangle(BoxBg, last.Inflate(3 * scale), 4);

            Rect stock;
            using (ctx.PushOpacity(e.Opacity))
            using (ctx.PushTransform(transform))
                stock = DrawElement(ctx, e, valueIndex, anchor, f, fg, ref hot);

            var drawn = stock.Width > 0 ? stock.TransformToAABB(transform) : default;
            _rects[e.Id] = drawn;
            if (e.Kind == HudElementKind.Ekf)
                hot = hot with { Ekf = drawn };
            else if (e.Kind == HudElementKind.Vibe)
                hot = hot with { Vibe = drawn };
            else if (e.Kind == HudElementKind.Prearm)
                hot = hot with { Prearm = drawn };
        }

        _hotspots = hot;
        DrawVideoStatus(ctx, VideoStatus, w, scale);
        if (hasVideo)
            DrawAttribution(ctx, Attribution, w, h, scale);
        if (f.Edit)
            DrawEditFrames(ctx, layout, scale);
    }

    /// <summary>Dashed frames round the elements while editing; the selected one in the accent colour, with its name.</summary>
    private void DrawEditFrames(DrawingContext ctx, IReadOnlyList<HudElement> layout, double scale)
    {
        foreach (var e in layout)
        {
            if (!e.Visible || !e.IsMovable || !_rects.TryGetValue(e.Id, out var r) || r.Width <= 0)
                continue;
            var selected = e.Id == _selected;
            ctx.DrawRectangle(null, selected ? SelectedPen : EditPen, r.Inflate(2));
            if (selected)
            {
                var name = Text(Core.Localization.L.Tr(e.DisplayName), 11 * scale, Yellow, FaceBold);
                Outlined(ctx, name, new Point(r.X, Math.Max(0, r.Y - name.Height - 3)));
            }
        }

        var hint = Text(Core.Localization.L.Tr("Editing the HUD: drag elements, right-click for more"), 11 * scale, Yellow, Face);
        Outlined(ctx, hint, new Point((Bounds.Width - hint.Width) / 2, Bounds.Height * 0.62));
    }

    private static readonly IPen EditPen = new Pen(new SolidColorBrush(Color.FromArgb(170, 255, 255, 255)), 1, new DashStyle([3, 3], 0));
    private static readonly IPen SelectedPen = new Pen(Yellow, 1.6, new DashStyle([4, 3], 0));

    /// <summary>The frame scaled to fill (cropped) or fit (with bars); false if it has no size.</summary>
    private static bool DrawVideo(DrawingContext ctx, IImage frame, VideoAspect aspect, double w, double h)
    {
        var size = frame.Size;
        if (size.Width <= 0 || size.Height <= 0)
            return false;
        var (src, dst) = VideoLayout.Place(size.Width, size.Height, w, h, aspect);
        if (aspect == VideoAspect.Fit)
            ctx.FillRectangle(VideoBars, new Rect(0, 0, w, h));
        // bilinear is enough down to half size; beyond that mipmaps avoid shimmer, at a price per frame
        var mode = dst.Width < src.Width * 0.5
            ? Avalonia.Media.Imaging.BitmapInterpolationMode.MediumQuality
            : Avalonia.Media.Imaging.BitmapInterpolationMode.LowQuality;
        using (ctx.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = mode }))
        {
            ctx.DrawImage(frame, new Rect(src.X, src.Y, src.Width, src.Height), new Rect(dst.X, dst.Y, dst.Width, dst.Height));
        }

        return true;
    }

    /// <summary>The map data credit of the 3D picture (e.g. "© OpenStreetMap contributors"), small, bottom right.</summary>
    private static void DrawAttribution(DrawingContext ctx, string? text, double w, double h, double scale)
    {
        if (string.IsNullOrEmpty(text))
            return;
        var t = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, 9 * scale, Brushes.White);
        var pad = 3 * scale;
        var at = new Point(w - t.Width - 2 * pad, h - t.Height - pad);
        ctx.FillRectangle(AttributionBg, new Rect(at.X - pad, at.Y - pad / 2, t.Width + 2 * pad, t.Height + pad), 2);
        ctx.DrawText(t, at);
    }

    private static readonly IBrush AttributionBg = new SolidColorBrush(Color.FromArgb(140, 12, 15, 19));

    private static void DrawVideoStatus(DrawingContext ctx, string? status, double w, double scale)
    {
        if (string.IsNullOrEmpty(status))
            return;
        // top left, between the speed tape and the middle, under the link quality
        var x = 64 * scale;
        var y = 48 * scale;
        var t = new FormattedText(status, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, 12 * scale, Amber)
        {
            MaxTextWidth = Math.Max(80, w / 2 - x),
            MaxLineCount = 3,
            Trimming = TextTrimming.CharacterEllipsis,
        };
        var pad = 4 * scale;
        ctx.FillRectangle(BoxBg, new Rect(x - pad, y - pad / 2, t.Width + 2 * pad, t.Height + pad), 3);
        ctx.DrawText(t, new Point(x, y));
    }

    private static void DrawHorizon(DrawingContext ctx, HudModel m, double w, double h, double cx, double cy, double ppd, double scale,
        (double VerticalFov, double Tilt)? camera, bool sky = true, bool lines = true, IBrush? fg = null)
    {
        var big = Math.Sqrt(w * w + h * h) * 2;

        // where an elevation (degrees above the horizon) lands on the vertical axis through the
        // centre, before roll: linear for the HUD's own camera, perspective for another one
        Func<double, double> rowOf;
        double lookPitch;
        if (camera is { } c)
        {
            var f = h / 2 / Math.Tan(c.VerticalFov * Math.PI / 360);
            lookPitch = m.Pitch + c.Tilt;
            var p = lookPitch;
            rowOf = deg =>
            {
                var a = Math.Clamp(p - deg, -89, 89) * Math.PI / 180;
                return f * Math.Tan(a);
            };
        }
        else
        {
            lookPitch = m.Pitch;
            rowOf = deg => (m.Pitch - deg) * ppd;
        }

        var horizon = rowOf(0);
        var transform = Matrix.CreateRotation(-m.Roll * Math.PI / 180) * Matrix.CreateTranslation(cx, cy);
        using (ctx.PushTransform(transform))
        {
            if (sky)
            {
                ctx.FillRectangle(Sky, new Rect(-big / 2, horizon - big, big, big));
                ctx.FillRectangle(GroundBrush(m.GroundColor), new Rect(-big / 2, horizon, big, big));
            }

            if (!lines)
                return;

            ctx.DrawLine(PenOf(fg, 1.6, WhitePen), new Point(-big / 2, horizon), new Point(big / 2, horizon));

            // pitch ladder, 5 degree steps, labelled every 10
            for (var deg = -60; deg <= 60; deg += 5)
            {
                if (deg == 0 || Math.Abs(deg - lookPitch) > 80)
                    continue;
                var y = rowOf(deg);
                // the classic ladder shows ±26° (26 · h/50 = 0.52 h): the same reach with any camera
                if (Math.Abs(y) > h * 0.52)
                    continue;
                var half = (deg % 10 == 0 ? 46 : 22) * scale;
                ctx.DrawLine(PenOf(fg, 1, WhiteThin), new Point(-half, y), new Point(half, y));
                if (deg % 10 == 0)
                {
                    var label = Text(deg.ToString(CultureInfo.InvariantCulture), 11 * scale, (fg ?? White), Face);
                    ctx.DrawText(label.Fill, new Point(half + 5 * scale, y - label.Height / 2));
                    ctx.DrawText(label.Fill, new Point(-half - 5 * scale - label.Width, y - label.Height / 2));
                }
            }
        }
    }

    private static void DrawRollScale(DrawingContext ctx, HudModel m, double cx, double cy, double h, double scale, IBrush? fg = null)
    {
        var r = h * 0.38;
        foreach (var deg in new[] { -60, -45, -30, -20, -10, 0, 10, 20, 30, 45, 60 })
        {
            var a = (deg - 90) * Math.PI / 180;
            var len = (deg % 30 == 0 ? 12 : 7) * scale;
            var p1 = new Point(cx + Math.Cos(a) * r, cy + Math.Sin(a) * r);
            var p2 = new Point(cx + Math.Cos(a) * (r + len), cy + Math.Sin(a) * (r + len));
            ctx.DrawLine(ShadowPen, p1, p2);
            ctx.DrawLine(PenOf(fg, 1.6, WhitePen), p1, p2);
        }

        // pointer turns with the aircraft
        var ra = (-m.Roll - 90) * Math.PI / 180;
        var tip = new Point(cx + Math.Cos(ra) * (r - 2), cy + Math.Sin(ra) * (r - 2));
        var baseL = new Point(cx + Math.Cos(ra - 0.05) * (r - 14 * scale), cy + Math.Sin(ra - 0.05) * (r - 14 * scale));
        var baseR = new Point(cx + Math.Cos(ra + 0.05) * (r - 14 * scale), cy + Math.Sin(ra + 0.05) * (r - 14 * scale));
        var tri = new StreamGeometry();
        using (var g = tri.Open())
        {
            g.BeginFigure(tip, true);
            g.LineTo(baseL);
            g.LineTo(baseR);
            g.EndFigure(true);
        }

        ctx.DrawGeometry(Yellow, null, tri);
    }

    private static void DrawAircraft(DrawingContext ctx, double cx, double cy, double scale, IBrush? fg = null)
    {
        var s = scale;
        var wing = new StreamGeometry();
        using (var g = wing.Open())
        {
            g.BeginFigure(new Point(cx - 70 * s, cy), false);
            g.LineTo(new Point(cx - 30 * s, cy));
            g.LineTo(new Point(cx - 15 * s, cy + 12 * s));
            g.LineTo(new Point(cx, cy));
            g.LineTo(new Point(cx + 15 * s, cy + 12 * s));
            g.LineTo(new Point(cx + 30 * s, cy));
            g.LineTo(new Point(cx + 70 * s, cy));
            g.EndFigure(false);
        }

        ctx.DrawGeometry(null, AircraftShadow, wing);
        ctx.DrawGeometry(null, fg == null ? AircraftPen : PenOf(fg, 4, AircraftPen, round: true), wing);
    }

    private static void DrawHeadingTape(DrawingContext ctx, HudModel m, double w, double scale, IBrush? fg = null)
    {
        var th = 24 * scale;
        ctx.FillRectangle(TapeBg, new Rect(0, 0, w, th));
        var span = 90.0; // degrees visible across the width
        var ppd = w / span;
        var hdg = Normalize(m.Heading);

        for (var d = (int)Math.Floor(hdg - span / 2) - 1; d <= hdg + span / 2 + 1; d++)
        {
            if (d % 5 != 0)
                continue;
            var x = w / 2 + (d - hdg) * ppd;
            var n = (int)Normalize(d);
            var tall = n % 15 == 0;
            ctx.DrawLine(PenOf(fg, 1, WhiteThin), new Point(x, th), new Point(x, th - (tall ? 8 : 4) * scale));
            if (tall)
            {
                var label = n switch
                {
                    0 => "N", 45 => "NE", 90 => "E", 135 => "SE", 180 => "S", 225 => "SW", 270 => "W", 315 => "NW",
                    _ => n.ToString(CultureInfo.InvariantCulture),
                };
                var t = Text(label, 11 * scale, (fg ?? White), label.Length <= 2 && !char.IsDigit(label[0]) ? FaceBold : Face);
                ctx.DrawText(t.Fill, new Point(x - t.Width / 2, 2 * scale));
            }
        }

        // target heading and bearing to waypoint
        Marker(m.TargetHeading, Red);
        Marker(m.NavBearing, Magenta);

        var box = Text(((int)Math.Round(hdg) % 360).ToString("000", CultureInfo.InvariantCulture), 13 * scale, (fg ?? White), FaceBold);
        var br = new Rect(w / 2 - box.Width / 2 - 6 * scale, 0, box.Width + 12 * scale, th + 2 * scale);
        ctx.FillRectangle(BoxBg, br, 3);
        ctx.DrawText(box.Fill, new Point(br.X + 6 * scale, (th - box.Height) / 2 + 1));

        void Marker(double bearing, IBrush brush)
        {
            var delta = NormalizeSigned(bearing - hdg);
            if (Math.Abs(delta) > span / 2)
                return;
            var x = w / 2 + delta * ppd;
            ctx.FillRectangle(brush, new Rect(x - 2 * scale, th - 5 * scale, 4 * scale, 5 * scale));
        }
    }

    private static void DrawSpeedTape(DrawingContext ctx, HudModel m, double h, double cy, double scale, IBrush? fg = null)
    {
        var tw = 54 * scale;
        var top = 34 * scale;
        var bottom = h - 64 * scale;
        DrawVerticalTape(ctx, new Rect(4 * scale, top, tw, bottom - top), cy, m.Groundspeed, 5, 2, scale, leftAligned: true, fg);
        if (m.TargetSpeed > 0)
            TapeBug(ctx, 4 * scale + tw, cy, m.TargetSpeed - m.Groundspeed, (bottom - top) / 40, scale);
        Label(ctx, m.SpeedUnit, new Point(6 * scale, top - 2), 10 * scale, (fg ?? White));
    }

    private static void DrawAltTape(DrawingContext ctx, HudModel m, double w, double h, double cy, double scale, IBrush? fg = null)
    {
        var tw = 54 * scale;
        var top = 34 * scale;
        var bottom = h - 64 * scale;
        var x = w - tw - 10 * scale;
        DrawVerticalTape(ctx, new Rect(x, top, tw, bottom - top), cy, m.Altitude, 10, 2, scale, leftAligned: false, fg);
        Label(ctx, m.AltUnit, new Point(x + 2 * scale, top - 2), 10 * scale, (fg ?? White));

        // vertical speed bar beside the tape, ±5 m/s full scale
        var vsH = (bottom - top) / 2;
        var vs = Math.Clamp(m.VerticalSpeed, -5, 5) / 5 * vsH;
        var bx = w - 8 * scale;
        ctx.FillRectangle(TapeBg, new Rect(bx, top, 5 * scale, bottom - top));
        ctx.FillRectangle(m.VerticalSpeed >= 0 ? Green : Amber,
            vs >= 0 ? new Rect(bx, cy - vs, 5 * scale, vs) : new Rect(bx, cy, 5 * scale, -vs));
    }

    private static void DrawVerticalTape(DrawingContext ctx, Rect r, double cy, double value, int major, int minor, double scale, bool leftAligned, IBrush? fg = null)
    {
        ctx.FillRectangle(TapeBg, r, 4);
        var ppu = r.Height / (major * 4.0);
        using (ctx.PushClip(r))
        {
            var first = (int)Math.Floor((value - r.Height / 2 / ppu) / minor) * minor;
            for (var v = first; v <= value + r.Height / 2 / ppu + minor; v += minor)
            {
                var y = cy - (v - value) * ppu;
                var isMajor = v % major == 0;
                var len = (isMajor ? 10 : 5) * scale;
                var x0 = leftAligned ? r.Right - len : r.Left;
                ctx.DrawLine(PenOf(fg, 1, WhiteThin), new Point(x0, y), new Point(x0 + len, y));
                if (isMajor)
                {
                    var t = Text(v.ToString(CultureInfo.InvariantCulture), 11 * scale, (fg ?? White), Face);
                    var tx = leftAligned ? r.Right - len - 3 * scale - t.Width : r.Left + len + 3 * scale;
                    ctx.DrawText(t.Fill, new Point(tx, y - t.Height / 2));
                }
            }
        }

        var box = Text(value.ToString(Math.Abs(value) < 100 ? "0.0" : "0", CultureInfo.InvariantCulture), 14 * scale, (fg ?? White), FaceBold);
        var bh = box.Height + 6 * scale;
        var br = new Rect(r.X - 2 * scale, cy - bh / 2, r.Width + 4 * scale, bh);
        ctx.FillRectangle(BoxBg, br, 3);
        ctx.DrawRectangle(null, PenOf(fg, 1, WhiteThin), br, 3, 3);
        ctx.DrawText(box.Fill, new Point(leftAligned ? br.Right - box.Width - 6 * scale : br.X + 6 * scale, cy - box.Height / 2));
    }

    private static void TapeBug(DrawingContext ctx, double x, double cy, double delta, double ppu, double scale)
    {
        var y = cy - Math.Clamp(delta * ppu, -cy, cy);
        ctx.FillRectangle(Magenta, new Rect(x, y - 4 * scale, 4 * scale, 8 * scale));
    }

    /// <summary>What every element of one frame needs: the model, the HUD's size and the stock measures.</summary>
    private sealed class Frame
    {
        public Frame(HudModel m, double w, double h, double cx, double cy, double scale, bool edit)
        {
            M = m;
            W = w;
            H = h;
            Cx = cx;
            Cy = cy;
            S = scale;
            Edit = edit;
            Line = 17 * scale;
            Fs = 13 * scale;
            var batt = m.BatteryRemaining >= 0
                ? $"Bat {m.BatteryVoltage:0.00}v {m.BatteryCurrent:0.0}A {m.BatteryRemaining}%"
                : $"Bat {m.BatteryVoltage:0.00}v {m.BatteryCurrent:0.0}A";
            if (m.CellVoltage is { } cell)
                batt += $" ({cell:0.00}v/cell)";
            Battery = batt;
            Gps = "GPS: " + m.GpsText;
            // EKF and Vibe sit half way between the battery and the GPS, as in Mission Planner
            var bw = Text(Battery, Fs, White, FaceBold).Width;
            var gw = Text(Gps, Fs, White, FaceBold).Width;
            Mid = (8 * scale + bw + (w - 8 * scale - gw)) / 2;
        }

        public HudModel M { get; }

        public double W { get; }

        public double H { get; }

        public double Cx { get; }

        public double Cy { get; }

        public double S { get; }

        public bool Edit { get; }

        public double Line { get; }

        public double Fs { get; }

        public string Battery { get; }

        public string Gps { get; }

        public double Mid { get; }

        public double Bottom => H - Line - 2 * S;

        public double TapeTop => 34 * S;

        public double TapeBottom => H - 64 * S;
    }

    /// <summary>
    /// The point an element is placed by in its stock place, and that it grows from: the left edge of a
    /// left-aligned label, the right edge of a right-aligned one, the centre of a centred one or a tape.
    /// </summary>
    private static Point Anchor(HudElementKind kind, int valueIndex, Frame f)
    {
        var s = f.S;
        return kind switch
        {
            HudElementKind.RollScale or HudElementKind.Aircraft => new Point(f.Cx, f.Cy),
            HudElementKind.HeadingTape => new Point(f.W / 2, 12 * s),
            HudElementKind.SpeedTape => new Point(4 * s + 27 * s, (f.TapeTop + f.TapeBottom) / 2),
            HudElementKind.AltTape => new Point(f.W - 10 * s - 27 * s, (f.TapeTop + f.TapeBottom) / 2),
            HudElementKind.Armed => new Point(f.Cx, f.Cy - f.H * 0.2),
            HudElementKind.LinkStatus => new Point(f.Cx, f.Cy - f.H * 0.2 + 16 * s),
            HudElementKind.Prearm => new Point(f.Cx, f.H - 2 * f.Line - 4 * s),
            HudElementKind.Message => new Point(f.Cx, f.H - 3 * f.Line - 8 * s),
            HudElementKind.Airspeed => new Point(64 * s, f.H - 3 * f.Line - 6 * s),
            HudElementKind.Groundspeed => new Point(64 * s, f.H - 2 * f.Line - 6 * s),
            HudElementKind.Mode => new Point(f.W - 72 * s, f.H - 3 * f.Line - 8 * s),
            HudElementKind.Waypoint => new Point(f.W - 72 * s, f.H - 2 * f.Line - 6 * s),
            HudElementKind.TimeInAir => new Point(f.W - 72 * s, 30 * s),
            HudElementKind.Battery => new Point(8 * s, f.Bottom),
            HudElementKind.Gps => new Point(f.W - 8 * s, f.Bottom),
            HudElementKind.Ekf => new Point(f.Mid - 8 * s, f.Bottom),
            HudElementKind.Vibe => new Point(f.Mid + 8 * s, f.Bottom),
            HudElementKind.LinkQuality => new Point(64 * s, 30 * s),
            HudElementKind.Value => new Point(64 * s, 30 * s + (valueIndex + 1) * 15 * s),
            _ => new Point(f.Cx, f.Cy),
        };
    }

    /// <summary>The anchor of the next telemetry value to be added (for "add here").</summary>
    internal Point NextValueAnchor()
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        var scale = Math.Clamp(Math.Min(w / 480, h / 360), 0.6, 2.2);
        var n = HudLayout.Elements.Count(e => e.Kind == HudElementKind.Value);
        return new Point(64 * scale, 30 * scale + (n + 1) * 15 * scale);
    }

    private enum Align
    {
        Left,
        Right,
        CenterTop,
        Center,
    }

    /// <summary>Draws one element in its stock place (the caller has moved and sized it); returns where, empty for nothing.</summary>
    private static Rect DrawElement(DrawingContext ctx, HudElement e, int valueIndex, Point a, Frame f, IBrush? fg, ref Hotspots hot)
    {
        var m = f.M;
        var s = f.S;
        var fs = f.Fs;
        var white = fg ?? White;
        switch (e.Kind)
        {
            case HudElementKind.RollScale:
                DrawRollScale(ctx, m, f.Cx, f.Cy, f.H, s, fg);
                var r = f.H * 0.38;
                return new Rect(f.Cx - r * 0.87 - 12 * s, f.Cy - r - 12 * s, 2 * (r * 0.87 + 12 * s), r * 0.5 + 12 * s);
            case HudElementKind.Aircraft:
                DrawAircraft(ctx, f.Cx, f.Cy, s, fg);
                return new Rect(f.Cx - 72 * s, f.Cy - 4 * s, 144 * s, 18 * s);
            case HudElementKind.HeadingTape:
                DrawHeadingTape(ctx, m, f.W, s, fg);
                return new Rect(0, 0, f.W, 26 * s);
            case HudElementKind.SpeedTape:
                DrawSpeedTape(ctx, m, f.H, f.Cy, s, fg);
                return new Rect(2 * s, f.TapeTop - 14 * s, 60 * s, f.TapeBottom - f.TapeTop + 14 * s);
            case HudElementKind.AltTape:
                DrawAltTape(ctx, m, f.W, f.H, f.Cy, s, fg);
                return new Rect(f.W - 66 * s, f.TapeTop - 14 * s, 66 * s, f.TapeBottom - f.TapeTop + 14 * s);
            case HudElementKind.Armed:
                return Put(ctx, m.Armed ? "ARMED" : "DISARMED", 22 * s, fg ?? Red, FaceBold, a, Align.Center);
            case HudElementKind.LinkStatus:
                if (!m.Connected)
                    return Put(ctx, "NO LINK", 14 * s, fg ?? Amber, FaceBold, a, Align.CenterTop);
                if (m.LinkLost)
                    return Put(ctx, m.LinkLostText, 15 * s, Red, FaceBold, a, Align.CenterTop);
                return f.Edit ? Sample(ctx, "NO LINK", 14 * s, fg ?? Amber, a, Align.CenterTop) : default;
            case HudElementKind.Prearm:
                if (m.Connected && !m.LinkLost && !m.Armed && !m.ReadyToArm)
                    return Put(ctx, "Not Ready to Arm", 13 * s, fg ?? Red, FaceBold, a, Align.CenterTop);
                return f.Edit ? Sample(ctx, "Not Ready to Arm", 13 * s, fg ?? Red, a, Align.CenterTop) : default;
            case HudElementKind.Message:
                if (!string.IsNullOrEmpty(m.Message))
                    return Put(ctx, m.Message, 13 * s, fg ?? Red, FaceBold, a, Align.CenterTop);
                return f.Edit ? Sample(ctx, Core.Localization.L.Tr("Vehicle message"), 13 * s, fg ?? Red, a, Align.CenterTop) : default;
            case HudElementKind.Airspeed:
                return Put(ctx, $"AS {m.Airspeed:0.0}{m.SpeedUnit}", fs, white, Face, a, Align.Left);
            case HudElementKind.Groundspeed:
                return Put(ctx, $"GS {m.Groundspeed:0.0}{m.SpeedUnit}", fs, white, Face, a, Align.Left);
            case HudElementKind.Mode:
                return Put(ctx, string.IsNullOrEmpty(m.Mode) ? "Unknown" : m.Mode, 15 * s, fg ?? (m.Armed ? Green : Red), FaceBold, a, Align.Right);
            case HudElementKind.Waypoint:
                return Put(ctx, $"{m.WpDistance:0}{m.AltUnit}>{m.WpNumber}", fs, white, Face, a, Align.Right);
            case HudElementKind.TimeInAir:
                return Put(ctx, m.TimeInAir.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture), fs, white, Face, a, Align.Right);
            case HudElementKind.Battery:
                var low = m.BatteryRemaining is >= 0 and < 20 || (m.BatteryVoltage > 0 && m.BatteryVoltage < 3);
                return Put(ctx, f.Battery, fs, low ? Red : white, FaceBold, a, Align.Left);
            case HudElementKind.Gps:
                return Put(ctx, f.Gps, fs, LevelOr(m.GpsLevel, white), FaceBold, a, Align.Right);
            case HudElementKind.Ekf:
                return Put(ctx, "EKF", fs, LevelOr(m.EkfLevel, white), FaceBold, a, Align.Right);
            case HudElementKind.Vibe:
                return Put(ctx, "Vibe", fs, LevelOr(m.VibeLevel, white), FaceBold, a, Align.Left);
            case HudElementKind.LinkQuality:
                if (m.Connected)
                    return Put(ctx, $"{m.LinkQuality}%", 11 * s, m.LinkQuality < 80 ? Amber : white, Face, a, Align.Left);
                return f.Edit ? Sample(ctx, "100%", 11 * s, white, a, Align.Left) : default;
            case HudElementKind.Value:
                if (valueIndex >= 0 && valueIndex < m.UserLines.Length)
                    return Put(ctx, m.UserLines[valueIndex], 11.5 * s, white, Face, a, Align.Left);
                return f.Edit ? Sample(ctx, Core.Localization.L.Tr(e.DisplayName), 11.5 * s, white, a, Align.Left) : default;
            default:
                return default;
        }
    }

    /// <summary>Draws a label placed by its anchor; returns where.</summary>
    private static Rect Put(DrawingContext ctx, string text, double size, IBrush brush, Typeface face, Point a, Align align)
    {
        var t = Text(text, size, brush, face);
        var at = align switch
        {
            Align.Right => new Point(a.X - t.Width, a.Y),
            Align.CenterTop => new Point(a.X - t.Width / 2, a.Y),
            Align.Center => new Point(a.X - t.Width / 2, a.Y - t.Height / 2),
            _ => a,
        };
        Outlined(ctx, t, at);
        return new Rect(at, new Size(t.Width, t.Height));
    }

    /// <summary>While editing: what an element that has nothing to show looks like, faded, so it can be placed.</summary>
    private static Rect Sample(DrawingContext ctx, string text, double size, IBrush brush, Point a, Align align)
    {
        using (ctx.PushOpacity(0.45))
            return Put(ctx, text, size, brush, FaceBold, a, align);
    }

    /// <summary>The level's colour; OK shows the element's own colour.</summary>
    private static IBrush LevelOr(HudLevel l, IBrush ok) => l == HudLevel.Ok ? ok : Level(l);

    private static readonly Dictionary<string, IBrush> ColorBrushes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<(IBrush, double, bool), IPen> ColorPens = new();

    /// <summary>The element's colour; null = its stock colours.</summary>
    private static IBrush? BrushOf(string color)
    {
        if (string.IsNullOrEmpty(color))
            return null;
        lock (ColorBrushes)
        {
            if (!ColorBrushes.TryGetValue(color, out var b))
                ColorBrushes[color] = b = Color.TryParse(color, out var c) ? new SolidColorBrush(c).ToImmutable() : White;
            return b;
        }
    }

    /// <summary>The stock pen, or one of the element's colour with the same width.</summary>
    private static IPen PenOf(IBrush? brush, double thickness, IPen stock, bool round = false)
    {
        if (brush == null)
            return stock;
        lock (ColorPens)
        {
            var key = (brush, thickness, round);
            if (!ColorPens.TryGetValue(key, out var pen))
                ColorPens[key] = pen = round
                    ? new Pen(brush, thickness, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round)
                    : new Pen(brush, thickness);
            return pen;
        }
    }

    private static IBrush Level(HudLevel l) => l switch
    {
        HudLevel.Ok => White,
        HudLevel.Warning => Amber,
        _ => Red,
    };

    private static void Label(DrawingContext ctx, string text, Point at, double size, IBrush brush) =>
        Outlined(ctx, Text(text, size, brush, Face), at);

    private static void Outlined(DrawingContext ctx, HudText t, Point at)
    {
        ctx.DrawText(t.Shadow, at + new Point(1, 1));
        ctx.DrawText(t.Fill, at);
    }

    private static HudText Text(string s, double size, IBrush brush, Typeface face) => new(
        new FormattedText(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, size, brush),
        new FormattedText(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, size, Shadow));

    /// <summary>A label and its drop shadow, measured once.</summary>
    private sealed record HudText(FormattedText Fill, FormattedText Shadow)
    {
        public double Width => Fill.Width;

        public double Height => Fill.Height;
    }

    private static double Normalize(double deg) => ((deg % 360) + 360) % 360;

    private static double NormalizeSigned(double deg)
    {
        var d = Normalize(deg);
        return d > 180 ? d - 360 : d;
    }
}
