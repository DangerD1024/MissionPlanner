using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.Json;
using MissionPlanner.App.Core.Synthetic.Cesium;

namespace MissionPlanner.App.Tests.Synthetic;

/// <summary>A scripted web server for the 3D data tests: answers by URL, records every request.</summary>
internal sealed class FakeHttp : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> _answer;

    public FakeHttp(Func<HttpRequestMessage, HttpResponseMessage> answer) => _answer = answer;

    public List<(Uri Url, string? Authorization)> Requests { get; } = new();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (Requests)
            Requests.Add((request.RequestUri!, request.Headers.Authorization?.ToString()));
        return Task.FromResult(_answer(request));
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Bytes(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
}

/// <summary>An in-memory tile server for selection tests (counts fetches per URL).</summary>
internal sealed class MemoryResource(Uri root, Dictionary<string, byte[]> files) : ITileResource
{
    public Uri Root { get; } = root;
    public IReadOnlyList<string> Attributions { get; } = Array.Empty<string>();
    public List<Uri> Fetched { get; } = new();

    public Task<TileResponse> GetAsync(Uri url, string? accept, double priority, CancellationToken cancel)
    {
        lock (Fetched)
            Fetched.Add(url);
        return Task.FromResult(files.TryGetValue(url.AbsolutePath, out var b) ? new TileResponse(200, b) : new TileResponse(404, null, "HTTP 404"));
    }
}

/// <summary>Builds small binary glTF, b3dm and quantized-mesh tiles by hand.</summary>
internal static class CesiumTestData
{
    /// <summary>A glb with one triangle-list primitive (float positions, uint16 indices) under one node.</summary>
    public static byte[] Glb(float[] positions, ushort[] indices, object? node = null, string? copyright = null, object? rootExtensions = null)
    {
        var posBytes = new byte[positions.Length * 4];
        for (var i = 0; i < positions.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(posBytes.AsSpan(i * 4), positions[i]);
        var idxBytes = new byte[(indices.Length * 2 + 3) / 4 * 4];
        for (var i = 0; i < indices.Length; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(idxBytes.AsSpan(i * 2), indices[i]);
        var bin = posBytes.Concat(idxBytes).ToArray();
        var nodeObj = node ?? new { mesh = 0 };
        var gltf = new Dictionary<string, object?>
        {
            ["asset"] = copyright == null ? new { version = "2.0" } : new { version = "2.0", copyright },
            ["scene"] = 0,
            ["scenes"] = new[] { new { nodes = new[] { 0 } } },
            ["nodes"] = new[] { nodeObj },
            ["meshes"] = new[] { new { primitives = new[] { new { attributes = new { POSITION = 0 }, indices = 1, mode = 4 } } } },
            ["accessors"] = new object[]
            {
                new { bufferView = 0, componentType = 5126, count = positions.Length / 3, type = "VEC3" },
                new { bufferView = 1, componentType = 5123, count = indices.Length, type = "SCALAR" },
            },
            ["bufferViews"] = new object[]
            {
                new { buffer = 0, byteOffset = 0, byteLength = posBytes.Length },
                new { buffer = 0, byteOffset = posBytes.Length, byteLength = indices.Length * 2 },
            },
            ["buffers"] = new[] { new { byteLength = bin.Length } },
        };
        if (rootExtensions != null)
            gltf["extensions"] = rootExtensions;
        return PackGlb(JsonSerializer.Serialize(gltf), bin);
    }

    public static byte[] PackGlb(string json, byte[] bin)
    {
        while (Encoding.UTF8.GetByteCount(json) % 4 != 0)
            json += " ";
        var jb = Encoding.UTF8.GetBytes(json);
        var binPadded = new byte[(bin.Length + 3) / 4 * 4];
        bin.CopyTo(binPadded, 0);
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(0x46546C67u);
        w.Write(2u);
        w.Write((uint)(12 + 8 + jb.Length + 8 + binPadded.Length));
        w.Write((uint)jb.Length);
        w.Write(0x4E4F534Au);
        w.Write(jb);
        w.Write((uint)binPadded.Length);
        w.Write(0x004E4942u);
        w.Write(binPadded);
        return ms.ToArray();
    }

    /// <summary>A b3dm around a glb, with a feature table JSON (RTC_CENTER) when given.</summary>
    public static byte[] B3dm(byte[] glb, double[]? rtcCentre = null)
    {
        var ft = rtcCentre == null ? "" : JsonSerializer.Serialize(new { BATCH_LENGTH = 0, RTC_CENTER = rtcCentre });
        while ((28 + Encoding.UTF8.GetByteCount(ft)) % 8 != 0)
            ft += " ";
        var ftb = Encoding.UTF8.GetBytes(ft);
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(Encoding.ASCII.GetBytes("b3dm"));
        w.Write(1u);
        w.Write((uint)(28 + ftb.Length + glb.Length));
        w.Write((uint)ftb.Length);
        w.Write(0u);
        w.Write(0u);
        w.Write(0u);
        w.Write(ftb);
        w.Write(glb);
        return ms.ToArray();
    }

    /// <summary>
    /// A 3×3 grid of vertices (column, row) numbered so triangles name new vertices in order, as the
    /// high-water-mark coding needs: vertex 8 is the north-east corner.
    /// </summary>
    public static readonly (int I, int J)[] GridOrder = { (0, 0), (1, 0), (0, 1), (1, 1), (2, 0), (2, 1), (0, 2), (1, 2), (2, 2) };

    public static readonly uint[] GridTriangles = { 0, 1, 2, 1, 3, 2, 1, 4, 3, 4, 5, 3, 2, 3, 6, 3, 7, 6, 3, 5, 7, 5, 8, 7 };
    public static readonly uint[] GridWest = { 0, 2, 6 };
    public static readonly uint[] GridSouth = { 0, 1, 4 };
    public static readonly uint[] GridEast = { 4, 5, 8 };
    public static readonly uint[] GridNorth = { 6, 7, 8 };

    private static ushort ZigZag(int v) => (ushort)((v << 1) ^ (v >> 31));

    /// <summary>
    /// A quantized-mesh tile: vertices (u, v, h in 0..32767), triangles, edges, optional oct normals and metadata,
    /// encoded as the format says (zig-zag deltas, high-water marks).
    /// </summary>
    public static byte[] QuantizedMesh(D3 centre, float minH, float maxH, (int U, int V, int H)[] verts, uint[] tris,
        uint[] west, uint[] south, uint[] east, uint[] north, (byte X, byte Y)[]? octNormals = null, string? metadata = null,
        BoundingSphere? sphere = null)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(centre.X);
        w.Write(centre.Y);
        w.Write(centre.Z);
        w.Write(minH);
        w.Write(maxH);
        var bs = sphere ?? new BoundingSphere(centre, 1000);
        w.Write(bs.Centre.X);
        w.Write(bs.Centre.Y);
        w.Write(bs.Centre.Z);
        w.Write(bs.Radius);
        w.Write(centre.X);
        w.Write(centre.Y);
        w.Write(centre.Z);
        w.Write((uint)verts.Length);
        foreach (var sel in new Func<(int U, int V, int H), int>[] { v => v.U, v => v.V, v => v.H })
        {
            var prev = 0;
            foreach (var v in verts)
            {
                w.Write(ZigZag(sel(v) - prev));
                prev = sel(v);
            }
        }

        if (ms.Position % 2 != 0)
            w.Write((byte)0);
        w.Write((uint)(tris.Length / 3));
        uint highest = 0;
        foreach (var i in tris)
        {
            // high-water mark: indices must first appear in order 0, 1, 2…
            w.Write((ushort)(highest - i));
            if (i == highest)
                highest++;
        }

        foreach (var edge in new[] { west, south, east, north })
        {
            w.Write((uint)edge.Length);
            foreach (var e in edge)
                w.Write((ushort)e);
        }

        if (octNormals != null)
        {
            w.Write((byte)1);
            w.Write((uint)(octNormals.Length * 2));
            foreach (var (x, y) in octNormals)
            {
                w.Write(x);
                w.Write(y);
            }
        }

        if (metadata != null)
        {
            var mb = Encoding.UTF8.GetBytes(metadata);
            w.Write((byte)4);
            w.Write((uint)(mb.Length + 4));
            w.Write((uint)mb.Length);
            w.Write(mb);
        }

        return ms.ToArray();
    }
}
