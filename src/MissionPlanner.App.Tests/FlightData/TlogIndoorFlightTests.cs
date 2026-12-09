using MissionPlanner.App.Core.ViewModels.FlightData;

namespace MissionPlanner.App.Tests.FlightData;

/// <summary>
/// What a real optical-flow flight inside a room sent (a helicopter with its GPS switched off): the
/// receiver has no fix and reports positions far out at sea, and the rangefinder reads under a metre.
/// </summary>
[TestClass]
public class TlogIndoorFlightTests
{
    private const int RoomLat = 403207930;
    private const int RoomLng = -36879950;

    private static async Task<CurrentState> PlayAsync(Action<TlogWriter> write)
    {
        var path = TlogWriter.TempPath("indoor");
        using (var w = new TlogWriter(path))
        {
            w.Heartbeat(TlogWriter.T0, gcs: true);
            w.Heartbeat(TlogWriter.T0);
            write(w);
        }

        var mav = new MAVLinkInterface();
        using var engine = new TlogPlaybackEngine(mav, new FakeTlogClock());
        engine.Load(path);
        engine.Play();
        await engine.WaitForLoopAsync();
        return mav.MAV.cs;
    }

    private static void Position(TlogWriter w, int ms, int lat, int lng) =>
        w.Write(TlogWriter.T0.AddMilliseconds(ms), MAVLink.MAVLINK_MSG_ID.GLOBAL_POSITION_INT,
            new MAVLink.mavlink_global_position_int_t { time_boot_ms = (uint)ms, lat = lat, lon = lng, alt = 600_000, relative_alt = 500 });

    private static void Gps(TlogWriter w, int ms, int lat, int lng, MAVLink.GPS_FIX_TYPE fix) =>
        w.Write(TlogWriter.T0.AddMilliseconds(ms), MAVLink.MAVLINK_MSG_ID.GPS_RAW_INT,
            new MAVLink.mavlink_gps_raw_int_t { time_usec = (ulong)ms * 1000, lat = lat, lon = lng, alt = 600_000, fix_type = (byte)fix, eph = 9999, satellites_visible = 0 });

    [TestMethod]
    public async Task APositionFromAGpsWithoutAFixIsNotTheVehiclesPosition()
    {
        // the autopilot restarts: until its origin is set again it reports 0,0, and the GPS reports noise
        var cs = await PlayAsync(w =>
        {
            Position(w, 100, RoomLat, RoomLng);
            Position(w, 200, 0, 0);
            Gps(w, 300, 342270602, -147790210, MAVLink.GPS_FIX_TYPE.NO_FIX);
            Gps(w, 400, 281095085, -121231127, MAVLink.GPS_FIX_TYPE.NO_FIX);
        });

        Assert.AreEqual(RoomLat / 1e7, cs.lat, 1e-9, "the last position the autopilot gave stays");
        Assert.AreEqual(RoomLng / 1e7, cs.lng, 1e-9);
        Assert.AreEqual((float)(byte)MAVLink.GPS_FIX_TYPE.NO_FIX, cs.gpsstatus, "the rest of GPS_RAW_INT is still read");
    }

    [TestMethod]
    public async Task APositionFromAGpsWithAFixIsUsedWhileTheAutopilotHasNone()
    {
        var cs = await PlayAsync(w =>
        {
            Position(w, 100, 0, 0);
            Gps(w, 200, RoomLat + 1000, RoomLng - 1000, MAVLink.GPS_FIX_TYPE._3D_FIX);
        });

        Assert.AreEqual((RoomLat + 1000) / 1e7, cs.lat, 1e-9);
        Assert.AreEqual((RoomLng - 1000) / 1e7, cs.lng, 1e-9);
    }

    [TestMethod]
    public async Task ADownwardRangefinderUnderAMetreKeepsItsCentimetres()
    {
        var cs = await PlayAsync(w => w.Write(TlogWriter.T0.AddMilliseconds(100), MAVLink.MAVLINK_MSG_ID.DISTANCE_SENSOR,
            new MAVLink.mavlink_distance_sensor_t
            {
                time_boot_ms = 100,
                min_distance = 2,
                max_distance = 800,
                current_distance = 83,
                orientation = (byte)MAVLink.MAV_SENSOR_ORIENTATION.MAV_SENSOR_ROTATION_PITCH_270,
            }));

        Assert.AreEqual(0.83, cs.sonarrange / CurrentState.multiplieralt, 1e-4, "83 cm used to be cut down to 0 m");
    }
}
