using System.Globalization;
using System.Numerics;

namespace MissionPlanner.App.Core.Synthetic;

/// <summary>
/// Time, sun, sky and weather of the 3D view: holds the settings, the clock (vehicle GPS, log or
/// computer time, or a manual one) and the live weather, and gives each frame its
/// <see cref="SceneEnvironment"/>. Settings and time readings come from any thread; frames are
/// evaluated on the render thread.
/// </summary>
public sealed class SceneAtmosphere
{
    private const double ReanchorKm = 100;

    private AtmosphereSettings _settings = new();
    private volatile bool _enabled;
    private (double Lat, double Lng)? _anchor;
    private Vector2 _drift;
    private double _lastTime = double.NaN;
    private SceneEnvironment _latest = SceneEnvironment.Fixed;
    private (double Lat, double Lng) _place;

    public SceneAtmosphere(OpenMeteoWeather? weather = null, SceneClock? clock = null)
    {
        Weather = weather ?? new OpenMeteoWeather(null);
        Clock = clock ?? new SceneClock();
    }

    public SceneClock Clock { get; }

    public OpenMeteoWeather Weather { get; }

    /// <summary>
    /// Off (the default for a bare scene): the fixed daylight look, no clouds or weather. The app
    /// switches it on when it loads the settings.
    /// </summary>
    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    public AtmosphereSettings Settings
    {
        get => Volatile.Read(ref _settings);
        set => Volatile.Write(ref _settings, value ?? new AtmosphereSettings());
    }

    /// <summary>The environment of the newest frame (any thread).</summary>
    public SceneEnvironment Latest => Volatile.Read(ref _latest);

    /// <summary>The weather now in use (manual sliders, the live report, or clear).</summary>
    public SceneWeather CurrentWeather(AtmosphereSettings s) => s.Weather switch
    {
        WeatherMode.Manual => s.ManualWeather(),
        WeatherMode.Live => Weather.Current is { } r ? OpenMeteoWeather.ToScene(r) : SceneWeather.Clear,
        _ => SceneWeather.Clear,
    };

    /// <summary>
    /// The environment for a frame at <paramref name="time"/> seconds (steady clock) with the vehicle
    /// at <paramref name="lat"/>, <paramref name="lng"/> and the ground reference (home) at
    /// <paramref name="groundMsl"/>. Render thread.
    /// </summary>
    public SceneEnvironment Evaluate(double lat, double lng, double groundMsl, double time)
    {
        if (!Enabled)
        {
            Volatile.Write(ref _latest, SceneEnvironment.Fixed);
            return SceneEnvironment.Fixed;
        }

        var s = Settings;
        _place = (lat, lng);
        if (s.Weather == WeatherMode.Live)
            Weather.Poll(lat, lng);
        var weather = CurrentWeather(s);
        var (utc, source) = Clock.Resolve(s);
        if (!s.RealTime && !s.ManualTimeSet)
            utc = AtmosphereSettings.DaylightUtc(lat, lng);
        var cloudBase = weather.CloudBaseMsl ?? groundMsl + weather.CloudBaseAgl;
        var env = EnvironmentModel.Build(utc, source, lat, lng, weather, cloudBase, s);

        // clouds drift with the wind (stronger aloft); the pattern is fixed to the ground
        var dt = double.IsNaN(_lastTime) ? 0 : Math.Clamp(time - _lastTime, 0, 0.5);
        _lastTime = time;
        var to = (weather.WindFrom + 180) * Math.PI / 180;
        var aloft = weather.WindSpeed * 1.6;
        _drift += new Vector2((float)(Math.Sin(to) * aloft * dt), (float)(Math.Cos(to) * aloft * dt));
        if (_drift.Length() > 50000)
            _drift = Vector2.Zero;

        if (_anchor is not { } a || OpenMeteoWeather.DistanceKm(a.Lat, a.Lng, lat, lng) > ReanchorKm)
            _anchor = a = (lat, lng);
        var (e, n) = new LocalFrame(a.Lat, a.Lng).ToLocal(lat, lng);

        env = env with
        {
            CloudDrift = _drift,
            WorldOrigin = new Vector2((float)e, (float)n),
            Time = (float)(time % 100000),
        };
        Volatile.Write(ref _latest, env);
        return env;
    }

    /// <summary>The UTC offset to show times in, at the place of the newest frame.</summary>
    public TimeSpan DisplayOffset()
    {
        var reported = Settings.Weather == WeatherMode.Live ? Weather.Current?.UtcOffset : null;
        return SceneClock.DisplayOffset(_place.Lng, Latest.Utc, reported);
    }

    /// <summary>"14:32 UTC+2 (GPS) · sun 23° · clouds 40% at 1200 m · vis 10 km · wind 270° 4 m/s · rain".</summary>
    public string Readout()
    {
        var env = Latest;
        if (env.Source == SceneTimeSource.Fixed)
            return "";
        return ReadoutText(env, DisplayOffset(), Settings, CurrentWeather(Settings), Weather.Error);
    }

    public static string ReadoutText(SceneEnvironment env, TimeSpan offset, AtmosphereSettings s, SceneWeather w, string? weatherError = null)
    {
        var inv = CultureInfo.InvariantCulture;
        var local = env.Utc + offset;
        var source = env.Source switch
        {
            SceneTimeSource.Vehicle => " (GPS)",
            SceneTimeSource.Log => " (log)",
            SceneTimeSource.Manual => " (set)",
            _ => "",
        };
        var parts = new List<string>
        {
            local.ToString("d MMM HH:mm", inv) + " " + SceneClock.OffsetText(offset) + source,
            $"sun {env.Sun.Elevation.ToString("0", inv)}°",
        };
        if (s.Weather != WeatherMode.Off)
        {
            if (s.Weather == WeatherMode.Live && weatherError != null && w == SceneWeather.Clear)
                parts.Add("weather unavailable");
            else
            {
                parts.Add(w.CloudCover > 0.005
                    ? $"clouds {(w.CloudCover * 100).ToString("0", inv)}% at {w.CloudBaseAgl.ToString("0", inv)} m"
                    : "clear");
                if (double.IsFinite(w.Visibility))
                    parts.Add(w.Visibility >= 10000 ? $"vis {(w.Visibility / 1000).ToString("0", inv)} km" : $"vis {(w.Visibility / 1000).ToString("0.0", inv)} km");
                parts.Add($"wind {w.WindFrom.ToString("000", inv)}° {w.WindSpeed.ToString("0", inv)} m/s");
                if (w.Precipitation != PrecipitationKind.None && w.PrecipitationIntensity > 0)
                    parts.Add(w.Precipitation == PrecipitationKind.Snow ? "snow" : "rain");
                if (w.TemperatureC is { } t)
                    parts.Add($"{t.ToString("0", inv)} °C");
            }
        }

        return string.Join(" · ", parts);
    }
}
