using MissionPlanner.App.Core.ViewModels.FlightData;

namespace MissionPlanner.App.Tests.FlightData;

/// <summary>
/// What a real optical-flow flight inside a room sent: the rangefinder reads under a metre.
/// </summary>
[TestClass]
public class TlogIndoorFlightTests
{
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
