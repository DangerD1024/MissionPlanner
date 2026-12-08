using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using MissionPlanner.App.Core.ViewModels.FlightData;

namespace MissionPlanner.App.Controls;

/// <summary>
/// A <see cref="HudTheme"/> turned into the brushes, pens and typefaces the <see cref="Hud"/> draws with.
/// Made once per theme and kept, so a frame allocates nothing for it.
/// </summary>
internal sealed class HudPalette
{
    private static readonly Dictionary<HudTheme, HudPalette> Made = new(ReferenceEqualityComparer.Instance);

    /// <summary>The palette of a theme, made on first use.</summary>
    public static HudPalette For(HudTheme theme)
    {
        lock (Made)
        {
            if (!Made.TryGetValue(theme, out var p))
                Made[theme] = p = new HudPalette(theme);
            return p;
        }
    }

    private HudPalette(HudTheme t)
    {
        Theme = t;
        if (t.SkyFill)
        {
            Sky = Gradient(Parse(t.SkyTop), Parse(t.SkyBottom));
            Ground = Gradient(Parse(t.GroundTop), Parse(t.GroundBottom));
        }

        Backdrop = Solid(t.Backdrop);
        Fg = Solid(t.Foreground)!;
        TextEdge = Solid(t.TextEdgeColor)!;
        TapeBg = Solid(t.TapeBackground)!;
        BoxBg = Solid(t.BoxBackground)!;
        LabelPanel = Solid(t.LabelPanel);
        Accent = Solid(t.Accent)!;
        Good = Solid(t.Good)!;
        Warning = Solid(t.Warning)!;
        Danger = Solid(t.Danger)!;
        Target = Solid(t.Target)!;
        Radius = (float)t.PanelRadius;

        var ls = t.LineScale;
        LinePen = new ImmutablePen(Fg.ToImmutable(), 1.6 * ls);
        ThinPen = new ImmutablePen(Fg.ToImmutable(), 1 * ls);
        var lineShadow = Parse(t.LineShadow);
        ShadowPen = new ImmutablePen(new ImmutableSolidColorBrush(lineShadow), 3.2 * ls);
        AircraftPen = new ImmutablePen(Accent.ToImmutable(), 4 * ls, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        // the aircraft's shadow is a little darker than the lines'
        var aircraftShadow = Color.FromArgb((byte)Math.Min(255, lineShadow.A + 40), lineShadow.R, lineShadow.G, lineShadow.B);
        AircraftShadow = new ImmutablePen(new ImmutableSolidColorBrush(aircraftShadow), 7 * ls, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        DashPen = new ImmutablePen(Fg.ToImmutable(), 1.3 * ls, new ImmutableDashStyle([5, 4], 0));
        if (t.PanelBorder.Length > 0)
            BorderPen = new ImmutablePen(new ImmutableSolidColorBrush(Parse(t.PanelBorder)), Math.Max(1, ls));

        Face = new Typeface(FontFamily.Default, FontStyle.Normal, t.HeavyText ? FontWeight.Bold : FontWeight.SemiBold);
        FaceBold = new Typeface(FontFamily.Default, FontStyle.Normal, t.HeavyText ? FontWeight.ExtraBold : FontWeight.Bold);
    }

    public HudTheme Theme { get; }

    /// <summary>Null when the theme has no sky (then <see cref="Backdrop"/>).</summary>
    public IBrush? Sky { get; }

    public IBrush? Ground { get; }

    public IBrush? Backdrop { get; }

    public IBrush Fg { get; }

    public IBrush TextEdge { get; }

    public IBrush TapeBg { get; }

    public IBrush BoxBg { get; }

    public IBrush? LabelPanel { get; }

    public IBrush Accent { get; }

    public IBrush Good { get; }

    public IBrush Warning { get; }

    public IBrush Danger { get; }

    public IBrush Target { get; }

    /// <summary>Corner radius of boxes (tapes one larger).</summary>
    public float Radius { get; }

    public IPen LinePen { get; }

    public IPen ThinPen { get; }

    public IPen ShadowPen { get; }

    public IPen AircraftPen { get; }

    public IPen AircraftShadow { get; }

    /// <summary>Negative pitch lines of the fighter ladder.</summary>
    public IPen DashPen { get; }

    /// <summary>Outline of tapes and boxes, or null.</summary>
    public IPen? BorderPen { get; }

    public Typeface Face { get; }

    public Typeface FaceBold { get; }

    private string _groundKey = "";
    private IBrush? _ground;

    /// <summary>The ground: the theme's, or the HUD options colour shaded the same way.</summary>
    public IBrush? GroundFor(string color)
    {
        if (Ground == null || !Theme.UsesGroundOption || color.Length == 0)
            return Ground;
        lock (this)
        {
            if (color == _groundKey && _ground != null)
                return _ground;
            _groundKey = color;
            if (!Color.TryParse(color, out var c))
                return _ground = Ground;
            var dark = Color.FromRgb((byte)(c.R * 0.62), (byte)(c.G * 0.62), (byte)(c.B * 0.62));
            return _ground = Gradient(c, dark);
        }
    }

    private static IBrush Gradient(Color top, Color bottom) => new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops = { new GradientStop(top, 0), new GradientStop(bottom, 1) },
    };

    private static Color Parse(string s) => Color.TryParse(s, out var c) ? c : Colors.White;

    private static IBrush? Solid(string s) => s.Length == 0 ? null : new ImmutableSolidColorBrush(Parse(s));
}
