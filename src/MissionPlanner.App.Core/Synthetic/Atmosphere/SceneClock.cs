namespace MissionPlanner.App.Core.Synthetic;

/// <summary>
/// The 3D view's date and time: set by hand, else the time in a log being played, else the vehicle's
/// GPS time, else the computer's clock. Readings are noted as they arrive (any thread) and run on with
/// the computer's clock between them.
/// </summary>
public sealed class SceneClock
{
    /// <summary>A vehicle time not refreshed for this long is no longer trusted.</summary>
    public static readonly TimeSpan VehicleStale = TimeSpan.FromSeconds(15);

    /// <summary>A log time not refreshed for this long (log closed or paused for long) runs on regardless.</summary>
    public static readonly TimeSpan LogStale = TimeSpan.FromSeconds(5);

    private readonly Func<DateTime> _now;
    private readonly object _gate = new();
    private (DateTime Utc, DateTime At)? _vehicle;
    private (DateTime Utc, DateTime At, bool Running)? _log;

    public SceneClock(Func<DateTime>? utcNow = null) => _now = utcNow ?? (() => DateTime.UtcNow);

    /// <summary>Whether a reported time is a real date (autopilots send 1970 without a GPS fix).</summary>
    public static bool IsPlausible(DateTime utc) => utc.Year is >= 2015 and < 2200;

    /// <summary>The vehicle's GPS time (CurrentState.gpstime from SYSTEM_TIME); ignored unless plausible.</summary>
    public void NoteVehicleTime(DateTime utc)
    {
        if (utc.Kind == DateTimeKind.Local)
            utc = utc.ToUniversalTime();
        if (!IsPlausible(utc))
            return;
        lock (_gate)
        {
            // the same reading again (the state is polled faster than it changes): keep its arrival time
            if (_vehicle is { } v && v.Utc == utc)
                return;
            _vehicle = (utc, _now());
        }
    }

    /// <summary>
    /// The time in a log being played, or null when no log is open. <paramref name="playing"/>: the
    /// log advances (between readings the time runs on); paused it stays.
    /// </summary>
    public void NoteLogTime(DateTime? utc, bool playing)
    {
        lock (_gate)
        {
            if (utc is not { } t || !IsPlausible(t))
            {
                _log = null;
                return;
            }

            if (t.Kind == DateTimeKind.Local)
                t = t.ToUniversalTime();
            if (_log is { } l && l.Utc == t && l.Running == playing)
                return;
            _log = (t, _now(), playing);
        }
    }

    public void ForgetVehicle()
    {
        lock (_gate)
            _vehicle = null;
    }

    /// <summary>The time to show and where it came from.</summary>
    public (DateTime Utc, SceneTimeSource Source) Resolve(AtmosphereSettings settings)
    {
        var now = _now();
        if (!settings.RealTime)
            return (DateTime.SpecifyKind(settings.ManualTimeUtc, DateTimeKind.Utc), SceneTimeSource.Manual);
        lock (_gate)
        {
            if (_log is { } l)
            {
                // a paused log keeps its time; a playing one runs on until the next packet
                var since = now - l.At;
                return (l.Running ? l.Utc + (since < LogStale ? since : LogStale) : l.Utc, SceneTimeSource.Log);
            }

            if (_vehicle is { } v && now - v.At < VehicleStale)
                return (v.Utc + (now - v.At), SceneTimeSource.Vehicle);
        }

        return (now, SceneTimeSource.Computer);
    }

    /// <summary>
    /// The UTC offset for showing a time at <paramref name="lng"/>: the zone a weather report gave for
    /// the place, else this computer's zone when the place is near it (its daylight saving included),
    /// else the nominal zone of the longitude.
    /// </summary>
    public static TimeSpan DisplayOffset(double lng, DateTime utc, TimeSpan? reported, TimeZoneInfo? local = null)
    {
        if (reported is { } r)
            return r;
        local ??= TimeZoneInfo.Local;
        var localOffset = local.GetUtcOffset(utc);
        var nominal = Math.Round(Math.Clamp(lng, -180, 180) / 15);
        if (Math.Abs(localOffset.TotalHours - lng / 15) <= 2)
            return localOffset;
        return TimeSpan.FromHours(nominal);
    }

    /// <summary>"UTC+2", "UTC−3:30", "UTC".</summary>
    public static string OffsetText(TimeSpan offset)
    {
        if (offset == TimeSpan.Zero)
            return "UTC";
        var sign = offset < TimeSpan.Zero ? "−" : "+";
        var a = offset.Duration();
        return a.Minutes == 0 ? $"UTC{sign}{a.Hours}" : $"UTC{sign}{a.Hours}:{a.Minutes:00}";
    }
}
