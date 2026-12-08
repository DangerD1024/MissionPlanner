using MissionPlanner.Utilities;

namespace MissionPlanner.App.Core.ViewModels.FlightData;

/// <summary>How the HUD shows speed and altitude.</summary>
public enum HudGaugeStyle
{
    /// <summary>Moving vertical tapes with the value boxed in the middle (Mission Planner).</summary>
    Tape,

    /// <summary>Large boxed digital readouts.</summary>
    Box,

    /// <summary>Round dials with a needle and the value in the middle.</summary>
    Dial,
}

/// <summary>How the HUD shows the heading.</summary>
public enum HudHeadingStyle
{
    /// <summary>A strip across the top (Mission Planner).</summary>
    Tape,

    /// <summary>A compass arc across the top, with the heading boxed over it.</summary>
    Arc,
}

/// <summary>How the HUD draws the pitch ladder.</summary>
public enum HudLadderStyle
{
    /// <summary>Full lines every 5°, labelled every 10° (Mission Planner).</summary>
    Classic,

    /// <summary>Fighter jet style: split lines with end ticks, dashed below the horizon.</summary>
    Fighter,

    /// <summary>Short lines every 10° only.</summary>
    Minimal,
}

/// <summary>The symbol in the middle of the HUD.</summary>
public enum HudAircraftStyle
{
    /// <summary>The yellow "W" wings (Mission Planner).</summary>
    Wings,

    /// <summary>A small boresight: circle, wings and fin, in the HUD's colour.</summary>
    Boresight,
}

/// <summary>What keeps text readable over the picture.</summary>
public enum HudTextEdge
{
    /// <summary>A drop shadow down and right.</summary>
    Shadow,

    /// <summary>A dark outline all round (bright sunlight).</summary>
    Outline,
}

/// <summary>
/// A HUD visual theme: colours, line and text weights and the style of each instrument. Colours are
/// "#rrggbb" or "#aarrggbb"; empty means "none". Plain data, so the Avalonia HUD and the tests share it.
/// </summary>
public sealed record HudTheme
{
    /// <summary>Saved in the settings; never changes once released.</summary>
    public required string Id { get; init; }

    /// <summary>English name, translated where shown.</summary>
    public required string Name { get; init; }

    /// <summary>One English line on what the theme is for, translated where shown.</summary>
    public string Description { get; init; } = "";

    /// <summary>Sky and ground follow the attitude; false draws <see cref="Backdrop"/> (or nothing over video).</summary>
    public bool SkyFill { get; init; } = true;

    public string SkyTop { get; init; } = "#1f5f9e";

    public string SkyBottom { get; init; } = "#6fb3e6";

    public string GroundTop { get; init; } = "#7c9a33";

    public string GroundBottom { get; init; } = "#4b621c";

    /// <summary>The HUD options' ground colour replaces <see cref="GroundTop"/> / <see cref="GroundBottom"/>.</summary>
    public bool UsesGroundOption { get; init; } = true;

    /// <summary>Behind the overlays when there is no sky and no video.</summary>
    public string Backdrop { get; init; } = "";

    /// <summary>Lines, scales and text.</summary>
    public string Foreground { get; init; } = "#ffffff";

    /// <summary>Text shadow or outline.</summary>
    public string TextEdgeColor { get; init; } = "#96000000";

    public HudTextEdge TextEdge { get; init; } = HudTextEdge.Shadow;

    /// <summary>Under line work (roll scale, aircraft).</summary>
    public string LineShadow { get; init; } = "#78000000";

    /// <summary>Behind tapes and the heading strip.</summary>
    public string TapeBackground { get; init; } = "#6e0a0e12";

    /// <summary>Behind value boxes and the element background box.</summary>
    public string BoxBackground { get; init; } = "#e60c0f13";

    /// <summary>Outline of tapes and boxes; empty for none.</summary>
    public string PanelBorder { get; init; } = "";

    /// <summary>Corner radius of value boxes (tapes and element backgrounds are one larger).</summary>
    public double PanelRadius { get; init; } = 3;

    /// <summary>A translucent rounded panel behind every text label; empty for none.</summary>
    public string LabelPanel { get; init; } = "";

    /// <summary>The aircraft symbol and the roll pointer.</summary>
    public string Accent { get; init; } = "#ffd21f";

    public string Good { get; init; } = "#7ddc3a";

    public string Warning { get; init; } = "#ffb020";

    public string Danger { get; init; } = "#ff4d4d";

    /// <summary>Target heading/speed bugs and the waypoint bearing.</summary>
    public string Target { get; init; } = "#ff5cd6";

    /// <summary>Line widths relative to Mission Planner's.</summary>
    public double LineScale { get; init; } = 1;

    /// <summary>Text sizes relative to Mission Planner's.</summary>
    public double TextScale { get; init; } = 1;

    /// <summary>Text weight: false semi-bold labels with bold values, true everything bold.</summary>
    public bool HeavyText { get; init; }

    /// <summary>Small vector icons (battery, satellite, signal, clock) beside those labels.</summary>
    public bool Icons { get; init; }

    public HudGaugeStyle Gauges { get; init; } = HudGaugeStyle.Tape;

    public HudHeadingStyle Heading { get; init; } = HudHeadingStyle.Tape;

    public HudLadderStyle Ladder { get; init; } = HudLadderStyle.Classic;

    public HudAircraftStyle Aircraft { get; init; } = HudAircraftStyle.Wings;

    /// <summary>Roll scale ticks, degrees either side of level.</summary>
    public IReadOnlyList<int> RollTicks { get; init; } = [-60, -45, -30, -20, -10, 0, 10, 20, 30, 45, 60];

    /// <summary>Every colour of the theme by name, for checks.</summary>
    public IEnumerable<(string Name, string Value)> Colors()
    {
        yield return (nameof(SkyTop), SkyTop);
        yield return (nameof(SkyBottom), SkyBottom);
        yield return (nameof(GroundTop), GroundTop);
        yield return (nameof(GroundBottom), GroundBottom);
        yield return (nameof(Backdrop), Backdrop);
        yield return (nameof(Foreground), Foreground);
        yield return (nameof(TextEdgeColor), TextEdgeColor);
        yield return (nameof(LineShadow), LineShadow);
        yield return (nameof(TapeBackground), TapeBackground);
        yield return (nameof(BoxBackground), BoxBackground);
        yield return (nameof(PanelBorder), PanelBorder);
        yield return (nameof(LabelPanel), LabelPanel);
        yield return (nameof(Accent), Accent);
        yield return (nameof(Good), Good);
        yield return (nameof(Warning), Warning);
        yield return (nameof(Danger), Danger);
        yield return (nameof(Target), Target);
    }

    /// <summary>The colours that must be set (the others may be empty for "none").</summary>
    public static IReadOnlySet<string> RequiredColors { get; } = new HashSet<string>
    {
        nameof(Foreground), nameof(TextEdgeColor), nameof(LineShadow), nameof(TapeBackground), nameof(BoxBackground),
        nameof(Accent), nameof(Good), nameof(Warning), nameof(Danger), nameof(Target),
    };

    /// <summary>"#rgb", "#rrggbb" or "#aarrggbb".</summary>
    public static bool IsColor(string s) =>
        s.Length is 4 or 7 or 9 && s[0] == '#' && s.Skip(1).All(Uri.IsHexDigit);
}

/// <summary>
/// The HUD themes and the one in use (saved as <see cref="Key"/>). Every HUD — the DATA screen's, its own
/// window, the streamed one and the phone app's — draws with <see cref="Current"/>.
/// </summary>
public static class HudThemes
{
    public const string Key = "next_hud_theme";

    /// <summary>Mission Planner's HUD, unchanged.</summary>
    public static HudTheme Classic { get; } = new()
    {
        Id = "classic",
        Name = "Classic",
        Description = "Mission Planner's HUD",
    };

    /// <summary>Softer sky, thin lines, translucent rounded panels, dials and a compass arc.</summary>
    public static HudTheme Glass { get; } = new()
    {
        Id = "glass",
        Name = "Glass",
        Description = "Soft colours, translucent panels, dials and a compass arc",
        SkyTop = "#3f7fbf",
        SkyBottom = "#a6d0ef",
        GroundTop = "#8fa564",
        GroundBottom = "#5c6e3a",
        TextEdgeColor = "#70000000",
        LineShadow = "#40000000",
        TapeBackground = "#3cffffff",
        BoxBackground = "#a0121a24",
        PanelBorder = "#70ffffff",
        PanelRadius = 8,
        LabelPanel = "#5a121a24",
        Accent = "#ffc83d",
        Good = "#6ee7a0",
        Warning = "#ffc04d",
        Danger = "#ff6b6b",
        Target = "#e879f9",
        LineScale = 0.7,
        Icons = true,
        Gauges = HudGaugeStyle.Dial,
        Heading = HudHeadingStyle.Arc,
    };

    /// <summary>Monochrome green over a dark or video picture, fighter ladder, boxed readouts.</summary>
    public static HudTheme Military { get; } = new()
    {
        Id = "military",
        Name = "Military green",
        Description = "Monochrome green, no sky, fighter jet ladder, boxed speed and altitude",
        SkyFill = false,
        UsesGroundOption = false,
        Backdrop = "#08130b",
        Foreground = "#3dff6e",
        TextEdgeColor = "#b4000000",
        LineShadow = "#64000000",
        TapeBackground = "#00000000",
        BoxBackground = "#e6000000",
        PanelBorder = "#3dff6e",
        PanelRadius = 0,
        Accent = "#3dff6e",
        Good = "#3dff6e",
        // warnings keep their own colours: a pilot must not miss them
        Warning = "#ffd23d",
        Danger = "#ff5a4d",
        Target = "#b6ffc8",
        LineScale = 1.1,
        Icons = true,
        Gauges = HudGaugeStyle.Box,
        Heading = HudHeadingStyle.Tape,
        Ladder = HudLadderStyle.Fighter,
        Aircraft = HudAircraftStyle.Boresight,
    };

    /// <summary>Large bold outlined text, strong colours, fewer lines: readable in sunlight.</summary>
    public static HudTheme HighContrast { get; } = new()
    {
        Id = "contrast",
        Name = "High contrast",
        Description = "Large outlined text and few lines, for bright sunlight",
        SkyTop = "#003a8c",
        SkyBottom = "#1f6fd1",
        GroundTop = "#7a4a12",
        GroundBottom = "#4a2c08",
        TextEdgeColor = "#ff000000",
        TextEdge = HudTextEdge.Outline,
        LineShadow = "#ff000000",
        TapeBackground = "#a0000000",
        BoxBackground = "#f0000000",
        PanelBorder = "#ffffff",
        Accent = "#ffe600",
        Good = "#4dff4d",
        Warning = "#ffb000",
        Danger = "#ff3030",
        Target = "#ff40ff",
        LineScale = 1.6,
        TextScale = 1.25,
        HeavyText = true,
        Icons = true,
        Gauges = HudGaugeStyle.Box,
        Heading = HudHeadingStyle.Tape,
        Ladder = HudLadderStyle.Minimal,
        RollTicks = [-60, -30, 0, 30, 60],
    };

    public static IReadOnlyList<HudTheme> All { get; } = [Classic, Glass, Military, HighContrast];

    private static HudTheme? _current;
    private static long _version;

    /// <summary>The theme with this id; Classic for an unknown or empty one.</summary>
    public static HudTheme Find(string? id) =>
        All.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase)) ?? Classic;

    /// <summary>The theme every HUD draws with. Setting it saves it and redraws the HUDs.</summary>
    public static HudTheme Current
    {
        get => _current ??= Find(Settings.Instance[Key]);
        set
        {
            if (ReferenceEquals(value, _current) && Settings.Instance[Key] == value.Id)
                return;
            _current = value;
            Settings.Instance[Key] = value.Id;
            Settings.Instance.Save();
            Interlocked.Increment(ref _version);
            Changed?.Invoke(null, EventArgs.Empty);
        }
    }

    /// <summary>Moves on every change of <see cref="Current"/>, so a HUD knows to redraw.</summary>
    public static long Version => Interlocked.Read(ref _version);

    /// <summary>Raised after <see cref="Current"/> changes.</summary>
    public static event EventHandler? Changed;

    /// <summary>Reads the saved theme again (tests, or settings replaced underneath).</summary>
    public static void Reload()
    {
        _current = null;
        Interlocked.Increment(ref _version);
    }
}
