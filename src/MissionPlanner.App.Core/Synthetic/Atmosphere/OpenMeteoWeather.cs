using System.Globalization;
using System.Text.Json;
using log4net;

namespace MissionPlanner.App.Core.Synthetic;

/// <summary>Current conditions from Open-Meteo, as reported (units: %, m, mm, cm, m/s, °, °C).</summary>
public sealed record WeatherReport
{
    /// <summary>The (rounded) place asked about.</summary>
    public double Latitude { get; init; }

    public double Longitude { get; init; }

    /// <summary>When it was fetched (computer clock, UTC).</summary>
    public DateTime FetchedUtc { get; init; }

    /// <summary>The time the conditions are for (UTC), if given.</summary>
    public DateTime? ObservedUtc { get; init; }

    public double? CloudCover { get; init; }
    public double? CloudCoverLow { get; init; }
    public double? CloudCoverMid { get; init; }
    public double? CloudCoverHigh { get; init; }
    public double? Visibility { get; init; }
    public double? Precipitation { get; init; }
    public double? Rain { get; init; }
    public double? Showers { get; init; }
    public double? Snowfall { get; init; }
    public int? WeatherCode { get; init; }
    public double? WindSpeed { get; init; }
    public double? WindFrom { get; init; }
    public double? Temperature { get; init; }
    public double? DewPoint { get; init; }

    /// <summary>The model's ground height at the place, metres above sea level.</summary>
    public double? Elevation { get; init; }

    /// <summary>The place's UTC offset (timezone=auto), daylight saving included.</summary>
    public TimeSpan? UtcOffset { get; init; }
}

/// <summary>
/// Live weather from the Open-Meteo forecast API (no key; free for non-commercial use). Only the
/// vehicle's position rounded to 0.1° (about 11 km) is sent, with a generic User-Agent. Answers are
/// kept on disk per rounded place and refreshed every 15 minutes or after moving more than 20 km.
/// </summary>
public sealed class OpenMeteoWeather
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(OpenMeteoWeather));

    public static readonly TimeSpan RefreshAge = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan RetryAfterError = TimeSpan.FromMinutes(2);
    public const double RefreshDistanceKm = 20;
    public const string UserAgent = "MissionPlanner";

    public const string Fields =
        "cloud_cover,cloud_cover_low,cloud_cover_mid,cloud_cover_high,visibility,precipitation,rain,showers,snowfall," +
        "weather_code,wind_speed_10m,wind_direction_10m,temperature_2m,dew_point_2m";

    private readonly HttpClient _http;
    private readonly string? _cacheDir;
    private readonly Func<DateTime> _now;
    private readonly object _gate = new();
    private Task? _fetch;
    private DateTime _retryAt = DateTime.MinValue;
    private WeatherReport? _current;

    public OpenMeteoWeather(string? cacheDir, HttpMessageHandler? handler = null, Func<DateTime>? utcNow = null)
    {
        _cacheDir = cacheDir;
        _now = utcNow ?? (() => DateTime.UtcNow);
        _http = handler != null ? new HttpClient(handler) : new HttpClient();
        _http.Timeout = TimeSpan.FromSeconds(20);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
    }

    /// <summary>The newest report, or null before the first.</summary>
    public WeatherReport? Current
    {
        get
        {
            lock (_gate)
                return _current;
        }
    }

    /// <summary>The last fetch's error, or null.</summary>
    public string? Error { get; private set; }

    /// <summary>Raised (on a pool thread) when <see cref="Current"/> changes.</summary>
    public event EventHandler? Updated;

    /// <summary>A coordinate rounded to 0.1° (the precision sent).</summary>
    public static double Round(double degrees) => Math.Round(degrees, 1, MidpointRounding.AwayFromZero);

    public static Uri BuildUri(double lat, double lng)
    {
        var la = Round(Math.Clamp(lat, -90, 90)).ToString("0.0", CultureInfo.InvariantCulture);
        var lo = Round(((lng + 540) % 360) - 180).ToString("0.0", CultureInfo.InvariantCulture);
        return new Uri($"https://api.open-meteo.com/v1/forecast?latitude={la}&longitude={lo}&current={Fields}&wind_speed_unit=ms&timezone=auto");
    }

    /// <summary>Whether a report is too old or too far away for the vehicle at <paramref name="lat"/>, <paramref name="lng"/>.</summary>
    public static bool NeedsRefresh(WeatherReport? report, double lat, double lng, DateTime nowUtc) =>
        report == null || nowUtc - report.FetchedUtc >= RefreshAge || nowUtc < report.FetchedUtc - TimeSpan.FromMinutes(1)
        || DistanceKm(report.Latitude, report.Longitude, lat, lng) > RefreshDistanceKm;

    /// <summary>Great-circle distance, km.</summary>
    public static double DistanceKm(double lat1, double lng1, double lat2, double lng2)
    {
        const double r = Math.PI / 180;
        var dlat = (lat2 - lat1) * r;
        var dlng = (lng2 - lng1) * r;
        var a = Math.Sin(dlat / 2) * Math.Sin(dlat / 2) + Math.Cos(lat1 * r) * Math.Cos(lat2 * r) * Math.Sin(dlng / 2) * Math.Sin(dlng / 2);
        return 2 * 6371.0 * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }

    /// <summary>
    /// Asks for fresh conditions when needed (cheap; call as often as convenient). Never blocks:
    /// the answer arrives through <see cref="Updated"/>.
    /// </summary>
    public void Poll(double lat, double lng)
    {
        if (!double.IsFinite(lat) || !double.IsFinite(lng))
            return;
        var now = _now();
        lock (_gate)
        {
            if (_fetch is { IsCompleted: false } || now < _retryAt || !NeedsRefresh(_current, lat, lng, now))
                return;
            _fetch = Task.Run(() => FetchAsync(lat, lng));
        }
    }

    /// <summary>The fetch started by <see cref="Poll"/>, for tests.</summary>
    internal Task PendingFetch
    {
        get
        {
            lock (_gate)
                return _fetch ?? Task.CompletedTask;
        }
    }

    /// <summary>Gets the report for a place: from the disk cache when fresh, else from Open-Meteo.</summary>
    public async Task<WeatherReport?> FetchAsync(double lat, double lng, CancellationToken cancel = default)
    {
        var rlat = Round(lat);
        var rlng = Round(lng);
        var now = _now();
        try
        {
            var report = ReadCache(rlat, rlng, now);
            if (report == null)
            {
                var json = await _http.GetStringAsync(BuildUri(rlat, rlng), cancel).ConfigureAwait(false);
                report = Parse(json, now) with { Latitude = rlat, Longitude = rlng };
                WriteCache(rlat, rlng, now, json);
            }

            lock (_gate)
                _current = report;
            Error = null;
            Updated?.Invoke(this, EventArgs.Empty);
            return report;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException or FormatException or KeyNotFoundException or InvalidOperationException)
        {
            Error = ex.Message;
            lock (_gate)
                _retryAt = _now() + RetryAfterError;
            Log.Warn("Open-Meteo: " + ex.Message);
            Updated?.Invoke(this, EventArgs.Empty);
            return null;
        }
    }

    private string? CachePath(double rlat, double rlng) => _cacheDir == null
        ? null
        : Path.Combine(_cacheDir, string.Create(CultureInfo.InvariantCulture, $"open-meteo_{rlat:0.0}_{rlng:0.0}.json"));

    private WeatherReport? ReadCache(double rlat, double rlng, DateTime now)
    {
        var path = CachePath(rlat, rlng);
        if (path == null || !File.Exists(path))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var fetched = doc.RootElement.GetProperty("fetched").GetDateTime().ToUniversalTime();
            if (now - fetched >= RefreshAge || fetched > now + TimeSpan.FromMinutes(1))
                return null;
            return Parse(doc.RootElement.GetProperty("response").GetRawText(), fetched) with { Latitude = rlat, Longitude = rlng };
        }
        catch (Exception ex) when (ex is JsonException or IOException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private void WriteCache(double rlat, double rlng, DateTime fetched, string json)
    {
        var path = CachePath(rlat, rlng);
        if (path == null)
            return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var response = JsonDocument.Parse(json);
            using var file = File.Create(path);
            using var w = new Utf8JsonWriter(file);
            w.WriteStartObject();
            w.WriteString("fetched", DateTime.SpecifyKind(fetched, DateTimeKind.Utc));
            w.WritePropertyName("response");
            response.RootElement.WriteTo(w);
            w.WriteEndObject();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn("weather cache: " + ex.Message);
        }
    }

    /// <summary>Reads an Open-Meteo forecast answer's <c>current</c> block.</summary>
    public static WeatherReport Parse(string json, DateTime fetchedUtc)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.True)
            throw new InvalidOperationException(root.TryGetProperty("reason", out var r) ? r.GetString() : "Open-Meteo error");
        var c = root.GetProperty("current");
        TimeSpan? offset = root.TryGetProperty("utc_offset_seconds", out var off) && off.ValueKind == JsonValueKind.Number
            ? TimeSpan.FromSeconds(off.GetDouble())
            : null;
        DateTime? observed = null;
        if (c.TryGetProperty("time", out var time) && time.ValueKind == JsonValueKind.String &&
            DateTime.TryParse(time.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var local))
            observed = DateTime.SpecifyKind(local - (offset ?? TimeSpan.Zero), DateTimeKind.Utc);

        return new WeatherReport
        {
            Latitude = Num(root, "latitude") ?? 0,
            Longitude = Num(root, "longitude") ?? 0,
            FetchedUtc = fetchedUtc,
            ObservedUtc = observed,
            CloudCover = Num(c, "cloud_cover"),
            CloudCoverLow = Num(c, "cloud_cover_low"),
            CloudCoverMid = Num(c, "cloud_cover_mid"),
            CloudCoverHigh = Num(c, "cloud_cover_high"),
            Visibility = Num(c, "visibility"),
            Precipitation = Num(c, "precipitation"),
            Rain = Num(c, "rain"),
            Showers = Num(c, "showers"),
            Snowfall = Num(c, "snowfall"),
            WeatherCode = Num(c, "weather_code") is { } code ? (int)code : null,
            WindSpeed = Num(c, "wind_speed_10m"),
            WindFrom = Num(c, "wind_direction_10m"),
            Temperature = Num(c, "temperature_2m"),
            DewPoint = Num(c, "dew_point_2m"),
            Elevation = Num(root, "elevation"),
            UtcOffset = offset,
        };
    }

    private static double? Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d) ? d : null;

    // ---- report → scene ---------------------------------------------------------------------

    /// <summary>
    /// Cloud base above the ground from the temperature / dew point spread (about 125 m per °C, the
    /// height where rising air saturates), or null without both.
    /// </summary>
    public static double? EstimatedCloudBase(double? temperature, double? dewPoint) =>
        temperature is { } t && dewPoint is { } d ? Math.Max(0, t - d) * 125 : null;

    /// <summary>The scene weather a report describes.</summary>
    public static SceneWeather ToScene(WeatherReport r)
    {
        var low = r.CloudCoverLow ?? 0;
        var mid = r.CloudCoverMid ?? 0;
        var high = r.CloudCoverHigh ?? 0;
        var spreadBase = EstimatedCloudBase(r.Temperature, r.DewPoint);
        double cover, baseAgl, thickness;
        // the lowest layer that is there is the one that matters to the pilot (and hides the others)
        if (low >= 15 || (r.CloudCoverLow == null && (r.CloudCover ?? 0) > 0))
        {
            cover = r.CloudCoverLow == null ? r.CloudCover ?? 0 : low;
            baseAgl = Math.Clamp(spreadBase ?? 900, 150, 2000);
            thickness = AtmosphereSettings.CloudThicknessFor(cover / 100);
        }
        else if (mid >= 15)
        {
            cover = mid;
            baseAgl = Math.Clamp(spreadBase ?? 2500, 2000, 4500);
            thickness = 700;
        }
        else if (high >= 15)
        {
            cover = high * 0.6; // thin cirrus
            baseAgl = 6500;
            thickness = 400;
        }
        else
        {
            cover = Math.Max(low, Math.Max(mid, high));
            baseAgl = Math.Clamp(spreadBase ?? 1200, 300, 2000);
            thickness = 250;
        }

        var visibility = r.Visibility is { } v and > 0 ? v
            : r.WeatherCode is 45 or 48 ? 500
            : double.PositiveInfinity;

        var (kind, intensity) = PrecipitationOf(r);
        return new SceneWeather(
            Math.Clamp(cover / 100, 0, 1),
            baseAgl,
            r.Elevation is { } e ? e + baseAgl : null,
            thickness,
            visibility,
            kind,
            intensity,
            r.WindSpeed ?? 0,
            r.WindFrom ?? 0,
            r.Temperature);
    }

    /// <summary>Rain or snow and how heavy (0 … 1), from the amounts and the WMO weather code.</summary>
    public static (PrecipitationKind Kind, double Intensity) PrecipitationOf(WeatherReport r)
    {
        var code = r.WeatherCode ?? 0;
        var snowCode = code is >= 71 and <= 77 or 85 or 86;
        var rainCode = code is >= 51 and <= 67 or >= 80 and <= 82 or >= 95;
        var fromCode = code switch
        {
            51 or 56 or 77 => 0.15,
            53 or 61 or 71 or 80 => 0.3,
            55 or 57 or 63 or 66 or 73 or 81 or 85 => 0.55,
            65 or 67 or 75 or 82 or 86 => 0.85,
            >= 95 => 0.9,
            _ => 0.0,
        };
        var snowfall = r.Snowfall ?? 0; // cm
        var rain = Math.Max(r.Rain ?? 0, 0) + Math.Max(r.Showers ?? 0, 0);
        var total = Math.Max(r.Precipitation ?? 0, rain + snowfall * 0.7);
        var snow = snowCode || snowfall > 0 && snowfall * 0.7 >= rain;
        if (total <= 0 && !snowCode && !rainCode)
            return (PrecipitationKind.None, 0);
        var fromAmount = total > 0 ? Math.Clamp(total / 4, 0.12, 1) : 0;
        return (snow ? PrecipitationKind.Snow : PrecipitationKind.Rain, Math.Max(fromAmount, fromCode));
    }
}
