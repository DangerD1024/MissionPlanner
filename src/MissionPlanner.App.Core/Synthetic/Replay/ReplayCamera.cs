using System.Numerics;

namespace MissionPlanner.App.Core.Synthetic.Replay;

/// <summary>
/// The log 3D view's orbit camera: it looks at <see cref="Target"/> (scene metres: x east, y up,
/// z south) along compass <see cref="Heading"/>, <see cref="Elevation"/> degrees from above the
/// horizon, from <see cref="Distance"/> metres. Drag to orbit, pan to move the target, wheel to zoom.
/// </summary>
public sealed record ReplayCamera
{
    public const float VerticalFov = 50 * MathF.PI / 180;

    public Vector3 Target { get; init; }

    public double Heading { get; init; } = 30;

    public double Elevation { get; init; } = 35;

    public double Distance { get; init; } = 400;

    public Vector3 Eye => SceneCamera.ChasePosition(Target, Heading, Elevation, Distance);

    public Matrix4x4 View() => Matrix4x4.CreateLookAt(Eye, Target, Vector3.UnitY);

    public Matrix4x4 Projection(float aspect) =>
        SceneCamera.Projection(VerticalFov, aspect, (float)Math.Clamp(Distance / 500, 0.3, 50), 60000);

    /// <summary>Turns about the target by a mouse drag (pixels).</summary>
    public ReplayCamera Orbit(double dx, double dy) => this with
    {
        Heading = PoseTracker.Norm360(Heading - dx * 0.35),
        Elevation = Math.Clamp(Elevation + dy * 0.3, 3, 89),
    };

    /// <summary>Moves the target over the ground so the scene follows a drag of (dx, dy) pixels in a view <paramref name="height"/> pixels tall.</summary>
    public ReplayCamera Pan(double dx, double dy, double height)
    {
        var metresPerPixel = 2 * Distance * Math.Tan(VerticalFov / 2) / Math.Max(1, height);
        var h = Heading * Math.PI / 180;
        // screen right and screen "up" (away from the camera) on the ground
        var right = SceneCamera.FromNed((float)-Math.Sin(h), (float)Math.Cos(h), 0);
        var forward = SceneCamera.FromNed((float)Math.Cos(h), (float)Math.Sin(h), 0);
        var move = right * (float)(-dx * metresPerPixel) + forward * (float)(dy * metresPerPixel);
        return this with { Target = Target + move };
    }

    public ReplayCamera Zoom(double factor) => this with { Distance = Math.Clamp(Distance * factor, 5, 60000) };

    /// <summary>A camera that shows a whole track of <paramref name="radius"/> metres around <paramref name="centre"/>.</summary>
    public static ReplayCamera Fit(Vector3 centre, double radius) => new()
    {
        Target = centre,
        Distance = Math.Clamp(radius * 2.4 + 60, 80, 50000),
    };
}

/// <summary>Finds the point of a drawn path under the mouse (screen space), for click-to-seek.</summary>
public static class TrackPicker
{
    /// <summary>
    /// The time on the path nearest to screen point (x, y) (pixels, top-down), interpolated along the
    /// segment; null when no segment passes within <paramref name="maxPixels"/>.
    /// </summary>
    public static double? Pick(IReadOnlyList<Vector3> points, IReadOnlyList<double> times, Matrix4x4 viewProjection,
        float width, float height, float x, float y, float maxPixels = 10)
    {
        if (points.Count == 0 || points.Count != times.Count)
            return null;
        var mouse = new Vector2(x, y);
        var best = maxPixels;
        double? found = null;
        Vector2? prev = null;
        for (var i = 0; i < points.Count; i++)
        {
            var s = Screen(points[i], viewProjection, width, height);
            if (s is { } p)
            {
                if (prev is { } q && i > 0)
                {
                    var ab = p - q;
                    var len2 = ab.LengthSquared();
                    var t = len2 > 1e-6f ? Math.Clamp(Vector2.Dot(mouse - q, ab) / len2, 0, 1) : 0;
                    var d = Vector2.Distance(mouse, q + ab * t);
                    if (d <= best)
                    {
                        best = d;
                        found = times[i - 1] + (times[i] - times[i - 1]) * t;
                    }
                }
                else if (Vector2.Distance(mouse, p) <= best)
                {
                    best = Vector2.Distance(mouse, p);
                    found = times[i];
                }
            }

            prev = s;
        }

        return found;
    }

    /// <summary>Pixel position of a scene point (null behind the camera).</summary>
    public static Vector2? Screen(Vector3 world, Matrix4x4 viewProjection, float width, float height)
    {
        var clip = Vector4.Transform(new Vector4(world, 1), viewProjection);
        if (clip.W <= 1e-4f)
            return null;
        return new Vector2((clip.X / clip.W + 1) / 2 * width, (clip.Y / clip.W + 1) / 2 * height);
    }
}
