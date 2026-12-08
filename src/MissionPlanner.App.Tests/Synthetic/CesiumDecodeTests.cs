using System.Numerics;
using MissionPlanner.App.Core.Synthetic;
using MissionPlanner.App.Core.Synthetic.Cesium;

namespace MissionPlanner.App.Tests.Synthetic;

/// <summary>Geodesy, quantized-mesh terrain, glTF / b3dm content and Draco decoding of the Cesium 3D data.</summary>
[TestClass]
public class CesiumDecodeTests
{
    [TestMethod]
    public void EcefRoundTripsAndKnownPoints()
    {
        var eq = Wgs84.ToEcef(0, 0, 0);
        Assert.AreEqual(Wgs84.A, eq.X, 1e-6);
        Assert.AreEqual(0, eq.Y, 1e-6);
        var pole = Wgs84.ToEcef(90, 0, 0);
        Assert.AreEqual(Wgs84.B, pole.Z, 1e-6);

        foreach (var (lat, lng, h) in new[] { (-35.363261, 149.16523, 584.0), (51.5, -0.12, 30.0), (-89.0, 10.0, 2800.0), (12.0, -179.9, -400.0) })
        {
            var (la, lo, hh) = Wgs84.ToGeodetic(Wgs84.ToEcef(lat, lng, h));
            Assert.AreEqual(lat, la, 1e-9);
            Assert.AreEqual(lng, lo, 1e-9);
            Assert.AreEqual(h, hh, 1e-3);
        }
    }

    [TestMethod]
    public void SceneFrameIsEastUpSouthAboveMeanSeaLevel()
    {
        const double lat = -35.363261, lng = 149.16523, geoid = 20.5;
        var f = new SceneFrame(lat, lng, geoid);
        // the vehicle's own position: x = z = 0, y = ellipsoid height − geoid height
        var at = f.ToScene(Wgs84.ToEcef(lat, lng, 600 + geoid));
        Assert.AreEqual(0, at.X, 1e-6);
        Assert.AreEqual(600, at.Y, 1e-6);
        Assert.AreEqual(0, at.Z, 1e-6);

        // 1 km north: z ≈ −1000 and the ground dips by the Earth's curvature (d²/2R ≈ 7.8 cm)
        var north = f.ToScene(Wgs84.ToEcef(lat + 1000 / 110_950.0, lng, geoid));
        Assert.AreEqual(-1000, north.Z, 5);
        Assert.AreEqual(0, north.X, 0.01);
        Assert.IsTrue(north.Y is < -0.05 and > -0.12, $"curvature drop {north.Y}");

        var east = f.ToScene(Wgs84.ToEcef(lat, lng + 0.01, geoid));
        Assert.IsTrue(east.X > 900, $"east {east.X}");

        // round trip, and the model matrix places an ECEF offset where ToScene does
        var p = Wgs84.ToEcef(lat + 0.002, lng - 0.003, 700);
        var back = f.ToEcef(f.ToScene(p));
        Assert.AreEqual(0, (back - p).Length, 1e-6);
        var centre = Wgs84.ToEcef(lat + 0.0021, lng - 0.0029, 650);
        var m = f.ModelMatrix(centre);
        var offset = p - centre;
        var placed = Vector3.Transform(new Vector3((float)offset.X, (float)offset.Y, (float)offset.Z), m);
        var expected = f.ToScene(p);
        Assert.AreEqual(expected.X, placed.X, 0.01);
        Assert.AreEqual(expected.Y, placed.Y, 0.01);
        Assert.AreEqual(expected.Z, placed.Z, 0.01);
    }

    [TestMethod]
    public void FrustumCullsBehindAndBeyond()
    {
        var view = System.Numerics.Matrix4x4.CreateLookAt(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY);
        var proj = SceneCamera.Projection(1f, 1.5f, 1f, 1000f);
        var fr = new Frustum(view * proj);
        Assert.IsTrue(fr.Intersects(new Vector3(0, 0, -100), 1));
        Assert.IsFalse(fr.Intersects(new Vector3(0, 0, 100), 1), "behind");
        Assert.IsFalse(fr.Intersects(new Vector3(0, 0, -2000), 10), "beyond far");
        Assert.IsFalse(fr.Intersects(new Vector3(500, 0, -100), 10), "far to the right");
        Assert.IsTrue(fr.Intersects(new Vector3(0, 0, 50), 60), "sphere reaching into view");
    }

    [TestMethod]
    public void QuantizedMeshTileDecodes()
    {
        // a level-14 tile over Canberra, 2×2 quads (9 vertices), height 500–700 m
        var key = new GeoTileKey(14, 29558, 10600);
        var (w, s, e, n) = key.Rect;
        var centre = Wgs84.ToEcef((s + n) / 2, (w + e) / 2, 600);
        const int M = QuantizedMeshTile.MaxValue;
        var verts = new List<(int, int, int)>();
        foreach (var (i, j) in CesiumTestData.GridOrder)
            verts.Add((i * M / 2, j * M / 2, (i + j) * M / 4));
        var tris = CesiumTestData.GridTriangles;
        var normals = Enumerable.Repeat(((byte)128, (byte)255), 9).ToArray();
        var bytes = CesiumTestData.QuantizedMesh(centre, 500, 700, verts.ToArray(), tris,
            CesiumTestData.GridWest, CesiumTestData.GridSouth, CesiumTestData.GridEast, CesiumTestData.GridNorth,
            octNormals: normals, metadata: """{"available":[[{"startX":59116,"startY":21200,"endX":59117,"endY":21201}]]}""");

        var q = QuantizedMeshTile.Decode(bytes);
        Assert.AreEqual(9, q.VertexCount);
        Assert.AreEqual(M, q.U[8]);
        Assert.AreEqual(M, q.V[8]);
        Assert.AreEqual(M, q.H[8]);
        Assert.AreEqual(M / 4, q.H[1]);
        CollectionAssert.AreEqual(tris, q.Indices, "high-water-mark indices");
        CollectionAssert.AreEqual(CesiumTestData.GridWest, q.West);
        CollectionAssert.AreEqual(new uint[] { 6, 7, 8 }, q.North);
        Assert.AreEqual(500f, q.MinHeight);
        Assert.AreEqual(0, (q.Centre - centre).Length, 1e-6);
        Assert.IsNotNull(q.Normals);
        Assert.IsTrue(q.Normals![0].Y > 0.99f, $"oct normal {q.Normals[0]}");
        StringAssert.Contains(q.Metadata, "59116");

        var (lat, lng, h) = q.Geodetic(8, key.Rect);
        Assert.AreEqual(n, lat, 1e-12);
        Assert.AreEqual(e, lng, 1e-12);
        Assert.AreEqual(700, h, 1e-9);

        var mesh = q.ToMesh(key, null, skirt: 100);
        // 9 vertices + 12 skirt vertices; 8 triangles + 4 edges × 2 quads × 2 triangles
        Assert.AreEqual(21, mesh.VertexCount);
        Assert.AreEqual((8 + 16) * 3, mesh.Indices.Length);
        var corner = mesh.VertexEcef(8);
        Assert.AreEqual(0, (corner - Wgs84.ToEcef(n, e, 700)).Length, 0.01);
        var skirtHeights = Enumerable.Range(9, 12).Select(i => Wgs84.ToGeodetic(mesh.VertexEcef(i)).H).ToArray();
        Assert.IsTrue(skirtHeights.All(x => x < 610), "skirts hang below the edges");
    }

    [TestMethod]
    public void ZigZagAndOctDecode()
    {
        Assert.AreEqual(0, QuantizedMeshTile.ZigZag(0));
        Assert.AreEqual(-1, QuantizedMeshTile.ZigZag(1));
        Assert.AreEqual(1, QuantizedMeshTile.ZigZag(2));
        Assert.AreEqual(-2, QuantizedMeshTile.ZigZag(3));
        var z = QuantizedMeshTile.OctDecode(128, 128);
        Assert.IsTrue(z.Z > 0.99f);
        var down = QuantizedMeshTile.OctDecode(0, 0);
        Assert.IsTrue(down.Z < -0.99f, $"{down}");
    }

    [TestMethod]
    public void GlbNodeTransformsAndYUpBecomeEcef()
    {
        // one triangle 10 m long on the glTF x axis and up its y (up) axis, node moved 5 m along y
        var glb = CesiumTestData.Glb(new float[] { 0, 0, 0, 10, 0, 0, 0, 10, 0 }, new ushort[] { 0, 1, 2 },
            new { mesh = 0, translation = new[] { 0.0, 5.0, 0.0 } }, copyright: "Google;Airbus");
        var tileCentre = Wgs84.ToEcef(-35.36, 149.16, 600);
        var mesh = GltfReader.ReadGlb(glb, D4.Translation(tileCentre));
        Assert.AreEqual(3, mesh.VertexCount);
        Assert.AreEqual("Google;Airbus", mesh.Copyright);
        // glTF y (up) became tile z: node translation (0, 5, 0) is +5 in ECEF z
        var p0 = mesh.VertexEcef(0) - tileCentre;
        Assert.AreEqual(0, p0.X, 1e-4);
        Assert.AreEqual(0, p0.Y, 1e-4);
        Assert.AreEqual(5, p0.Z, 1e-4);
        var p2 = mesh.VertexEcef(2) - tileCentre;
        Assert.AreEqual(15, p2.Z, 1e-4);
        Assert.IsTrue(mesh.Lit, "untextured: shaded");

        // the same through a matrix node (column-major), scale 2
        var glb2 = CesiumTestData.Glb(new float[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 }, new ushort[] { 0, 1, 2 },
            new { mesh = 0, matrix = new double[] { 2, 0, 0, 0, 0, 2, 0, 0, 0, 0, 2, 0, 100, 0, 0, 1 } });
        var m2 = GltfReader.ReadGlb(glb2, D4.Identity);
        Assert.AreEqual(102, m2.VertexEcef(0).X, 1e-4);
        Assert.AreEqual(2, m2.VertexEcef(1).Z, 1e-4, "glTF y → z");
        Assert.AreEqual(-2, m2.VertexEcef(2).Y, 1e-4, "glTF z → −y");
    }

    [TestMethod]
    public void B3dmRtcCentreAndTileTransform()
    {
        var rtc = Wgs84.ToEcef(47.0, 8.0, 400);
        var glb = CesiumTestData.Glb(new float[] { 0, 0, 0, 1, 0, 0, 0, 1, 0 }, new ushort[] { 0, 1, 2 });
        var b3dm = CesiumTestData.B3dm(glb, new[] { rtc.X, rtc.Y, rtc.Z });
        var (centre, _, _) = GltfReader.ReadB3dm(b3dm);
        Assert.IsNotNull(centre);
        Assert.AreEqual(rtc.X, centre!.Value.X, 1e-6);

        var meshes = GltfReader.ReadContent(b3dm, D4.Identity);
        Assert.AreEqual(1, meshes.Count);
        Assert.AreEqual(0, (meshes[0].VertexEcef(0) - rtc).Length, 1e-3);
        // a tile transform on top of RTC: translate 10 m in ECEF x
        var moved = GltfReader.ReadContent(b3dm, D4.Translation(new D3(10, 0, 0)));
        Assert.AreEqual(rtc.X + 10, moved[0].VertexEcef(0).X, 1e-3);

        // CESIUM_RTC (glTF extension) does the same
        var glbRtc = CesiumTestData.Glb(new float[] { 0, 0, 0, 1, 0, 0, 0, 1, 0 }, new ushort[] { 0, 1, 2 },
            rootExtensions: new { CESIUM_RTC = new { center = new[] { rtc.X, rtc.Y, rtc.Z } } });
        Assert.AreEqual(0, (GltfReader.ReadGlb(glbRtc, D4.Identity).VertexEcef(0) - rtc).Length, 1e-3);
    }

    [TestMethod]
    public void DracoCompressedGlbDecodes()
    {
        // Khronos "Box" (glTF-Draco), compressed by Google's encoder (Fixtures/README.txt)
        var glb = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Synthetic", "Fixtures", "box-draco.glb"));
        var mesh = GltfReader.ReadGlb(glb, D4.Identity);
        Assert.AreEqual(24, mesh.VertexCount);
        Assert.AreEqual(36, mesh.Indices.Length);
        Assert.IsTrue(mesh.Indices.All(i => i < 24));
        for (var i = 0; i < mesh.VertexCount; i++)
        {
            var p = mesh.VertexEcef(i);
            foreach (var c in new[] { p.X, p.Y, p.Z })
                Assert.AreEqual(0.5, Math.Abs(c), 1e-3, $"vertex {i}: {p}");
            var nrm = new Vector3(mesh.Vertices[i * 8 + 3], mesh.Vertices[i * 8 + 4], mesh.Vertices[i * 8 + 5]);
            Assert.AreEqual(1, nrm.Length(), 1e-3, "decoded normals are unit length");
        }

        Assert.AreEqual(1, mesh.Parts.Count);
        Assert.AreEqual(0.8f, mesh.Parts[0].Colour.X, 1e-6, "base colour factor (red)");
    }

    [TestMethod]
    public void BoundingVolumes()
    {
        var box = BoundingSphere.FromBox(new double[] { 1, 2, 3, 10, 0, 0, 0, 20, 0, 0, 0, 5 }, D4.Translation(new D3(100, 0, 0)));
        Assert.AreEqual(101, box.Centre.X, 1e-9);
        Assert.AreEqual(Math.Sqrt(100 + 400 + 25), box.Radius, 1e-9);
        var sphere = BoundingSphere.FromSphere(new double[] { 0, 0, 0, 7 }, D4.Identity);
        Assert.AreEqual(7, sphere.Radius);
        const double d = Math.PI / 180;
        var region = BoundingSphere.FromRegion(149.0 * d, -35.5 * d, 149.2 * d, -35.3 * d, 500, 800);
        var c = Wgs84.ToGeodetic(region.Centre);
        Assert.AreEqual(-35.4, c.Lat, 0.01);
        Assert.AreEqual(149.1, c.Lng, 0.01);
        Assert.IsTrue(region.Radius is > 12000 and < 20000, $"radius {region.Radius}");
    }
}
