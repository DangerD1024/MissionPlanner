using MissionPlanner.App.Core.Maps;
using MissionPlanner.App.Core.Session;
using MissionPlanner.App.Core.Synthetic;
using MissionPlanner.App.Core.ViewModels.FlightData;
using MissionPlanner.ArduPilot;
using MissionPlanner.Utilities;

namespace MissionPlanner.App.Tests.FlightData;

/// <summary>
/// A helicopter log from the forum (indoor flight on optical flow): the GPS reports no fix and 0
/// satellites while its position wanders over the Atlantic (29..42°N, 12..18°W); the autopilot's
/// estimate is 0,0 until its origin is set and now and then afterwards. The map drew the track as a
/// fan of lines out to the GPS's positions and a quadcopter for the helicopter.
/// </summary>
[TestClass]
public class NoGpsFixPlaybackTests
{
    private const double Lat0 = 40.320793;
    private const double Lng0 = -3.687995;

    [ClassInitialize]
    public static void Init(TestContext _) =>
        MapTiles.Initialize(Path.Combine(TestEnvironment.DataRoot, "gmapcache") + Path.DirectorySeparatorChar);

    private static void Heartbeat(TlogWriter w, DateTime t) =>
        w.Write(t, MAVLink.MAVLINK_MSG_ID.HEARTBEAT, new MAVLink.mavlink_heartbeat_t(
            custom_mode: 0,
            type: (byte)MAVLink.MAV_TYPE.HELICOPTER,
            autopilot: (byte)MAVLink.MAV_AUTOPILOT.ARDUPILOTMEGA,
            base_mode: (byte)MAVLink.MAV_MODE_FLAG.CUSTOM_MODE_ENABLED,
            system_status: (byte)MAVLink.MAV_STATE.STANDBY,
            mavlink_version: 3));

    /// <summary>GPS_RAW_INT as that receiver sent it: no fix, 0 satellites, somewhere west of Africa.</summary>
    private static void NoFixGps(TlogWriter w, DateTime t, int k)
    {
        var lat = (int)((29.9 + k % 7 * 1.7) * 1e7);
        var lng = (int)((-15.6 + k % 5 * 0.9) * 1e7);
        w.Write(t, MAVLink.MAVLINK_MSG_ID.GPS_RAW_INT, new MAVLink.mavlink_gps_raw_int_t(
            (ulong)k * 250_000, lat, lng, 0, ushort.MaxValue, ushort.MaxValue, 0, ushort.MaxValue,
            (byte)MAVLink.GPS_FIX_TYPE.NO_FIX, 0, 0, 0, 0, 0, 0, 0));
    }

    private static void Position(TlogWriter w, DateTime t, int k, double lat, double lng) =>
        w.Write(t, MAVLink.MAVLINK_MSG_ID.GLOBAL_POSITION_INT, new MAVLink.mavlink_global_position_int_t(
            (uint)k * 250, (int)Math.Round(lat * 1e7), (int)Math.Round(lng * 1e7), 600_000, 1_000, 0, 0, 0, 0));

    /// <summary>
    /// 1 s with the estimate at 0,0, then 3 s drifting a few metres around the room with a 0,0
    /// estimate every 8th report; GPS_RAW_INT after every position.
    /// </summary>
    private static string CreateFlight()
    {
        var path = TlogWriter.TempPath("no-gps-fix");
        using var w = new TlogWriter(path);
        w.Heartbeat(TlogWriter.T0, gcs: true);
        Heartbeat(w, TlogWriter.T0);
        var frame = new LocalFrame(Lat0, Lng0);
        for (var k = 0; k <= 16; k++)
        {
            var t = TlogWriter.T0.AddMilliseconds(250 * k);
            w.Write(t, MAVLink.MAVLINK_MSG_ID.ATTITUDE, new MAVLink.mavlink_attitude_t((uint)k * 250, 0, 0, 0, 0, 0, 0));
            if (k < 4 || k % 8 == 7)
            {
                Position(w, t, k, 0, 0);
            }
            else
            {
                var (lat, lng) = frame.ToGeo(Math.Sin(k) * 2, k * 0.2);
                Position(w, t, k, lat, lng);
            }

            NoFixGps(w, t.AddMilliseconds(5), k);
            if (k % 4 == 0)
                Heartbeat(w, t);
        }

        return path;
    }

    /// <summary>
    /// The forum's log itself (not in the repository), when MP_TEST_TLOG names it: played at 10×,
    /// the whole track and every drawn vehicle position stay within a kilometre of the first one.
    /// </summary>
    [TestMethod]
    [Timeout(300000, CooperativeCancellation = true)]
    public async Task ARealLogWithoutGpsFixStaysPut()
    {
        var path = Environment.GetEnvironmentVariable("MP_TEST_TLOG");
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            Assert.Inconclusive("set MP_TEST_TLOG to a telemetry log flown without a GPS fix");
            return;
        }

        var vm = new FlightDataViewModel(FakeUi.Services(out _)) { Zoom = 20 };
        await vm.Tlogs.LoadFileAsync(path);
        vm.Tlogs.SelectedSpeed = vm.Tlogs.Speeds.First(s => s.Value == 10);
        try
        {
            LocalFrame? frame = null;
            var shown = 0;
            var until = DateTime.UtcNow.AddMinutes(4);
            while (vm.Tlogs.IsPlaying && DateTime.UtcNow < until)
            {
                vm.Tick();
                if (vm.MapModel.HasPosition)
                {
                    shown++;
                    frame ??= new LocalFrame(vm.MapModel.Lat, vm.MapModel.Lng);
                    var (e, n) = frame.Value.ToLocal(vm.MapModel.Lat, vm.MapModel.Lng);
                    Assert.IsLessThan(1000, Math.Abs(e) + Math.Abs(n), $"vehicle drawn at {vm.MapModel.Lat:0.0000},{vm.MapModel.Lng:0.0000}");
                }

                await Task.Delay(50);
            }

            Assert.IsNotNull(frame, "the vehicle was never shown");
            var track = vm.MapModel.Track;
            for (var i = 0; i < track.Count; i++)
            {
                var (e, n) = frame.Value.ToLocal(track[i].Lat, track[i].Lng);
                Assert.IsLessThan(1000, Math.Abs(e) + Math.Abs(n), $"track point {i} at {track[i].Lat:0.0000},{track[i].Lng:0.0000}");
            }

            Console.WriteLine($"shown {shown} ticks, track {track.Count} points, icon {vm.MapModel.Kind}");
        }
        finally
        {
            vm.Tlogs.StopCommand.Execute(null);
            await vm.Tlogs.Engine.WaitForLoopAsync();
        }
    }

    [TestMethod]
    public void AGpsPositionWithoutAFixIsNoPlace()
    {
        var cs = new CurrentState();
        cs.lat = 33.2;
        cs.lng = -16.1;
        Assert.IsTrue(cs.PositionFromGpsRaw(), "nothing from GLOBAL_POSITION_INT yet");
        cs.gpsstatus = (int)MAVLink.GPS_FIX_TYPE.NO_FIX;
        Assert.IsFalse(VehicleLocation.IsKnown(cs), "the receiver's guess without a fix");
        cs.gpsstatus = (int)MAVLink.GPS_FIX_TYPE._3D_FIX;
        Assert.IsTrue(VehicleLocation.IsKnown(cs), "a fix makes it a place");
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task TheTrackStaysInTheRoomAndTheIconIsAHelicopter()
    {
        var path = CreateFlight();
        var vm = new FlightDataViewModel(FakeUi.Services(out _)) { Zoom = 20 };
        await vm.Tlogs.LoadFileAsync(path);
        try
        {
            var frame = new LocalFrame(Lat0, Lng0);
            var shown = 0;
            var until = DateTime.UtcNow.AddSeconds(8);
            while (vm.Tlogs.IsPlaying && DateTime.UtcNow < until)
            {
                vm.Tick();
                vm.AdvanceVehicleMotion();
                if (vm.MapModel.HasPosition)
                {
                    shown++;
                    var (e, n) = frame.ToLocal(vm.MapModel.Lat, vm.MapModel.Lng);
                    Assert.IsLessThan(50, Math.Abs(e) + Math.Abs(n), $"vehicle drawn at {vm.MapModel.Lat:0.0000},{vm.MapModel.Lng:0.0000}");
                }

                await Task.Delay(20);
            }

            vm.Tick();
            Assert.IsGreaterThan(0, shown, "the vehicle was never shown");
            Assert.AreEqual(VehicleIconKind.Helicopter, vm.MapModel.Kind);

            var track = vm.MapModel.Track;
            Assert.IsGreaterThanOrEqualTo(3, track.Count);
            for (var i = 0; i < track.Count; i++)
            {
                var (e, n) = frame.ToLocal(track[i].Lat, track[i].Lng);
                Assert.IsLessThan(50, Math.Abs(e) + Math.Abs(n), $"track point {i} at {track[i].Lat:0.0000},{track[i].Lng:0.0000}");
            }
        }
        finally
        {
            vm.Tlogs.StopCommand.Execute(null);
            await vm.Tlogs.Engine.WaitForLoopAsync();
            File.Delete(path);
        }
    }
}
