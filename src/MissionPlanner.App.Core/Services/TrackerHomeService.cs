using System.Globalization;
using MissionPlanner.Utilities;

namespace MissionPlanner.App.Core.Services;

/// <summary>Where the antenna tracker stands.</summary>
/// <param name="Alt">Metres above sea level.</param>
public sealed record TrackerHome(double Lat, double Lng, double Alt);

/// <summary>
/// The antenna tracker's position (Mission Planner's "Tracker Home", set from the PLAN map's menu): what
/// SETUP > Antenna Tracker points from, drawn on the DATA and PLAN maps. Kept in the settings, so it
/// survives a restart (Mission Planner forgot it). Set from any thread.
/// </summary>
public sealed class TrackerHomeService
{
    public const string SettingsKey = "next_tracker_home";

    private TrackerHome? _current = Parse(Settings.Instance[SettingsKey]);

    /// <summary>The tracker's position, or null when none was set.</summary>
    public TrackerHome? Current => Volatile.Read(ref _current);

    /// <summary>Raised (on the thread that changed it) when the position is set or cleared.</summary>
    public event EventHandler? Changed;

    public void Set(TrackerHome home)
    {
        ArgumentNullException.ThrowIfNull(home);
        Volatile.Write(ref _current, home);
        Settings.Instance[SettingsKey] = Format(home);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Clear()
    {
        Settings.Instance.Remove(SettingsKey);
        if (Interlocked.Exchange(ref _current, null) != null)
            Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>"lat,lng,alt" in invariant culture.</summary>
    internal static string Format(TrackerHome h) =>
        string.Join(",", new[] { h.Lat, h.Lng, h.Alt }.Select(v => v.ToString("R", CultureInfo.InvariantCulture)));

    internal static TrackerHome? Parse(string? text)
    {
        var parts = text?.Split(',');
        if (parts is not { Length: 3 })
            return null;
        var values = new double[3];
        for (var i = 0; i < 3; i++)
        {
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]) || !double.IsFinite(values[i]))
                return null;
        }

        if (Math.Abs(values[0]) > 90 || Math.Abs(values[1]) > 180 || values[0] == 0 && values[1] == 0)
            return null;
        return new TrackerHome(values[0], values[1], values[2]);
    }
}
