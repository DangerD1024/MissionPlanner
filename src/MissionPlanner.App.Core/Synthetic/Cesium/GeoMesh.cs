using System.Numerics;

namespace MissionPlanner.App.Core.Synthetic.Cesium;

/// <summary>An RGBA texture decoded on a worker thread, uploaded on the render thread.</summary>
public sealed record MeshTexture(byte[] Rgba, int Width, int Height);

/// <summary>A run of triangles with one material.</summary>
public sealed record MeshPart(int FirstIndex, int IndexCount, int Texture, Vector4 Colour);

/// <summary>
/// Triangles placed on the Earth, ready for the GPU: interleaved float vertices (position as an offset in
/// ECEF axes from <see cref="Centre"/>, normal in ECEF axes, u, v), indices and materials. Floats stay
/// precise because offsets are small; <see cref="SceneFrame.ModelMatrix"/> places the mesh each frame.
/// </summary>
public sealed class GeoMesh
{
    public const int FloatsPerVertex = 8;

    public required D3 Centre { get; init; }
    public required float[] Vertices { get; init; }
    public required uint[] Indices { get; init; }
    public List<MeshPart> Parts { get; init; } = new();
    public List<MeshTexture> Textures { get; init; } = new();

    /// <summary>Shade with the normals (false: photogrammetry with its lighting baked into the texture).</summary>
    public bool Lit { get; init; } = true;

    /// <summary>The glTF asset's copyright (Google's data providers), for the attribution line.</summary>
    public string? Copyright { get; init; }

    public int VertexCount => Vertices.Length / FloatsPerVertex;

    /// <summary>GPU memory it takes, roughly (for the cache budget).</summary>
    public long Bytes => Vertices.Length * 4L + Indices.Length * 4L + Textures.Sum(t => t.Width * (long)t.Height * 4 * 4 / 3);

    /// <summary>Scene-space position of a vertex (tests).</summary>
    public D3 VertexEcef(int i) =>
        Centre + new D3(Vertices[i * FloatsPerVertex], Vertices[i * FloatsPerVertex + 1], Vertices[i * FloatsPerVertex + 2]);

    /// <summary>Builds a mesh from ECEF positions (double), normals and uvs.</summary>
    public static GeoMesh Build(D3 centre, IReadOnlyList<D3> ecef, IReadOnlyList<Vector3>? normals, IReadOnlyList<Vector2>? uvs, uint[] indices,
        List<MeshPart>? parts = null, List<MeshTexture>? textures = null, bool lit = true, string? copyright = null)
    {
        var v = new float[ecef.Count * FloatsPerVertex];
        for (var i = 0; i < ecef.Count; i++)
        {
            var p = ecef[i] - centre;
            var k = i * FloatsPerVertex;
            v[k] = (float)p.X;
            v[k + 1] = (float)p.Y;
            v[k + 2] = (float)p.Z;
            if (normals != null)
            {
                v[k + 3] = normals[i].X;
                v[k + 4] = normals[i].Y;
                v[k + 5] = normals[i].Z;
            }

            if (uvs != null)
            {
                v[k + 6] = uvs[i].X;
                v[k + 7] = uvs[i].Y;
            }
        }

        return new GeoMesh
        {
            Centre = centre,
            Vertices = v,
            Indices = indices,
            Parts = parts ?? new List<MeshPart> { new(0, indices.Length, textures is { Count: > 0 } ? 0 : -1, Vector4.One) },
            Textures = textures ?? new List<MeshTexture>(),
            Lit = lit,
            Copyright = copyright,
        };
    }

    /// <summary>Per-vertex normals from the triangles (area weighted), for meshes that come without any.</summary>
    public static Vector3[] ComputeNormals(IReadOnlyList<D3> ecef, D3 centre, uint[] indices)
    {
        var n = new Vector3[ecef.Count];
        Vector3 P(uint i)
        {
            var d = ecef[(int)i] - centre;
            return new Vector3((float)d.X, (float)d.Y, (float)d.Z);
        }

        for (var t = 0; t + 2 < indices.Length; t += 3)
        {
            var (a, b, c) = (indices[t], indices[t + 1], indices[t + 2]);
            var f = Vector3.Cross(P(b) - P(a), P(c) - P(a));
            n[a] += f;
            n[b] += f;
            n[c] += f;
        }

        for (var i = 0; i < n.Length; i++)
            n[i] = n[i].LengthSquared() > 0 ? Vector3.Normalize(n[i]) : Vector3.UnitZ;
        return n;
    }
}
