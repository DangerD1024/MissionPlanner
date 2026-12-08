namespace MissionPlanner.App.Core.Synthetic.Buildings;

/// <summary>
/// Ear-clipping triangulation of a polygon with holes: a C# port of Mapbox's earcut (ISC licence,
/// https://github.com/mapbox/earcut), without its z-order hashing (footprints are small). Holes are
/// bridged into the outline; self-touching or slightly broken outlines (common in map data) are
/// cured or split rather than failing.
/// </summary>
public static class Earcut
{
    /// <summary>
    /// Triangles over x,y pairs: the outline first, then each hole starting at an index in
    /// <paramref name="holeStarts"/> (vertex indices). Returns vertex indices, three per triangle.
    /// Ring orientation does not matter.
    /// </summary>
    public static List<int> Triangulate(IReadOnlyList<double> xy, IReadOnlyList<int>? holeStarts = null)
    {
        var triangles = new List<int>();
        var hasHoles = holeStarts is { Count: > 0 };
        var outerLen = hasHoles ? holeStarts![0] * 2 : xy.Count;
        var outer = LinkedList(xy, 0, outerLen, true);
        if (outer == null || outer.Next == outer.Prev)
            return triangles;
        if (hasHoles)
            outer = EliminateHoles(xy, holeStarts!, outer);
        EarcutLinked(outer, triangles, 0);
        return triangles;
    }

    /// <summary>Twice the signed area of a ring of x,y pairs (positive: counter-clockwise with y up).</summary>
    public static double SignedArea(IReadOnlyList<double> xy, int start, int end)
    {
        double sum = 0;
        for (int i = start, j = end - 2; i < end; i += 2)
        {
            sum += (xy[j] - xy[i]) * (xy[i + 1] + xy[j + 1]);
            j = i;
        }

        return sum;
    }

    private sealed class Node(int i, double x, double y)
    {
        public readonly int I = i;
        public readonly double X = x;
        public readonly double Y = y;
        public Node Prev = null!;
        public Node Next = null!;
        public bool Steiner;
    }

    private static Node? LinkedList(IReadOnlyList<double> xy, int start, int end, bool clockwise)
    {
        Node? last = null;
        if (clockwise == (SignedArea(xy, start, end) > 0))
        {
            for (var i = start; i < end; i += 2)
                last = InsertNode(i / 2, xy[i], xy[i + 1], last);
        }
        else
        {
            for (var i = end - 2; i >= start; i -= 2)
                last = InsertNode(i / 2, xy[i], xy[i + 1], last);
        }

        if (last != null && EqualsPt(last, last.Next))
        {
            RemoveNode(last);
            last = last.Next;
        }

        return last;
    }

    private static Node? FilterPoints(Node? start, Node? end = null)
    {
        if (start == null)
            return null;
        end ??= start;
        var p = start;
        bool again;
        do
        {
            again = false;
            if (!p.Steiner && (EqualsPt(p, p.Next) || Area(p.Prev, p, p.Next) == 0))
            {
                RemoveNode(p);
                p = end = p.Prev;
                if (p == p.Next)
                    break;
                again = true;
            }
            else
            {
                p = p.Next;
            }
        } while (again || p != end);

        return end;
    }

    private static void EarcutLinked(Node? ear, List<int> triangles, int pass)
    {
        if (ear == null)
            return;
        var stop = ear;
        // a bound on the work for pathological input (each pass removes at least one node or ends)
        var guard = 0;
        while (ear.Prev != ear.Next && guard++ < 1_000_000)
        {
            var prev = ear.Prev;
            var next = ear.Next;
            if (IsEar(ear))
            {
                triangles.Add(prev.I);
                triangles.Add(ear.I);
                triangles.Add(next.I);
                RemoveNode(ear);
                ear = next.Next;
                stop = next.Next;
                continue;
            }

            ear = next;
            if (ear == stop)
            {
                if (pass == 0)
                {
                    EarcutLinked(FilterPoints(ear), triangles, 1);
                }
                else if (pass == 1)
                {
                    var cured = CureLocalIntersections(FilterPoints(ear)!, triangles);
                    EarcutLinked(cured, triangles, 2);
                }
                else if (pass == 2)
                {
                    SplitEarcut(ear, triangles);
                }

                break;
            }
        }
    }

    private static bool IsEar(Node ear)
    {
        var a = ear.Prev;
        var b = ear;
        var c = ear.Next;
        if (Area(a, b, c) >= 0)
            return false; // reflex
        double ax = a.X, bx = b.X, cx = c.X, ay = a.Y, by = b.Y, cy = c.Y;
        var x0 = Math.Min(ax, Math.Min(bx, cx));
        var y0 = Math.Min(ay, Math.Min(by, cy));
        var x1 = Math.Max(ax, Math.Max(bx, cx));
        var y1 = Math.Max(ay, Math.Max(by, cy));
        var p = c.Next;
        while (p != a)
        {
            if (p.X >= x0 && p.X <= x1 && p.Y >= y0 && p.Y <= y1 &&
                PointInTriangle(ax, ay, bx, by, cx, cy, p.X, p.Y) && Area(p.Prev, p, p.Next) >= 0)
                return false;
            p = p.Next;
        }

        return true;
    }

    private static Node? CureLocalIntersections(Node start, List<int> triangles)
    {
        var p = start;
        do
        {
            var a = p.Prev;
            var b = p.Next.Next;
            if (!EqualsPt(a, b) && Intersects(a, p, p.Next, b) && LocallyInside(a, b) && LocallyInside(b, a))
            {
                triangles.Add(a.I);
                triangles.Add(p.I);
                triangles.Add(b.I);
                RemoveNode(p);
                RemoveNode(p.Next);
                p = start = b;
            }

            p = p.Next;
        } while (p != start);

        return FilterPoints(p);
    }

    private static void SplitEarcut(Node start, List<int> triangles)
    {
        var a = start;
        do
        {
            var b = a.Next.Next;
            while (b != a.Prev)
            {
                if (a.I != b.I && IsValidDiagonal(a, b))
                {
                    var c = SplitPolygon(a, b);
                    var fa = FilterPoints(a, a.Next);
                    var fc = FilterPoints(c, c.Next);
                    EarcutLinked(fa, triangles, 0);
                    EarcutLinked(fc, triangles, 0);
                    return;
                }

                b = b.Next;
            }

            a = a.Next;
        } while (a != start);
    }

    private static Node EliminateHoles(IReadOnlyList<double> xy, IReadOnlyList<int> holeStarts, Node outer)
    {
        var queue = new List<Node>();
        for (var i = 0; i < holeStarts.Count; i++)
        {
            var start = holeStarts[i] * 2;
            var end = i < holeStarts.Count - 1 ? holeStarts[i + 1] * 2 : xy.Count;
            var list = LinkedList(xy, start, end, false);
            if (list == null)
                continue;
            if (list == list.Next)
                list.Steiner = true;
            queue.Add(GetLeftmost(list));
        }

        queue.Sort((a, b) => a.X.CompareTo(b.X));
        foreach (var hole in queue)
            outer = EliminateHole(hole, outer);
        return outer;
    }

    private static Node EliminateHole(Node hole, Node outer)
    {
        var bridge = FindHoleBridge(hole, outer);
        if (bridge == null)
            return outer;
        var bridgeReverse = SplitPolygon(bridge, hole);
        FilterPoints(bridgeReverse, bridgeReverse.Next);
        return FilterPoints(bridge, bridge.Next)!;
    }

    private static Node? FindHoleBridge(Node hole, Node outer)
    {
        var p = outer;
        var hx = hole.X;
        var hy = hole.Y;
        var qx = double.NegativeInfinity;
        Node? m = null;
        // the segment of the outline left of the hole's leftmost point, closest to it
        do
        {
            if (hy <= p.Y && hy >= p.Next.Y && p.Next.Y != p.Y)
            {
                var x = p.X + (hy - p.Y) * (p.Next.X - p.X) / (p.Next.Y - p.Y);
                if (x <= hx && x > qx)
                {
                    qx = x;
                    m = p.X < p.Next.X ? p : p.Next;
                    if (x == hx)
                        return m;
                }
            }

            p = p.Next;
        } while (p != outer);

        if (m == null)
            return null;

        // a vertex inside the triangle (hole point, segment intersection, endpoint) may block the
        // bridge: then take the one at the smallest angle to the ray
        var stop = m;
        var mx = m.X;
        var my = m.Y;
        var tanMin = double.PositiveInfinity;
        p = m;
        do
        {
            if (hx >= p.X && p.X >= mx && hx != p.X &&
                PointInTriangle(hy < my ? hx : qx, hy, mx, my, hy < my ? qx : hx, hy, p.X, p.Y))
            {
                var tan = Math.Abs(hy - p.Y) / (hx - p.X);
                if (LocallyInside(p, hole) &&
                    (tan < tanMin || (tan == tanMin && (p.X > m.X || (p.X == m.X && SectorContainsSector(m, p))))))
                {
                    m = p;
                    tanMin = tan;
                }
            }

            p = p.Next;
        } while (p != stop);

        return m;
    }

    private static bool SectorContainsSector(Node m, Node p) => Area(m.Prev, m, p.Prev) < 0 && Area(p.Next, m, m.Next) < 0;

    private static Node GetLeftmost(Node start)
    {
        var p = start;
        var leftmost = start;
        do
        {
            if (p.X < leftmost.X || (p.X == leftmost.X && p.Y < leftmost.Y))
                leftmost = p;
            p = p.Next;
        } while (p != start);

        return leftmost;
    }

    private static bool PointInTriangle(double ax, double ay, double bx, double by, double cx, double cy, double px, double py) =>
        (cx - px) * (ay - py) >= (ax - px) * (cy - py) &&
        (ax - px) * (by - py) >= (bx - px) * (ay - py) &&
        (bx - px) * (cy - py) >= (cx - px) * (by - py);

    private static bool IsValidDiagonal(Node a, Node b) =>
        a.Next.I != b.I && a.Prev.I != b.I && !IntersectsPolygon(a, b) &&
        ((LocallyInside(a, b) && LocallyInside(b, a) && MiddleInside(a, b) &&
          (Area(a.Prev, a, b.Prev) != 0 || Area(a, b.Prev, b) != 0)) ||
         (EqualsPt(a, b) && Area(a.Prev, a, a.Next) > 0 && Area(b.Prev, b, b.Next) > 0));

    private static double Area(Node p, Node q, Node r) => (q.Y - p.Y) * (r.X - q.X) - (q.X - p.X) * (r.Y - q.Y);

    private static bool EqualsPt(Node a, Node b) => a.X == b.X && a.Y == b.Y;

    private static bool Intersects(Node p1, Node q1, Node p2, Node q2)
    {
        var o1 = Math.Sign(Area(p1, q1, p2));
        var o2 = Math.Sign(Area(p1, q1, q2));
        var o3 = Math.Sign(Area(p2, q2, p1));
        var o4 = Math.Sign(Area(p2, q2, q1));
        if (o1 != o2 && o3 != o4)
            return true;
        if (o1 == 0 && OnSegment(p1, p2, q1))
            return true;
        if (o2 == 0 && OnSegment(p1, q2, q1))
            return true;
        if (o3 == 0 && OnSegment(p2, p1, q2))
            return true;
        if (o4 == 0 && OnSegment(p2, q1, q2))
            return true;
        return false;
    }

    private static bool OnSegment(Node p, Node q, Node r) =>
        q.X <= Math.Max(p.X, r.X) && q.X >= Math.Min(p.X, r.X) && q.Y <= Math.Max(p.Y, r.Y) && q.Y >= Math.Min(p.Y, r.Y);

    private static bool IntersectsPolygon(Node a, Node b)
    {
        var p = a;
        do
        {
            if (p.I != a.I && p.Next.I != a.I && p.I != b.I && p.Next.I != b.I && Intersects(p, p.Next, a, b))
                return true;
            p = p.Next;
        } while (p != a);

        return false;
    }

    private static bool LocallyInside(Node a, Node b) =>
        Area(a.Prev, a, a.Next) < 0
            ? Area(a, b, a.Next) >= 0 && Area(a, a.Prev, b) >= 0
            : Area(a, b, a.Prev) < 0 || Area(a, a.Next, b) < 0;

    private static bool MiddleInside(Node a, Node b)
    {
        var p = a;
        var inside = false;
        var px = (a.X + b.X) / 2;
        var py = (a.Y + b.Y) / 2;
        do
        {
            if (p.Y > py != p.Next.Y > py && p.Next.Y != p.Y && px < (p.Next.X - p.X) * (py - p.Y) / (p.Next.Y - p.Y) + p.X)
                inside = !inside;
            p = p.Next;
        } while (p != a);

        return inside;
    }

    private static Node SplitPolygon(Node a, Node b)
    {
        var a2 = new Node(a.I, a.X, a.Y);
        var b2 = new Node(b.I, b.X, b.Y);
        var an = a.Next;
        var bp = b.Prev;
        a.Next = b;
        b.Prev = a;
        a2.Next = an;
        an.Prev = a2;
        b2.Next = a2;
        a2.Prev = b2;
        bp.Next = b2;
        b2.Prev = bp;
        return b2;
    }

    private static Node InsertNode(int i, double x, double y, Node? last)
    {
        var p = new Node(i, x, y);
        if (last == null)
        {
            p.Prev = p;
            p.Next = p;
        }
        else
        {
            p.Next = last.Next;
            p.Prev = last;
            last.Next.Prev = p;
            last.Next = p;
        }

        return p;
    }

    private static void RemoveNode(Node p)
    {
        p.Next.Prev = p.Prev;
        p.Prev.Next = p.Next;
    }
}
