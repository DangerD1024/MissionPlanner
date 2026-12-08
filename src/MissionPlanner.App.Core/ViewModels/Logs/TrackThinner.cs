using System.Numerics;

namespace MissionPlanner.App.Core.ViewModels.Logs;

/// <summary>
/// Thins a 3D flight path for drawing while keeping its shape: each point gets an importance by
/// Ramer–Douglas–Peucker (how far it stands off the line between its neighbours at the level it was
/// split, never more than its parent's), and the most important points are kept. Endpoints and any
/// points asked for (mode changes) always stay. <see cref="WithDetail"/> adds every sample of a time
/// window, so the stretch around the cursor is drawn in full.
/// </summary>
public static class TrackThinner
{
    /// <summary>Points the path is thinned to for the 3D view.</summary>
    public const int DefaultMaxPoints = 6000;

    /// <summary>Above this many samples, an even stride comes first (RDP's cost grows with the input).</summary>
    public const int MaxRdpInput = 250_000;

    /// <summary>Indices (ascending) of at most <paramref name="maxPoints"/> points, plus <paramref name="keep"/>.</summary>
    public static int[] Thin(IReadOnlyList<Vector3> points, int maxPoints = DefaultMaxPoints, IEnumerable<int>? keep = null)
    {
        ArgumentNullException.ThrowIfNull(points);
        var n = points.Count;
        if (n <= Math.Max(2, maxPoints))
            return Enumerable.Range(0, n).ToArray();

        // very long paths: an even stride first (first, last and the kept ones included)
        int[] candidates;
        if (n > MaxRdpInput)
        {
            var set = new SortedSet<int>();
            var step = (double)(n - 1) / (MaxRdpInput - 1);
            for (var i = 0; i < MaxRdpInput; i++)
                set.Add((int)Math.Round(i * step));
            if (keep != null)
            {
                foreach (var k in keep)
                {
                    if (k >= 0 && k < n)
                        set.Add(k);
                }
            }

            candidates = set.ToArray();
        }
        else
        {
            candidates = Enumerable.Range(0, n).ToArray();
        }

        var sub = new Vector3[candidates.Length];
        for (var i = 0; i < sub.Length; i++)
            sub[i] = points[candidates[i]];
        var importance = Importance(sub);
        if (keep != null)
        {
            var forced = keep.ToHashSet();
            for (var i = 0; i < candidates.Length; i++)
            {
                if (forced.Contains(candidates[i]))
                    importance[i] = double.PositiveInfinity;
            }
        }

        var chosen = Select(importance, maxPoints);
        var result = new int[chosen.Length];
        for (var i = 0; i < chosen.Length; i++)
            result[i] = candidates[chosen[i]];
        return result;
    }

    /// <summary>RDP importance of each point (metres); the endpoints are infinite.</summary>
    public static double[] Importance(IReadOnlyList<Vector3> points)
    {
        var n = points.Count;
        var importance = new double[n];
        if (n == 0)
            return importance;
        importance[0] = importance[n - 1] = double.PositiveInfinity;
        var stack = new Stack<(int A, int B, double Cap)>();
        stack.Push((0, n - 1, double.PositiveInfinity));
        while (stack.Count > 0)
        {
            var (a, b, cap) = stack.Pop();
            if (b - a < 2)
                continue;
            var pa = points[a];
            var pb = points[b];
            var best = -1.0;
            var at = a + 1;
            for (var i = a + 1; i < b; i++)
            {
                var d = DistanceToSegment(points[i], pa, pb);
                if (d > best)
                {
                    best = d;
                    at = i;
                }
            }

            var v = Math.Min(best, cap);
            importance[at] = v;
            stack.Push((a, at, v));
            stack.Push((at, b, v));
        }

        return importance;
    }

    /// <summary>Indices (ascending) of the <paramref name="maxPoints"/> most important points.</summary>
    public static int[] Select(double[] importance, int maxPoints)
    {
        var n = importance.Length;
        if (n <= maxPoints)
            return Enumerable.Range(0, n).ToArray();
        var order = Enumerable.Range(0, n).ToArray();
        var keys = new double[n];
        for (var i = 0; i < n; i++)
            keys[i] = -importance[i];
        Array.Sort(keys, order);
        var forced = 0;
        while (forced < n && double.IsPositiveInfinity(importance[order[forced]]))
            forced++;
        var take = Math.Max(maxPoints, forced);
        var chosen = order[..take];
        Array.Sort(chosen);
        return chosen;
    }

    /// <summary>
    /// <paramref name="baseIndices"/> plus the samples whose time is within [from, to] (evenly thinned
    /// to <paramref name="maxDetail"/>), ascending without repeats.
    /// </summary>
    public static int[] WithDetail(int[] baseIndices, IReadOnlyList<double> times, double from, double to, int maxDetail = 4000)
    {
        if (times.Count == 0 || to < from)
            return baseIndices;
        var lo = LowerBound(times, from);
        var hi = LowerBound(times, to + 1e-9) - 1;
        if (hi < lo)
            return baseIndices;
        var set = new SortedSet<int>(baseIndices);
        var count = hi - lo + 1;
        var step = count > maxDetail ? (double)(count - 1) / (maxDetail - 1) : 1;
        for (var k = 0; k < Math.Min(count, maxDetail); k++)
            set.Add(lo + (int)Math.Round(k * step));
        return set.ToArray();
    }

    private static int LowerBound(IReadOnlyList<double> times, double t)
    {
        int lo = 0, hi = times.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (times[mid] < t)
                lo = mid + 1;
            else
                hi = mid;
        }

        return lo;
    }

    internal static double DistanceToSegment(Vector3 p, Vector3 a, Vector3 b)
    {
        var ab = b - a;
        var len2 = ab.LengthSquared();
        if (len2 <= 1e-12f)
            return Vector3.Distance(p, a);
        var t = Math.Clamp(Vector3.Dot(p - a, ab) / len2, 0f, 1f);
        return Vector3.Distance(p, a + ab * t);
    }
}
