using System.Globalization;
using System.Numerics;

namespace MissionPlanner.App.Core.Synthetic.Replay;

/// <summary>
/// Vertex data of the log view's overlays, built on the CPU: lines of a width in pixels (expanded in the
/// vertex shader), see-through fills (the curtain under the path), and round markers of a size in pixels.
/// </summary>
public sealed class OverlayGeometry
{
    /// <summary>a.xyz, b.xyz, end (0 = a, 1 = b), side (±1), rgba, width px.</summary>
    public const int LineFloats = 13;

    /// <summary>xyz, rgba.</summary>
    public const int FillFloats = 7;

    /// <summary>centre.xyz, corner.xy, rgba, size px.</summary>
    public const int MarkerFloats = 10;

    public List<float> Lines { get; } = new();

    public List<float> Fills { get; } = new();

    public List<float> Markers { get; } = new();

    /// <summary>Markers drawn over everything (the cursor).</summary>
    public List<float> TopMarkers { get; } = new();

    public void Line(Vector3 a, Vector3 b, Vector4 color, float width)
    {
        if (a == b)
            return;
        foreach (var (end, side) in new[] { (0f, 1f), (0f, -1f), (1f, 1f), (1f, 1f), (0f, -1f), (1f, -1f) })
        {
            Lines.AddRange([a.X, a.Y, a.Z, b.X, b.Y, b.Z, end, side, color.X, color.Y, color.Z, color.W, width]);
        }
    }

    /// <summary>A connected path; colour per point (segment i takes point i's).</summary>
    public void Path(IReadOnlyList<Vector3> points, IReadOnlyList<Vector4> colors, float width)
    {
        for (var i = 1; i < points.Count; i++)
            Line(points[i - 1], points[i], colors[i - 1], width);
    }

    /// <summary>A quad standing from the ground under a to the ground under b (the curtain).</summary>
    public void Wall(Vector3 a, Vector3 b, float groundA, float groundB, Vector4 color)
    {
        var a0 = a with { Y = groundA };
        var b0 = b with { Y = groundB };
        foreach (var p in new[] { a, a0, b, b, a0, b0 })
            Fills.AddRange([p.X, p.Y, p.Z, color.X, color.Y, color.Z, color.W]);
    }

    public void Marker(Vector3 centre, Vector4 color, float size, bool onTop = false)
    {
        var list = onTop ? TopMarkers : Markers;
        foreach (var (cx, cy) in new[] { (-1f, -1f), (1f, -1f), (1f, 1f), (1f, 1f), (-1f, 1f), (-1f, -1f) })
            list.AddRange([centre.X, centre.Y, centre.Z, cx, cy, color.X, color.Y, color.Z, color.W, size]);
    }

    /// <summary>"#rrggbb" to RGBA 0..1.</summary>
    public static Vector4 Color(string hex, float alpha = 1)
    {
        var s = hex.TrimStart('#');
        if (s.Length < 6 || !int.TryParse(s[..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v))
            return new Vector4(1, 1, 1, alpha);
        return new Vector4(((v >> 16) & 0xff) / 255f, ((v >> 8) & 0xff) / 255f, (v & 0xff) / 255f, alpha);
    }
}
