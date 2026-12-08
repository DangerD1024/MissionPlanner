using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using MissionPlanner.App.Core.Maps;
using MissionPlanner.Utilities;

namespace MissionPlanner.App.Core.ViewModels.FlightData;

/// <summary>
/// The mission route laid out by distance: metres from home to each mission item (index = mission
/// sequence, 0 = home) and the sequence numbers of the items the route passes through.
/// </summary>
public sealed record MissionRoute(double[] Cumulative, IReadOnlyList<int> Waypoints)
{
    public static readonly MissionRoute Empty = new([], []);

    /// <summary>Length of the whole route, metres.</summary>
    public double Total => Cumulative.Length < 2 ? 0 : Cumulative[^1];
}

/// <summary>A dot on the mission distance bar: a waypoint (or home, sequence 0) at its distance along the route.</summary>
public readonly record struct MissionBarPoint(int Seq, double Distance, bool Reached);

/// <summary>
/// What Mission Planner's distance bar shows along the top of the DATA map: the route's waypoints by
/// distance (those already passed drawn larger) and how far along it the vehicle is.
/// </summary>
public sealed record MissionBarModel(IReadOnlyList<MissionBarPoint> Points, double Total, double Flown, bool ShowFlown, int CurrentWp)
{
    public static readonly MissionBarModel Empty = new([], 0, 0, false, 0);

    /// <summary>The vehicle's place on the bar, 0..1.</summary>
    public double Fraction => Total > 0 ? Math.Clamp(Flown / Total, 0, 1) : 0;

    /// <summary>The same picture (records compare lists by reference).</summary>
    public bool SameAs(MissionBarModel? other) =>
        other != null && other.Total == Total && other.Flown == Flown && other.ShowFlown == ShowFlown &&
        other.CurrentWp == CurrentWp && other.Points.SequenceEqual(Points);
}

/// <summary>How far along the mission the vehicle is (Mission Planner's distance bar).</summary>
public static class MissionProgress
{
    /// <summary>
    /// Distance along the route from home to each mission item (index = mission sequence; 0 = home).
    /// Items without a location keep the distance of the item before.
    /// </summary>
    public static double[] Cumulative(double homeLat, double homeLng, IReadOnlyList<(double Lat, double Lng, bool HasLocation)> items)
    {
        var cum = new double[items.Count + 1];
        var lastLat = homeLat;
        var lastLng = homeLng;
        for (var i = 0; i < items.Count; i++)
        {
            var (lat, lng, has) = items[i];
            cum[i + 1] = cum[i];
            if (!has || (lat == 0 && lng == 0))
                continue;
            if (lastLat != 0 || lastLng != 0)
                cum[i + 1] += new PointLatLngAlt(lastLat, lastLng).GetDistance(new PointLatLngAlt(lat, lng));
            lastLat = lat;
            lastLng = lng;
        }

        return cum;
    }

    /// <summary>Flown and total metres for the current waypoint and the distance still to it.</summary>
    public static (double Flown, double Total) At(double[] cumulative, int currentWp, double distToWp)
    {
        if (cumulative.Length < 2)
            return (0, 0);
        var total = cumulative[^1];
        var wp = Math.Clamp(currentWp, 0, cumulative.Length - 1);
        return (Math.Clamp(cumulative[wp] - distToWp, 0, total), total);
    }

    /// <summary>
    /// The route the map draws (home, then the navigation commands with a position, as
    /// <see cref="MissionOverlay"/>), by distance. Items are mission sequence 1, 2, ...
    /// </summary>
    public static MissionRoute Route(TrackPoint? home, IReadOnlyList<PlanItem> mission)
    {
        var items = mission
            .Select(i => (i.Lat, i.Lng, MissionOverlay.IsRouteCommand(i.Command) && Math.Abs(i.Lat) <= 90 && Math.Abs(i.Lng) <= 180))
            .ToList();
        var hasHome = home is { } h && (h.Lat != 0 || h.Lng != 0);
        var cum = Cumulative(hasHome ? home!.Value.Lat : 0, hasHome ? home!.Value.Lng : 0, items);
        var waypoints = new List<int>();
        if (hasHome)
            waypoints.Add(0);
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].Item3 && (items[i].Lat != 0 || items[i].Lng != 0))
                waypoints.Add(i + 1);
        }

        return new MissionRoute(cum, waypoints);
    }

    /// <summary>
    /// The bar for the waypoint being flown to (MISSION_CURRENT) and the distance still to it, metres.
    /// Waypoints before the current one count as reached; <paramref name="showFlown"/> places the
    /// vehicle on the bar (only meaningful while it flies the mission).
    /// </summary>
    public static MissionBarModel Bar(MissionRoute route, int currentWp, double distToWp, bool showFlown)
    {
        var total = route.Total;
        if (total <= 0)
            return MissionBarModel.Empty;
        var points = route.Waypoints
            .Select(seq => new MissionBarPoint(seq, route.Cumulative[seq], currentWp > 0 && seq < currentWp))
            .ToList();
        var flown = showFlown ? At(route.Cumulative, currentWp, distToWp).Flown : 0;
        return new MissionBarModel(points, total, flown, showFlown, currentWp);
    }

    /// <summary>
    /// Whether the bar shows: a route, connected, and the setting (in Auto, as Mission Planner, or
    /// whenever there is a mission).
    /// </summary>
    public static bool IsVisible(MissionBarMode mode, bool connected, bool inAuto, double total) =>
        connected && total > 0 && mode switch
        {
            MissionBarMode.InAuto => inAuto,
            MissionBarMode.Always => true,
            _ => false,
        };

    /// <summary>"1.20 / 3.40 km" (or "450 / 800 m", feet as they are), in the user's distance unit; flown left out if negative.</summary>
    public static string DistanceText(double flownMetres, double totalMetres, double multiplier, string unit)
    {
        var total = totalMetres * multiplier;
        var flown = flownMetres * multiplier;
        var km = unit == "m" && total >= 1000;
        var scale = km ? 1000.0 : 1.0;
        var format = km ? "0.00" : "0";
        var u = km ? "km" : unit;
        var t = (total / scale).ToString(format, CultureInfo.InvariantCulture);
        return flownMetres < 0
            ? $"{t} {u}"
            : $"{(flown / scale).ToString(format, CultureInfo.InvariantCulture)} / {t} {u}";
    }
}

/// <summary>The GPS line over the DATA map.</summary>
public static class GpsInfoText
{
    public static string FixName(int fixType) => fixType switch
    {
        0 or 1 => "No fix",
        2 => "2D fix",
        3 => "3D fix",
        4 => "DGPS",
        5 => "RTK float",
        6 => "RTK fixed",
        _ => "GPS " + fixType.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>"3D fix · HDOP 0.7 · VDOP 1.1 · 14 sats"; VDOP only when the GPS reports it.</summary>
    public static string Format(int fixType, double hdop, double? vdop, double sats)
    {
        var v = vdop is { } d ? string.Create(CultureInfo.InvariantCulture, $" · VDOP {d:0.0}") : "";
        return string.Create(CultureInfo.InvariantCulture, $"{FixName(fixType)} · HDOP {hdop:0.0}{v} · {sats:0} sats");
    }

    /// <summary>VDOP from GPS_RAW_INT's epv (VDOP × 100, UINT16_MAX when unknown).</summary>
    public static double? Vdop(ushort epv) => epv == ushort.MaxValue ? null : Math.Round(epv / 100.0, 2);
}

public sealed partial class FlightDataViewModel
{
    private MissionRoute _missionRoute = MissionRoute.Empty;
    private int _infoTick;

    /// <summary>"3D fix · HDOP 0.7 · VDOP 1.1 · 14 sats" over the map.</summary>
    [ObservableProperty]
    private string _gpsInfo = "";

    [ObservableProperty]
    private bool _showWind;

    /// <summary>Where the wind blows towards, for the arrow (0 = up/north).</summary>
    [ObservableProperty]
    private double _windArrowAngle;

    [ObservableProperty]
    private string _windText = "";

    /// <summary>The mission distance bar along the top of the map (Map settings: in Auto, always or off).</summary>
    [ObservableProperty]
    private bool _showMissionProgress;

    [ObservableProperty]
    private MissionBarModel _missionBar = MissionBarModel.Empty;

    /// <summary>"1.20 / 3.40 km" beside the bar.</summary>
    [ObservableProperty]
    private string _missionProgressText = "";

    /// <summary>"WP 3 · 150 m": the waypoint being flown to and the distance still to it (in Auto).</summary>
    [ObservableProperty]
    private string _missionNextText = "";

    /// <summary>GPS line, wind arrow and mission progress over the map (a few times a second).</summary>
    private void UpdateMapInfo(MAVState vehicle, CurrentState cs)
    {
        if (++_infoTick % 4 != 0)
            return;

        // a link, or a telemetry log being played back
        var hasVehicle = IsConnected || Tlogs.IsLoaded;
        if (!hasVehicle)
        {
            GpsInfo = "";
            ShowWind = false;
            ShowMissionProgress = false;
            return;
        }

        double? vdop = null;
        try
        {
            if (vehicle.getPacketLast((uint)MAVLink.MAVLINK_MSG_ID.GPS_RAW_INT) is { } raw)
                vdop = GpsInfoText.Vdop(raw.ToStructure<MAVLink.mavlink_gps_raw_int_t>().epv);
        }
        catch (Exception)
        {
            // a malformed packet: no VDOP
        }

        GpsInfo = GpsInfoText.Format((int)cs.gpsstatus, cs.gpshdop, vdop, cs.satcount);

        // CurrentState.wind_dir is where the wind comes from
        var windMs = cs.wind_vel / CurrentState.multiplierspeed;
        ShowWind = windMs > 0.3;
        if (ShowWind)
        {
            WindArrowAngle = (cs.wind_dir + 180) % 360;
            WindText = string.Create(CultureInfo.InvariantCulture, $"{cs.wind_dir:0}° {cs.wind_vel:0.0} {Units.Speed}");
        }

        var auto = string.Equals(cs.mode, "Auto", StringComparison.OrdinalIgnoreCase);
        var show = MissionProgress.IsVisible(MapOptions.MissionBar, hasVehicle, auto, _missionRoute.Total);
        ShowMissionProgress = show;
        if (!show)
            return;

        var wpno = (int)cs.wpno;
        var bar = MissionProgress.Bar(_missionRoute, wpno, cs.wp_dist / CurrentState.multiplierdist, showFlown: auto);
        if (!bar.SameAs(MissionBar))
            MissionBar = bar;
        MissionProgressText = MissionProgress.DistanceText(auto ? bar.Flown : -1, bar.Total, CurrentState.multiplierdist, Units.Distance);
        MissionNextText = auto && wpno > 0
            ? L.Format("WP {0} · {1}", wpno, string.Create(CultureInfo.InvariantCulture, $"{cs.wp_dist:0} {Units.Distance}"))
            : "";
    }

    private Mission.PoiActions? _poi;

    /// <summary>The map's POI menu.</summary>
    public Mission.PoiActions Poi => _poi ??= new Mission.PoiActions(Services);

    /// <summary>A click on the HUD's EKF, Vibe or "Not Ready to Arm" opens its window, as Mission Planner.</summary>
    public void OpenHudItem(string item)
    {
        PageViewModel? page = item switch
        {
            "ekf" => new EkfStatusViewModel(Services),
            "vibe" => new VibrationViewModel(Services),
            "prearm" => new PrearmViewModel(Services),
            _ => null,
        };
        if (page != null)
            Services.Windows.Show(page, 560, item == "prearm" ? 420 : 380);
    }

    private bool? _hudSwapped;

    /// <summary>The HUD is shown big on the map side and the map small in its place (remembered).</summary>
    public bool IsHudSwapped
    {
        get => _hudSwapped ??= Settings.Instance.GetBoolean("next_hud_swap", false);
        set
        {
            if (IsHudSwapped == value)
                return;
            _hudSwapped = value;
            Settings.Instance["next_hud_swap"] = value.ToString();
            OnPropertyChanged();
        }
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void SwapHud() => IsHudSwapped = !IsHudSwapped;

    /// <summary>HUD menu > HUD options: ground colour, cells, user items.</summary>
    public Task OpenHudOptionsAsync() => Services.Windows.ShowDialogAsync(new HudOptionsViewModel(), 820, 620);

    /// <summary>Details of an ADS-B aircraft clicked on the map.</summary>
    public void ShowAdsbDetails(AdsbContact c)
    {
        var alt = c.AltitudeM * CurrentState.multiplieralt;
        var text = string.Create(CultureInfo.InvariantCulture,
            $"{c.Label} (ICAO {c.IcaoText}) · {alt:0} {Units.Altitude} · {c.SpeedMs * CurrentState.multiplierspeed:0} {Units.Speed} · heading {c.HeadingDeg:0}° · {(c.VerticalSpeedMs >= 0 ? "+" : "")}{c.VerticalSpeedMs:0.0} m/s · squawk {c.Squawk:0000}");
        if (c.IsStale)
            text += string.Create(CultureInfo.InvariantCulture, $" · last heard {c.Age.TotalSeconds:0} s ago");
        ShowToast(text, c.Threat == MAVLink.MAV_COLLISION_THREAT_LEVEL.HIGH, 8000);
    }
}
