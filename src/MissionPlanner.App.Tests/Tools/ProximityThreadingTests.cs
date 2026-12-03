using System.Diagnostics;
using MissionPlanner.App.Core.ViewModels.Tools;
using MissionPlanner.App.Tests.FlightData;
using MissionPlanner.Utilities;
using static MAVLink;

namespace MissionPlanner.App.Tests.Tools;

/// <summary>
/// The radar reads the readings on the UI thread while the link's reader adds to them. A log with a
/// MAVLink lidar (OBSTACLE_DISTANCE, 72 readings per packet, kept 0.2 s) played with the radar open
/// broke the reading list that way: a null in it, a NullReferenceException in the UI tick, and the app
/// froze while the voice went on.
/// </summary>
[TestClass]
public class ProximityThreadingTests
{
    [TestMethod]
    [Timeout(60000)]
    public void ReadingsAddedByTheLinkWhileTheRadarDrawsStayIntact()
    {
        var services = FakeUi.Services(out _);
        var mav = services.Session.Mav;
        // a loaded log, playing (so the radar reads it on every redraw)
        mav.logplaybackfile = new BinaryReader(new MemoryStream());
        var vehicle = new MAVState(mav, 18, 196);
        mav.MAVlist[18, 196] = vehicle;
        mav.sysidcurrent = 18;
        mav.compidcurrent = 196;
        mav.logreadmode = true;
        var state = vehicle.Proximity.DirectionState;
        var radar = new ProximityViewModel(services);

        Exception? linkError = null;
        var stop = false;
        // the link's reader: OBSTACLE_DISTANCE as the lidar in the log sends it (0.8° steps, 30 of 72
        // used), and its distance sensors; readings that expire almost at once, so both threads remove
        var link = new Thread(() =>
        {
            try
            {
                var offset = 0.0;
                while (!Volatile.Read(ref stop))
                {
                    for (var a = 0; a < 30; a++)
                        state.Add(0, offset + 0.8 * a, 0.8, 100 + a, DateTime.Now, 0.0005);
                    state.Add(10, MAV_SENSOR_ORIENTATION.MAV_SENSOR_ROTATION_NONE, 300, DateTime.Now, 0.0005);
                    offset = (offset + 24) % 360;
                }
            }
            catch (Exception ex)
            {
                linkError = ex;
            }
        }) { IsBackground = true };
        link.Start();

        try
        {
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed.TotalSeconds < 8 && linkError == null)
            {
                // the UI tick (the radar redraws every other tick; a new log time each time)
                mav.lastlogread = mav.lastlogread.AddMilliseconds(1);
                radar.Tick();
                radar.Tick();
                lock (state)
                    Assert.IsFalse(state.GetRaw().Contains(null), "the reading list was broken by the two threads");
                state.GetClosest();
                state.GetWarnings();
            }
        }
        finally
        {
            Volatile.Write(ref stop, true);
            link.Join(5000);
        }

        Assert.IsNull(linkError, linkError?.ToString());
    }
}
