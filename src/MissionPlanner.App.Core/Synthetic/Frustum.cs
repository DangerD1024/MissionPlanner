using System.Numerics;

namespace MissionPlanner.App.Core.Synthetic;

/// <summary>The six planes of a view-projection matrix (System.Numerics row vectors: clip = p · M), for culling.</summary>
public readonly struct Frustum
{
    private readonly Vector4[] _planes;

    public Frustum(Matrix4x4 viewProjection)
    {
        var m = viewProjection;
        var c1 = new Vector4(m.M11, m.M21, m.M31, m.M41);
        var c2 = new Vector4(m.M12, m.M22, m.M32, m.M42);
        var c3 = new Vector4(m.M13, m.M23, m.M33, m.M43);
        var c4 = new Vector4(m.M14, m.M24, m.M34, m.M44);
        // near as −w ≤ z (OpenGL's range; looser than 0 ≤ z, so nothing visible is ever culled)
        _planes = [c4 + c1, c4 - c1, c4 + c2, c4 - c2, c4 + c3, c4 - c3];
        for (var i = 0; i < _planes.Length; i++)
        {
            var len = new Vector3(_planes[i].X, _planes[i].Y, _planes[i].Z).Length();
            if (len > 0)
                _planes[i] /= len;
        }
    }

    /// <summary>Whether any part of the sphere may be visible.</summary>
    public bool Intersects(Vector3 centre, float radius)
    {
        foreach (var p in _planes)
        {
            if (p.X * centre.X + p.Y * centre.Y + p.Z * centre.Z + p.W < -radius)
                return false;
        }

        return true;
    }
}
