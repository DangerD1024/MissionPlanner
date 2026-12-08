using System.Numerics;

namespace MissionPlanner.App.Core.Synthetic;

/// <summary>Where a body is in the sky, seen from a place on the ground.</summary>
/// <param name="Elevation">Degrees above the horizon (sun: with atmospheric refraction).</param>
/// <param name="Azimuth">Degrees clockwise from true north.</param>
public readonly record struct SkyPosition(double Elevation, double Azimuth)
{
    /// <summary>Unit vector towards the body in the 3D view's frame (x east, y up, z south).</summary>
    public Vector3 Direction
    {
        get
        {
            var el = Elevation * Math.PI / 180;
            var az = Azimuth * Math.PI / 180;
            return Vector3.Normalize(new Vector3(
                (float)(Math.Cos(el) * Math.Sin(az)),
                (float)Math.Sin(el),
                (float)(-Math.Cos(el) * Math.Cos(az))));
        }
    }
}

/// <summary>
/// Sun and moon positions. The sun follows NOAA's solar calculator (Meeus, "Astronomical Algorithms"),
/// good to about 0.01° between 1800 and 2100 including refraction; the moon uses the Astronomical
/// Almanac's low-precision series (about 0.3°) with the parallax of the observer, plenty for drawing it.
/// </summary>
public static class Astronomy
{
    private const double Deg = Math.PI / 180;

    public static double JulianDay(DateTime utc)
    {
        utc = utc.Kind == DateTimeKind.Local ? utc.ToUniversalTime() : utc;
        return 2440587.5 + (utc - DateTime.UnixEpoch).TotalDays;
    }

    private static double Centuries(DateTime utc) => (JulianDay(utc) - 2451545.0) / 36525.0;

    private static double Norm360(double d) => ((d % 360) + 360) % 360;

    /// <summary>The sun's declination (degrees) and the equation of time (minutes) at an instant.</summary>
    public static (double Declination, double EquationOfTime) SunDeclinationAndEquationOfTime(DateTime utc)
    {
        var t = Centuries(utc);
        var l0 = Norm360(280.46646 + t * (36000.76983 + t * 0.0003032));
        var m = 357.52911 + t * (35999.05029 - 0.0001537 * t);
        var e = 0.016708634 - t * (0.000042037 + 0.0000001267 * t);
        var c = Math.Sin(m * Deg) * (1.914602 - t * (0.004817 + 0.000014 * t))
                + Math.Sin(2 * m * Deg) * (0.019993 - 0.000101 * t)
                + Math.Sin(3 * m * Deg) * 0.000289;
        var trueLong = l0 + c;
        var omega = 125.04 - 1934.136 * t;
        var lambda = trueLong - 0.00569 - 0.00478 * Math.Sin(omega * Deg);
        var eps0 = 23 + (26 + (21.448 - t * (46.815 + t * (0.00059 - t * 0.001813))) / 60) / 60;
        var eps = eps0 + 0.00256 * Math.Cos(omega * Deg);
        var decl = Math.Asin(Math.Sin(eps * Deg) * Math.Sin(lambda * Deg)) / Deg;
        var y = Math.Tan(eps * Deg / 2);
        y *= y;
        var eqt = 4 / Deg * (y * Math.Sin(2 * l0 * Deg) - 2 * e * Math.Sin(m * Deg)
                             + 4 * e * y * Math.Sin(m * Deg) * Math.Cos(2 * l0 * Deg)
                             - 0.5 * y * y * Math.Sin(4 * l0 * Deg) - 1.25 * e * e * Math.Sin(2 * m * Deg));
        return (decl, eqt);
    }

    /// <summary>The sun seen from <paramref name="lat"/>, <paramref name="lng"/> (degrees, east positive) at <paramref name="utc"/>.</summary>
    public static SkyPosition Sun(double lat, double lng, DateTime utc, bool refraction = true)
    {
        utc = utc.Kind == DateTimeKind.Local ? utc.ToUniversalTime() : utc;
        var (decl, eqt) = SunDeclinationAndEquationOfTime(utc);
        var minutes = utc.TimeOfDay.TotalMinutes;
        var trueSolar = ((minutes + eqt + 4 * lng) % 1440 + 1440) % 1440;
        var hourAngle = trueSolar / 4 - 180;
        return Horizontal(lat, decl, hourAngle, refraction);
    }

    private static SkyPosition Horizontal(double lat, double decl, double hourAngle, bool refraction)
    {
        var cosZ = Math.Sin(lat * Deg) * Math.Sin(decl * Deg) + Math.Cos(lat * Deg) * Math.Cos(decl * Deg) * Math.Cos(hourAngle * Deg);
        var zenith = Math.Acos(Math.Clamp(cosZ, -1, 1)) / Deg;
        var elevation = 90 - zenith;
        var az = Math.Atan2(Math.Sin(hourAngle * Deg),
            Math.Cos(hourAngle * Deg) * Math.Sin(lat * Deg) - Math.Tan(decl * Deg) * Math.Cos(lat * Deg)) / Deg + 180;
        if (refraction)
            elevation += Refraction(elevation);
        return new SkyPosition(elevation, Norm360(az));
    }

    /// <summary>NOAA's approximate atmospheric refraction, degrees to add to a true elevation.</summary>
    public static double Refraction(double elevation)
    {
        if (elevation > 85)
            return 0;
        var te = Math.Tan(elevation * Deg);
        double arcsec;
        if (elevation > 5)
            arcsec = 58.1 / te - 0.07 / (te * te * te) + 0.000086 / Math.Pow(te, 5);
        else if (elevation > -0.575)
            arcsec = 1735 + elevation * (-518.2 + elevation * (103.4 + elevation * (-12.79 + elevation * 0.711)));
        else
            arcsec = -20.772 / te;
        return arcsec / 3600;
    }

    /// <summary>The moon seen from a place (topocentric, no refraction) and how much of it is lit (0 new … 1 full).</summary>
    public static (SkyPosition Position, double Illumination) Moon(double lat, double lng, DateTime utc)
    {
        utc = utc.Kind == DateTimeKind.Local ? utc.ToUniversalTime() : utc;
        var t = Centuries(utc);
        double S(double a) => Math.Sin(a * Deg);
        double C(double a) => Math.Cos(a * Deg);
        var lambda = 218.32 + 481267.881 * t
                     + 6.29 * S(135.0 + 477198.87 * t) - 1.27 * S(259.3 - 413335.36 * t)
                     + 0.66 * S(235.7 + 890534.22 * t) + 0.21 * S(269.9 + 954397.74 * t)
                     - 0.19 * S(357.5 + 35999.05 * t) - 0.11 * S(186.5 + 966404.03 * t);
        var beta = 5.13 * S(93.3 + 483202.02 * t) + 0.28 * S(228.2 + 960400.89 * t)
                   - 0.28 * S(318.3 + 6003.15 * t) - 0.17 * S(217.6 - 407332.21 * t);
        var parallax = 0.9508 + 0.0518 * C(135.0 + 477198.87 * t) + 0.0095 * C(259.3 - 413335.36 * t)
                       + 0.0078 * C(235.7 + 890534.22 * t) + 0.0028 * C(269.9 + 954397.74 * t);

        var eps = 23.439 - 0.0130 * t;
        var l = C(beta) * C(lambda);
        var m = C(eps) * C(beta) * S(lambda) - S(eps) * S(beta);
        var n = S(eps) * C(beta) * S(lambda) + C(eps) * S(beta);
        var ra = Math.Atan2(m, l) / Deg;
        var decl = Math.Asin(n) / Deg;

        var jd = JulianDay(utc);
        var gmst = Norm360(280.46061837 + 360.98564736629 * (jd - 2451545.0));
        var hourAngle = Norm360(gmst + lng - ra);
        var geo = Horizontal(lat, decl, hourAngle, refraction: false);
        // seen from the surface the moon sits lower by up to its horizontal parallax (~1°)
        var elevation = geo.Elevation - Math.Asin(Math.Sin(parallax * Deg) * Math.Cos(geo.Elevation * Deg)) / Deg;

        // phase from the elongation from the sun (geocentric)
        var sunLambda = SunApparentLongitude(t);
        var cosElong = C(beta) * C(lambda - sunLambda);
        var illumination = (1 - cosElong) / 2;
        return (new SkyPosition(elevation, geo.Azimuth), illumination);
    }

    private static double SunApparentLongitude(double t)
    {
        var l0 = 280.46646 + t * 36000.76983;
        var m = 357.52911 + t * 35999.05029;
        var c = Math.Sin(m * Deg) * 1.914602 + Math.Sin(2 * m * Deg) * 0.019993;
        return l0 + c - 0.00569 - 0.00478 * Math.Sin((125.04 - 1934.136 * t) * Deg);
    }

    /// <summary>Angle between two sky positions, degrees.</summary>
    public static double Separation(SkyPosition a, SkyPosition b)
    {
        var d = Vector3.Dot(a.Direction, b.Direction);
        return Math.Acos(Math.Clamp(d, -1, 1)) / Deg;
    }
}
