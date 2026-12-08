using System.Numerics;
using MissionPlanner.App.Core.ViewModels.Logs;

namespace MissionPlanner.App.Core.Synthetic.Replay;

/// <summary>
/// A track laid out in the log view's scene: positions in metres around the flight's centre (x east,
/// y metres above sea level, z south), the RDP-thinned indices to draw, and the indices of mode changes.
/// Made once per track, off the render thread.
/// </summary>
public sealed class PreparedTrack
{
    public PreparedTrack(FlightTrack track)
    {
        Track = track;
        var (lat, lng) = track.Centre;
        Frame = new LocalFrame(lat, lng);
        var n = track.Positions.Count;
        Points = new Vector3[n];
        Times = new double[n];
        for (var i = 0; i < n; i++)
        {
            var p = track.Positions[i];
            var (e, no) = Frame.ToLocal(p.Lat, p.Lng);
            Points[i] = new Vector3((float)e, (float)p.Alt, (float)-no);
            Times[i] = p.Time;
        }

        // mode boundaries stay in the drawn path, so colours change where the mode did
        var keep = track.Modes.Skip(1).Select(m => track.PositionIndexAt(m.Start)).ToList();
        BaseIndices = TrackThinner.Thin(Points, TrackThinner.DefaultMaxPoints, keep);
    }

    public FlightTrack Track { get; }

    public LocalFrame Frame { get; }

    /// <summary>Every position, scene metres (y as logged: add the altitude offset to draw).</summary>
    public Vector3[] Points { get; }

    public double[] Times { get; }

    public int[] BaseIndices { get; }

    public Vector3 Local(double lat, double lng, double alt)
    {
        var (e, n) = Frame.ToLocal(lat, lng);
        return new Vector3((float)e, (float)alt, (float)-n);
    }
}

/// <summary>Builds what the log view draws over the terrain: the path, its curtain, the mission, the cursor.</summary>
public static class ReplayContent
{
    public const float PathWidth = 3.5f;
    public static readonly Vector4 MissionColor = new(0.96f, 0.82f, 0.2f, 0.95f);
    public static readonly Vector4 HomeColor = new(0.3f, 0.85f, 0.35f, 1f);

    /// <summary>
    /// The path (thinned, detailed around the cursor), coloured by mode, with a see-through curtain to
    /// the ground, plus the mission. Returns the drawn points and their times for picking.
    /// </summary>
    public static (OverlayGeometry Geometry, Vector3[] Points, double[] Times) Path(PreparedTrack t, int[] indices,
        Func<double, double, float?> ground, float altOffset, float fallbackGround)
    {
        var g = new OverlayGeometry();
        var track = t.Track;
        var pts = new Vector3[indices.Length];
        var times = new double[indices.Length];
        var colors = new Vector4[indices.Length];
        var grounds = new float[indices.Length];
        var span = 0;
        for (var k = 0; k < indices.Length; k++)
        {
            var i = indices[k];
            pts[k] = t.Points[i] with { Y = t.Points[i].Y + altOffset };
            times[k] = t.Times[i];
            while (span + 1 < track.Modes.Count && track.Modes[span + 1].Start <= times[k])
                span++;
            colors[k] = OverlayGeometry.Color(track.Modes.Count > 0 ? track.Modes[span].Color : FlightTrack.UnknownModeColor);
            var p = track.Positions[i];
            grounds[k] = Math.Min(ground(p.Lat, p.Lng) ?? fallbackGround, pts[k].Y);
        }

        for (var k = 1; k < pts.Length; k++)
            g.Wall(pts[k - 1], pts[k], grounds[k - 1], grounds[k], colors[k - 1] with { W = 0.2f });
        g.Path(pts, colors, PathWidth);

        Mission(g, t, ground, altOffset, fallbackGround);
        return (g, pts, times);
    }

    /// <summary>Where a mission item is drawn (scene metres), its altitude resolved from its frame.</summary>
    public static Vector3 MissionPoint(PreparedTrack t, FlightMissionItem item, Func<double, double, float?> ground, float homeAlt)
    {
        var alt = item.Frame switch
        {
            MissionAltitudeFrame.Absolute => item.Alt,
            MissionAltitudeFrame.Terrain => (ground(item.Lat, item.Lng) ?? homeAlt) + item.Alt,
            _ => homeAlt + item.Alt,
        };
        return t.Local(item.Lat, item.Lng, alt);
    }

    private static void Mission(OverlayGeometry g, PreparedTrack t, Func<double, double, float?> ground, float altOffset, float fallbackGround)
    {
        var track = t.Track;
        var homeAlt = (float)(track.Home?.Alt ?? (track.AltitudeReference == FlightAltitudeReference.RelativeToHome
            ? altOffset
            : track.Positions.Count > 0 ? ground(track.Positions[0].Lat, track.Positions[0].Lng) ?? track.Positions[0].Alt : fallbackGround));
        Vector3? previous = null;
        foreach (var item in track.Mission)
        {
            var p = MissionPoint(t, item, ground, homeAlt);
            var under = ground(item.Lat, item.Lng) ?? fallbackGround;
            g.Line(p with { Y = Math.Min(under, p.Y) }, p, new Vector4(1, 1, 1, 0.55f), 1.5f);
            if (previous is { } q)
                g.Line(q, p, MissionColor, 2f);
            g.Marker(p, MissionColor, 7);
            previous = p;
        }

        if (track.Home is { } h)
        {
            var p = t.Local(h.Lat, h.Lng, h.Alt);
            g.Marker(p with { Y = Math.Max(p.Y, ground(h.Lat, h.Lng) ?? p.Y) }, HomeColor, 7);
        }
    }

    /// <summary>The cursor: a line down to the ground under the vehicle and a dot always in sight.</summary>
    public static OverlayGeometry Cursor(Vector3 vehicle, float groundBelow)
    {
        var g = new OverlayGeometry();
        g.Line(vehicle with { Y = Math.Min(groundBelow, vehicle.Y) }, vehicle, new Vector4(1, 1, 1, 0.85f), 1.5f);
        g.Marker(vehicle, new Vector4(1, 1, 1, 1), 4, onTop: true);
        return g;
    }
}
