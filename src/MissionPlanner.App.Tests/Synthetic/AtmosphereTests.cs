using System.Net;
using System.Numerics;
using MissionPlanner.App.Core.Synthetic;
using MissionPlanner.App.Core.ViewModels.Video;

namespace MissionPlanner.App.Tests.Synthetic;

/// <summary>Sun and moon, the 3D view's clock, sky and light by sun elevation, Open-Meteo weather, settings.</summary>
[TestClass]
public class AtmosphereTests
{
    private static DateTime Utc(int y, int mo, int d, int h, int mi, int s = 0) => new(y, mo, d, h, mi, s, DateTimeKind.Utc);

    // ---- sun ------------------------------------------------------------------------------------

    [TestMethod]
    public void SunMatchesTheNrelSpaReferenceCase()
    {
        // NREL SPA paper (Reda & Andreas 2004): 2003-10-17 12:30:30 MST (UTC−7) at 39.742476 N, 105.1786 W:
        // zenith 50.11162° (elevation 39.88838°), azimuth 194.34024°
        var sun = Astronomy.Sun(39.742476, -105.1786, Utc(2003, 10, 17, 19, 30, 30));
        Assert.AreEqual(39.88838, sun.Elevation, 0.05);
        Assert.AreEqual(194.34024, sun.Azimuth, 0.05);
    }

    [TestMethod]
    public void SolsticeAndEquinoxDeclinations()
    {
        // June solstice 2024-06-20 20:51 UTC, March equinox 2024-03-20 03:06 UTC
        Assert.AreEqual(23.44, Astronomy.SunDeclinationAndEquationOfTime(Utc(2024, 6, 20, 20, 51)).Declination, 0.01);
        Assert.AreEqual(0, Astronomy.SunDeclinationAndEquationOfTime(Utc(2024, 3, 20, 3, 6)).Declination, 0.01);
        // equation of time: about +16.4 min early November, −14.2 min mid February
        Assert.AreEqual(16.4, Astronomy.SunDeclinationAndEquationOfTime(Utc(2024, 11, 3, 12, 0)).EquationOfTime, 0.2);
        Assert.AreEqual(-14.2, Astronomy.SunDeclinationAndEquationOfTime(Utc(2024, 2, 11, 12, 0)).EquationOfTime, 0.2);
    }

    private const double CanberraLat = -35.2809, CanberraLng = 149.1300;

    /// <summary>The first minute in [from, to) when the true (unrefracted) elevation crosses −0.833° (sunrise/sunset).</summary>
    private static DateTime Crossing(DateTime from, DateTime to, bool rising)
    {
        for (var t = from; t < to; t = t.AddMinutes(0.25))
        {
            var a = Astronomy.Sun(CanberraLat, CanberraLng, t, refraction: false).Elevation + 0.833;
            var b = Astronomy.Sun(CanberraLat, CanberraLng, t.AddMinutes(0.25), refraction: false).Elevation + 0.833;
            if (rising ? a < 0 && b >= 0 : a > 0 && b <= 0)
                return t;
        }

        throw new AssertFailedException("no crossing");
    }

    [DataTestMethod]
    // timeanddate.com, Canberra, December 2026 (AEDT = UTC+11): sunrise, sunset, solar noon, noon altitude
    [DataRow(1, "05:42", "20:02", "12:52", 76.5)]
    [DataRow(21, "05:45", "20:17", "13:01", 78.2)]
    public void CanberraSunriseSunsetAndNoonMatchPublishedTables(int day, string rise, string set, string noon, double noonAltitude)
    {
        var aedt = TimeSpan.FromHours(11);
        DateTime Local(string hm) => new DateTime(2026, 12, day, 0, 0, 0, DateTimeKind.Utc) + TimeSpan.Parse(hm) - aedt;

        var sunrise = Crossing(Local(rise).AddMinutes(-20), Local(rise).AddMinutes(20), rising: true);
        Assert.AreEqual(0, (sunrise - Local(rise)).TotalMinutes, 1.6, $"sunrise {sunrise:HH:mm:ss} UTC");
        var sunset = Crossing(Local(set).AddMinutes(-20), Local(set).AddMinutes(20), rising: false);
        Assert.AreEqual(0, (sunset - Local(set)).TotalMinutes, 1.6, $"sunset {sunset:HH:mm:ss} UTC");

        // solar noon: the highest point
        var best = DateTime.MinValue;
        var max = -90.0;
        for (var t = Local(noon).AddMinutes(-30); t < Local(noon).AddMinutes(30); t = t.AddSeconds(15))
        {
            var e = Astronomy.Sun(CanberraLat, CanberraLng, t).Elevation;
            if (e > max)
            {
                max = e;
                best = t;
            }
        }

        Assert.AreEqual(0, (best - Local(noon)).TotalMinutes, 1.5, $"noon {best:HH:mm:ss} UTC");
        Assert.AreEqual(noonAltitude, max, 0.1);
        // south of the tropic in summer: the noon sun stands to the north
        Assert.AreEqual(0, PoseTrackerNorm(Astronomy.Sun(CanberraLat, CanberraLng, best).Azimuth), 2);
    }

    private static double PoseTrackerNorm(double az) => az > 180 ? az - 360 : az;

    [TestMethod]
    public void SunDirectionIsInTheSceneFrame()
    {
        // x east, y up, z south
        Assert.IsTrue(Vector3.Distance(new SkyPosition(0, 90).Direction, Vector3.UnitX) < 1e-5);
        Assert.IsTrue(Vector3.Distance(new SkyPosition(0, 0).Direction, -Vector3.UnitZ) < 1e-5);
        Assert.IsTrue(Vector3.Distance(new SkyPosition(90, 123).Direction, Vector3.UnitY) < 1e-5);
    }

    [TestMethod]
    public void MoonPhaseAndTheEclipseOf8April2024()
    {
        Assert.IsTrue(Astronomy.Moon(0, 0, Utc(2024, 4, 23, 23, 49)).Illumination > 0.99, "full moon");
        Assert.IsTrue(Astronomy.Moon(0, 0, Utc(2024, 4, 8, 18, 21)).Illumination < 0.01, "new moon");
        // total eclipse over Dallas at 18:42 UTC: moon on the sun
        var (moon, _) = Astronomy.Moon(32.78, -96.80, Utc(2024, 4, 8, 18, 42));
        var sun = Astronomy.Sun(32.78, -96.80, Utc(2024, 4, 8, 18, 42), refraction: false);
        Assert.IsTrue(Astronomy.Separation(moon, sun) < 0.7, $"separation {Astronomy.Separation(moon, sun):0.00}°");
    }

    // ---- clock ----------------------------------------------------------------------------------

    private sealed class FakeTime
    {
        public DateTime Now = Utc(2026, 12, 8, 10, 0);
    }

    [TestMethod]
    public void TimeSourceSelection()
    {
        var t = new FakeTime();
        var clock = new SceneClock(() => t.Now);
        var real = new AtmosphereSettings { RealTime = true };

        Assert.AreEqual((t.Now, SceneTimeSource.Computer), clock.Resolve(real));

        // no GPS fix: autopilots send 1970
        clock.NoteVehicleTime(Utc(1970, 1, 1, 0, 0, 12));
        Assert.AreEqual(SceneTimeSource.Computer, clock.Resolve(real).Source);

        // the vehicle's time, run on between readings
        var gps = Utc(2025, 7, 1, 6, 30);
        clock.NoteVehicleTime(gps);
        t.Now = t.Now.AddSeconds(3);
        clock.NoteVehicleTime(gps); // the same reading polled again keeps its arrival time
        Assert.AreEqual((gps.AddSeconds(3), SceneTimeSource.Vehicle), clock.Resolve(real));

        // no new reading for a while: the computer clock
        t.Now = t.Now.AddSeconds(20);
        Assert.AreEqual(SceneTimeSource.Computer, clock.Resolve(real).Source);

        // a log being played wins over the vehicle
        clock.NoteVehicleTime(gps.AddMinutes(1));
        var log = Utc(2023, 3, 3, 18, 0);
        clock.NoteLogTime(log, playing: false);
        t.Now = t.Now.AddSeconds(2);
        Assert.AreEqual((log, SceneTimeSource.Log), clock.Resolve(real), "paused: the log's time stays");
        clock.NoteLogTime(log, playing: true);
        t.Now = t.Now.AddSeconds(2);
        Assert.AreEqual((log.AddSeconds(2), SceneTimeSource.Log), clock.Resolve(real), "playing: runs on");
        clock.NoteLogTime(null, false);
        Assert.AreEqual(SceneTimeSource.Vehicle, clock.Resolve(real).Source);

        // set by hand wins over everything
        var manual = real with { RealTime = false, ManualTimeUtc = Utc(2026, 1, 1, 12, 0) };
        Assert.AreEqual((Utc(2026, 1, 1, 12, 0), SceneTimeSource.Manual), clock.Resolve(manual));
    }

    [TestMethod]
    public void UntilATimeIsChosenTheViewIsInDaylightWhereverItIs()
    {
        // the default: not the real time (a night sky in the evening), just day
        var d = new AtmosphereSettings();
        Assert.IsFalse(d.RealTime);
        Assert.IsFalse(d.ManualTimeSet);
        Assert.IsTrue((d with { ManualTimeUtc = Utc(2026, 1, 1, 3, 0) }).ManualTimeSet, "a time given is a time chosen");
        foreach (var (lat, lng) in new[] { (-35.9, 150.1), (50.4, 30.5), (64.1, -21.9), (-54.8, -68.3), (0.0, 179.0), (78.2, 15.6) })
        {
            var a = new SceneAtmosphere { Settings = d };
            var env = a.Evaluate(lat, lng, 0, 0);
            Assert.IsGreaterThan(20, env.Sun.Elevation, $"the sun is well up at {lat}, {lng}");
            Assert.AreEqual(0f, env.Stars);
        }
    }

    [TestMethod]
    public void DisplayTimeZone()
    {
        var utc = Utc(2026, 7, 1, 12, 0);
        var berlin = TimeZoneInfo.CreateCustomTimeZone("test+2", TimeSpan.FromHours(2), "test", "test");
        // a reported zone (Open-Meteo, timezone=auto) wins
        Assert.AreEqual(TimeSpan.FromHours(10), SceneClock.DisplayOffset(13.4, utc, TimeSpan.FromHours(10), berlin));
        // near the computer: its zone (with its daylight saving)
        Assert.AreEqual(TimeSpan.FromHours(2), SceneClock.DisplayOffset(13.4, utc, null, berlin));
        // far away: the longitude's nominal zone
        Assert.AreEqual(TimeSpan.FromHours(10), SceneClock.DisplayOffset(149.1, utc, null, berlin));
        Assert.AreEqual(TimeSpan.FromHours(-7), SceneClock.DisplayOffset(-105.2, utc, null, berlin));
        Assert.AreEqual("UTC+2", SceneClock.OffsetText(TimeSpan.FromHours(2)));
        Assert.AreEqual("UTC−3:30", SceneClock.OffsetText(TimeSpan.FromHours(-3.5)));
        Assert.AreEqual("UTC", SceneClock.OffsetText(TimeSpan.Zero));
    }

    // ---- sky and light --------------------------------------------------------------------------

    [TestMethod]
    public void SkyAndLightGrowWithTheSun()
    {
        float lastZenith = -1, lastAmbient = -1, lastSun = -1;
        for (var e = -30.0; e <= 90; e += 0.5)
        {
            var (zenith, horizon, ambient) = EnvironmentModel.Sky(e);
            var sun = EnvironmentModel.Luminance(EnvironmentModel.SunLight(e));
            var z = EnvironmentModel.Luminance(zenith);
            Assert.IsTrue(z >= lastZenith - 1e-6, $"zenith at {e}°");
            Assert.IsTrue(ambient >= lastAmbient - 1e-6, $"ambient at {e}°");
            Assert.IsTrue(sun >= lastSun - 1e-6, $"sun at {e}°");
            Assert.IsTrue(zenith.X is >= 0 and <= 1 && horizon.Y is >= 0 and <= 1);
            lastZenith = z;
            lastAmbient = ambient;
            lastSun = sun;
        }

        // day: blue overhead; night: dark; no direct sun below the horizon
        var (dayZ, dayH, dayA) = EnvironmentModel.Sky(45);
        Assert.IsTrue(dayZ.Z > dayZ.X + 0.3f && dayA > 0.7f);
        Assert.IsTrue(EnvironmentModel.Luminance(EnvironmentModel.Sky(-25).Zenith) < 0.03f);
        Assert.AreEqual(0f, EnvironmentModel.Luminance(EnvironmentModel.SunLight(-3)), 1e-6f);
        // sunset: the horizon and the light are warm
        var (_, sunsetH, _) = EnvironmentModel.Sky(0.5);
        Assert.IsTrue(sunsetH.X > sunsetH.Z + 0.3f, $"horizon {sunsetH}");
        var low = EnvironmentModel.SunLight(3);
        Assert.IsTrue(low.X > low.Z * 1.5f, $"light {low}");
        var high = EnvironmentModel.SunLight(60);
        Assert.AreEqual(high.X, high.Z, 1e-4f, "white by day");
        Assert.AreEqual(EnvironmentModel.Luminance(dayH), EnvironmentModel.Luminance(new Vector3(0.66f, 0.76f, 0.86f)), 0.02f);
    }

    private static SceneEnvironment Env(DateTime utc, AtmosphereSettings? s = null, SceneWeather? w = null) =>
        EnvironmentModel.Build(utc, SceneTimeSource.Manual, CanberraLat, CanberraLng, w ?? SceneWeather.Clear, 2000, s ?? new AtmosphereSettings());

    [TestMethod]
    public void NightLightingDarkensButKeepsTheGroundReadable()
    {
        var noon = Env(Utc(2026, 12, 21, 2, 0));
        var night = Env(Utc(2026, 12, 21, 14, 0));
        Assert.IsTrue(night.Sun.Elevation < -18);
        var dayLight = EnvironmentModel.Luminance(noon.Ambient + noon.LightColor * Math.Max(noon.LightDirection.Y, 0));
        var nightLight = EnvironmentModel.Luminance(night.Ambient + night.LightColor * Math.Max(night.LightDirection.Y, 0));
        Assert.IsTrue(nightLight < dayLight * 0.4f, $"night {nightLight}, day {dayLight}");
        Assert.IsTrue(EnvironmentModel.Luminance(night.Ambient) >= EnvironmentModel.MinNightAmbient - 1e-4f, "readable");
        Assert.IsTrue(night.Stars > 0.9f);
        Assert.AreEqual(Vector3.Zero, night.SunDiscColor);

        // night lighting off: lit as by day, the sky still dark
        var off = Env(Utc(2026, 12, 21, 14, 0), new AtmosphereSettings { NightLighting = false });
        Assert.IsTrue(EnvironmentModel.Luminance(off.Ambient) > 0.6f);
        Assert.IsTrue(EnvironmentModel.Luminance(off.SkyZenith) < 0.05f);
        Assert.AreEqual(0, Env(Utc(2026, 12, 21, 14, 0), new AtmosphereSettings { Stars = false }).Stars);
    }

    [TestMethod]
    public void OvercastGreysTheSkyAndCloudsWrapTheCamera()
    {
        var utc = Utc(2026, 12, 21, 2, 0);
        var clear = Env(utc);
        var overcast = Env(utc, w: SceneWeather.Clear with { CloudCover = 1, CloudThickness = 800 });
        Assert.IsTrue(EnvironmentModel.Luminance(overcast.LightColor) < EnvironmentModel.Luminance(clear.LightColor) * 0.3f);
        Assert.IsTrue(Math.Abs(overcast.SkyZenith.Z - overcast.SkyZenith.X) < Math.Abs(clear.SkyZenith.Z - clear.SkyZenith.X) * 0.5f, "grey");
        Assert.AreEqual(2000f, overcast.CloudBase);
        Assert.AreEqual(2800f, overcast.CloudTop);

        var below = overcast.ForEye(1500);
        Assert.AreEqual(0, below.InsideCloud);
        var inside = overcast.ForEye(2400);
        Assert.IsTrue(inside.InsideCloud > 0.9f && inside.Visibility < 100, $"inside {inside.InsideCloud}, vis {inside.Visibility}");
        var above = overcast.ForEye(3500);
        Assert.AreEqual(0, above.Overcast, "above the deck the sky is clear");
        // the edge fades in
        Assert.IsTrue(overcast.ForEye(2010).InsideCloud is > 0 and < 0.5f);

        // clouds off in the settings: no deck
        var off = Env(utc, new AtmosphereSettings { CloudQuality = CloudQuality.Off }, SceneWeather.Clear with { CloudCover = 1 });
        Assert.AreEqual(CloudQuality.Off, off.CloudQuality);
        Assert.AreEqual(0, off.ForEye(2400).InsideCloud);
    }

    [TestMethod]
    public void CloudLayersAreDrawnFarToNear()
    {
        var below = AtmosphereRenderer.CloudLayers(1000, 2000, 5, 500).Select(l => l.Y).ToArray();
        CollectionAssert.AreEqual(below.OrderByDescending(y => y).ToArray(), below, "from below: top first");
        var above = AtmosphereRenderer.CloudLayers(1000, 2000, 5, 3000).Select(l => l.Y).ToArray();
        CollectionAssert.AreEqual(above.OrderBy(y => y).ToArray(), above, "from above: base first");
        Assert.AreEqual(1100, below.Min(), 1e-3);

        var rain = new SceneEnvironment { Precipitation = PrecipitationKind.Rain, PrecipitationIntensity = 0.5f, CloudQuality = CloudQuality.Low, CloudCover = 1, CloudBase = 1000, CloudTop = 1600 };
        Assert.AreEqual(2500, AtmosphereRenderer.PrecipitationCount(rain, 500));
        Assert.AreEqual(0, AtmosphereRenderer.PrecipitationCount(rain, 2000), "none above the clouds");
    }

    [TestMethod]
    public void TheUniformBlockCarriesTheEnvironment()
    {
        var e = SceneEnvironment.Fixed;
        var d = EnvironmentBlock.Pack(e, 9000);
        Assert.AreEqual(48, d.Length);
        // the fixed look: ambient 0.72, sun 0.4, haze range, no visibility limit
        Assert.AreEqual(0.72f, d[12]);
        Assert.AreEqual(0.4f, d[8]);
        Assert.AreEqual(9000f, d[31]);
        Assert.AreEqual(1e9f, d[27]);
    }

    [TestMethod]
    public void TheAtmosphereFollowsTheSettingsAndTheWind()
    {
        var a = new SceneAtmosphere();
        Assert.AreSame(SceneEnvironment.Fixed, a.Evaluate(-35, 149, 600, 0), "off: the fixed look");
        a.Enabled = true;
        a.Settings = new AtmosphereSettings
        {
            RealTime = false,
            ManualTimeUtc = Utc(2026, 12, 21, 2, 0),
            Weather = WeatherMode.Manual,
            CloudCover = 60,
            CloudBase = 900,
            WindSpeed = 10,
            WindFrom = 270,
        };
        var e0 = a.Evaluate(-35, 149, 600, 10);
        Assert.AreEqual(SceneTimeSource.Manual, e0.Source);
        Assert.AreEqual(1500f, e0.CloudBase, "base above home");
        Assert.AreEqual(0.6f, e0.CloudCover, 1e-4f);
        var e1 = a.Evaluate(-35, 149, 600, 10.5);
        // a westerly carries the clouds east, faster aloft
        Assert.AreEqual(8f, e1.CloudDrift.X - e0.CloudDrift.X, 0.01f);
        Assert.AreEqual(0f, e1.CloudDrift.Y - e0.CloudDrift.Y, 0.01f);
        var moved = a.Evaluate(-35, 149.01, 600, 11);
        Assert.AreEqual(912, moved.WorldOrigin.X, 5, "the pattern stays on the ground");

        var text = SceneAtmosphere.ReadoutText(e1, TimeSpan.FromHours(11), a.Settings, a.CurrentWeather(a.Settings));
        StringAssert.Contains(text, "21 Dec 13:00 UTC+11 (set)");
        StringAssert.Contains(text, "clouds 60% at 900 m");
        StringAssert.Contains(text, "wind 270° 10 m/s");
    }

    // ---- settings -------------------------------------------------------------------------------

    private sealed class MemoryStore : IVideoSettingsStore
    {
        public readonly Dictionary<string, string> Values = new();
        public int Saves;

        public string? Get(string key) => Values.TryGetValue(key, out var v) ? v : null;

        public void Set(string key, string? value)
        {
            if (value == null)
                Values.Remove(key);
            else
                Values[key] = value;
        }

        public void Save() => Saves++;
    }

    [TestMethod]
    public void SettingsRoundTrip()
    {
        var store = new MemoryStore();
        Assert.AreEqual(new AtmosphereSettings(), AtmosphereSettings.Load(store.Get), "defaults");
        var s = new AtmosphereSettings
        {
            RealTime = false,
            ManualTimeUtc = Utc(2027, 3, 4, 5, 6, 7),
            NightLighting = false,
            Stars = false,
            CloudQuality = CloudQuality.High,
            Weather = WeatherMode.Live,
            CloudCover = 85,
            CloudBase = 450,
            VisibilityKm = 2.5,
            Precipitation = 30,
            Snow = true,
            WindSpeed = 12,
            WindFrom = 45,
            Readout = false,
        };
        s.Save(store.Set);
        Assert.IsTrue(AtmosphereSettings.Keys.All(k => k.StartsWith("next_3d_") && store.Values.ContainsKey(k)));
        // weather is switched off for now: a saved Live / Manual loads as Off, everything else round-trips
        Assert.AreEqual(AtmosphereSettings.WeatherEnabled ? s : s with { Weather = WeatherMode.Off }, AtmosphereSettings.Load(store.Get));

        // nonsense in the file falls back or is clamped
        store.Values[AtmosphereSettings.CoverKey] = "250";
        store.Values[AtmosphereSettings.WeatherKey] = "Sideways";
        var loaded = AtmosphereSettings.Load(store.Get);
        Assert.AreEqual(100, loaded.CloudCover);
        Assert.AreEqual(WeatherMode.Off, loaded.Weather);
    }

    [TestMethod]
    public void TheSettingsPageAppliesLiveAndCancelPutsThemBack()
    {
        var store = new MemoryStore();
        var atmosphere = new SceneAtmosphere { Settings = new AtmosphereSettings { CloudCover = 10 } };
        var vm = new AtmosphereSettingsViewModel(atmosphere, store);
        Assert.AreEqual(10, vm.CloudCover);
        vm.Weather = vm.WeatherModes.First(m => m.Value == WeatherMode.Manual);
        vm.CloudCover = 70;
        vm.RealTime = false;
        vm.ManualDate = new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero);
        vm.TimeOfDay = 13 * 60 + 30;
        Assert.AreEqual(70, atmosphere.Settings.CloudCover, "applied at once");
        Assert.AreEqual(WeatherMode.Manual, atmosphere.Settings.Weather);
        Assert.AreEqual(Utc(2026, 12, 21, 13, 30), atmosphere.Settings.ManualTimeUtc, "no frame yet: UTC");
        Assert.AreEqual("70", store.Get(AtmosphereSettings.CoverKey));
        Assert.IsTrue(store.Saves > 0);

        vm.Revert();
        Assert.AreEqual(10, atmosphere.Settings.CloudCover);
        Assert.AreEqual(WeatherMode.Off, atmosphere.Settings.Weather);
        Assert.AreEqual("10", store.Get(AtmosphereSettings.CoverKey));
        vm.Reset();
        Assert.AreEqual(new AtmosphereSettings().CloudCover, atmosphere.Settings.CloudCover);
    }

    // ---- Open-Meteo -----------------------------------------------------------------------------

    // a real answer (London, 8 Dec 2026, timezone=GMT)
    private const string London = """
        {"latitude":51.49288,"longitude":-0.102874756,"generationtime_ms":0.208,"utc_offset_seconds":0,"timezone":"GMT","timezone_abbreviation":"GMT","elevation":12.0,
         "current_units":{"time":"iso8601","interval":"seconds","cloud_cover":"%","cloud_cover_low":"%","cloud_cover_mid":"%","cloud_cover_high":"%","visibility":"m","precipitation":"mm","rain":"mm","showers":"mm","snowfall":"cm","weather_code":"wmo code","wind_speed_10m":"m/s","wind_direction_10m":"°","temperature_2m":"°C","dew_point_2m":"°C"},
         "current":{"time":"2026-12-08T19:30","interval":900,"cloud_cover":100,"cloud_cover_low":75,"cloud_cover_mid":100,"cloud_cover_high":84,"visibility":9500.00,"precipitation":0.15,"rain":0.15,"showers":0.00,"snowfall":0.00,"weather_code":53,"wind_speed_10m":2.70,"wind_direction_10m":244,"temperature_2m":9.4,"dew_point_2m":7.2}}
        """;

    [TestMethod]
    public void ParsesAnOpenMeteoAnswerAndMapsItToTheScene()
    {
        var r = OpenMeteoWeather.Parse(London, Utc(2026, 12, 8, 19, 40));
        Assert.AreEqual(75, r.CloudCoverLow);
        Assert.AreEqual(9500, r.Visibility);
        Assert.AreEqual(53, r.WeatherCode);
        Assert.AreEqual(2.7, r.WindSpeed);
        Assert.AreEqual(244, r.WindFrom);
        Assert.AreEqual(12, r.Elevation);
        Assert.AreEqual(TimeSpan.Zero, r.UtcOffset);
        Assert.AreEqual(Utc(2026, 12, 8, 19, 30), r.ObservedUtc);

        var w = OpenMeteoWeather.ToScene(r);
        Assert.AreEqual(0.75, w.CloudCover, 1e-9, "the low layer");
        // spread 2.2 °C × 125 m
        Assert.AreEqual(275, w.CloudBaseAgl, 1e-6);
        Assert.AreEqual(287, w.CloudBaseMsl!.Value, 1e-6);
        Assert.AreEqual(9500, w.Visibility);
        Assert.AreEqual(PrecipitationKind.Rain, w.Precipitation, "drizzle");
        Assert.AreEqual(0.3, w.PrecipitationIntensity, 1e-9);
        Assert.AreEqual(9.4, w.TemperatureC);
    }

    [TestMethod]
    public void WeatherCodesForSnowFogAndHighCloud()
    {
        var snow = OpenMeteoWeather.ToScene(new WeatherReport { WeatherCode = 73, Snowfall = 0.4, CloudCoverLow = 100, Temperature = -2, DewPoint = -3 });
        Assert.AreEqual(PrecipitationKind.Snow, snow.Precipitation);
        Assert.AreEqual(150, snow.CloudBaseAgl, "never lower than 150 m");
        var fog = OpenMeteoWeather.ToScene(new WeatherReport { WeatherCode = 45 });
        Assert.AreEqual(500, fog.Visibility);
        Assert.AreEqual(PrecipitationKind.None, fog.Precipitation);
        var cirrus = OpenMeteoWeather.ToScene(new WeatherReport { CloudCoverLow = 0, CloudCoverMid = 5, CloudCoverHigh = 80, Visibility = 24000 });
        Assert.AreEqual(6500, cirrus.CloudBaseAgl);
        Assert.AreEqual(0.48, cirrus.CloudCover, 1e-9);
        var storm = OpenMeteoWeather.PrecipitationOf(new WeatherReport { WeatherCode = 95, Rain = 12 });
        Assert.AreEqual((PrecipitationKind.Rain, 1.0), storm);
        var mid = OpenMeteoWeather.ToScene(new WeatherReport { CloudCoverLow = 0, CloudCoverMid = 60, Temperature = 20, DewPoint = 5 });
        Assert.AreEqual(2000, mid.CloudBaseAgl);
    }

    [TestMethod]
    public void CoordinatesAreRoundedToATenthOfADegree()
    {
        Assert.AreEqual(51.5, OpenMeteoWeather.Round(51.4567));
        Assert.AreEqual(-0.1, OpenMeteoWeather.Round(-0.1234));
        Assert.AreEqual(-35.4, OpenMeteoWeather.Round(-35.363261));
        var uri = OpenMeteoWeather.BuildUri(-35.363261, 149.16523).ToString();
        StringAssert.StartsWith(uri, "https://api.open-meteo.com/v1/forecast?latitude=-35.4&longitude=149.2&current=");
        StringAssert.Contains(uri, "wind_speed_unit=ms");
        StringAssert.Contains(uri, "timezone=auto");
        Assert.AreEqual("149.2", OpenMeteoWeather.BuildUri(0, 149.16523 + 360).Query.Split('&')[1].Split('=')[1], "wrapped");
    }

    [TestMethod]
    public void RefreshRules()
    {
        var now = Utc(2026, 12, 8, 12, 0);
        var r = new WeatherReport { Latitude = 51.5, Longitude = -0.1, FetchedUtc = now };
        Assert.IsTrue(OpenMeteoWeather.NeedsRefresh(null, 51.5, -0.1, now));
        Assert.IsFalse(OpenMeteoWeather.NeedsRefresh(r, 51.5, -0.1, now.AddMinutes(14)));
        Assert.IsTrue(OpenMeteoWeather.NeedsRefresh(r, 51.5, -0.1, now.AddMinutes(15)));
        Assert.IsFalse(OpenMeteoWeather.NeedsRefresh(r, 51.6, -0.1, now), "11 km");
        Assert.IsTrue(OpenMeteoWeather.NeedsRefresh(r, 51.7, -0.1, now), "22 km");
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public readonly List<HttpRequestMessage> Requests = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests)
                Requests.Add(request);
            return Task.FromResult(answer(request));
        }
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task FetchesThroughTheCacheAndBacksOffAfterErrors()
    {
        var dir = Path.Combine(TestEnvironment.DataRoot, "weather-" + Guid.NewGuid().ToString("N"));
        var t = new FakeTime { Now = Utc(2026, 12, 8, 19, 40) };
        var fail = false;
        var handler = new FakeHandler(_ => fail
            ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(London) });
        var weather = new OpenMeteoWeather(dir, handler, () => t.Now);
        var updates = 0;
        weather.Updated += (_, _) => Interlocked.Increment(ref updates);

        weather.Poll(51.4567, -0.1234);
        await weather.PendingFetch;
        Assert.AreEqual(1, handler.Requests.Count);
        var request = handler.Requests[0];
        Assert.AreEqual("https://api.open-meteo.com/v1/forecast?latitude=51.5&longitude=-0.1&current=" + OpenMeteoWeather.Fields + "&wind_speed_unit=ms&timezone=auto",
            request.RequestUri!.ToString(), "only the rounded position is sent");
        Assert.AreEqual("MissionPlanner", request.Headers.UserAgent.ToString());
        Assert.AreEqual(75, weather.Current!.CloudCoverLow);
        Assert.AreEqual(51.5, weather.Current.Latitude);
        Assert.AreEqual(1, updates);

        // nearby and soon: no new request
        t.Now = t.Now.AddMinutes(5);
        weather.Poll(51.52, -0.05);
        await weather.PendingFetch;
        Assert.AreEqual(1, handler.Requests.Count);

        // another app start with the same cache: answered from disk while fresh
        var again = new OpenMeteoWeather(dir, handler, () => t.Now);
        await again.FetchAsync(51.46, -0.14);
        Assert.AreEqual(1, handler.Requests.Count);
        Assert.AreEqual(75, again.Current!.CloudCoverLow);
        Assert.AreEqual(Utc(2026, 12, 8, 19, 40), again.Current.FetchedUtc);

        // 25 km on: a new place
        t.Now = t.Now.AddMinutes(1);
        weather.Poll(51.4567 + 0.23, -0.1234);
        await weather.PendingFetch;
        Assert.AreEqual(2, handler.Requests.Count);
        StringAssert.Contains(handler.Requests[1].RequestUri!.ToString(), "latitude=51.7&");

        // a failure: kept quiet for two minutes, then tried again
        fail = true;
        t.Now = t.Now.AddMinutes(16);
        weather.Poll(51.69, -0.12);
        await weather.PendingFetch;
        Assert.AreEqual(3, handler.Requests.Count);
        Assert.IsNotNull(weather.Error);
        Assert.IsNotNull(weather.Current, "the last report stays");
        weather.Poll(51.69, -0.12);
        await weather.PendingFetch;
        Assert.AreEqual(3, handler.Requests.Count, "backing off");
        t.Now = t.Now.AddMinutes(2.5);
        fail = false;
        weather.Poll(51.69, -0.12);
        await weather.PendingFetch;
        Assert.AreEqual(4, handler.Requests.Count);
        Assert.IsNull(weather.Error);
    }
}
