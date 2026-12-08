using System.Globalization;
using MissionPlanner.App.Core.Synthetic;

namespace MissionPlanner.App.Core.ViewModels.Logs;

/// <summary>A position of the vehicle in a log: degrees, metres above mean sea level (or above home, see <see cref="FlightTrack.AltitudeReference"/>).</summary>
public readonly record struct FlightPosition(double Time, double Lat, double Lng, double Alt);

/// <summary>An attitude sample, degrees (yaw 0..360, clockwise from north).</summary>
public readonly record struct FlightAttitude(double Time, double Roll, double Pitch, double Yaw);

/// <summary>Where the vehicle was and how it was turned at one time of the log (interpolated).</summary>
public readonly record struct FlightState(double Time, double Lat, double Lng, double Alt, double Roll, double Pitch, double Yaw, bool HasAttitude);

/// <summary>A stretch of the log flown in one mode, with its colour (#rrggbb).</summary>
public sealed record FlightModeSpan(double Start, double End, string Name, string Color);

/// <summary>A mode in the 3D view's legend.</summary>
public sealed record ModeLegendItem(string Name, string Color);

/// <summary>What a mission item's altitude is measured from.</summary>
public enum MissionAltitudeFrame
{
    /// <summary>Above mean sea level.</summary>
    Absolute,

    /// <summary>Above home.</summary>
    Relative,

    /// <summary>Above the terrain under the item.</summary>
    Terrain,
}

/// <summary>A mission item with a place (waypoint, loiter, land...), as the log recorded it.</summary>
public sealed record FlightMissionItem(int Seq, int Command, double Lat, double Lng, double Alt, MissionAltitudeFrame Frame)
{
    /// <summary>"WAYPOINT", "LAND"... (MAV_CMD), or the number when unknown.</summary>
    public string CommandName =>
        Command is >= 0 and <= ushort.MaxValue
            ? ((MAVLink.MAV_CMD)(ushort)Command).ToString()
            : Command.ToString(CultureInfo.InvariantCulture);
}

/// <summary>What the track's altitudes are measured from.</summary>
public enum FlightAltitudeReference
{
    /// <summary>Above mean sea level (the terrain's reference): drawn as they are.</summary>
    Amsl,

    /// <summary>Above home, where no altitude above sea level was logged: the 3D view adds the ground height at home.</summary>
    RelativeToHome,
}

/// <summary>
/// The flight of a log for the 3D view: positions and attitudes on the log's clock (the time axis of
/// the graphs), the flight modes as coloured spans, the mission, and the vehicle's shape. Reads and
/// interpolates at any time; built by <see cref="FlightTrackExtractor"/>.
/// </summary>
public sealed class FlightTrack
{
    /// <summary>Grey of the time before the first mode change.</summary>
    public const string UnknownModeColor = "#9aa4b0";

    // well-known modes keep their colour from log to log; others take the next of the palette
    private static readonly Dictionary<string, string> KnownModeColors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["STABILIZE"] = "#4fa3e3",
        ["MANUAL"] = "#4fa3e3",
        ["ALT_HOLD"] = "#f0b429",
        ["FBWA"] = "#f0b429",
        ["LOITER"] = "#8cc63f",
        ["QLOITER"] = "#8cc63f",
        ["AUTO"] = "#e5534b",
        ["GUIDED"] = "#b07fe0",
        ["RTL"] = "#f08c3f",
        ["QRTL"] = "#f08c3f",
        ["SMART_RTL"] = "#f08c3f",
        ["LAND"] = "#3fc6c6",
        ["QLAND"] = "#3fc6c6",
        ["POSHOLD"] = "#e06fb0",
        ["QHOVER"] = "#e06fb0",
        ["ACRO"] = "#a3b4ff",
        ["CRUISE"] = "#d7d75f",
        ["FBWB"] = "#d7d75f",
        ["CIRCLE"] = "#6fd6a0",
        ["BRAKE"] = "#c08060",
        ["HOLD"] = "#c08060",
    };

    private static readonly string[] ExtraColors =
    [
        "#6fd6a0", "#ff7aa8", "#c0a0ff", "#7fd3ff", "#ffcf7f", "#a0e060", "#ff9f6f", "#80a0c0",
    ];

    public FlightTrack(IReadOnlyList<FlightPosition> positions, IReadOnlyList<FlightAttitude> attitudes,
        IReadOnlyList<(double Time, string Name)> modeChanges, IReadOnlyList<FlightMissionItem> mission,
        VehicleShape shape, FlightAltitudeReference altitudeReference, (double Lat, double Lng, double Alt)? home = null)
    {
        Positions = positions;
        Attitudes = attitudes;
        Mission = mission;
        Shape = shape;
        AltitudeReference = altitudeReference;
        Home = home;

        if (positions.Count > 0)
        {
            Start = positions[0].Time;
            End = positions[^1].Time;
            double minLat = double.MaxValue, maxLat = double.MinValue, minLng = double.MaxValue, maxLng = double.MinValue;
            double minAlt = double.MaxValue, maxAlt = double.MinValue;
            foreach (var p in positions)
            {
                minLat = Math.Min(minLat, p.Lat);
                maxLat = Math.Max(maxLat, p.Lat);
                minLng = Math.Min(minLng, p.Lng);
                maxLng = Math.Max(maxLng, p.Lng);
                minAlt = Math.Min(minAlt, p.Alt);
                maxAlt = Math.Max(maxAlt, p.Alt);
            }

            Bounds = (minLat, minLng, maxLat, maxLng);
            AltitudeRange = (minAlt, maxAlt);
        }
        else
        {
            Start = attitudes.Count > 0 ? attitudes[0].Time : 0;
            End = attitudes.Count > 0 ? attitudes[^1].Time : 0;
        }

        Modes = BuildSpans(modeChanges, Start, End);
        Legend = Modes.Where(m => m.Name.Length > 0).GroupBy(m => m.Name).Select(g => new ModeLegendItem(g.Key, g.First().Color)).ToList();
    }

    public IReadOnlyList<FlightPosition> Positions { get; }

    public IReadOnlyList<FlightAttitude> Attitudes { get; }

    /// <summary>The modes flown, in time order, covering the track from start to end (unknown at the start: an empty name).</summary>
    public IReadOnlyList<FlightModeSpan> Modes { get; }

    /// <summary>The modes in the order first flown, with their colours.</summary>
    public IReadOnlyList<ModeLegendItem> Legend { get; }

    /// <summary>Mission items with a place, by sequence number (home is item 0 when logged).</summary>
    public IReadOnlyList<FlightMissionItem> Mission { get; }

    public VehicleShape Shape { get; }

    public FlightAltitudeReference AltitudeReference { get; }

    /// <summary>Home (AMSL altitude), when the log says.</summary>
    public (double Lat, double Lng, double Alt)? Home { get; }

    /// <summary>Whether there are places to draw (two positions or more).</summary>
    public bool HasPosition => Positions.Count > 1;

    /// <summary>Time of the first and last position (seconds, the log's clock).</summary>
    public double Start { get; }

    public double End { get; }

    public (double MinLat, double MinLng, double MaxLat, double MaxLng) Bounds { get; }

    public (double Min, double Max) AltitudeRange { get; }

    /// <summary>The middle of the track's bounding box.</summary>
    public (double Lat, double Lng) Centre => ((Bounds.MinLat + Bounds.MaxLat) / 2, (Bounds.MinLng + Bounds.MaxLng) / 2);

    /// <summary>Half the diagonal of the track's bounding box, metres.</summary>
    public double Radius
    {
        get
        {
            var (lat, lng) = Centre;
            var (e, n) = new LocalFrame(lat, lng).ToLocal(Bounds.MaxLat, Bounds.MaxLng);
            return Math.Sqrt(e * e + n * n);
        }
    }

    /// <summary>The colour of a mode: well-known modes always the same, others from a palette by their order.</summary>
    public static string ModeColor(string name, int order) =>
        name.Length == 0 ? UnknownModeColor
        : KnownModeColors.TryGetValue(name.Trim(), out var c) ? c
        : ExtraColors[order % ExtraColors.Length];

    private static List<FlightModeSpan> BuildSpans(IReadOnlyList<(double Time, string Name)> changes, double start, double end)
    {
        var spans = new List<FlightModeSpan>();
        var ordered = changes.Where(c => double.IsFinite(c.Time)).OrderBy(c => c.Time).ToList();
        var colors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var unknown = 0;
        string ColorOf(string name)
        {
            if (!colors.TryGetValue(name, out var c))
            {
                var known = KnownModeColors.ContainsKey(name.Trim());
                c = ModeColor(name, known ? 0 : unknown);
                if (!known)
                    unknown++;
                colors[name] = c;
            }

            return c;
        }

        // before the first mode change the mode is not known
        if (ordered.Count == 0 || ordered[0].Time > start)
            spans.Add(new FlightModeSpan(start, ordered.Count > 0 ? Math.Max(start, Math.Min(ordered[0].Time, end)) : end, "", UnknownModeColor));

        for (var i = 0; i < ordered.Count; i++)
        {
            var (time, name) = ordered[i];
            // a mode set before the track starts (at boot, before the GPS) holds from the start
            var spanStart = Math.Max(time, start);
            var last = i + 1 == ordered.Count;
            var spanEnd = last ? Math.Max(end, spanStart) : Math.Max(ordered[i + 1].Time, spanStart);
            if (!last && spanEnd <= spanStart)
                continue; // replaced before the track starts
            // the same mode again: one span
            if (spans.Count > 0 && spans[^1].Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                spans[^1] = spans[^1] with { End = spanEnd };
            else
                spans.Add(new FlightModeSpan(spanStart, spanEnd, name, ColorOf(name)));
        }

        return spans;
    }

    /// <summary>The mode flown at a time; null before the first mode change.</summary>
    public FlightModeSpan? ModeAt(double time)
    {
        FlightModeSpan? found = null;
        foreach (var span in Modes)
        {
            if (span.Start > time)
                break;
            found = span;
        }

        return found is { Name.Length: > 0 } ? found : null;
    }

    /// <summary>Index of the last position at or before <paramref name="time"/> (0 before the start).</summary>
    public int PositionIndexAt(double time) => IndexAt(Positions, time, p => p.Time);

    private static int IndexAt<T>(IReadOnlyList<T> list, double time, Func<T, double> timeOf)
    {
        int lo = 0, hi = list.Count - 1;
        if (hi < 0 || time <= timeOf(list[0]))
            return 0;
        if (time >= timeOf(list[hi]))
            return hi;
        while (hi - lo > 1)
        {
            var mid = (lo + hi) / 2;
            if (timeOf(list[mid]) <= time)
                lo = mid;
            else
                hi = mid;
        }

        return lo;
    }

    /// <summary>The position at a time, interpolated between samples (clamped to the ends); null without positions.</summary>
    public FlightPosition? PositionAt(double time)
    {
        if (Positions.Count == 0)
            return null;
        var i = PositionIndexAt(time);
        var a = Positions[i];
        if (i + 1 >= Positions.Count || time <= a.Time)
            return a with { Time = time };
        var b = Positions[i + 1];
        var f = b.Time > a.Time ? Math.Clamp((time - a.Time) / (b.Time - a.Time), 0, 1) : 0;
        return new FlightPosition(time, Lerp(a.Lat, b.Lat, f), Lerp(a.Lng, b.Lng, f), Lerp(a.Alt, b.Alt, f));
    }

    /// <summary>The attitude at a time, interpolated (yaw the short way round); null without attitude samples.</summary>
    public FlightAttitude? AttitudeAt(double time)
    {
        if (Attitudes.Count == 0)
            return null;
        var i = IndexAt(Attitudes, time, a => a.Time);
        var a = Attitudes[i];
        if (i + 1 >= Attitudes.Count || time <= a.Time)
            return a with { Time = time };
        var b = Attitudes[i + 1];
        var f = b.Time > a.Time ? Math.Clamp((time - a.Time) / (b.Time - a.Time), 0, 1) : 0;
        return new FlightAttitude(time, Lerp(a.Roll, b.Roll, f), Lerp(a.Pitch, b.Pitch, f),
            PoseTracker.Norm360(a.Yaw + PoseTracker.WrapDeg(b.Yaw - a.Yaw) * f));
    }

    /// <summary>Position and attitude at a time; null without positions. Without attitude the yaw follows the track.</summary>
    public FlightState? StateAt(double time)
    {
        if (PositionAt(time) is not { } p)
            return null;
        if (AttitudeAt(time) is { } a)
            return new FlightState(time, p.Lat, p.Lng, p.Alt, a.Roll, a.Pitch, double.IsFinite(a.Yaw) ? a.Yaw : CourseAt(time), true);
        return new FlightState(time, p.Lat, p.Lng, p.Alt, 0, 0, CourseAt(time), false);
    }

    /// <summary>Direction of travel around a time, degrees (0 when standing still).</summary>
    public double CourseAt(double time)
    {
        if (Positions.Count < 2)
            return 0;
        var i = PositionIndexAt(time);
        var a = Positions[Math.Max(0, Math.Min(i, Positions.Count - 2))];
        var b = Positions[Math.Max(1, Math.Min(i + 1, Positions.Count - 1))];
        var (e, n) = new LocalFrame(a.Lat, a.Lng).ToLocal(b.Lat, b.Lng);
        return e == 0 && n == 0 ? 0 : PoseTracker.Norm360(Math.Atan2(e, n) * 180 / Math.PI);
    }

    private static double Lerp(double a, double b, double f) => a + (b - a) * f;
}
