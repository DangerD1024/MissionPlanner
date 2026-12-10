using System.Globalization;

namespace MissionPlanner.App.Core.Synthetic;

/// <summary>Where the 3D view's weather comes from.</summary>
public enum WeatherMode
{
    /// <summary>Clear sky.</summary>
    Off,

    /// <summary>The sliders in the 3D settings.</summary>
    Manual,

    /// <summary>Current conditions at the vehicle from Open-Meteo.</summary>
    Live,
}

/// <summary>
/// The 3D view's time, sky and weather settings (<c>next_3d_*</c> keys in the app settings).
/// </summary>
public sealed record AtmosphereSettings
{
    public const string RealTimeKey = "next_3d_time_real";
    public const string ManualTimeKey = "next_3d_time_manual";
    public const string NightLightingKey = "next_3d_night_lighting";
    public const string StarsKey = "next_3d_stars";
    public const string CloudQualityKey = "next_3d_clouds";
    public const string WeatherKey = "next_3d_weather";
    public const string CoverKey = "next_3d_wx_cover";
    public const string BaseKey = "next_3d_wx_base";
    public const string VisibilityKey = "next_3d_wx_visibility_km";
    public const string PrecipitationKey = "next_3d_wx_precip";
    public const string SnowKey = "next_3d_wx_snow";
    public const string WindSpeedKey = "next_3d_wx_wind";
    public const string WindFromKey = "next_3d_wx_wind_from";
    public const string ReadoutKey = "next_3d_readout";

    /// <summary>
    /// Weather (clouds, rain, snow, live conditions) is switched off for now: saved settings load as
    /// Off and the settings page hides it. Time of day, sun, night lighting and stars stay.
    /// </summary>
    public const bool WeatherEnabled = false;

    public static string[] Keys { get; } =
    [
        RealTimeKey, ManualTimeKey, NightLightingKey, StarsKey, CloudQualityKey, WeatherKey, CoverKey, BaseKey,
        VisibilityKey, PrecipitationKey, SnowKey, WindSpeedKey, WindFromKey, ReadoutKey,
    ];

    /// <summary>Follow the real time (vehicle GPS, log or computer clock); off uses <see cref="ManualTimeUtc"/>.</summary>
    public bool RealTime { get; init; }

    /// <summary>The time chosen; giving one says it was chosen (<see cref="ManualTimeSet"/>).</summary>
    public DateTime ManualTimeUtc
    {
        get;
        init
        {
            field = value;
            ManualTimeSet = true;
        }
    } = new(2026, 6, 21, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Whether a time was chosen. Until one is (the default), the 3D view is simply in daylight: midday
    /// in summer wherever the vehicle is (<see cref="DaylightUtc"/>), not a clock time that is night somewhere.
    /// </summary>
    public bool ManualTimeSet { get; init; }

    /// <summary>Midday by the sun at a longitude, on the hemisphere's longest day: daylight at any place.</summary>
    public static DateTime DaylightUtc(double lat, double lng) =>
        new DateTime(2026, lat >= 0 ? 6 : 12, 21, 12, 0, 0, DateTimeKind.Utc).AddHours(-(double.IsFinite(lng) ? lng : 0) / 15);

    /// <summary>Darken the ground at night (with a minimum light so it stays readable).</summary>
    public bool NightLighting { get; init; } = true;

    public bool Stars { get; init; } = true;

    public CloudQuality CloudQuality { get; init; } = CloudQuality.Low;

    public WeatherMode Weather { get; init; } = WeatherMode.Off;

    /// <summary>Manual cloud cover, percent.</summary>
    public double CloudCover { get; init; } = 40;

    /// <summary>Manual cloud base, metres above home.</summary>
    public double CloudBase { get; init; } = 1200;

    /// <summary>Manual visibility, km.</summary>
    public double VisibilityKm { get; init; } = 40;

    /// <summary>Manual precipitation, percent of heavy.</summary>
    public double Precipitation { get; init; }

    /// <summary>Manual precipitation falls as snow.</summary>
    public bool Snow { get; init; }

    /// <summary>Manual wind, m/s.</summary>
    public double WindSpeed { get; init; } = 4;

    /// <summary>Manual wind direction (from), degrees.</summary>
    public double WindFrom { get; init; } = 270;

    /// <summary>Show the time and weather line in the corner of the 3D view.</summary>
    public bool Readout { get; init; } = true;

    public static AtmosphereSettings Load(Func<string, string?> get)
    {
        var d = new AtmosphereSettings();
        return new AtmosphereSettings
        {
            RealTime = Bool(get(RealTimeKey), d.RealTime),

            ManualTimeUtc = DateTime.TryParse(get(ManualTimeKey), CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t)
                ? DateTime.SpecifyKind(t, DateTimeKind.Utc)
                : d.ManualTimeUtc,
            ManualTimeSet = DateTime.TryParse(get(ManualTimeKey), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _),
            NightLighting = Bool(get(NightLightingKey), d.NightLighting),
            Stars = Bool(get(StarsKey), d.Stars),
            CloudQuality = Enum.TryParse<CloudQuality>(get(CloudQualityKey), out var q) ? q : d.CloudQuality,
            Weather = WeatherEnabled && Enum.TryParse<WeatherMode>(get(WeatherKey), out var w) ? w : WeatherMode.Off,
            CloudCover = Num(get(CoverKey), d.CloudCover, 0, 100),
            CloudBase = Num(get(BaseKey), d.CloudBase, 100, 8000),
            VisibilityKm = Num(get(VisibilityKey), d.VisibilityKm, 0.1, 100),
            Precipitation = Num(get(PrecipitationKey), d.Precipitation, 0, 100),
            Snow = Bool(get(SnowKey), d.Snow),
            WindSpeed = Num(get(WindSpeedKey), d.WindSpeed, 0, 40),
            WindFrom = Num(get(WindFromKey), d.WindFrom, 0, 360),
            Readout = Bool(get(ReadoutKey), d.Readout),
        };
    }

    public void Save(Action<string, string?> set)
    {
        set(RealTimeKey, RealTime.ToString());
        set(ManualTimeKey, ManualTimeSet ? ManualTimeUtc.ToString("o", CultureInfo.InvariantCulture) : "");
        set(NightLightingKey, NightLighting.ToString());
        set(StarsKey, Stars.ToString());
        set(CloudQualityKey, CloudQuality.ToString());
        set(WeatherKey, Weather.ToString());
        set(CoverKey, Str(CloudCover));
        set(BaseKey, Str(CloudBase));
        set(VisibilityKey, Str(VisibilityKm));
        set(PrecipitationKey, Str(Precipitation));
        set(SnowKey, Snow.ToString());
        set(WindSpeedKey, Str(WindSpeed));
        set(WindFromKey, Str(WindFrom));
        set(ReadoutKey, Readout.ToString());
    }

    /// <summary>The manual sliders as scene weather (cloud base relative to home).</summary>
    public SceneWeather ManualWeather() => new(
        CloudCover / 100,
        CloudBase,
        null,
        CloudThicknessFor(CloudCover / 100),
        VisibilityKm >= 99.5 ? double.PositiveInfinity : VisibilityKm * 1000,
        Precipitation > 0 ? Snow ? PrecipitationKind.Snow : PrecipitationKind.Rain : PrecipitationKind.None,
        Precipitation / 100,
        WindSpeed,
        WindFrom);

    /// <summary>Thicker decks with more cover: 250 m scattered fair-weather cloud to 900 m overcast.</summary>
    public static double CloudThicknessFor(double cover) => 250 + 650 * Math.Clamp(cover, 0, 1);

    private static bool Bool(string? s, bool fallback) => bool.TryParse(s, out var v) ? v : fallback;

    private static double Num(string? s, double fallback, double min, double max) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? Math.Clamp(v, min, max) : fallback;

    private static string Str(double v) => v.ToString("R", CultureInfo.InvariantCulture);
}
