using System.Numerics;
using MissionPlanner.App.Core.Synthetic;
using MissionPlanner.App.Core.Synthetic.Replay;
using MissionPlanner.App.Core.ViewModels.Logs;

namespace MissionPlanner.App.Tests.Logs;

/// <summary>The log reviewer's 3D flight: track, attitude, modes and mission from DataFlash and telemetry logs, interpolation, thinning, picking, playback.</summary>
[TestClass]
public class FlightTrackTests
{
    private static FlightTrack Extract(byte[] data, string extension)
    {
        using var log = LogSource.Open(FlightLogFiles.Write(data, extension));
        return FlightTrackExtractor.Extract(log);
    }

    [TestMethod]
    public void DataFlashTrackHasPositionsAttitudeAndShape()
    {
        var track = Extract(FlightLogFiles.DataFlash(FlightLogFiles.Line), ".bin");

        Assert.IsTrue(track.HasPosition);
        Assert.AreEqual(201, track.Positions.Count, "POS at 10 Hz for 20 s");
        Assert.AreEqual(FlightAltitudeReference.Amsl, track.AltitudeReference);
        Assert.AreEqual(VehicleShape.Plane, track.Shape, "ArduPlane in MSG");
        Assert.AreEqual(0, track.Start, 1e-9);
        Assert.AreEqual(20, track.End, 1e-9);
        Assert.AreEqual(201, track.Attitudes.Count);

        // interpolated between samples
        var p = track.PositionAt(2.55)!.Value;
        var (lat, lng, alt) = FlightLogFiles.Line(2.55);
        Assert.AreEqual(lat, p.Lat, 1e-7);
        Assert.AreEqual(lng, p.Lng, 1e-7);
        Assert.AreEqual(alt, p.Alt, 0.01);

        // clamped at the ends
        Assert.AreEqual(FlightLogFiles.HomeAlt, track.PositionAt(-5)!.Value.Alt, 0.01);
        Assert.AreEqual(FlightLogFiles.HomeAlt + 20, track.PositionAt(99)!.Value.Alt, 0.01);

        // yaw goes the short way through north: 359° at 0.9 s, 0° at 1.0 s
        var a = track.AttitudeAt(0.95)!.Value;
        Assert.AreEqual(359.5, a.Yaw, 0.01);
        Assert.AreEqual(5 * Math.Sin(0.95), a.Roll, 0.05);

        var s = track.StateAt(10)!.Value;
        Assert.IsTrue(s.HasAttitude);
        Assert.AreEqual(FlightLogFiles.HomeAlt + 10, s.Alt, 0.01);
    }

    [TestMethod]
    public void ModesBecomeColouredSpansWithALegend()
    {
        var track = Extract(FlightLogFiles.DataFlash(FlightLogFiles.Line), ".bin");

        var names = track.Modes.Select(m => m.Name.ToUpperInvariant()).ToArray();
        CollectionAssert.AreEqual(new[] { "", "MANUAL", "LOITER", "AUTO", "LOITER" }, names);
        Assert.AreEqual(0, track.Modes[0].Start, 1e-9);
        Assert.AreEqual(0.5, track.Modes[0].End, 1e-6);
        Assert.AreEqual(5, track.Modes[2].Start, 1e-6);
        Assert.AreEqual(12, track.Modes[2].End, 1e-6);
        Assert.AreEqual(20, track.Modes[^1].End, 1e-9);
        // the spans join up
        for (var i = 1; i < track.Modes.Count; i++)
            Assert.AreEqual(track.Modes[i - 1].End, track.Modes[i].Start, 1e-9);

        // a mode keeps its colour; different modes differ; unknown is grey
        Assert.AreEqual(track.Modes[2].Color, track.Modes[4].Color);
        Assert.AreEqual(3, track.Modes.Skip(1).Select(m => m.Color).Distinct().Count());
        Assert.AreEqual(FlightTrack.UnknownModeColor, track.Modes[0].Color);
        CollectionAssert.AreEqual(new[] { "MANUAL", "LOITER", "AUTO" }, track.Legend.Select(l => l.Name.ToUpperInvariant()).ToArray());

        Assert.AreEqual("AUTO", track.ModeAt(13)!.Name.ToUpperInvariant());
        Assert.IsNull(track.ModeAt(0.2), "before the first mode change");
    }

    [TestMethod]
    public void ModeSpansFromChangesBeforeTheTrackStarts()
    {
        var pos = new[] { new FlightPosition(10, 1.5, 1.5, 0), new FlightPosition(20, 1.6, 1.6, 0) };
        var track = new FlightTrack(pos, [], [(1, "STABILIZE"), (2, "LOITER"), (15, "AUTO")], [], VehicleShape.Multirotor, FlightAltitudeReference.Amsl);
        // STABILIZE was replaced before the track started; LOITER holds from its start
        CollectionAssert.AreEqual(new[] { "LOITER", "AUTO" }, track.Modes.Select(m => m.Name).ToArray());
        Assert.AreEqual(10, track.Modes[0].Start);
        Assert.AreEqual(15, track.Modes[0].End);
        Assert.AreEqual(FlightTrack.ModeColor("LOITER", 0), track.Modes[0].Color);
    }

    [TestMethod]
    public void DataFlashMissionTakesTheNewestOfEachItem()
    {
        var track = Extract(FlightLogFiles.DataFlash(FlightLogFiles.Line), ".bin");

        Assert.IsNotNull(track.Home);
        Assert.AreEqual(FlightLogFiles.HomeAlt, track.Home!.Value.Alt, 0.01);
        // home is not in the list; the RTL has no place
        CollectionAssert.AreEqual(new[] { 1, 2 }, track.Mission.Select(m => m.Seq).ToArray());
        Assert.AreEqual(45, track.Mission[0].Alt, 1e-3, "the second upload wins");
        Assert.AreEqual(MissionAltitudeFrame.Relative, track.Mission[0].Frame);
        Assert.AreEqual(MissionAltitudeFrame.Terrain, track.Mission[1].Frame);
        Assert.AreEqual("WAYPOINT", track.Mission[0].CommandName);

        // drawn above home / above the ground under it
        var prepared = new PreparedTrack(track);
        var rel = ReplayContent.MissionPoint(prepared, track.Mission[0], (_, _) => 600, (float)FlightLogFiles.HomeAlt);
        Assert.AreEqual(FlightLogFiles.HomeAlt + 45, rel.Y, 0.01);
        var terrain = ReplayContent.MissionPoint(prepared, track.Mission[1], (_, _) => 600, (float)FlightLogFiles.HomeAlt);
        Assert.AreEqual(640, terrain.Y, 0.01);
    }

    [TestMethod]
    public void GpsIsUsedWithoutPos()
    {
        var track = Extract(FlightLogFiles.DataFlash(FlightLogFiles.Line, pos: false), ".bin");
        Assert.AreEqual(101, track.Positions.Count, "GPS at 5 Hz");
        Assert.AreEqual(FlightLogFiles.HomeAlt + 4, track.PositionAt(4)!.Value.Alt, 0.01);
    }

    [TestMethod]
    public void HeightsAboveHomeBecomeAboveSeaLevel()
    {
        // POS without an altitude above sea level (all zero) but with RelHomeAlt; home from the mission
        var track = Extract(FlightLogFiles.DataFlash(FlightLogFiles.Line, relativeOnly: true), ".bin");
        Assert.AreEqual(FlightAltitudeReference.Amsl, track.AltitudeReference);
        Assert.AreEqual(FlightLogFiles.HomeAlt + 7, track.PositionAt(7)!.Value.Alt, 0.01);

        // without a home: kept above home, for the view to stand on the ground
        var pos = new[] { new FlightPosition(0, 1.5, 1.5, 0), new FlightPosition(1, 1.6, 1.6, 10) };
        var relative = new FlightTrack(pos, [], [], [], VehicleShape.Multirotor, FlightAltitudeReference.RelativeToHome);
        Assert.AreEqual(FlightAltitudeReference.RelativeToHome, relative.AltitudeReference);
    }

    [TestMethod]
    public void NoPositionWithoutAGpsFix()
    {
        // the autopilot without a fix: positions around 0,0 are no place
        var track = Extract(FlightLogFiles.DataFlash(t => (t * 1e-6, t * 1e-6, 10), gpsStatus: 1), ".bin");
        Assert.IsFalse(track.HasPosition);
        Assert.AreEqual(0, track.Positions.Count);
        Assert.IsTrue(track.Attitudes.Count > 0, "attitude is still there");

        // and a log with no position at all
        var none = Extract(LogTestFiles.BinaryLog(withGps: false), ".bin");
        Assert.IsFalse(none.HasPosition);
        Assert.IsNull(none.PositionAt(1));
        Assert.IsNull(none.StateAt(1));
    }

    [TestMethod]
    public async Task ReplayTellsWhenThereIsNoPosition()
    {
        var path = FlightLogFiles.Write(LogTestFiles.BinaryLog(withGps: false), ".bin");
        using var log = LogSource.Open(path);
        var replay = new LogReplayViewModel();
        await replay.LoadAsync(log);
        Assert.IsFalse(replay.HasFlight);
        StringAssert.Contains(replay.Message, "No position");
        replay.PlayPauseCommand.Execute(null);
        Assert.IsFalse(replay.IsPlaying);
    }

    [TestMethod]
    public void TlogTrackAttitudeModesAndMission()
    {
        var track = Extract(FlightLogFiles.Tlog(new DateTime(2025, 3, 1, 10, 0, 0, DateTimeKind.Utc), FlightLogFiles.Line), ".tlog");

        Assert.IsTrue(track.HasPosition);
        Assert.AreEqual(31, track.Positions.Count);
        Assert.AreEqual(VehicleShape.Multirotor, track.Shape);
        Assert.AreEqual(FlightAltitudeReference.Amsl, track.AltitudeReference);
        Assert.AreEqual(FlightLogFiles.HomeAlt + 3.1, track.PositionAt(3.1)!.Value.Alt, 0.01);
        // ATTITUDE is in radians
        Assert.AreEqual(0.05 * 180 / Math.PI, track.AttitudeAt(1)!.Value.Roll, 0.01);
        Assert.AreEqual(0.1 * 3 * 180 / Math.PI, track.AttitudeAt(3)!.Value.Yaw, 0.05);

        CollectionAssert.AreEqual(new[] { "STABILIZE", "LOITER", "AUTO" }, track.Legend.Select(l => l.Name.ToUpperInvariant()).ToArray());
        Assert.AreEqual("LOITER", track.ModeAt(3)!.Name.ToUpperInvariant());

        Assert.AreEqual(FlightLogFiles.HomeAlt, track.Home!.Value.Alt, 0.01);
        CollectionAssert.AreEqual(new[] { 1, 2 }, track.Mission.Select(m => m.Seq).ToArray());
        Assert.AreEqual(40, track.Mission[1].Alt, 1e-3);
        Assert.AreEqual(MissionAltitudeFrame.Relative, track.Mission[1].Frame);
        Assert.AreEqual(FlightLogFiles.Line(4).Lat, track.Mission[1].Lat, 1e-6);
    }

    [TestMethod]
    public void ThinningKeepsEndsShapeAndChosenPoints()
    {
        // a wavy climb of 100 000 samples
        var pts = new Vector3[100_000];
        for (var i = 0; i < pts.Length; i++)
            pts[i] = new Vector3(i * 0.1f, 50 + 20 * MathF.Sin(i / 2000f), 30 * MathF.Cos(i / 3000f));
        var keep = new[] { 12_345, 54_321 };
        var idx = TrackThinner.Thin(pts, 800, keep);

        Assert.IsTrue(idx.Length <= 802, $"{idx.Length} points");
        Assert.AreEqual(0, idx[0]);
        Assert.AreEqual(pts.Length - 1, idx[^1]);
        CollectionAssert.IsSubsetOf(keep, idx);
        for (var i = 1; i < idx.Length; i++)
            Assert.IsTrue(idx[i] > idx[i - 1], "ascending, no repeats");

        // every original point stays close to the thinned line
        var worst = 0.0;
        var k = 0;
        for (var i = 0; i < pts.Length; i++)
        {
            while (k + 1 < idx.Length && idx[k + 1] < i)
                k++;
            var a = pts[idx[k]];
            var b = pts[idx[Math.Min(k + 1, idx.Length - 1)]];
            worst = Math.Max(worst, TrackThinner.DistanceToSegment(pts[i], a, b));
        }

        Assert.IsTrue(worst < 0.5, $"shape kept within {worst:0.00} m of 20 m waves");

        // a short path comes back whole
        Assert.AreEqual(10, TrackThinner.Thin(pts[..10], 800).Length);
    }

    [TestMethod]
    public void DetailWindowAddsEverySampleNearTheCursor()
    {
        var times = Enumerable.Range(0, 1000).Select(i => i * 0.1).ToArray();
        int[] baseIdx = [0, 500, 999];
        var idx = TrackThinner.WithDetail(baseIdx, times, 20, 30);
        CollectionAssert.IsSubsetOf(baseIdx, idx);
        CollectionAssert.IsSubsetOf(Enumerable.Range(200, 101).ToArray(), idx);
        Assert.AreEqual(3 + 101, idx.Length);
        // capped
        Assert.IsTrue(TrackThinner.WithDetail(baseIdx, times, 0, 100, maxDetail: 50).Length <= 53);
    }

    [TestMethod]
    public void PathIsColouredByModeWithACurtain()
    {
        var track = Extract(FlightLogFiles.DataFlash(FlightLogFiles.Line), ".bin");
        var prepared = new PreparedTrack(track);
        CollectionAssert.Contains(prepared.BaseIndices, track.PositionIndexAt(12), "a mode change point is kept");

        var (geometry, points, times) = ReplayContent.Path(prepared, prepared.BaseIndices, (_, _) => 580, 0, 580);
        Assert.AreEqual(points.Length, times.Length);
        var segments = points.Length - 1;
        Assert.AreEqual(segments * 6 * OverlayGeometry.FillFloats, geometry.Fills.Count, "one curtain quad per segment");

        // the segment starting at 13 s is AUTO-coloured
        var k = Array.FindIndex(times, t => t >= 13);
        var auto = OverlayGeometry.Color(track.ModeAt(13)!.Color);
        var lineStart = 0;
        var lines = geometry.Lines;
        // lines start with the path's segments, 6 vertices each
        var v = (lineStart + k * 6) * OverlayGeometry.LineFloats;
        Assert.AreEqual(auto.X, lines[v + 8], 1e-4);
        Assert.AreEqual(auto.Y, lines[v + 9], 1e-4);
        Assert.AreEqual(auto.Z, lines[v + 10], 1e-4);
        // two waypoints and home: markers
        Assert.AreEqual(3 * 6 * OverlayGeometry.MarkerFloats, geometry.Markers.Count);
    }

    [TestMethod]
    public void ClickingThePathFindsTheTimeThere()
    {
        Vector3[] pts = [new(-100, 0, 0), new(0, 0, 0), new(100, 0, 0)];
        double[] times = [10, 20, 30];
        var camera = new ReplayCamera { Target = Vector3.Zero, Heading = 0, Elevation = 60, Distance = 300 };
        var vp = camera.View() * camera.Projection(800f / 600);
        var a = TrackPicker.Screen(pts[1], vp, 800, 600)!.Value;
        var b = TrackPicker.Screen(pts[2], vp, 800, 600)!.Value;
        var mid = (a + b) / 2 + new Vector2(0, 3);
        Assert.AreEqual(25, TrackPicker.Pick(pts, times, vp, 800, 600, mid.X, mid.Y)!.Value, 0.2);
        // far from the path: nothing
        Assert.IsNull(TrackPicker.Pick(pts, times, vp, 800, 600, mid.X, mid.Y + 100));
    }

    [TestMethod]
    public void CameraPansOverTheGroundAndZooms()
    {
        var c = new ReplayCamera { Target = Vector3.Zero, Heading = 0, Elevation = 45, Distance = 100 };
        // dragging right moves the target west (the ground follows the mouse), with heading north
        var panned = c.Pan(100, 0, 600);
        Assert.IsTrue(panned.Target.X < 0);
        Assert.AreEqual(0, panned.Target.Y, 1e-4);
        // dragging down brings the far ground nearer: the target moves north (-z)
        Assert.IsTrue(c.Pan(0, 100, 600).Target.Z < 0);
        Assert.AreEqual(50, c.Zoom(0.5).Distance, 1e-9);
        Assert.AreEqual(89, c.Orbit(0, 1000).Elevation, 1e-9);
    }

    [TestMethod]
    public async Task PlaybackMovesTheCursorAtItsSpeed()
    {
        using var log = LogSource.Open(FlightLogFiles.Write(FlightLogFiles.DataFlash(FlightLogFiles.Line), ".bin"));
        var replay = new LogReplayViewModel();
        await replay.LoadAsync(log);
        Assert.IsTrue(replay.HasFlight);
        Assert.AreEqual(0, replay.CursorTime, 1e-9);
        Assert.IsFalse(replay.Advance(1), "paused");

        replay.PlayPauseCommand.Execute(null);
        Assert.IsTrue(replay.IsPlaying);
        replay.Advance(0.5);
        Assert.AreEqual(0.5, replay.CursorTime, 1e-9);
        replay.FasterCommand.Execute(null);
        replay.FasterCommand.Execute(null);
        Assert.AreEqual(5, replay.Speed);
        replay.Advance(1);
        Assert.AreEqual(5.5, replay.CursorTime, 1e-9);
        Assert.AreEqual("LOITER", replay.CurrentMode!.ToUpperInvariant());

        // stops at the end; play again starts over
        replay.Advance(100);
        Assert.AreEqual(20, replay.CursorTime, 1e-9);
        Assert.IsFalse(replay.IsPlaying);
        replay.PlayPauseCommand.Execute(null);
        Assert.AreEqual(0, replay.CursorTime, 1e-9);

        replay.Seek(-4);
        Assert.AreEqual(0, replay.CursorTime, "clamped to the flight");
        replay.SlowerCommand.Execute(null);
        Assert.AreEqual(2, replay.Speed);
    }

    [TestMethod]
    public async Task LogBrowserReadsTheFlightForThe3DView()
    {
        var ui = new FakeUiServices();
        using var vm = new LogBrowserViewModel(ui.CreateServices());
        await vm.OpenFileAsync(FlightLogFiles.Write(FlightLogFiles.DataFlash(FlightLogFiles.Line), ".bin"));
        Assert.IsTrue(vm.ThreeDVisible);
        Assert.IsTrue(vm.Replay.HasFlight);
        Assert.AreEqual(3, vm.Replay.Legend.Count);
        Assert.IsTrue(vm.Replay.HasMission);
        Assert.IsNull(vm.Replay.Message);

        vm.Show3D = false;
        Assert.IsFalse(vm.ThreeDVisible);
    }
}
