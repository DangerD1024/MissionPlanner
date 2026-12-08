using System.Numerics;

namespace MissionPlanner.App.Core.Synthetic.Cesium;

/// <summary>A point or vector in double precision (Earth-centred coordinates need it).</summary>
public readonly record struct D3(double X, double Y, double Z)
{
    public static D3 operator +(D3 a, D3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static D3 operator -(D3 a, D3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static D3 operator *(D3 a, double s) => new(a.X * s, a.Y * s, a.Z * s);
    public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);
    public static double Dot(D3 a, D3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    public D3 Normalized => this * (1 / Length);
}

/// <summary>A 4×4 affine matrix in double precision, column vectors (p' = M·p), as glTF and 3D Tiles store them (column-major arrays).</summary>
public readonly struct D4
{
    // row-major storage: M[row, col]
    private readonly double[] _m;

    private D4(double[] m) => _m = m;

    public static readonly D4 Identity = new(new double[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 });

    public double this[int row, int col] => (_m ?? Identity._m)[row * 4 + col];

    /// <summary>From a glTF / 3D Tiles column-major array of 16.</summary>
    public static D4 FromColumnMajor(IReadOnlyList<double> a)
    {
        var m = new double[16];
        for (var c = 0; c < 4; c++)
        for (var r = 0; r < 4; r++)
            m[r * 4 + c] = a[c * 4 + r];
        return new D4(m);
    }

    public static D4 Translation(D3 t) => new(new double[] { 1, 0, 0, t.X, 0, 1, 0, t.Y, 0, 0, 1, t.Z, 0, 0, 0, 1 });

    /// <summary>Translation, rotation (unit quaternion x, y, z, w) and scale, as a glTF node's TRS.</summary>
    public static D4 Trs(D3 t, (double X, double Y, double Z, double W) q, D3 s)
    {
        double x = q.X, y = q.Y, z = q.Z, w = q.W;
        return new D4(new[]
        {
            (1 - 2 * (y * y + z * z)) * s.X, 2 * (x * y - z * w) * s.Y, 2 * (x * z + y * w) * s.Z, t.X,
            2 * (x * y + z * w) * s.X, (1 - 2 * (x * x + z * z)) * s.Y, 2 * (y * z - x * w) * s.Z, t.Y,
            2 * (x * z - y * w) * s.X, 2 * (y * z + x * w) * s.Y, (1 - 2 * (x * x + y * y)) * s.Z, t.Z,
            0, 0, 0, 1,
        });
    }

    /// <summary>glTF is y-up, 3D Tiles z-up: (x, y, z) → (x, −z, y).</summary>
    public static readonly D4 YUpToZUp = new(new double[] { 1, 0, 0, 0, 0, 0, -1, 0, 0, 1, 0, 0, 0, 0, 0, 1 });

    public static D4 operator *(D4 a, D4 b)
    {
        var m = new double[16];
        for (var r = 0; r < 4; r++)
        for (var c = 0; c < 4; c++)
        {
            double s = 0;
            for (var k = 0; k < 4; k++)
                s += a[r, k] * b[k, c];
            m[r * 4 + c] = s;
        }

        return new D4(m);
    }

    public D3 Point(D3 p) => new(
        this[0, 0] * p.X + this[0, 1] * p.Y + this[0, 2] * p.Z + this[0, 3],
        this[1, 0] * p.X + this[1, 1] * p.Y + this[1, 2] * p.Z + this[1, 3],
        this[2, 0] * p.X + this[2, 1] * p.Y + this[2, 2] * p.Z + this[2, 3]);

    public D3 Vector(D3 v) => new(
        this[0, 0] * v.X + this[0, 1] * v.Y + this[0, 2] * v.Z,
        this[1, 0] * v.X + this[1, 1] * v.Y + this[1, 2] * v.Z,
        this[2, 0] * v.X + this[2, 1] * v.Y + this[2, 2] * v.Z);

    /// <summary>Largest scale of the upper 3×3 (to scale bounding radii).</summary>
    public double MaxScale => Math.Max(Vector(new D3(1, 0, 0)).Length, Math.Max(Vector(new D3(0, 1, 0)).Length, Vector(new D3(0, 0, 1)).Length));

    public bool IsIdentity => _m == null || _m.SequenceEqual(Identity._m);
}

/// <summary>WGS84 ellipsoid: geodetic ↔ Earth-centred, Earth-fixed (ECEF) metres.</summary>
public static class Wgs84
{
    public const double A = 6378137.0;
    public const double F = 1 / 298.257223563;
    public const double B = A * (1 - F);
    public static readonly double E2 = F * (2 - F);

    /// <summary>ECEF of a latitude, longitude (degrees) and height above the ellipsoid (metres).</summary>
    public static D3 ToEcef(double latDeg, double lngDeg, double h)
    {
        double lat = latDeg * Math.PI / 180, lng = lngDeg * Math.PI / 180;
        double sl = Math.Sin(lat), cl = Math.Cos(lat);
        var n = A / Math.Sqrt(1 - E2 * sl * sl);
        return new D3((n + h) * cl * Math.Cos(lng), (n + h) * cl * Math.Sin(lng), (n * (1 - E2) + h) * sl);
    }

    /// <summary>ECEF of radians (as quantized-mesh and 3D Tiles regions give them).</summary>
    public static D3 ToEcefRad(double lat, double lng, double h) => ToEcef(lat * 180 / Math.PI, lng * 180 / Math.PI, h);

    /// <summary>Latitude, longitude (degrees) and ellipsoid height of an ECEF point (Bowring, sub-millimetre near the surface).</summary>
    public static (double Lat, double Lng, double H) ToGeodetic(D3 p)
    {
        var lng = Math.Atan2(p.Y, p.X);
        var r = Math.Sqrt(p.X * p.X + p.Y * p.Y);
        var ep2 = (A * A - B * B) / (B * B);
        var th = Math.Atan2(p.Z * A, r * B);
        var lat = Math.Atan2(p.Z + ep2 * B * Math.Pow(Math.Sin(th), 3), r - E2 * A * Math.Pow(Math.Cos(th), 3));
        var sl = Math.Sin(lat);
        var n = A / Math.Sqrt(1 - E2 * sl * sl);
        var h = Math.Abs(Math.Cos(lat)) > 1e-10 ? r / Math.Cos(lat) - n : Math.Abs(p.Z) - B;
        return (lat * 180 / Math.PI, lng * 180 / Math.PI, h);
    }

    /// <summary>The outward ellipsoid normal at a geodetic position (ECEF unit vector).</summary>
    public static D3 Up(double latDeg, double lngDeg)
    {
        double lat = latDeg * Math.PI / 180, lng = lngDeg * Math.PI / 180;
        return new D3(Math.Cos(lat) * Math.Cos(lng), Math.Cos(lat) * Math.Sin(lng), Math.Sin(lat));
    }
}

/// <summary>
/// The 3D view's world for one frame, tied to the ellipsoid: origin at a latitude/longitude on mean
/// sea level (the vehicle's position; the view keeps the vehicle at x = z = 0), axes x east, y up,
/// z south as <see cref="SceneCamera"/>. Heights come out above mean sea level as the rest of the
/// scene uses: an ellipsoid height h at the origin is y = h − N (N the geoid height there).
/// </summary>
public readonly struct SceneFrame
{
    public SceneFrame(double lat, double lng, double geoidHeight)
    {
        Lat = lat;
        Lng = lng;
        GeoidHeight = geoidHeight;
        Origin = Wgs84.ToEcef(lat, lng, 0);
        double la = lat * Math.PI / 180, lo = lng * Math.PI / 180;
        East = new D3(-Math.Sin(lo), Math.Cos(lo), 0);
        North = new D3(-Math.Sin(la) * Math.Cos(lo), -Math.Sin(la) * Math.Sin(lo), Math.Cos(la));
        Up = new D3(Math.Cos(la) * Math.Cos(lo), Math.Cos(la) * Math.Sin(lo), Math.Sin(la));
    }

    public double Lat { get; }
    public double Lng { get; }

    /// <summary>Geoid height N at the origin (ellipsoid − mean sea level), metres.</summary>
    public double GeoidHeight { get; }

    public D3 Origin { get; }
    public D3 East { get; }
    public D3 North { get; }
    public D3 Up { get; }

    /// <summary>An ECEF point in the scene (double precision).</summary>
    public D3 ToScene(D3 ecef)
    {
        var d = ecef - Origin;
        return new D3(D3.Dot(d, East), D3.Dot(d, Up) - GeoidHeight, -D3.Dot(d, North));
    }

    /// <summary>A scene point back to ECEF.</summary>
    public D3 ToEcef(D3 scene) => Origin + East * scene.X + Up * (scene.Y + GeoidHeight) - North * scene.Z;

    /// <summary>An ECEF direction in scene axes.</summary>
    public Vector3 DirectionToScene(D3 v) => new((float)D3.Dot(v, East), (float)D3.Dot(v, Up), (float)-D3.Dot(v, North));

    /// <summary>
    /// Model matrix (System.Numerics row-vector convention, as the renderer uses) of a mesh whose
    /// vertices are float offsets in ECEF axes from <paramref name="centre"/>: rotation into the scene's
    /// axes, then the centre's scene position. Large values stay in double until the final subtraction.
    /// </summary>
    public Matrix4x4 ModelMatrix(D3 centre)
    {
        var t = ToScene(centre);
        // row i of a row-vector matrix = where ECEF axis i goes
        var ex = DirectionToScene(new D3(1, 0, 0));
        var ey = DirectionToScene(new D3(0, 1, 0));
        var ez = DirectionToScene(new D3(0, 0, 1));
        return new Matrix4x4(
            ex.X, ex.Y, ex.Z, 0,
            ey.X, ey.Y, ey.Z, 0,
            ez.X, ez.Y, ez.Z, 0,
            (float)t.X, (float)t.Y, (float)t.Z, 1);
    }
}

/// <summary>A sphere in ECEF, the bounding volume everything is culled and measured with.</summary>
public readonly record struct BoundingSphere(D3 Centre, double Radius)
{
    public static BoundingSphere FromPoints(IReadOnlyList<D3> points)
    {
        var c = new D3(0, 0, 0);
        foreach (var p in points)
            c += p;
        c *= 1.0 / points.Count;
        var r = 0.0;
        foreach (var p in points)
            r = Math.Max(r, (p - c).Length);
        return new BoundingSphere(c, r);
    }

    /// <summary>A 3D Tiles region: west, south, east, north (radians), minimum and maximum height (metres).</summary>
    public static BoundingSphere FromRegion(double west, double south, double east, double north, double minH, double maxH)
    {
        var pts = new List<D3>();
        if (east < west)
            east += 2 * Math.PI;
        for (var i = 0; i <= 2; i++)
        for (var j = 0; j <= 2; j++)
        {
            var lat = south + (north - south) * i / 2;
            var lng = west + (east - west) * j / 2;
            pts.Add(Wgs84.ToEcefRad(lat, lng, minH));
            pts.Add(Wgs84.ToEcefRad(lat, lng, maxH));
        }

        return FromPoints(pts);
    }

    /// <summary>A 3D Tiles box: centre and three half-axis vectors (12 numbers), through a transform.</summary>
    public static BoundingSphere FromBox(IReadOnlyList<double> b, D4 transform)
    {
        var c = transform.Point(new D3(b[0], b[1], b[2]));
        var x = transform.Vector(new D3(b[3], b[4], b[5]));
        var y = transform.Vector(new D3(b[6], b[7], b[8]));
        var z = transform.Vector(new D3(b[9], b[10], b[11]));
        // the corner furthest from the centre: |x + y + z| at most √(|x|² + |y|² + |z|²) for orthogonal axes
        var r = Math.Sqrt(D3.Dot(x, x) + D3.Dot(y, y) + D3.Dot(z, z));
        return new BoundingSphere(c, r);
    }

    public static BoundingSphere FromSphere(IReadOnlyList<double> s, D4 transform) =>
        new(transform.Point(new D3(s[0], s[1], s[2])), s[3] * transform.MaxScale);
}

/// <summary>The view's frustum in scene coordinates, for culling bounding spheres.</summary>
public readonly struct Frustum
{
    private readonly Vector4[] _planes;

    /// <summary>Planes of a view-projection matrix (row vectors, v·M, as System.Numerics).</summary>
    public Frustum(Matrix4x4 vp)
    {
        // clip = (x, y, z, 1)·M: column j of M gives clip component j
        var c0 = new Vector4(vp.M11, vp.M21, vp.M31, vp.M41);
        var c1 = new Vector4(vp.M12, vp.M22, vp.M32, vp.M42);
        var c2 = new Vector4(vp.M13, vp.M23, vp.M33, vp.M43);
        var c3 = new Vector4(vp.M14, vp.M24, vp.M34, vp.M44);
        // System.Numerics projection maps depth to 0..w (z ≥ 0 near plane)
        _planes = new[] { c3 + c0, c3 - c0, c3 + c1, c3 - c1, c2, c3 - c2 };
        for (var i = 0; i < _planes.Length; i++)
        {
            var n = new Vector3(_planes[i].X, _planes[i].Y, _planes[i].Z).Length();
            _planes[i] /= n;
        }
    }

    public bool Intersects(D3 centre, double radius)
    {
        if (_planes == null)
            return true;
        foreach (var p in _planes)
        {
            if (p.X * centre.X + p.Y * centre.Y + p.Z * centre.Z + p.W < -radius)
                return false;
        }

        return true;
    }
}
