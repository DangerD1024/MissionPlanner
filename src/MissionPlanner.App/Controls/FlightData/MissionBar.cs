using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using MissionPlanner.App.Core.ViewModels.FlightData;

namespace MissionPlanner.App.Controls.FlightData;

/// <summary>
/// Mission Planner's distance bar: the mission route laid out by distance, a yellow dot per waypoint
/// (larger once passed, ringed for the one being flown to) and the vehicle's progress along it.
/// </summary>
public sealed class MissionBar : Control
{
    public static readonly StyledProperty<MissionBarModel?> ModelProperty =
        AvaloniaProperty.Register<MissionBar, MissionBarModel?>(nameof(Model));

    /// <summary>The bar itself (the theme's line colour over the map panels).</summary>
    public static readonly StyledProperty<IBrush?> TrackBrushProperty =
        AvaloniaProperty.Register<MissionBar, IBrush?>(nameof(TrackBrush));

    /// <summary>The part of the route already flown.</summary>
    public static readonly StyledProperty<IBrush?> FlownBrushProperty =
        AvaloniaProperty.Register<MissionBar, IBrush?>(nameof(FlownBrush));

    /// <summary>The vehicle's marker and the ring round the waypoint being flown to.</summary>
    public static readonly StyledProperty<IBrush?> MarkerBrushProperty =
        AvaloniaProperty.Register<MissionBar, IBrush?>(nameof(MarkerBrush));

    private static readonly IBrush DefaultTrack = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255));
    private static readonly IBrush DefaultFlown = new SolidColorBrush(Color.FromArgb(160, 255, 255, 255));
    private static readonly IBrush Dot = new SolidColorBrush(Color.Parse("#ffd400"));
    private static readonly IPen DotEdge = new Pen(new SolidColorBrush(Color.FromArgb(170, 0, 0, 0)), 1);
    private static readonly IPen MarkerEdge = new Pen(new SolidColorBrush(Color.FromArgb(170, 0, 0, 0)), 1);

    private const double BarHeight = 6;
    private const double DotRadius = 3.5;
    private const double ReachedRadius = 5.5;

    static MissionBar()
    {
        AffectsRender<MissionBar>(ModelProperty, TrackBrushProperty, FlownBrushProperty, MarkerBrushProperty);
    }

    public MissionBar()
    {
        Height = 24;
        MinWidth = 80;
    }

    public MissionBarModel? Model
    {
        get => GetValue(ModelProperty);
        set => SetValue(ModelProperty, value);
    }

    public IBrush? TrackBrush
    {
        get => GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    public IBrush? FlownBrush
    {
        get => GetValue(FlownBrushProperty);
        set => SetValue(FlownBrushProperty, value);
    }

    public IBrush? MarkerBrush
    {
        get => GetValue(MarkerBrushProperty);
        set => SetValue(MarkerBrushProperty, value);
    }

    public override void Render(DrawingContext ctx)
    {
        var m = Model;
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (m == null || m.Total <= 0 || w < 20 || h < 12)
            return;

        // room at the ends for the largest dot and its ring
        const double pad = ReachedRadius + 3;
        var left = pad;
        var width = w - 2 * pad;
        // the bar sits low enough for the vehicle's marker above it
        var mid = Math.Max(h / 2, h - ReachedRadius - 4);
        var bar = new Rect(left, mid - BarHeight / 2, width, BarHeight);
        ctx.DrawRectangle(TrackBrush ?? DefaultTrack, null, bar, BarHeight / 2, BarHeight / 2);

        double X(double distance) => left + width * Math.Clamp(distance / m.Total, 0, 1);

        if (m.ShowFlown && m.Flown > 0)
            ctx.DrawRectangle(FlownBrush ?? DefaultFlown, null, new Rect(left, bar.Y, X(m.Flown) - left, BarHeight),
                BarHeight / 2, BarHeight / 2);

        var marker = MarkerBrush ?? Brushes.White;
        foreach (var p in m.Points)
        {
            var r = p.Reached ? ReachedRadius : DotRadius;
            var c = new Point(X(p.Distance), mid);
            ctx.DrawEllipse(Dot, DotEdge, c, r, r);
            if (p.Seq == m.CurrentWp && m.CurrentWp > 0)
                ctx.DrawEllipse(null, new Pen(marker, 1.5), c, r + 2.5, r + 2.5);
        }

        if (!m.ShowFlown)
            return;

        // the vehicle: a small marker pointing down onto the bar
        var x = X(m.Flown);
        var tip = mid - BarHeight / 2;
        var top = Math.Max(0, tip - 9);
        var tri = new StreamGeometry();
        using (var g = tri.Open())
        {
            g.BeginFigure(new Point(x - 5.5, top), true);
            g.LineTo(new Point(x + 5.5, top));
            g.LineTo(new Point(x, tip));
            g.EndFigure(true);
        }

        ctx.DrawGeometry(marker, MarkerEdge, tri);
    }
}
