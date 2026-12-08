namespace MissionPlanner.App.Core.ViewModels.SetupScreens.Tracker;

/// <summary>A position: degrees, and metres above sea level.</summary>
public readonly record struct GeoPoint(double Lat, double Lng, double Alt);

/// <summary>Where the tracker has to point: compass bearing (0-360, 0 = north) and elevation above the horizon, degrees.</summary>
public readonly record struct TrackerAim(double Bearing, double Elevation, double Distance);

/// <summary>
/// The antenna tracker's arithmetic (Mission Planner's CurrentState.AZToMAV / ELToMAV and the Maestro
/// driver's angle to pulse width), kept apart from the page so it can be tested.
/// </summary>
public static class TrackerMath
{
    private const double EarthRadius = 6371008.8;

    /// <summary>Bearing, elevation and ground distance from the tracker to the vehicle.</summary>
    public static TrackerAim Aim(GeoPoint tracker, GeoPoint vehicle)
    {
        var distance = Distance(tracker, vehicle);
        return new TrackerAim(Bearing(tracker, vehicle), Elevation(distance, vehicle.Alt - tracker.Alt), distance);
    }

    /// <summary>Initial great-circle bearing from <paramref name="from"/> to <paramref name="to"/>, 0 to 360 degrees (0 when they coincide).</summary>
    public static double Bearing(GeoPoint from, GeoPoint to)
    {
        var lat1 = Rad(from.Lat);
        var lat2 = Rad(to.Lat);
        var dLng = Rad(to.Lng - from.Lng);
        var y = Math.Sin(dLng) * Math.Cos(lat2);
        var x = Math.Cos(lat1) * Math.Sin(lat2) - Math.Sin(lat1) * Math.Cos(lat2) * Math.Cos(dLng);
        if (Math.Abs(x) < 1e-15 && Math.Abs(y) < 1e-15)
            return 0;
        var bearing = Math.Atan2(y, x) * 180 / Math.PI;
        return bearing < 0 ? bearing + 360 : bearing;
    }

    /// <summary>Ground distance in metres (haversine).</summary>
    public static double Distance(GeoPoint a, GeoPoint b)
    {
        var dLat = Rad(b.Lat - a.Lat);
        var dLng = Rad(b.Lng - a.Lng);
        var h = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(Rad(a.Lat)) * Math.Cos(Rad(b.Lat)) * Math.Sin(dLng / 2) * Math.Sin(dLng / 2);
        return 2 * EarthRadius * Math.Asin(Math.Min(1, Math.Sqrt(h)));
    }

    /// <summary>Angle above the horizon of a point <paramref name="height"/> metres higher, <paramref name="distance"/> metres away.</summary>
    public static double Elevation(double distance, double height)
    {
        if (distance <= 0 && height == 0)
            return 0;
        return Math.Atan2(height, distance) * 180 / Math.PI;
    }

    /// <summary>An angle brought into -180..180, as the drivers' wrap_180 does for angles within one turn of it.</summary>
    public static double Wrap180(double angle)
    {
        while (angle > 180)
            angle -= 360;
        while (angle < -180)
            angle += 360;
        return angle;
    }

    /// <summary>
    /// The pulse width (µs) a servo gets for an angle, as the Maestro driver works it out: the angle less the trim
    /// (wrapped to ±180 for pan), scaled so the whole <paramref name="angleRange"/> spans <paramref name="pwmRange"/>,
    /// reversed if asked, around <paramref name="center"/>, and held within center ± pwmRange / 2.
    /// </summary>
    public static int Pwm(double angle, double trim, int angleRange, int pwmRange, int center, bool reverse, bool wrap)
    {
        if (angleRange == 0)
            return center;
        var offset = angle - trim;
        if (wrap)
            offset = Wrap180(offset);
        var pulse = pwmRange / (double)Math.Abs(angleRange) * offset * (reverse ? -1 : 1) + center;
        var min = center - pwmRange / 2;
        var max = center + pwmRange / 2;
        return pulse < min ? min : pulse > max ? max : (int)pulse;
    }

    /// <summary>The pan servo's pulse width for a bearing.</summary>
    public static int PanPwm(double bearing, TrackerSettings s) =>
        Pwm(bearing, s.PanTrim, s.PanEndRange - s.PanStartRange, s.PanPwmRange, s.PanCenter, s.PanReverse, wrap: true);

    /// <summary>The tilt servo's pulse width for an elevation.</summary>
    public static int TiltPwm(double elevation, TrackerSettings s) =>
        Pwm(elevation, s.TiltTrim, s.TiltEndRange - s.TiltStartRange, s.TiltPwmRange, s.TiltCenter, s.TiltReverse, wrap: false);

    private static double Rad(double degrees) => degrees * Math.PI / 180;
}
