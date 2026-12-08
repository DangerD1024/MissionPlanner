using MissionPlanner.App.Core.Maps;
using MissionPlanner.App.Core.ViewModels.FlightData;
using MissionPlanner.Utilities;

namespace MissionPlanner.App.Tests.FlightData;

/// <summary>
/// The DATA map's forum requests: Mission Planner's mission distance bar, VDOP beside HDOP, and
/// double-click Fly To Here (with its confirmation and Map settings switch).
/// </summary>
[TestClass]
public class MissionBarTests
{
    private static readonly string[] Keys = [MapOptions.MissionBarKey, MapOptions.DoubleClickFlyToKey];

    private Dictionary<string, string?> _saved = new();

    [ClassInitialize]
    public static void Init(TestContext _) =>
        MapTiles.Initialize(Path.Combine(TestEnvironment.DataRoot, "gmapcache") + Path.DirectorySeparatorChar);

    [TestInitialize]
    public void Save()
    {
        _saved = Keys.ToDictionary(k => k, k => Settings.Instance[k]);
        foreach (var k in Keys)
            Settings.Instance.Remove(k);
    }

    [TestCleanup]
    public void Restore()
    {
        foreach (var (k, v) in _saved)
        {
            if (v == null)
                Settings.Instance.Remove(k);
            else
                Settings.Instance[k] = v;
        }
    }

    private static PlanItem Wp(double lat, double lng) => new(MAVLink.MAV_CMD.WAYPOINT, 0, lat, lng);

    // home, WP1, a DO item, WP3, an ROI (a location, but not flown through), WP5: ~111 m legs northwards
    private static readonly TrackPoint Home = new(-35.001, 149);

    private static readonly PlanItem[] Mission =
    [
        Wp(-35.000, 149),
        new(MAVLink.MAV_CMD.DO_CHANGE_SPEED, 5, 0, 0),
        Wp(-34.999, 149),
        new(MAVLink.MAV_CMD.DO_SET_ROI, 0, -34.5, 149.5),
        Wp(-34.998, 149),
    ];

    [TestMethod]
    public void TheRouteLaysTheWaypointsOutByDistance()
    {
        var route = MissionProgress.Route(Home, Mission);
        CollectionAssert.AreEqual(new[] { 0, 1, 3, 5 }, route.Waypoints.ToArray(), "home and the flown-through waypoints only");
        Assert.HasCount(Mission.Length + 1, route.Cumulative);
        Assert.AreEqual(111.2, route.Cumulative[1], 1);
        Assert.AreEqual(route.Cumulative[1], route.Cumulative[2], 1e-9, "a DO item adds nothing");
        Assert.AreEqual(222.4, route.Cumulative[3], 2);
        Assert.AreEqual(route.Cumulative[3], route.Cumulative[4], 1e-9, "the ROI is not on the route");
        Assert.AreEqual(333.6, route.Total, 2);
    }

    [TestMethod]
    public void WithoutHomeTheBarStartsAtTheFirstWaypoint()
    {
        var route = MissionProgress.Route(null, Mission);
        CollectionAssert.AreEqual(new[] { 1, 3, 5 }, route.Waypoints.ToArray());
        Assert.AreEqual(0, route.Cumulative[1]);
        Assert.AreEqual(222.4, route.Total, 2);
    }

    [TestMethod]
    public void PassedWaypointsAreReachedAndTheVehicleSitsShortOfTheCurrentOne()
    {
        var route = MissionProgress.Route(Home, Mission);

        // flying to WP 3, 40 m still to go
        var bar = MissionProgress.Bar(route, 3, 40, showFlown: true);
        Assert.AreEqual(route.Total, bar.Total, 1e-9);
        Assert.AreEqual(3, bar.CurrentWp);
        CollectionAssert.AreEqual(new[] { true, true, false, false }, bar.Points.Select(p => p.Reached).ToArray(),
            "home and WP 1 passed, WP 3 and WP 5 ahead");
        CollectionAssert.AreEqual(route.Waypoints.Select(s => route.Cumulative[s]).ToArray(), bar.Points.Select(p => p.Distance).ToArray());
        Assert.AreEqual(route.Cumulative[3] - 40, bar.Flown, 1e-9);
        Assert.AreEqual(bar.Flown / bar.Total, bar.Fraction, 1e-12);

        // not started: nothing reached; outside Auto the vehicle is not placed
        var before = MissionProgress.Bar(route, 0, 0, showFlown: false);
        Assert.IsTrue(before.Points.All(p => !p.Reached));
        Assert.IsFalse(before.ShowFlown);
        Assert.AreEqual(0, before.Flown);

        // past the end: everything reached, flown clamped to the route
        var done = MissionProgress.Bar(route, 9, 0, showFlown: true);
        Assert.IsTrue(done.Points.All(p => p.Reached));
        Assert.AreEqual(route.Total, done.Flown, 1e-9);

        Assert.AreEqual(0, MissionProgress.Bar(route, 1, 5000, true).Flown, "never before home");
        Assert.AreSame(MissionBarModel.Empty, MissionProgress.Bar(MissionProgress.Route(Home, []), 1, 0, true));
        Assert.AreSame(MissionBarModel.Empty, MissionProgress.Bar(MissionRoute.Empty, 1, 0, true));
    }

    [TestMethod]
    public void SameAsComparesThePicture()
    {
        var route = MissionProgress.Route(Home, Mission);
        var a = MissionProgress.Bar(route, 3, 40, true);
        Assert.IsTrue(a.SameAs(MissionProgress.Bar(route, 3, 40, true)));
        Assert.IsFalse(a.SameAs(MissionProgress.Bar(route, 3, 39, true)));
        Assert.IsFalse(a.SameAs(MissionProgress.Bar(route, 5, 40, true)));
        Assert.IsFalse(a.SameAs(null));
    }

    [TestMethod]
    public void TheBarShowsAsTheMapSettingSays()
    {
        Assert.AreEqual(MissionBarMode.InAuto, MapOptions.MissionBar, "Mission Planner's: in Auto");
        Assert.IsTrue(MissionProgress.IsVisible(MissionBarMode.InAuto, true, true, 100));
        Assert.IsFalse(MissionProgress.IsVisible(MissionBarMode.InAuto, true, false, 100));
        Assert.IsTrue(MissionProgress.IsVisible(MissionBarMode.Always, true, false, 100));
        Assert.IsFalse(MissionProgress.IsVisible(MissionBarMode.Always, false, false, 100), "not without a link");
        Assert.IsFalse(MissionProgress.IsVisible(MissionBarMode.Always, true, true, 0), "not without a route");
        Assert.IsFalse(MissionProgress.IsVisible(MissionBarMode.Off, true, true, 100));

        Settings.Instance[MapOptions.MissionBarKey] = "nonsense";
        Assert.AreEqual(MissionBarMode.InAuto, MapOptions.MissionBar);
    }

    [TestMethod]
    public void DistancesAreInTheUsersUnit()
    {
        Assert.AreEqual("1.20 / 3.40 km", MissionProgress.DistanceText(1200, 3400, 1, "m"));
        Assert.AreEqual("450 / 800 m", MissionProgress.DistanceText(450, 800, 1, "m"));
        Assert.AreEqual("3.40 km", MissionProgress.DistanceText(-1, 3400, 1, "m"), "flown left out outside Auto");
        Assert.AreEqual("328 / 656 ft", MissionProgress.DistanceText(100, 200, 3.2808399, "ft"));
    }

    [TestMethod]
    public void GpsLineHasVdopBesideHdopWhenTheGpsReportsIt()
    {
        Assert.AreEqual("3D fix · HDOP 0.7 · VDOP 1.1 · 14 sats", GpsInfoText.Format(3, 0.7, 1.1, 14));
        Assert.AreEqual("RTK fixed · HDOP 0.5 · 21 sats", GpsInfoText.Format(6, 0.5, null, 21));
        Assert.AreEqual("No fix · HDOP 99.9 · 0 sats", GpsInfoText.Format(0, 99.9, null, 0));

        // GPS_RAW_INT epv: VDOP x 100, UINT16_MAX when unknown
        Assert.AreEqual(1.1, GpsInfoText.Vdop(110));
        Assert.IsNull(GpsInfoText.Vdop(ushort.MaxValue));
    }

    [TestMethod]
    public void DoubleClickFliesOnlyWhenOnAndCommandable()
    {
        Assert.IsTrue(MapOptions.DoubleClickFlyTo, "on unless switched off");
        Assert.IsTrue(MapDoubleClickFlyTo.Wanted(true, true, false, false));
        Assert.IsFalse(MapDoubleClickFlyTo.Wanted(false, true, false, false), "switched off in Map settings");
        Assert.IsFalse(MapDoubleClickFlyTo.Wanted(true, false, false, false), "no vehicle to command");
        Assert.IsFalse(MapDoubleClickFlyTo.Wanted(true, true, true, false), "Ctrl+click has flown there already");
        Assert.IsFalse(MapDoubleClickFlyTo.Wanted(true, true, false, true), "on an aircraft or POI");

        Assert.AreEqual("Fly to -35.363262, 149.165237 at 100 m above home?",
            MapDoubleClickFlyTo.ConfirmText(-35.3632621, 149.1652374, 100, "m", "above home"));
        Assert.AreEqual("Fly to -35.000000, 149.000000 at 32.8 ft above terrain?",
            MapDoubleClickFlyTo.ConfirmText(-35, 149, 32.81, "ft", "above terrain"));
    }

    [TestMethod]
    public async Task DoubleClickWithoutAVehicleAsksNothing()
    {
        var services = FakeUi.Services(out var ui);
        var vm = new FlightDataViewModel(services);
        await vm.FlyToHereOnDoubleClickAsync(-35, 149, ctrlHeld: false, onItem: false);
        Assert.IsEmpty(ui.Confirms);
        Assert.IsFalse(vm.IsToastVisible, "a double-click on the map without a vehicle is no error");
    }

    /// <summary>
    /// A log flown in Auto: the mission the vehicle sent (MISSION_ITEM_INT), MISSION_CURRENT 2 and
    /// 40 m still to go, a 3D fix with HDOP 0.7 and VDOP 1.1.
    /// </summary>
    private static string CreateAutoFlight()
    {
        var path = TlogWriter.TempPath("mission-bar");
        using var w = new TlogWriter(path);
        w.Heartbeat(TlogWriter.T0, gcs: true);
        const double lat0 = -35.001, lng0 = 149;
        for (var k = 0; k <= 12; k++)
        {
            var t = TlogWriter.T0.AddMilliseconds(250 * k);
            if (k % 4 == 0)
            {
                w.Write(t, MAVLink.MAVLINK_MSG_ID.HEARTBEAT, new MAVLink.mavlink_heartbeat_t(
                    custom_mode: 3, // Copter AUTO
                    type: (byte)MAVLink.MAV_TYPE.QUADROTOR,
                    autopilot: (byte)MAVLink.MAV_AUTOPILOT.ARDUPILOTMEGA,
                    base_mode: (byte)(MAVLink.MAV_MODE_FLAG.CUSTOM_MODE_ENABLED | MAVLink.MAV_MODE_FLAG.SAFETY_ARMED),
                    system_status: (byte)MAVLink.MAV_STATE.ACTIVE,
                    mavlink_version: 3));
            }

            if (k == 1)
            {
                // the mission as the vehicle sent it to a GCS: home, WP 1..3 ~111 m apart northwards
                for (ushort seq = 0; seq <= 3; seq++)
                {
                    w.Write(t, MAVLink.MAVLINK_MSG_ID.MISSION_ITEM_INT, new MAVLink.mavlink_mission_item_int_t
                    {
                        seq = seq, command = (ushort)MAVLink.MAV_CMD.WAYPOINT, frame = (byte)MAVLink.MAV_FRAME.GLOBAL_RELATIVE_ALT,
                        x = (int)Math.Round((lat0 + seq * 0.001) * 1e7), y = (int)Math.Round(lng0 * 1e7), z = 20,
                        target_system = 255, target_component = 190, mission_type = (byte)MAVLink.MAV_MISSION_TYPE.MISSION,
                    });
                }
            }

            w.Write(t, MAVLink.MAVLINK_MSG_ID.GLOBAL_POSITION_INT, new MAVLink.mavlink_global_position_int_t(
                (uint)k * 250, (int)Math.Round((lat0 + 0.0016) * 1e7), (int)Math.Round(lng0 * 1e7), 600_000, 20_000, 0, 0, 0, 0));
            w.Write(t, MAVLink.MAVLINK_MSG_ID.GPS_RAW_INT, new MAVLink.mavlink_gps_raw_int_t
            {
                time_usec = (ulong)k * 250_000, lat = (int)Math.Round((lat0 + 0.0016) * 1e7), lon = (int)Math.Round(lng0 * 1e7),
                fix_type = (byte)MAVLink.GPS_FIX_TYPE._3D_FIX, eph = 70, epv = 110, satellites_visible = 14,
                vel = ushort.MaxValue, cog = ushort.MaxValue,
            });
            w.Write(t, MAVLink.MAVLINK_MSG_ID.MISSION_CURRENT, new MAVLink.mavlink_mission_current_t { seq = 2 });
            w.Write(t, MAVLink.MAVLINK_MSG_ID.NAV_CONTROLLER_OUTPUT, new MAVLink.mavlink_nav_controller_output_t { wp_dist = 40 });
        }

        return path;
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task AReplayedAutoFlightShowsTheBarAndVdop()
    {
        var path = CreateAutoFlight();
        var vm = new FlightDataViewModel(FakeUi.Services(out _));
        await vm.Tlogs.LoadFileAsync(path);
        try
        {
            var until = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < until && !(vm.ShowMissionProgress && vm.MissionBar.Flown > 0 && vm.GpsInfo.Contains("VDOP")))
            {
                vm.Tick();
                await Task.Delay(20);
            }

            Assert.AreEqual("3D fix · HDOP 0.7 · VDOP 1.1 · 14 sats", vm.GpsInfo);
            Assert.IsTrue(vm.ShowMissionProgress, "in Auto with the vehicle's mission");
            var bar = vm.MissionBar;
            Assert.AreEqual(2, bar.CurrentWp);
            Assert.IsTrue(bar.ShowFlown);
            CollectionAssert.AreEqual(new[] { 1, 2, 3 }, bar.Points.Where(p => p.Seq > 0).Select(p => p.Seq).ToArray());
            CollectionAssert.AreEqual(new[] { true, false, false }, bar.Points.Where(p => p.Seq > 0).Select(p => p.Reached).ToArray());
            var wp2 = bar.Points.Single(p => p.Seq == 2).Distance;
            Assert.AreEqual(wp2 - 40, bar.Flown, 1, "40 m short of WP 2");
            StringAssert.StartsWith(vm.MissionNextText, "WP 2 · 40 m");
            StringAssert.EndsWith(vm.MissionProgressText, " m");
        }
        finally
        {
            vm.Tlogs.StopCommand.Execute(null);
            await vm.Tlogs.Engine.WaitForLoopAsync();
            File.Delete(path);
        }
    }

    [TestMethod]
    public void MapSettingsWriteTheBarAndDoubleClickOptions()
    {
        var services = FakeUi.Services(out _);
        var page = services.MapSettings;
        Assert.AreEqual(nameof(MissionBarMode.InAuto), page.MissionBarMode.Key);
        Assert.IsTrue(page.DoubleClickFlyTo);

        page.MissionBarMode = MapSettingsViewModel.MissionBarModes.Single(m => m.Key == nameof(MissionBarMode.Always));
        Assert.AreEqual("Always", Settings.Instance[MapOptions.MissionBarKey]);
        Assert.AreEqual(MissionBarMode.Always, MapOptions.MissionBar);

        page.DoubleClickFlyTo = false;
        Assert.AreEqual("False", Settings.Instance[MapOptions.DoubleClickFlyToKey]);
        Assert.IsFalse(MapOptions.DoubleClickFlyTo);

        page.MissionBarMode = MapSettingsViewModel.MissionBarModes[0];
        page.DoubleClickFlyTo = true;
    }
}
