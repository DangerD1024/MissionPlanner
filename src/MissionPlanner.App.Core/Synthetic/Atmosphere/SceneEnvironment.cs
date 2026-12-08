using System.Numerics;

namespace MissionPlanner.App.Core.Synthetic;

/// <summary>Where the 3D view's date and time come from.</summary>
public enum SceneTimeSource
{
    /// <summary>The computer's clock.</summary>
    Computer,

    /// <summary>The vehicle's GPS time (SYSTEM_TIME).</summary>
    Vehicle,

    /// <summary>The time in a telemetry log being played.</summary>
    Log,

    /// <summary>Set by hand in the 3D settings.</summary>
    Manual,

    /// <summary>Not time driven: the fixed daylight look of the 3D view (tests, or before settings are loaded).</summary>
    Fixed,
}

public enum PrecipitationKind
{
    None,
    Rain,
    Snow,
}

/// <summary>How the cloud deck is drawn.</summary>
public enum CloudQuality
{
    Off,
    Low,
    High,
}

/// <summary>The weather the 3D view shows (resolved from manual settings or a live report).</summary>
/// <param name="CloudCover">0 … 1.</param>
/// <param name="CloudBaseAgl">Cloud base, metres above the ground reference.</param>
/// <param name="CloudBaseMsl">Cloud base above sea level when the source knows its ground (Open-Meteo); else null.</param>
/// <param name="CloudThickness">Metres.</param>
/// <param name="Visibility">Metres; <see cref="double.PositiveInfinity"/> for none.</param>
/// <param name="PrecipitationIntensity">0 … 1.</param>
/// <param name="WindSpeed">m/s at 10 m.</param>
/// <param name="WindFrom">Degrees the wind blows from.</param>
public sealed record SceneWeather(
    double CloudCover,
    double CloudBaseAgl,
    double? CloudBaseMsl,
    double CloudThickness,
    double Visibility,
    PrecipitationKind Precipitation,
    double PrecipitationIntensity,
    double WindSpeed,
    double WindFrom,
    double? TemperatureC = null)
{
    public static SceneWeather Clear { get; } = new(0, 1500, null, 600, double.PositiveInfinity, PrecipitationKind.None, 0, 0, 0);
}

/// <summary>
/// Everything about light, sky and weather for one frame — the shared "environment" every render
/// pass reads (uploaded once per view as the <c>SceneEnvironment</c> uniform block, see
/// <see cref="EnvironmentBlock"/>). Directions are in the 3D view's frame: x east, y up, z south.
/// </summary>
public sealed record SceneEnvironment
{
    public DateTime Utc { get; init; }

    public SceneTimeSource Source { get; init; } = SceneTimeSource.Fixed;

    /// <summary>The sun's position (elevation includes refraction).</summary>
    public SkyPosition Sun { get; init; } = new(58, 41);

    public SkyPosition Moon { get; init; } = new(-30, 0);

    public double MoonIllumination { get; init; }

    /// <summary>Unit vector towards the sun (for the sun disc and glow).</summary>
    public Vector3 SunDirection { get; init; } = Vector3.Normalize(new Vector3(0.35f, 0.85f, 0.4f));

    public Vector3 MoonDirection { get; init; } = new(0, -1, 0);

    /// <summary>Unit vector towards the key light (the sun, or the moon at night).</summary>
    public Vector3 LightDirection { get; init; } = Vector3.Normalize(new Vector3(0.35f, 0.85f, 0.4f));

    /// <summary>Direct light colour × intensity (multiplied by N·L).</summary>
    public Vector3 LightColor { get; init; } = new(0.4f);

    /// <summary>Ambient light colour × intensity.</summary>
    public Vector3 Ambient { get; init; } = new(0.72f);

    public Vector3 SkyZenith { get; init; } = new(0.16f, 0.36f, 0.66f);

    public Vector3 SkyHorizon { get; init; } = new(0.66f, 0.76f, 0.86f);

    /// <summary>Haze/fog colour (the clear colour too).</summary>
    public Vector3 FogColor { get; init; } = new(0.66f, 0.76f, 0.86f);

    /// <summary>Colour of the sun disc and glow (0 hides them).</summary>
    public Vector3 SunDiscColor { get; init; } = Vector3.Zero;

    /// <summary>0 … 1: how visible the stars are.</summary>
    public float Stars { get; init; }

    /// <summary>0 … 1: how much the sky is greyed by cloud overhead.</summary>
    public float Overcast { get; init; }

    /// <summary>Meteorological visibility, metres (infinity: only the draw-distance haze).</summary>
    public float Visibility { get; init; } = float.PositiveInfinity;

    public CloudQuality CloudQuality { get; init; } = CloudQuality.Off;

    public float CloudCover { get; init; }

    /// <summary>Cloud base and top in the scene's height frame (metres above sea level).</summary>
    public float CloudBase { get; init; } = 1500;

    public float CloudTop { get; init; } = 2100;

    /// <summary>How far the wind has carried the cloud pattern (east, north metres).</summary>
    public Vector2 CloudDrift { get; init; }

    /// <summary>The vehicle's east/north position from a fixed anchor, so the cloud pattern stays on the ground.</summary>
    public Vector2 WorldOrigin { get; init; }

    public PrecipitationKind Precipitation { get; init; }

    public float PrecipitationIntensity { get; init; }

    public float WindSpeed { get; init; }

    public float WindFrom { get; init; }

    /// <summary>Seconds on a steady clock (animation of rain, snow).</summary>
    public float Time { get; init; }

    /// <summary>0 … 1: how deep the camera is inside the cloud (set per view).</summary>
    public float InsideCloud { get; init; }

    /// <summary>The same environment without the cloud overhead (seen from above the deck), or null.</summary>
    public SceneEnvironment? AboveClouds { get; init; }

    /// <summary>The fixed daylight look (the 3D view before time and weather were added).</summary>
    public static SceneEnvironment Fixed { get; } = new();

    /// <summary>
    /// This environment as seen from an eye at <paramref name="eyeY"/> metres: inside the cloud the
    /// visibility drops to tens of metres and the fog turns cloud-grey; above the deck the sky is clear.
    /// </summary>
    public SceneEnvironment ForEye(float eyeY)
    {
        if (CloudQuality == CloudQuality.Off || CloudCover <= 0.01f)
            return this;
        var inside = EnvironmentModel.InsideCloud(eyeY, CloudBase, CloudTop, CloudCover);
        var above = eyeY > CloudTop;
        if (inside <= 0 && !above)
            return this;
        var cloudColor = Vector3.Clamp(Ambient * 1.1f + LightColor * 0.5f, Vector3.Zero, Vector3.One);
        var fogInside = Vector3.Lerp(FogColor, cloudColor, inside);
        var visibility = inside > 0 ? MathF.Min(Visibility, Lerp(3000, 60, inside)) : Visibility;
        if (above)
        {
            // above the deck: the clear sky and full sun (the deck below lit by it)
            return (AboveClouds ?? this) with
            {
                InsideCloud = 0,
                Overcast = 0,
                CloudDrift = CloudDrift,
                WorldOrigin = WorldOrigin,
                Time = Time,
                Visibility = Visibility,
            };
        }

        return this with { InsideCloud = inside, FogColor = fogInside, Visibility = visibility };
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
}

/// <summary>Daylight, sky colours and lighting from the sun's elevation and the weather (pure functions).</summary>
public static class EnvironmentModel
{
    /// <summary>Lowest ambient light with night lighting on, so the ground stays readable.</summary>
    public const float MinNightAmbient = 0.28f;

    private readonly record struct Key(double Elevation, Vector3 Zenith, Vector3 Horizon, float Ambient);

    // sky colours through twilight to day; between keys colours blend linearly
    private static readonly Key[] Keys =
    [
        new(-18, new(0.010f, 0.014f, 0.035f), new(0.025f, 0.030f, 0.055f), 0.03f),
        new(-12, new(0.020f, 0.030f, 0.080f), new(0.060f, 0.065f, 0.120f), 0.06f),
        new(-6, new(0.060f, 0.090f, 0.220f), new(0.300f, 0.240f, 0.300f), 0.16f),
        new(-2, new(0.110f, 0.180f, 0.390f), new(0.700f, 0.420f, 0.300f), 0.34f),
        new(0, new(0.140f, 0.250f, 0.490f), new(0.880f, 0.540f, 0.320f), 0.44f),
        new(4, new(0.155f, 0.310f, 0.590f), new(0.920f, 0.720f, 0.520f), 0.56f),
        new(10, new(0.160f, 0.350f, 0.650f), new(0.760f, 0.780f, 0.800f), 0.65f),
        new(20, new(0.160f, 0.360f, 0.660f), new(0.660f, 0.760f, 0.860f), 0.72f),
    ];

    /// <summary>Clear-sky zenith and horizon colours and the ambient level (0 … 0.72) for a sun elevation.</summary>
    public static (Vector3 Zenith, Vector3 Horizon, float Ambient) Sky(double sunElevation)
    {
        if (sunElevation <= Keys[0].Elevation)
            return (Keys[0].Zenith, Keys[0].Horizon, Keys[0].Ambient);
        for (var i = 1; i < Keys.Length; i++)
        {
            if (sunElevation <= Keys[i].Elevation)
            {
                var a = Keys[i - 1];
                var b = Keys[i];
                var t = (float)((sunElevation - a.Elevation) / (b.Elevation - a.Elevation));
                return (Vector3.Lerp(a.Zenith, b.Zenith, t), Vector3.Lerp(a.Horizon, b.Horizon, t), a.Ambient + (b.Ambient - a.Ambient) * t);
            }
        }

        var last = Keys[^1];
        return (last.Zenith, last.Horizon, last.Ambient);
    }

    /// <summary>Direct sunlight colour × intensity: 0.4 white by day, warm and weak near the horizon, none below it.</summary>
    public static Vector3 SunLight(double sunElevation)
    {
        var intensity = 0.4f * SmoothStep(-1.5f, 12f, (float)sunElevation);
        var warm = SmoothStep(0, 25, (float)sunElevation);
        return Vector3.Lerp(new Vector3(1f, 0.56f, 0.3f), Vector3.One, warm) * intensity;
    }

    public static float Luminance(Vector3 c) => 0.2126f * c.X + 0.7152f * c.Y + 0.0722f * c.Z;

    public static float SmoothStep(float e0, float e1, float x)
    {
        var t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3 - 2 * t);
    }

    /// <summary>0 … 1 how far inside a cloud slab an eye is (fades in over the outer 40 m, scaled by cover).</summary>
    public static float InsideCloud(float eyeY, float cloudBase, float cloudTop, float cover)
    {
        if (eyeY <= cloudBase || eyeY >= cloudTop || cover <= 0)
            return 0;
        var depth = MathF.Min(eyeY - cloudBase, cloudTop - eyeY);
        var edge = MathF.Min(40f, (cloudTop - cloudBase) / 2);
        return SmoothStep(0, edge, depth) * MathF.Min(1, MathF.Pow(cover, 0.7f) * 1.1f);
    }

    /// <summary>
    /// The environment at <paramref name="utc"/> over <paramref name="lat"/>, <paramref name="lng"/>
    /// with the given weather. <paramref name="cloudBaseMsl"/> is the deck's base above sea level.
    /// </summary>
    public static SceneEnvironment Build(
        DateTime utc,
        SceneTimeSource source,
        double lat,
        double lng,
        SceneWeather weather,
        double cloudBaseMsl,
        AtmosphereSettings settings)
    {
        var sun = Astronomy.Sun(lat, lng, utc);
        var (moon, illumination) = Astronomy.Moon(lat, lng, utc);
        // night lighting off: the ground is lit as by day whatever the time (the sky still follows it)
        var lightElevation = settings.NightLighting ? sun.Elevation : Math.Max(sun.Elevation, 35);
        var (zenith, horizon, ambientLevel) = Sky(sun.Elevation);
        var (_, _, lightAmbient) = Sky(lightElevation);
        var sunLight = SunLight(lightElevation);

        var lightDir = settings.NightLighting || sun.Elevation > 0 ? sun.Direction : new SkyPosition(35, sun.Azimuth).Direction;
        // the moon lights the night a little
        if (settings.NightLighting && sun.Elevation < -4 && moon.Elevation > 0)
        {
            var moonUp = SmoothStep(0, 10, (float)moon.Elevation) * (float)illumination;
            sunLight = new Vector3(0.55f, 0.62f, 0.8f) * 0.09f * moonUp * SmoothStep(-4, -10, (float)sun.Elevation);
            lightDir = moon.Direction;
            lightAmbient += 0.05f * moonUp;
        }

        var dayness = SmoothStep(-8, 6, (float)lightElevation);
        var ambientTint = Vector3.Lerp(new Vector3(0.62f, 0.72f, 1f), Vector3.One, dayness);
        var ambient = ambientTint * lightAmbient;
        if (settings.NightLighting && EnvironmentModel.Luminance(ambient) < MinNightAmbient)
            ambient *= MinNightAmbient / Math.Max(Luminance(ambient), 1e-4f);

        // cloud overhead greys the sky and takes the direct light
        var clouds = settings.CloudQuality != CloudQuality.Off ? (float)Math.Clamp(weather.CloudCover, 0, 1) : 0f;
        var overcast = MathF.Pow(clouds, 1.6f);
        var precipitation = weather.Precipitation != PrecipitationKind.None ? (float)Math.Clamp(weather.PrecipitationIntensity, 0, 1) : 0f;
        overcast = Math.Max(overcast, precipitation * 0.6f);
        var grey = new Vector3(Luminance(horizon) * 0.95f);
        zenith = Vector3.Lerp(zenith, new Vector3(Luminance(zenith) * 0.9f + Luminance(horizon) * 0.4f), overcast * 0.85f);
        horizon = Vector3.Lerp(horizon, grey, overcast * 0.8f);
        sunLight *= 1 - 0.8f * overcast;
        ambient *= 1 + 0.12f * overcast;

        var stars = settings.Stars ? SmoothStep(-6, -14, (float)sun.Elevation) * (1 - overcast) : 0;
        var disc = SmoothStep(-1.2f, 1.5f, (float)sun.Elevation) * (1 - overcast);
        var discColor = Vector3.Lerp(new Vector3(1f, 0.55f, 0.25f), new Vector3(1f, 0.97f, 0.9f), SmoothStep(0, 20, (float)sun.Elevation)) * disc;

        var visibility = double.IsFinite(weather.Visibility) ? (float)Math.Max(weather.Visibility, 50) : float.PositiveInfinity;
        var thickness = (float)Math.Clamp(weather.CloudThickness, 100, 3000);
        var deck = clouds > 0.01f ? settings.CloudQuality : CloudQuality.Off;
        // what the sky looks like from above the deck: as with no cloud and no rain, the deck still there
        SceneEnvironment? aboveClouds = null;
        if (deck != CloudQuality.Off && overcast > 0)
        {
            aboveClouds = Build(utc, source, lat, lng,
                weather with { CloudCover = 0, Precipitation = PrecipitationKind.None, PrecipitationIntensity = 0 }, cloudBaseMsl, settings) with
            {
                CloudQuality = deck,
                CloudCover = clouds,
                CloudBase = (float)cloudBaseMsl,
                CloudTop = (float)cloudBaseMsl + thickness,
            };
        }

        return new SceneEnvironment
        {
            AboveClouds = aboveClouds,
            Utc = utc,
            Source = source,
            Sun = sun,
            Moon = moon,
            MoonIllumination = illumination,
            SunDirection = sun.Direction,
            MoonDirection = moon.Direction,
            LightDirection = lightDir,
            LightColor = sunLight,
            Ambient = ambient,
            SkyZenith = zenith,
            SkyHorizon = horizon,
            FogColor = horizon,
            SunDiscColor = discColor,
            Stars = stars,
            Overcast = overcast,
            Visibility = visibility,
            CloudQuality = deck,
            CloudCover = clouds,
            CloudBase = (float)cloudBaseMsl,
            CloudTop = (float)cloudBaseMsl + thickness,
            Precipitation = precipitation > 0 ? weather.Precipitation : PrecipitationKind.None,
            PrecipitationIntensity = precipitation,
            WindSpeed = (float)weather.WindSpeed,
            WindFrom = (float)weather.WindFrom,
        };
    }
}
