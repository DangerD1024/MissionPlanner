using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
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

    // the editor's own colour, the same in every theme
    private static readonly IBrush Yellow = new ImmutableSolidColorBrush(Color.Parse("#ffd21f"));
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
        if ((Model is { } m && m.Version != _drawnVersion) || HudLayout.Version != _layoutDrawn || HudThemes.Version != _themeDrawn)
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
    private long _themeDrawn = -1;

    public Hud()
    {
        AddHandler(ContextRequestedEvent, OnContextRequested, Avalonia.Interactivity.RoutingStrategies.Bubble);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        HudLayout.Changed += OnLayoutChanged;
        HudThemes.Changed += OnLayoutChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        HudLayout.Changed -= OnLayoutChanged;
        HudThemes.Changed -= OnLayoutChanged;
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
        _themeDrawn = HudThemes.Version;
        var p = HudPalette.For(HudThemes.Current);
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
                DrawHorizon(ctx, p, m, w, h, cx, cy, ppd, scale, Camera, sky: true, lines: false);
            else
                DrawAttribution(ctx, p, Attribution, w, h, scale);
            return;
        }

        var layout = HudLayout.Elements;
        var horizon = layout.FirstOrDefault(x => x.Kind == HudElementKind.Horizon);
        if (horizon is not { Visible: true } && !hasVideo)
            DrawHorizon(ctx, p, m, w, h, cx, cy, ppd, scale, Camera, sky: true, lines: false); // the sky stays without its lines

        var f = new Frame(p, m, w, h, cx, cy, scale, Editing);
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
                    DrawHorizon(ctx, p, m, w, h, cx, cy, ppd, scale, Camera, sky: !hasVideo, fg: fg);
                _rects[e.Id] = new Rect(0, 0, w, h);
                continue;
            }

            var anchor = Anchor(e.Kind, valueIndex, f);
            var transform = Matrix.CreateTranslation(-anchor.X, -anchor.Y) * Matrix.CreateScale(e.Size, e.Size) *
                            Matrix.CreateTranslation(anchor.X + e.Dx * w, anchor.Y + e.Dy * h);
            if (e.Background && _rects.TryGetValue(e.Id, out var last) && last.Width > 0)
                ctx.FillRectangle(p.BoxBg, last.Inflate(3 * scale), p.Radius + 1);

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
        DrawVideoStatus(ctx, p, VideoStatus, w, scale);
        if (hasVideo)
            DrawAttribution(ctx, p, Attribution, w, h, scale);
        if (f.Edit)
            DrawEditFrames(ctx, p, layout, scale);
    }

    /// <summary>Dashed frames round the elements while editing; the selected one in the accent colour, with its name.</summary>
    private void DrawEditFrames(DrawingContext ctx, HudPalette p, IReadOnlyList<HudElement> layout, double scale)
    {
        foreach (var e in layout)
        {
            if (!e.Visible || !e.IsMovable || !_rects.TryGetValue(e.Id, out var r) || r.Width <= 0)
                continue;
            var selected = e.Id == _selected;
            ctx.DrawRectangle(null, selected ? SelectedPen : EditPen, r.Inflate(2));
            if (selected)
            {
                var name = Text(p, Core.Localization.L.Tr(e.DisplayName), 11 * scale, Yellow, p.FaceBold);
                Outlined(ctx, p, name, new Point(r.X, Math.Max(0, r.Y - name.Height - 3)));
            }
        }

        var hint = Text(p, Core.Localization.L.Tr("Editing the HUD: drag elements, right-click for more"), 11 * scale, Yellow, p.Face);
        Outlined(ctx, p, hint, new Point((Bounds.Width - hint.Width) / 2, Bounds.Height * 0.62));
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
    private static void DrawAttribution(DrawingContext ctx, HudPalette p, string? text, double w, double h, double scale)
    {
        if (string.IsNullOrEmpty(text))
            return;
        var t = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, p.Face, 9 * scale, Brushes.White);
        var pad = 3 * scale;
        var at = new Point(w - t.Width - 2 * pad, h - t.Height - pad);
        ctx.FillRectangle(AttributionBg, new Rect(at.X - pad, at.Y - pad / 2, t.Width + 2 * pad, t.Height + pad), 2);
        ctx.DrawText(t, at);
    }

    private static readonly IBrush AttributionBg = new SolidColorBrush(Color.FromArgb(140, 12, 15, 19));

    private static void DrawVideoStatus(DrawingContext ctx, HudPalette p, string? status, double w, double scale)
    {
        if (string.IsNullOrEmpty(status))
            return;
        // top left, between the speed tape and the middle, under the link quality
        var x = 64 * scale;
        var y = 48 * scale;
        var t = new FormattedText(status, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, p.Face, 12 * scale * p.Theme.TextScale, p.Warning)
        {
            MaxTextWidth = Math.Max(80, w / 2 - x),
            MaxLineCount = 3,
            Trimming = TextTrimming.CharacterEllipsis,
        };
        var pad = 4 * scale;
        ctx.FillRectangle(p.BoxBg, new Rect(x - pad, y - pad / 2, t.Width + 2 * pad, t.Height + pad), p.Radius);
        ctx.DrawText(t, new Point(x, y));
    }

    private static void DrawHorizon(DrawingContext ctx, HudPalette p, HudModel m, double w, double h, double cx, double cy, double ppd, double scale,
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
            var pitch = lookPitch;
            rowOf = deg =>
            {
                var a = Math.Clamp(pitch - deg, -89, 89) * Math.PI / 180;
                return f * Math.Tan(a);
            };
        }
        else
        {
            lookPitch = m.Pitch;
            rowOf = deg => (m.Pitch - deg) * ppd;
        }

        // a theme without sky and ground: its backdrop, still
        if (sky && p.Sky == null && p.Backdrop != null)
            ctx.FillRectangle(p.Backdrop, new Rect(0, 0, w, h));

        var horizon = rowOf(0);
        var transform = Matrix.CreateRotation(-m.Roll * Math.PI / 180) * Matrix.CreateTranslation(cx, cy);
        using (ctx.PushTransform(transform))
        {
            if (sky && p.Sky != null)
            {
                ctx.FillRectangle(p.Sky, new Rect(-big / 2, horizon - big, big, big));
                ctx.FillRectangle(p.GroundFor(m.GroundColor)!, new Rect(-big / 2, horizon, big, big));
            }

            if (!lines)
                return;

            var style = p.Theme.Ladder;
            var outline = p.Theme.TextEdge == HudTextEdge.Outline;
            var linePen = PenOf(fg, p.LinePen);
            if (style == HudLadderStyle.Fighter)
            {
                // the horizon parts round the aircraft symbol
                var gap = 26 * scale;
                ctx.DrawLine(linePen, new Point(-big / 2, horizon), new Point(-gap, horizon));
                ctx.DrawLine(linePen, new Point(gap, horizon), new Point(big / 2, horizon));
            }
            else
            {
                if (outline)
                    ctx.DrawLine(p.ShadowPen, new Point(-big / 2, horizon), new Point(big / 2, horizon));
                ctx.DrawLine(linePen, new Point(-big / 2, horizon), new Point(big / 2, horizon));
            }

            // pitch ladder: 5 degree steps (10 for the minimal one), labelled every 10
            var step = style == HudLadderStyle.Minimal ? 10 : 5;
            var thin = PenOf(fg, p.ThinPen);
            var dashed = PenOf(fg, p.DashPen, dashed: true);
            for (var deg = -60; deg <= 60; deg += step)
            {
                if (deg == 0 || Math.Abs(deg - lookPitch) > 80)
                    continue;
                var y = rowOf(deg);
                // the classic ladder shows ±26° (26 · h/50 = 0.52 h): the same reach with any camera
                if (Math.Abs(y) > h * 0.52)
                    continue;
                double half;
                if (style == HudLadderStyle.Fighter)
                {
                    half = (deg % 10 == 0 ? 52 : 36) * scale;
                    var gap = 20 * scale;
                    var pen = deg > 0 ? thin : dashed;
                    // the end ticks point to the horizon
                    var tick = (deg > 0 ? 7 : -7) * scale;
                    ctx.DrawLine(pen, new Point(-half, y), new Point(-gap, y));
                    ctx.DrawLine(pen, new Point(gap, y), new Point(half, y));
                    ctx.DrawLine(thin, new Point(-half, y), new Point(-half, y + tick));
                    ctx.DrawLine(thin, new Point(half, y), new Point(half, y + tick));
                }
                else
                {
                    half = style == HudLadderStyle.Minimal ? 34 * scale : (deg % 10 == 0 ? 46 : 22) * scale;
                    if (outline)
                        ctx.DrawLine(p.ShadowPen, new Point(-half, y), new Point(half, y));
                    ctx.DrawLine(thin, new Point(-half, y), new Point(half, y));
                }

                if (deg % 10 == 0)
                {
                    var label = Text(p, deg.ToString(CultureInfo.InvariantCulture), 11 * scale, fg ?? p.Fg, p.Face);
                    var right = new Point(half + 5 * scale, y - label.Height / 2);
                    var left = new Point(-half - 5 * scale - label.Width, y - label.Height / 2);
                    if (outline)
                    {
                        Outlined(ctx, p, label, right);
                        Outlined(ctx, p, label, left);
                    }
                    else
                    {
                        ctx.DrawText(label.Fill, right);
                        ctx.DrawText(label.Fill, left);
                    }
                }
            }
        }
    }

    private static void DrawRollScale(DrawingContext ctx, HudPalette p, HudModel m, double cx, double cy, double h, double scale, IBrush? fg = null)
    {
        var r = h * 0.38;
        var ticks = p.Theme.RollTicks;
        var pen = PenOf(fg, p.LinePen);
        for (var i = 0; i < ticks.Count; i++)
        {
            var deg = ticks[i];
            var a = (deg - 90) * Math.PI / 180;
            var len = (deg % 30 == 0 ? 12 : 7) * scale;
            var p1 = new Point(cx + Math.Cos(a) * r, cy + Math.Sin(a) * r);
            var p2 = new Point(cx + Math.Cos(a) * (r + len), cy + Math.Sin(a) * (r + len));
            ctx.DrawLine(p.ShadowPen, p1, p2);
            ctx.DrawLine(pen, p1, p2);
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

        ctx.DrawGeometry(p.Accent, null, tri);
    }

    /// <summary>The aircraft symbol; returns where.</summary>
    private static Rect DrawAircraft(DrawingContext ctx, HudPalette p, double cx, double cy, double scale, IBrush? fg = null)
    {
        var s = scale;
        if (p.Theme.Aircraft == HudAircraftStyle.Boresight)
        {
            // flight path marker: a ring with wings and a fin
            var pen = PenOf(fg, p.LinePen);
            var rr = 6 * s;
            ctx.DrawEllipse(null, p.ShadowPen, new Point(cx, cy), rr, rr);
            ctx.DrawEllipse(null, pen, new Point(cx, cy), rr, rr);
            ctx.DrawLine(pen, new Point(cx - rr, cy), new Point(cx - 20 * s, cy));
            ctx.DrawLine(pen, new Point(cx + rr, cy), new Point(cx + 20 * s, cy));
            ctx.DrawLine(pen, new Point(cx, cy - rr), new Point(cx, cy - 14 * s));
            return new Rect(cx - 22 * s, cy - 16 * s, 44 * s, 24 * s);
        }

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

        ctx.DrawGeometry(null, p.AircraftShadow, wing);
        ctx.DrawGeometry(null, PenOf(fg, p.AircraftPen, round: true), wing);
        return new Rect(cx - 72 * s, cy - 4 * s, 144 * s, 18 * s);
    }

    /// <summary>The heading strip or compass arc; returns where.</summary>
    private static Rect DrawHeading(DrawingContext ctx, HudPalette p, HudModel m, double w, double scale, IBrush? fg)
    {
        if (p.Theme.Heading == HudHeadingStyle.Arc)
            return DrawHeadingArc(ctx, p, m, w, scale, fg);
        DrawHeadingTape(ctx, p, m, w, scale, fg);
        return new Rect(0, 0, w, 26 * scale);
    }

    private static void DrawHeadingTape(DrawingContext ctx, HudPalette p, HudModel m, double w, double scale, IBrush? fg = null)
    {
        var th = 24 * scale;
        ctx.FillRectangle(p.TapeBg, new Rect(0, 0, w, th));
        var span = 90.0; // degrees visible across the width
        var ppd = w / span;
        var hdg = Normalize(m.Heading);
        var thin = PenOf(fg, p.ThinPen);
        if (p.BorderPen != null)
            ctx.DrawLine(PenOf(fg, p.BorderPen), new Point(0, th), new Point(w, th));

        for (var d = (int)Math.Floor(hdg - span / 2) - 1; d <= hdg + span / 2 + 1; d++)
        {
            if (d % 5 != 0)
                continue;
            var x = w / 2 + (d - hdg) * ppd;
            var n = (int)Normalize(d);
            var tall = n % 15 == 0;
            ctx.DrawLine(thin, new Point(x, th), new Point(x, th - (tall ? 8 : 4) * scale));
            if (tall)
            {
                var label = CompassLabel(n);
                var t = Text(p, label, 11 * scale, fg ?? p.Fg, label.Length <= 2 && !char.IsDigit(label[0]) ? p.FaceBold : p.Face);
                ctx.DrawText(t.Fill, new Point(x - t.Width / 2, 2 * scale));
            }
        }

        // target heading and bearing to waypoint
        Marker(m.TargetHeading, p.Danger);
        Marker(m.NavBearing, p.Target);

        var box = Text(p, ((int)Math.Round(hdg) % 360).ToString("000", CultureInfo.InvariantCulture), 13 * scale, fg ?? p.Fg, p.FaceBold);
        var br = new Rect(w / 2 - box.Width / 2 - 6 * scale, 0, box.Width + 12 * scale, th + 2 * scale);
        ctx.FillRectangle(p.BoxBg, br, p.Radius);
        if (p.BorderPen != null)
            ctx.DrawRectangle(null, PenOf(fg, p.BorderPen), br, p.Radius, p.Radius);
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

    /// <summary>
    /// A compass arc across the top: ticks every 5° and labels every 15° outside it (clear of the roll scale
    /// inside), a pointer under its top and the heading boxed over it.
    /// </summary>
    private static Rect DrawHeadingArc(DrawingContext ctx, HudPalette p, HudModel m, double w, double scale, IBrush? fg)
    {
        var s = scale;
        var span = 40.0; // degrees either side of the heading
        var radius = 220 * s;
        var acx = w / 2;
        var top = 30 * s;
        var acy = top + radius;
        var hdg = Normalize(m.Heading);
        var pen = PenOf(fg, p.LinePen);
        var thin = PenOf(fg, p.ThinPen);

        Point On(double deg, double r)
        {
            var a = deg * Math.PI / 180;
            return new Point(acx + Math.Sin(a) * r, acy - Math.Cos(a) * r);
        }

        // the heading box at the top of the arc: labels under it are left out
        var box = Text(p, ((int)Math.Round(hdg) % 360).ToString("000", CultureInfo.InvariantCulture), 13 * s, fg ?? p.Fg, p.FaceBold);
        var br = new Rect(acx - box.Width / 2 - 9 * s, 1 * s, box.Width + 18 * s, Math.Max(box.Height + 2 * s, top - 6 * s));

        // the arc, in short straight pieces (no geometry to build each frame)
        var prev = On(-span, radius);
        for (var a = -span + 4; a <= span + 0.01; a += 4)
        {
            var next = On(a, radius);
            ctx.DrawLine(p.ShadowPen, prev, next);
            ctx.DrawLine(pen, prev, next);
            prev = next;
        }

        for (var d = (int)Math.Ceiling(hdg - span); d <= hdg + span; d++)
        {
            if (d % 5 != 0)
                continue;
            var n = (int)Normalize(d);
            var tall = n % 15 == 0;
            var off = d - hdg;
            ctx.DrawLine(thin, On(off, radius), On(off, radius + (tall ? 9 : 5) * s));
            if (!tall)
                continue;
            var label = CompassLabel(n);
            var t = Text(p, label, 11 * s, fg ?? p.Fg, label.Length <= 2 && !char.IsDigit(label[0]) ? p.FaceBold : p.Face);
            var at = On(off, radius + 11 * s + t.Height / 2);
            if (Math.Abs(at.X - acx) < br.Width / 2 + t.Width / 2 + 2 * s)
                continue;
            Outlined(ctx, p, t, new Point(at.X - t.Width / 2, at.Y - t.Height / 2));
        }

        Marker(m.TargetHeading, p.Danger);
        Marker(m.NavBearing, p.Target);

        // the pointer under the arc and the heading over it (hiding the labels next to it)
        ctx.DrawLine(pen, new Point(acx - 5 * s, top + 8 * s), new Point(acx, top + 2 * s));
        ctx.DrawLine(pen, new Point(acx + 5 * s, top + 8 * s), new Point(acx, top + 2 * s));
        ctx.FillRectangle(p.BoxBg, br, (float)Math.Min(p.Radius, br.Height / 2));
        if (p.BorderPen != null)
            ctx.DrawRectangle(null, PenOf(fg, p.BorderPen), br, (float)Math.Min(p.Radius, br.Height / 2), (float)Math.Min(p.Radius, br.Height / 2));
        ctx.DrawText(box.Fill, new Point(acx - box.Width / 2, br.Y + (br.Height - box.Height) / 2));

        var half = Math.Sin(span * Math.PI / 180) * radius + 8 * s;
        return new Rect(acx - half, 0, 2 * half, top + radius * (1 - Math.Cos(span * Math.PI / 180)) + 8 * s);

        void Marker(double bearing, IBrush brush)
        {
            var delta = NormalizeSigned(bearing - hdg);
            if (Math.Abs(delta) > span)
                return;
            ctx.DrawEllipse(brush, null, On(delta, radius - 5 * s), 3.5 * s, 3.5 * s);
        }
    }

    private static string CompassLabel(int n) => n switch
    {
        0 => "N", 45 => "NE", 90 => "E", 135 => "SE", 180 => "S", 225 => "SW", 270 => "W", 315 => "NW",
        _ => n.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>Speed in the theme's style, on the left; returns where.</summary>
    private static Rect DrawSpeed(DrawingContext ctx, Frame f, IBrush? fg)
    {
        var (p, m, s, cy) = (f.P, f.M, f.S, f.Cy);
        switch (p.Theme.Gauges)
        {
            case HudGaugeStyle.Box:
                return DrawGaugeBox(ctx, p, 4 * s, cy, Core.Localization.L.Tr("SPD"), m.Groundspeed, m.SpeedUnit,
                    m.TargetSpeed > 0 ? "> " + m.TargetSpeed.ToString("0.0", CultureInfo.InvariantCulture) : null, p.Target, s, fg, left: true);
            case HudGaugeStyle.Dial:
                return DrawDial(ctx, p, new Point(42 * s, cy), 36 * s, m.Groundspeed, 50, m.SpeedUnit, m.TargetSpeed > 0 ? m.TargetSpeed : double.NaN, s, fg);
            default:
                DrawSpeedTape(ctx, p, m, f.H, cy, s, fg);
                return new Rect(2 * s, f.TapeTop - 14 * s, 60 * s, f.TapeBottom - f.TapeTop + 14 * s);
        }
    }

    /// <summary>Altitude in the theme's style, on the right, with the climb bar; returns where.</summary>
    private static Rect DrawAltitude(DrawingContext ctx, Frame f, IBrush? fg)
    {
        var (p, m, s, cy, w) = (f.P, f.M, f.S, f.Cy, f.W);
        Rect r;
        switch (p.Theme.Gauges)
        {
            case HudGaugeStyle.Box:
                var vs = m.VerticalSpeed;
                r = DrawGaugeBox(ctx, p, w - 18 * s - 66 * s, cy, Core.Localization.L.Tr("ALT"), m.Altitude, m.AltUnit,
                    (vs >= 0 ? "+" : "") + vs.ToString("0.0", CultureInfo.InvariantCulture), vs >= 0 ? p.Good : p.Warning, s, fg, left: false);
                break;
            case HudGaugeStyle.Dial:
                r = DrawDial(ctx, p, new Point(w - 52 * s, cy), 36 * s, m.Altitude, 100, m.AltUnit,
                    m.TargetAltitude != 0 ? m.TargetAltitude : double.NaN, s, fg);
                break;
            default:
                DrawAltTape(ctx, p, m, w, f.H, cy, s, fg);
                return new Rect(w - 66 * s, f.TapeTop - 14 * s, 66 * s, f.TapeBottom - f.TapeTop + 14 * s);
        }

        DrawClimbBar(ctx, p, m, w, cy, f.TapeTop, f.TapeBottom, s);
        return r.Union(new Rect(w - 8 * s, f.TapeTop, 5 * s, f.TapeBottom - f.TapeTop));
    }

    private static void DrawSpeedTape(DrawingContext ctx, HudPalette p, HudModel m, double h, double cy, double scale, IBrush? fg = null)
    {
        var tw = 54 * scale;
        var top = 34 * scale;
        var bottom = h - 64 * scale;
        DrawVerticalTape(ctx, p, new Rect(4 * scale, top, tw, bottom - top), cy, m.Groundspeed, 5, 2, scale, leftAligned: true, fg);
        if (m.TargetSpeed > 0)
            TapeBug(ctx, p, 4 * scale + tw, cy, m.TargetSpeed - m.Groundspeed, (bottom - top) / 40, scale);
        Label(ctx, p, m.SpeedUnit, new Point(6 * scale, top - 2), 10 * scale, fg ?? p.Fg);
    }

    private static void DrawAltTape(DrawingContext ctx, HudPalette p, HudModel m, double w, double h, double cy, double scale, IBrush? fg = null)
    {
        var tw = 54 * scale;
        var top = 34 * scale;
        var bottom = h - 64 * scale;
        var x = w - tw - 10 * scale;
        DrawVerticalTape(ctx, p, new Rect(x, top, tw, bottom - top), cy, m.Altitude, 10, 2, scale, leftAligned: false, fg);
        Label(ctx, p, m.AltUnit, new Point(x + 2 * scale, top - 2), 10 * scale, fg ?? p.Fg);
        DrawClimbBar(ctx, p, m, w, cy, top, bottom, scale);
    }

    /// <summary>Vertical speed bar at the right edge, ±5 m/s full scale.</summary>
    private static void DrawClimbBar(DrawingContext ctx, HudPalette p, HudModel m, double w, double cy, double top, double bottom, double scale)
    {
        var vsH = (bottom - top) / 2;
        var vs = Math.Clamp(m.VerticalSpeed, -5, 5) / 5 * vsH;
        var bx = w - 8 * scale;
        ctx.FillRectangle(p.TapeBg, new Rect(bx, top, 5 * scale, bottom - top));
        ctx.FillRectangle(m.VerticalSpeed >= 0 ? p.Good : p.Warning,
            vs >= 0 ? new Rect(bx, cy - vs, 5 * scale, vs) : new Rect(bx, cy, 5 * scale, -vs));
    }

    private static void DrawVerticalTape(DrawingContext ctx, HudPalette p, Rect r, double cy, double value, int major, int minor, double scale, bool leftAligned, IBrush? fg = null)
    {
        ctx.FillRectangle(p.TapeBg, r, p.Radius + 1);
        if (p.BorderPen != null)
            ctx.DrawRectangle(null, PenOf(fg, p.BorderPen), r, p.Radius + 1, p.Radius + 1);
        var ppu = r.Height / (major * 4.0);
        var thin = PenOf(fg, p.ThinPen);
        using (ctx.PushClip(r))
        {
            var first = (int)Math.Floor((value - r.Height / 2 / ppu) / minor) * minor;
            for (var v = first; v <= value + r.Height / 2 / ppu + minor; v += minor)
            {
                var y = cy - (v - value) * ppu;
                var isMajor = v % major == 0;
                var len = (isMajor ? 10 : 5) * scale;
                var x0 = leftAligned ? r.Right - len : r.Left;
                ctx.DrawLine(thin, new Point(x0, y), new Point(x0 + len, y));
                if (isMajor)
                {
                    var t = Text(p, v.ToString(CultureInfo.InvariantCulture), 11 * scale, fg ?? p.Fg, p.Face);
                    var tx = leftAligned ? r.Right - len - 3 * scale - t.Width : r.Left + len + 3 * scale;
                    ctx.DrawText(t.Fill, new Point(tx, y - t.Height / 2));
                }
            }
        }

        var box = Text(p, value.ToString(Math.Abs(value) < 100 ? "0.0" : "0", CultureInfo.InvariantCulture), 14 * scale, fg ?? p.Fg, p.FaceBold);
        var bh = box.Height + 6 * scale;
        var br = new Rect(r.X - 2 * scale, cy - bh / 2, r.Width + 4 * scale, bh);
        ctx.FillRectangle(p.BoxBg, br, p.Radius);
        ctx.DrawRectangle(null, thin, br, p.Radius, p.Radius);
        ctx.DrawText(box.Fill, new Point(leftAligned ? br.Right - box.Width - 6 * scale : br.X + 6 * scale, cy - box.Height / 2));
    }

    /// <summary>A boxed digital readout: name and unit small on top, the value large, a note below.</summary>
    private static Rect DrawGaugeBox(DrawingContext ctx, HudPalette p, double x, double cy, string name, double value, string unit,
        string? note, IBrush noteBrush, double s, IBrush? fg, bool left)
    {
        var head = Text(p, name + " " + unit, 10 * s, fg ?? p.Fg, p.Face);
        var big = Text(p, value.ToString(Math.Abs(value) < 100 ? "0.0" : "0", CultureInfo.InvariantCulture), 20 * s, fg ?? p.Fg, p.FaceBold);
        var small = note == null ? null : Text(p, note, 10 * s, noteBrush, p.Face);
        var pad = 6 * s;
        var bw = Math.Max(66 * s, Math.Max(head.Width, big.Width) + 2 * pad);
        var bh = head.Height + big.Height + (small?.Height ?? 0) + pad;
        if (!left)
            x = x + 66 * s - bw;
        var box = new Rect(x, cy - bh / 2, bw, bh);
        ctx.FillRectangle(p.BoxBg, box, p.Radius);
        ctx.DrawRectangle(null, PenOf(fg, p.BorderPen ?? p.ThinPen), box, p.Radius, p.Radius);
        var y = box.Y + pad / 2;
        Outlined(ctx, p, head, new Point(left ? box.X + pad : box.Right - pad - head.Width, y));
        y += head.Height;
        Outlined(ctx, p, big, new Point(left ? box.Right - pad - big.Width : box.X + pad, y));
        y += big.Height;
        if (small != null)
            Outlined(ctx, p, small, new Point(left ? box.Right - pad - small.Width : box.X + pad, y));
        return box;
    }

    /// <summary>
    /// A round dial: ticks round the rim, a needle turning once per <paramref name="revolution"/> units (as an
    /// altimeter's), the target as a dot on the rim and the exact value boxed in the middle.
    /// </summary>
    private static Rect DrawDial(DrawingContext ctx, HudPalette p, Point c, double r, double value, int revolution, string unit,
        double target, double s, IBrush? fg)
    {
        ctx.DrawEllipse(p.TapeBg, PenOf(fg, p.BorderPen ?? p.ThinPen), c, r, r);
        var thin = PenOf(fg, p.ThinPen);

        Point On(double units, double radius)
        {
            var a = (units / revolution * 360 - 90) * Math.PI / 180;
            return new Point(c.X + Math.Cos(a) * radius, c.Y + Math.Sin(a) * radius);
        }

        for (var i = 0; i < 20; i++)
        {
            var u = i * revolution / 20.0;
            var major = i % 2 == 0;
            ctx.DrawLine(thin, On(u, r - 1), On(u, r - (major ? 7 : 4) * s));
            if (i % 4 != 0)
                continue;
            var t = Text(p, u.ToString("0", CultureInfo.InvariantCulture), 8.5 * s, fg ?? p.Fg, p.Face);
            var at = On(u, r - 13 * s);
            ctx.DrawText(t.Fill, new Point(at.X - t.Width / 2, at.Y - t.Height / 2));
        }

        if (!double.IsNaN(target))
            ctx.DrawEllipse(p.Target, null, On(Wrap(target), r + 3 * s), 3 * s, 3 * s);

        var needle = PenOf(fg ?? p.Accent, p.AircraftPen, round: true, thickness: Math.Round(Math.Max(2, 1.6 * s) * 4) / 4);
        var tip = On(Wrap(value), r - 4 * s);
        var tail = On(Wrap(value) + revolution / 2.0, 6 * s);
        ctx.DrawLine(p.ShadowPen, tail, tip);
        ctx.DrawLine(needle, tail, tip);

        // the exact value over the hub
        var v = Text(p, value.ToString(Math.Abs(value) < 100 ? "0.0" : "0", CultureInfo.InvariantCulture), 12 * s, fg ?? p.Fg, p.FaceBold);
        var u2 = Text(p, unit, 8 * s, fg ?? p.Fg, p.Face);
        var bw = Math.Max(v.Width, u2.Width) + 8 * s;
        var bh = v.Height + u2.Height;
        var box = new Rect(c.X - bw / 2, c.Y - bh / 2 + 6 * s, bw, bh);
        ctx.FillRectangle(p.BoxBg, box, (float)Math.Min(p.Radius, bh / 2));
        ctx.DrawText(v.Fill, new Point(c.X - v.Width / 2, box.Y));
        ctx.DrawText(u2.Fill, new Point(c.X - u2.Width / 2, box.Y + v.Height));
        return new Rect(c.X - r - 4 * s, c.Y - r - 4 * s, 2 * r + 8 * s, 2 * r + 8 * s);

        double Wrap(double x) => ((x % revolution) + revolution) % revolution;
    }

    private static void TapeBug(DrawingContext ctx, HudPalette p, double x, double cy, double delta, double ppu, double scale)
    {
        var y = cy - Math.Clamp(delta * ppu, -cy, cy);
        ctx.FillRectangle(p.Target, new Rect(x, y - 4 * scale, 4 * scale, 8 * scale));
    }

    /// <summary>What every element of one frame needs: the model, the HUD's size and the stock measures.</summary>
    private sealed class Frame
    {
        public Frame(HudPalette p, HudModel m, double w, double h, double cx, double cy, double scale, bool edit)
        {
            P = p;
            M = m;
            W = w;
            H = h;
            Cx = cx;
            Cy = cy;
            S = scale;
            Edit = edit;
            Line = 17 * scale * p.Theme.TextScale;
            Fs = 13 * scale;
            var icons = p.Theme.Icons;
            var batt = m.BatteryRemaining >= 0
                ? $"{(icons ? "" : "Bat ")}{m.BatteryVoltage:0.00}v {m.BatteryCurrent:0.0}A {m.BatteryRemaining}%"
                : $"{(icons ? "" : "Bat ")}{m.BatteryVoltage:0.00}v {m.BatteryCurrent:0.0}A";
            if (m.CellVoltage is { } cell)
                batt += $" ({cell:0.00}v/cell)";
            Battery = batt;
            Gps = icons ? m.GpsText : "GPS: " + m.GpsText;
            // EKF and Vibe sit half way between the battery and the GPS, as in Mission Planner
            var bt = Text(p, Battery, Fs, p.Fg, p.FaceBold);
            var gt = Text(p, Gps, Fs, p.Fg, p.FaceBold);
            var bw = bt.Width + (icons ? IconSpace(HudIcon.Battery, bt.Height) : 0);
            var gw = gt.Width + (icons ? IconSpace(HudIcon.Gps, gt.Height) : 0);
            Mid = (8 * scale + bw + (w - 8 * scale - gw)) / 2;
        }

        public HudPalette P { get; }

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
            HudElementKind.Value => new Point(64 * s, 30 * s + (valueIndex + 1) * 15 * s * f.P.Theme.TextScale),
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
        return new Point(64 * scale, 30 * scale + (n + 1) * 15 * scale * HudThemes.Current.TextScale);
    }

    private enum Align
    {
        Left,
        Right,
        CenterTop,
        Center,
    }

    /// <summary>The small pictures some themes put before a label.</summary>
    private enum HudIcon
    {
        None,
        Battery,
        Gps,
        Link,
        Clock,
    }

    /// <summary>Draws one element in its stock place (the caller has moved and sized it); returns where, empty for nothing.</summary>
    private static Rect DrawElement(DrawingContext ctx, HudElement e, int valueIndex, Point a, Frame f, IBrush? fg, ref Hotspots hot)
    {
        var p = f.P;
        var m = f.M;
        var s = f.S;
        var fs = f.Fs;
        var white = fg ?? p.Fg;
        var icons = p.Theme.Icons;
        switch (e.Kind)
        {
            case HudElementKind.RollScale:
                DrawRollScale(ctx, p, m, f.Cx, f.Cy, f.H, s, fg);
                var r = f.H * 0.38;
                return new Rect(f.Cx - r * 0.87 - 12 * s, f.Cy - r - 12 * s, 2 * (r * 0.87 + 12 * s), r * 0.5 + 12 * s);
            case HudElementKind.Aircraft:
                return DrawAircraft(ctx, p, f.Cx, f.Cy, s, fg);
            case HudElementKind.HeadingTape:
                return DrawHeading(ctx, p, m, f.W, s, fg);
            case HudElementKind.SpeedTape:
                return DrawSpeed(ctx, f, fg);
            case HudElementKind.AltTape:
                return DrawAltitude(ctx, f, fg);
            case HudElementKind.Armed:
                return Put(ctx, p, m.Armed ? "ARMED" : "DISARMED", 22 * s, fg ?? p.Danger, p.FaceBold, a, Align.Center);
            case HudElementKind.LinkStatus:
                if (!m.Connected)
                    return Put(ctx, p, "NO LINK", 14 * s, fg ?? p.Warning, p.FaceBold, a, Align.CenterTop);
                if (m.LinkLost)
                    return Put(ctx, p, m.LinkLostText, 15 * s, p.Danger, p.FaceBold, a, Align.CenterTop);
                return f.Edit ? Sample(ctx, p, "NO LINK", 14 * s, fg ?? p.Warning, a, Align.CenterTop) : default;
            case HudElementKind.Prearm:
                if (m.Connected && !m.LinkLost && !m.Armed && !m.ReadyToArm)
                    return Put(ctx, p, "Not Ready to Arm", 13 * s, fg ?? p.Danger, p.FaceBold, a, Align.CenterTop);
                return f.Edit ? Sample(ctx, p, "Not Ready to Arm", 13 * s, fg ?? p.Danger, a, Align.CenterTop) : default;
            case HudElementKind.Message:
                if (!string.IsNullOrEmpty(m.Message))
                    return Put(ctx, p, m.Message, 13 * s, fg ?? p.Danger, p.FaceBold, a, Align.CenterTop);
                return f.Edit ? Sample(ctx, p, Core.Localization.L.Tr("Vehicle message"), 13 * s, fg ?? p.Danger, a, Align.CenterTop) : default;
            case HudElementKind.Airspeed:
                return Put(ctx, p, $"AS {m.Airspeed:0.0}{m.SpeedUnit}", fs, white, p.Face, a, Align.Left);
            case HudElementKind.Groundspeed:
                return Put(ctx, p, $"GS {m.Groundspeed:0.0}{m.SpeedUnit}", fs, white, p.Face, a, Align.Left);
            case HudElementKind.Mode:
                return Put(ctx, p, string.IsNullOrEmpty(m.Mode) ? "Unknown" : m.Mode, 15 * s, fg ?? (m.Armed ? p.Good : p.Danger), p.FaceBold, a, Align.Right);
            case HudElementKind.Waypoint:
                return Put(ctx, p, $"{m.WpDistance:0}{m.AltUnit}>{m.WpNumber}", fs, white, p.Face, a, Align.Right);
            case HudElementKind.TimeInAir:
                return Put(ctx, p, m.TimeInAir.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture), fs, white, p.Face, a, Align.Right,
                    icons ? HudIcon.Clock : HudIcon.None);
            case HudElementKind.Battery:
                var low = m.BatteryRemaining is >= 0 and < 20 || (m.BatteryVoltage > 0 && m.BatteryVoltage < 3);
                return Put(ctx, p, f.Battery, fs, low ? p.Danger : white, p.FaceBold, a, Align.Left,
                    icons ? HudIcon.Battery : HudIcon.None, m.BatteryRemaining >= 0 ? m.BatteryRemaining / 100.0 : 1);
            case HudElementKind.Gps:
                return Put(ctx, p, f.Gps, fs, LevelOr(p, m.GpsLevel, white), p.FaceBold, a, Align.Right, icons ? HudIcon.Gps : HudIcon.None);
            case HudElementKind.Ekf:
                return Put(ctx, p, "EKF", fs, LevelOr(p, m.EkfLevel, white), p.FaceBold, a, Align.Right);
            case HudElementKind.Vibe:
                return Put(ctx, p, "Vibe", fs, LevelOr(p, m.VibeLevel, white), p.FaceBold, a, Align.Left);
            case HudElementKind.LinkQuality:
                if (m.Connected)
                    return Put(ctx, p, $"{m.LinkQuality}%", 11 * s, m.LinkQuality < 80 ? p.Warning : white, p.Face, a, Align.Left,
                        icons ? HudIcon.Link : HudIcon.None, m.LinkQuality / 100.0);
                return f.Edit ? Sample(ctx, p, "100%", 11 * s, white, a, Align.Left) : default;
            case HudElementKind.Value:
                if (valueIndex >= 0 && valueIndex < m.UserLines.Length)
                    return Put(ctx, p, m.UserLines[valueIndex], 11.5 * s, white, p.Face, a, Align.Left);
                return f.Edit ? Sample(ctx, p, Core.Localization.L.Tr(e.DisplayName), 11.5 * s, white, a, Align.Left) : default;
            default:
                return default;
        }
    }

    /// <summary>Draws a label placed by its anchor, with the theme's icon before it; returns where.</summary>
    private static Rect Put(DrawingContext ctx, HudPalette p, string text, double size, IBrush brush, Typeface face, Point a, Align align,
        HudIcon icon = HudIcon.None, double level = 1)
    {
        var t = Text(p, text, size, brush, face);
        var iw = icon == HudIcon.None ? 0 : IconSpace(icon, t.Height);
        var width = iw + t.Width;
        var at = align switch
        {
            Align.Right => new Point(a.X - width, a.Y),
            Align.CenterTop => new Point(a.X - width / 2, a.Y),
            Align.Center => new Point(a.X - width / 2, a.Y - t.Height / 2),
            _ => a,
        };
        var rect = new Rect(at, new Size(width, t.Height));
        if (p.LabelPanel != null)
        {
            var padX = t.Height * 0.3;
            var padY = t.Height * 0.06;
            ctx.FillRectangle(p.LabelPanel, rect.Inflate(new Thickness(padX, padY)), (float)Math.Min(p.Radius, t.Height / 2));
        }

        if (icon != HudIcon.None)
            DrawIcon(ctx, p, icon, new Rect(at.X, at.Y, iw, t.Height), brush, level);
        Outlined(ctx, p, t, new Point(at.X + iw, at.Y));
        return rect;
    }

    /// <summary>The icon's width and the gap after it, for a label of this height.</summary>
    private static double IconSpace(HudIcon icon, double textHeight)
    {
        var ih = textHeight * 0.6;
        var w = icon switch
        {
            HudIcon.Battery => ih * 1.8,
            HudIcon.Gps => ih * 1.7,
            HudIcon.Link => ih * 1.1,
            _ => ih,
        };
        return w + ih * 0.45;
    }

    /// <summary>
    /// A small vector picture in the left of <paramref name="space"/>: battery filled to <paramref name="level"/>,
    /// satellite, signal bars up to <paramref name="level"/>, clock. Lines and rectangles only, nothing kept.
    /// </summary>
    private static void DrawIcon(DrawingContext ctx, HudPalette p, HudIcon icon, Rect space, IBrush brush, double level)
    {
        var ih = space.Height * 0.6;
        var y = space.Y + (space.Height - ih) / 2;
        var x = space.X;
        var lw = Math.Round(Math.Max(1, ih * 0.13) * 4) / 4;
        var pen = PenOf(brush, p.ThinPen, thickness: lw);
        var edge = PenOf(p.TextEdge, p.ThinPen, thickness: lw + 2);
        level = Math.Clamp(level, 0, 1);
        switch (icon)
        {
            case HudIcon.Battery:
            {
                var body = new Rect(x, y, ih * 1.6, ih);
                var nub = new Rect(body.Right, y + ih * 0.28, ih * 0.2, ih * 0.44);
                ctx.DrawRectangle(null, edge, body, 1.5, 1.5);
                ctx.FillRectangle(p.TextEdge, nub.Inflate(1));
                ctx.DrawRectangle(null, pen, body, 1.5, 1.5);
                ctx.FillRectangle(brush, nub);
                var inner = body.Deflate(lw + 1);
                if (level > 0 && inner.Width > 0)
                    ctx.FillRectangle(brush, inner.WithWidth(inner.Width * level));
                break;
            }

            case HudIcon.Gps:
            {
                // a satellite: body, two solar panels and their struts
                var cx = x + ih * 0.85;
                var cy = y + ih / 2;
                var b = ih * 0.38;
                var body = new Rect(cx - b / 2, cy - b / 2, b, b);
                var left = new Rect(x, cy - ih * 0.3, ih * 0.5, ih * 0.6);
                var right = new Rect(cx + ih * 0.35, cy - ih * 0.3, ih * 0.5, ih * 0.6);
                Satellite(edge);
                Satellite(pen);

                ctx.FillRectangle(brush, body);
                break;

                void Satellite(IPen pn)
                {
                    ctx.DrawLine(pn, new Point(left.Right, cy), new Point(right.Left, cy));
                    ctx.DrawRectangle(null, pn, left);
                    ctx.DrawRectangle(null, pn, right);
                }
            }

            case HudIcon.Link:
            {
                // four signal bars, filled up to the link quality
                var bw = ih * 1.1 / 4;
                for (var i = 0; i < 4; i++)
                {
                    var bh = ih * (i + 1) / 4;
                    var bar = new Rect(x + i * bw, y + ih - bh, bw * 0.7, bh);
                    if (level >= (i + 1) * 0.25 - 0.01)
                    {
                        ctx.FillRectangle(p.TextEdge, bar.Inflate(1));
                        ctx.FillRectangle(brush, bar);
                    }
                    else
                    {
                        ctx.DrawRectangle(null, pen, bar);
                    }
                }

                break;
            }

            case HudIcon.Clock:
            {
                var c = new Point(x + ih / 2, y + ih / 2);
                var r = ih / 2;
                ctx.DrawEllipse(null, edge, c, r, r);
                ctx.DrawEllipse(null, pen, c, r, r);
                ctx.DrawLine(pen, c, new Point(c.X, c.Y - r * 0.65));
                ctx.DrawLine(pen, c, new Point(c.X + r * 0.5, c.Y));
                break;
            }
        }
    }

    /// <summary>While editing: what an element that has nothing to show looks like, faded, so it can be placed.</summary>
    private static Rect Sample(DrawingContext ctx, HudPalette p, string text, double size, IBrush brush, Point a, Align align)
    {
        using (ctx.PushOpacity(0.45))
            return Put(ctx, p, text, size, brush, p.FaceBold, a, align);
    }

    /// <summary>The level's colour; OK shows the element's own colour.</summary>
    private static IBrush LevelOr(HudPalette p, HudLevel l, IBrush ok) => l switch
    {
        HudLevel.Ok => ok,
        HudLevel.Warning => p.Warning,
        _ => p.Danger,
    };

    private static readonly Dictionary<string, IBrush> ColorBrushes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<(IBrush, double, bool, bool), IPen> ColorPens = new();

    /// <summary>The element's colour; null = its stock colours.</summary>
    private static IBrush? BrushOf(string color)
    {
        if (string.IsNullOrEmpty(color))
            return null;
        lock (ColorBrushes)
        {
            if (!ColorBrushes.TryGetValue(color, out var b))
                ColorBrushes[color] = b = Color.TryParse(color, out var c) ? new SolidColorBrush(c).ToImmutable() : Brushes.White;
            return b;
        }
    }

    /// <summary>The stock pen, or one of the element's colour (or of another width) shaped the same.</summary>
    private static IPen PenOf(IBrush? brush, IPen stock, bool round = false, bool dashed = false, double thickness = 0)
    {
        if (thickness <= 0)
            thickness = stock.Thickness;
        if (brush == null)
        {
            if (thickness == stock.Thickness)
                return stock;
            brush = stock.Brush!;
        }

        lock (ColorPens)
        {
            var key = (brush, thickness, round, dashed);
            if (!ColorPens.TryGetValue(key, out var pen))
                ColorPens[key] = pen = new Pen(brush, thickness,
                    dashed ? new DashStyle([5, 4], 0) : null,
                    round ? PenLineCap.Round : PenLineCap.Flat,
                    round ? PenLineJoin.Round : PenLineJoin.Miter);
            return pen;
        }
    }

    private static void Label(DrawingContext ctx, HudPalette p, string text, Point at, double size, IBrush brush) =>
        Outlined(ctx, p, Text(p, text, size, brush, p.Face), at);

    /// <summary>A label with the theme's edge: a drop shadow, or an outline all round.</summary>
    private static void Outlined(DrawingContext ctx, HudPalette p, HudText t, Point at)
    {
        if (p.Theme.TextEdge == HudTextEdge.Outline)
        {
            // four diagonal copies: a closed outline at a third of the cost of eight
            var d = Math.Max(1, t.Height / 13);
            ctx.DrawText(t.Shadow, at + new Point(-d, -d));
            ctx.DrawText(t.Shadow, at + new Point(d, -d));
            ctx.DrawText(t.Shadow, at + new Point(-d, d));
            ctx.DrawText(t.Shadow, at + new Point(d, d));
        }
        else
        {
            ctx.DrawText(t.Shadow, at + new Point(1, 1));
        }

        ctx.DrawText(t.Fill, at);
    }

    private static HudText Text(HudPalette p, string s, double size, IBrush brush, Typeface face) => new(
        new FormattedText(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, size * p.Theme.TextScale, brush),
        new FormattedText(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, size * p.Theme.TextScale, p.TextEdge));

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
