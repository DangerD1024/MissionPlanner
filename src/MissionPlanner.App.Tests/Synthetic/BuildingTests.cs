using System.Numerics;
using MissionPlanner.App.Core.Synthetic;
using MissionPlanner.App.Core.Synthetic.Buildings;

namespace MissionPlanner.App.Tests.Synthetic;

/// <summary>
/// 3D buildings from OpenStreetMap: reading Overpass answers (tags, multipolygons, parts), the
/// triangulation and extrusion, the tile cache and the server backoff. No network.
/// </summary>
[TestClass]
public class BuildingTests
{
    // ---- Overpass JSON ------------------------------------------------------------------------

    /// <summary>A closed square way of about 20 m at a point, as Overpass returns it with <c>out geom</c>.</summary>
    private static string Way(long id, double lat, double lng, string tags, double size = 0.0002) =>
        $$"""
          {"type":"way","id":{{id}},"geometry":[{{Pt(lat, lng)}},{{Pt(lat, lng + size)}},{{Pt(lat + size, lng + size)}},{{Pt(lat + size, lng)}},{{Pt(lat, lng)}}],"tags":{{"{" + tags + "}"}}}
          """;

    private static string Pt(double lat, double lng) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $$"""{"lat":{{lat}},"lon":{{lng}}}""");

    private static string Answer(params string[] elements) =>
        """{"version":0.6,"generator":"Overpass API","osm3s":{"copyright":"The data included in this document is from www.openstreetmap.org."},"elements":[""" +
        string.Join(",", elements) + "]}";

    [TestMethod]
    public void HeightsFollowTheSimple3DBuildingsTags()
    {
        float? H(params string[] kv) => OverpassParser.Heights(Tags(kv)).Height;
        float Min(params string[] kv) => OverpassParser.Heights(Tags(kv)).MinHeight;

        Assert.AreEqual(25f, H("building", "yes", "height", "25", "building:levels", "3"), "height wins over levels");
        Assert.AreEqual(12.5f, H("building", "yes", "height", "12.5 m"));
        Assert.AreEqual(12.5f, H("building", "yes", "height", "12,5"));
        Assert.AreEqual(30 * 0.3048f, H("building", "yes", "height", "30 ft")!.Value, 0.01f);
        Assert.AreEqual((10 * 12 + 6) * 0.0254f, H("building", "yes", "height", "10'6\"")!.Value, 0.01f);
        Assert.AreEqual(18f, H("building", "yes", "building:height", "18"));
        Assert.AreEqual(12f, H("building", "apartments", "building:levels", "4"), "4 levels × 3 m");
        Assert.AreEqual(15f, H("building", "apartments", "building:levels", "4", "roof:levels", "1"), "roof levels count");
        Assert.AreEqual(OverpassParser.DefaultHeight, H("building", "yes"));
        Assert.AreEqual(OverpassParser.SmallHeight, H("building", "garage"));
        Assert.AreEqual(OverpassParser.HouseHeight, H("building", "house"));
        Assert.IsNull(H("building", "no"));
        Assert.AreEqual(0f, Min("building", "yes"));
    }

    [TestMethod]
    public void UnreadableHeightFallsBackAndPartsStartAtTheirMinimum()
    {
        // an unreadable height is no height: the default stands in
        Assert.AreEqual(OverpassParser.DefaultHeight, OverpassParser.Heights(Tags("building", "yes", "height", "unknown")).Height);
        Assert.AreEqual(10f, OverpassParser.Heights(Tags("building:part", "yes", "height", "40", "min_height", "10")).MinHeight);
        Assert.AreEqual(9f, OverpassParser.Heights(Tags("building:part", "yes", "height", "40", "building:min_level", "3")).MinHeight);
        var roof = OverpassParser.Heights(Tags("building", "roof", "height", "5"));
        Assert.AreEqual(5f, roof.Height);
        Assert.AreEqual(4f, roof.MinHeight, "a canopy is a slab, not a box");
        var inverted = OverpassParser.Heights(Tags("building:part", "yes", "height", "10", "min_height", "12"));
        Assert.IsTrue(inverted.Height > inverted.MinHeight);
    }

    private static Dictionary<string, string> Tags(params string[] kv)
    {
        var d = new Dictionary<string, string>();
        for (var i = 0; i < kv.Length; i += 2)
            d[kv[i]] = kv[i + 1];
        return d;
    }

    [TestMethod]
    public void WaysAreReadWithTheirTagsAndUnderdgroundOrNonBuildingsAreSkipped()
    {
        var json = Answer(
            Way(1, 47.37, 8.54, "\"building\":\"yes\",\"height\":\"21\",\"building:colour\":\"#ff0000\",\"roof:colour\":\"grey\""),
            Way(2, 47.371, 8.54, "\"building\":\"no\""),
            Way(3, 47.372, 8.54, "\"building\":\"yes\",\"location\":\"underground\""),
            // an unclosed way is not a footprint
            """{"type":"way","id":4,"geometry":[{"lat":47.373,"lon":8.54},{"lat":47.373,"lon":8.541},{"lat":47.374,"lon":8.541}],"tags":{"building":"yes"}}""");
        var list = OverpassParser.Parse(json);
        Assert.AreEqual(1, list.Count);
        var b = list[0];
        Assert.AreEqual(1, b.Id);
        Assert.AreEqual(21f, b.Height);
        Assert.AreEqual(4, b.Rings[0].Length, "the repeated closing point is dropped");
        Assert.AreEqual(0xFF0000u, b.WallColour);
        Assert.AreEqual(0x9A9A98u, b.RoofColour);
    }

    [TestMethod]
    public void AMultipolygonRelationJoinsSplitOuterWaysAndKeepsItsCourtyard()
    {
        // outer ring 47.0–47.001 / 8.0–8.001 split into two ways (one reversed), a courtyard inside
        var relation = """
            {"type":"relation","id":77,"members":[
              {"type":"way","ref":10,"role":"outer","geometry":[{"lat":47.0,"lon":8.0},{"lat":47.0,"lon":8.001},{"lat":47.001,"lon":8.001}]},
              {"type":"way","ref":11,"role":"outer","geometry":[{"lat":47.0,"lon":8.0},{"lat":47.001,"lon":8.0},{"lat":47.001,"lon":8.001}]},
              {"type":"way","ref":12,"role":"inner","geometry":[{"lat":47.0004,"lon":8.0004},{"lat":47.0004,"lon":8.0006},{"lat":47.0006,"lon":8.0006},{"lat":47.0006,"lon":8.0004},{"lat":47.0004,"lon":8.0004}]},
              {"type":"node","ref":13,"role":"entrance","lat":47.0,"lon":8.0005}
            ],"tags":{"type":"multipolygon","building":"office","building:levels":"5"}}
            """;
        var list = OverpassParser.Parse(Answer(relation));
        Assert.AreEqual(1, list.Count);
        var b = list[0];
        Assert.AreEqual(-77, b.Id, "relations get negative ids");
        Assert.AreEqual(15f, b.Height);
        Assert.AreEqual(2, b.Rings.Length, "outline and courtyard");
        Assert.AreEqual(4, b.Rings[0].Length);
        Assert.AreEqual(4, b.Rings[1].Length);
    }

    [TestMethod]
    public void AnOutlineWithMappedPartsIsReplacedByItsParts()
    {
        var json = Answer(
            Way(1, 47.0, 8.0, "\"building\":\"yes\",\"height\":\"30\"", 0.001),
            Way(2, 47.0001, 8.0001, "\"building:part\":\"yes\",\"height\":\"30\"", 0.0003),
            Way(3, 47.0005, 8.0005, "\"building:part\":\"yes\",\"height\":\"60\",\"min_height\":\"30\"", 0.0003),
            // a neighbour with no parts stays
            Way(4, 47.01, 8.01, "\"building\":\"yes\""));
        var list = OverpassParser.Parse(json);
        CollectionAssert.AreEquivalent(new long[] { 2, 3, 4 }, list.Select(b => b.Id).ToArray());
        Assert.AreEqual(30f, list.Single(b => b.Id == 3).MinHeight);
        Assert.IsTrue(list.Single(b => b.Id == 2).IsPart);
    }

    [TestMethod]
    public void EachBuildingBelongsToTheTileHoldingItsCentre()
    {
        const int z = 15;
        var x = (int)Math.Floor(Tiles.X(8.54, z));
        var y = (int)Math.Floor(Tiles.Y(47.37, z));
        var edgeLng = Tiles.Lng(x + 1, z);
        var json = Answer(
            Way(1, 47.37, 8.54, "\"building\":\"yes\""),
            // straddles the east edge, centre just across it
            Way(2, 47.37, edgeLng - 0.00005, "\"building\":\"yes\"", 0.0002));
        var inTile = OverpassParser.Parse(json, (z, x, y));
        var inNeighbour = OverpassParser.Parse(json, (z, x + 1, y));
        CollectionAssert.AreEqual(new long[] { 1 }, inTile.Select(b => b.Id).ToArray());
        CollectionAssert.AreEqual(new long[] { 2 }, inNeighbour.Select(b => b.Id).ToArray());
    }

    [TestMethod]
    public void AnErrorRemarkIsNotData()
    {
        var json = """{"elements":[],"remark":"runtime error: Query timed out in \"query\" at line 1 after 26 seconds."}""";
        Assert.ThrowsExactly<OverpassException>(() => OverpassParser.Parse(json));
    }

    // ---- triangulation and extrusion ------------------------------------------------------------

    private static double TriangleArea(IReadOnlyList<double> xy, List<int> tris)
    {
        double area = 0;
        for (var i = 0; i < tris.Count; i += 3)
        {
            double ax = xy[tris[i] * 2], ay = xy[tris[i] * 2 + 1];
            double bx = xy[tris[i + 1] * 2], by = xy[tris[i + 1] * 2 + 1];
            double cx = xy[tris[i + 2] * 2], cy = xy[tris[i + 2] * 2 + 1];
            area += Math.Abs((bx - ax) * (cy - ay) - (cx - ax) * (by - ay)) / 2;
        }

        return area;
    }

    [TestMethod]
    public void AConcavePolygonIsTriangulatedWithoutSpillingOutside()
    {
        // an L: 20×20 minus the 10×10 top-right corner = 300 m², clockwise for good measure
        double[] l = [0, 0, 0, 20, 10, 20, 10, 10, 20, 10, 20, 0];
        var tris = Earcut.Triangulate(l);
        Assert.AreEqual(3 * 4, tris.Count, "6 corners → 4 triangles");
        Assert.AreEqual(300, TriangleArea(l, tris), 1e-6);
        Assert.AreEqual(-600, Earcut.SignedArea(l, 0, l.Length), 1e-9, "twice the area, negative clockwise");
    }

    [TestMethod]
    public void APolygonWithAHoleCoversOnlyTheRing()
    {
        // 30×30 courtyard building with a 10×10 courtyard: 800 m²
        double[] xy = [0, 0, 30, 0, 30, 30, 0, 30, /* hole */ 10, 10, 20, 10, 20, 20, 10, 20];
        var tris = Earcut.Triangulate(xy, [4]);
        Assert.AreEqual(800, TriangleArea(xy, tris), 1e-6);
        Assert.AreEqual(8 * 3, tris.Count, "8 corners with one hole → 8 triangles");
    }

    private static BuildingGround Flat(float h, object? key = null) =>
        new() { Key = key ?? new object(), HeightAt = (_, _) => h };

    private static BuildingFootprint Square(double lat, double lng, double metres, float height, float minHeight = 0, long id = 1)
    {
        var frame = new LocalFrame(lat, lng);
        GeoPoint P(double e, double n)
        {
            var (la, lo) = frame.ToGeo(e, n);
            return new GeoPoint(la, lo);
        }

        var h = metres / 2;
        return new BuildingFootprint
        {
            Id = id,
            Height = height,
            MinHeight = minHeight,
            IsPart = minHeight > 0,
            Rings = [[P(-h, -h), P(h, -h), P(h, h), P(-h, h)]],
        };
    }

    private static (int Z, int X, int Y) TileOf(double lat, double lng, int z = 15) =>
        (z, (int)Math.Floor(Tiles.X(lng, z)), (int)Math.Floor(Tiles.Y(lat, z)));

    private static IEnumerable<Vector3> Positions(BuildingMesh m)
    {
        for (var i = 0; i < m.Vertices.Length; i += BuildingMesh.FloatsPerVertex)
            yield return new Vector3(m.Vertices[i], m.Vertices[i + 1], m.Vertices[i + 2]);
    }

    [TestMethod]
    public void ABoxGetsFourWallsAndARoofAtItsHeightAboveTheGround()
    {
        var (z, x, y) = TileOf(47.37, 8.54);
        var tile = new BuildingTile(z, x, y, [Square(47.37, 8.54, 20, 15)]);
        var mesh = BuildingMesher.Build(tile, Flat(400));
        Assert.AreEqual(1, mesh.Buildings);
        // 4 walls × 4 corners + 4 roof corners; 4 walls × 2 triangles + 2 roof triangles
        Assert.AreEqual(20, mesh.Vertices.Length / BuildingMesh.FloatsPerVertex);
        Assert.AreEqual(10, mesh.Triangles);
        var ys = Positions(mesh).Select(p => p.Y).Distinct().OrderBy(v => v).ToArray();
        CollectionAssert.AreEqual(new[] { 400 - BuildingMesher.Bury, 415f }, ys, "walls go a metre into the ground, roof 15 m up");

        // the walls face out: each wall normal points away from the middle of the building
        var centre = Positions(mesh).Aggregate(Vector3.Zero, (a, p) => a + p) / 20;
        for (var i = 0; i < 16; i++)
        {
            var o = i * BuildingMesh.FloatsPerVertex;
            var p = new Vector3(mesh.Vertices[o], centre.Y, mesh.Vertices[o + 2]);
            var n = new Vector3(mesh.Vertices[o + 3], mesh.Vertices[o + 4], mesh.Vertices[o + 5]);
            Assert.IsTrue(Vector3.Dot(n, p - centre) > 0, $"wall vertex {i} normal {n} faces in");
        }

        // roof normals up; roofs have no drape here
        var roof = 16 * BuildingMesh.FloatsPerVertex;
        Assert.AreEqual(1f, mesh.Vertices[roof + 4]);
        Assert.AreEqual(-1f, mesh.Vertices[roof + 6]);
    }

    [TestMethod]
    public void OnASlopeTheBuildingStandsOnTheLowestGroundUnderIt()
    {
        var (z, x, y) = TileOf(47.37, 8.54);
        var frame = new LocalFrame(47.37, 8.54);
        // ground rising 1 m per metre eastwards
        var slope = new BuildingGround
        {
            Key = new object(),
            HeightAt = (lat, lng) => 500 + (float)frame.ToLocal(lat, lng).East,
        };
        var mesh = BuildingMesher.Build(new BuildingTile(z, x, y, [Square(47.37, 8.54, 20, 10)]), slope);
        var ys = Positions(mesh).Select(p => p.Y).ToArray();
        Assert.AreEqual(490 - BuildingMesher.Bury, ys.Min(), 0.05, "base below the low (west) side");
        Assert.AreEqual(500, ys.Max(), 0.05, "roof 10 m above the lowest ground");
    }

    [TestMethod]
    public void ARaisedPartGetsAnUndersideAndNoGroundMeansNoBuildingYet()
    {
        var (z, x, y) = TileOf(47.37, 8.54);
        var tile = new BuildingTile(z, x, y, [Square(47.37, 8.54, 20, 30, minHeight: 10)]);
        var mesh = BuildingMesher.Build(tile, Flat(400));
        Assert.AreEqual(24, mesh.Vertices.Length / BuildingMesh.FloatsPerVertex, "walls, roof and underside");
        Assert.AreEqual(12, mesh.Triangles);
        Assert.AreEqual(410f, Positions(mesh).Min(p => p.Y), "starts 10 m up, not buried");

        var none = BuildingMesher.Build(tile, new BuildingGround { Key = new object(), HeightAt = (_, _) => null });
        Assert.AreEqual(0, none.Buildings);
        Assert.AreEqual(0, none.Triangles);
    }

    [TestMethod]
    public void BuildingsSitInTheirTilesFrameWhereTheSceneOffsetsThem()
    {
        var (z, x, y) = TileOf(47.37, 8.54);
        var mesh = BuildingMesher.Build(new BuildingTile(z, x, y, [Square(47.37, 8.54, 20, 15)]), Flat(0));
        // the building's middle, in the vehicle's frame at its corner, lands where LocalFrame says it is
        var vehicle = new LocalFrame(47.369, 8.539);
        var (e, n) = vehicle.ToLocal(mesh.Frame.Lat, mesh.Frame.Lng);
        var offset = new Vector3((float)e, 0, (float)-n);
        var middle = Positions(mesh).Aggregate(Vector3.Zero, (a, p) => a + p) / 20 + offset;
        var (be, bn) = vehicle.ToLocal(47.37, 8.54);
        Assert.AreEqual(be, middle.X, 0.5);
        Assert.AreEqual(-bn, middle.Z, 0.5);
        Assert.IsTrue(mesh.Radius > 14 && mesh.Radius < 20, $"radius {mesh.Radius}");
    }

    [TestMethod]
    public void TheFrustumKeepsWhatIsInFrontAndDropsWhatIsBehind()
    {
        var view = Matrix4x4.CreateLookAt(Vector3.Zero, new Vector3(0, 0, -1), Vector3.UnitY);
        var proj = SceneCamera.Projection(MathF.PI / 3, 1, 1, 5000);
        var f = new Frustum(view * proj);
        Assert.IsTrue(f.Intersects(new Vector3(0, 0, -100), 10));
        Assert.IsFalse(f.Intersects(new Vector3(0, 0, 100), 10), "behind");
        Assert.IsFalse(f.Intersects(new Vector3(500, 0, -100), 10), "far to the right");
        Assert.IsTrue(f.Intersects(new Vector3(70, 0, -100), 20), "a big tile straddling the edge");
        Assert.IsFalse(f.Intersects(new Vector3(0, 0, -6000), 10), "beyond the far plane");
    }

    // ---- source: cache and backoff --------------------------------------------------------------

    private static string NewCacheDir() => Path.Combine(TestEnvironment.DataRoot, "buildings-" + Guid.NewGuid().ToString("N"));

    private sealed class FakeServer
    {
        public readonly Queue<OverpassResponse> Responses = new();
        public int Calls;
        public string? LastQuery;
        public string? LastEndpoint;

        public Task<OverpassResponse> Answer(string endpoint, string query, CancellationToken _)
        {
            Calls++;
            LastQuery = query;
            LastEndpoint = endpoint;
            return Task.FromResult(Responses.Count > 0 ? Responses.Dequeue() : new OverpassResponse(200, BuildingTests.Answer()));
        }
    }

    private static (int X, int Y) Zurich => ((int)Math.Floor(Tiles.X(8.5417, 15)), (int)Math.Floor(Tiles.Y(47.3769, 15)));

    [TestMethod]
    public async Task ACachedTileIsServedWithoutTheNetwork()
    {
        var dir = NewCacheDir();
        var (x, y) = Zurich;
        var lat = Tiles.Lat(y + 0.5, 15);
        var lng = Tiles.Lng(x + 0.5, 15);
        var server = new FakeServer();
        server.Responses.Enqueue(new OverpassResponse(200, Answer(Way(42, lat, lng, "\"building\":\"yes\",\"height\":\"33\""))));
        var first = new OverpassBuildingSource(dir) { Download = server.Answer, MinInterval = TimeSpan.Zero };
        var tile = await first.GetTileAsync(x, y, CancellationToken.None);
        Assert.IsNotNull(tile);
        Assert.AreEqual(1, server.Calls);
        StringAssert.Contains(server.LastQuery, "way[\"building\"]");
        StringAssert.Contains(server.LastQuery, "out geom");
        Assert.AreEqual(OverpassBuildingSource.DefaultEndpoint, server.LastEndpoint);
        Assert.IsTrue(File.Exists(first.CacheFile(x, y)));

        // a new run: the network must not be touched
        var second = new OverpassBuildingSource(dir)
        {
            Download = (_, _, _) => throw new AssertFailedException("the cache should have answered"),
        };
        var cached = await second.GetTileAsync(x, y, CancellationToken.None);
        Assert.IsNotNull(cached);
        Assert.AreEqual(0, second.Requests);
        var b = cached.Buildings.Single();
        Assert.AreEqual(42, b.Id);
        Assert.AreEqual(33f, b.Height);
        Assert.AreEqual(tile.Buildings[0].Rings[0][2].Lat, b.Rings[0][2].Lat, 1e-7);

        // after 30 days it is asked for again; if the server fails, the old copy still serves
        var later = new OverpassBuildingSource(dir)
        {
            Download = (_, _, _) => Task.FromResult(new OverpassResponse(504, null)),
            Clock = () => DateTime.UtcNow + OverpassBuildingSource.Expiry + TimeSpan.FromDays(1),
            MinInterval = TimeSpan.Zero,
        };
        var stale = await later.GetTileAsync(x, y, CancellationToken.None);
        Assert.AreEqual(1, later.Requests);
        Assert.IsNotNull(stale);
        Assert.AreEqual(42, stale.Buildings.Single().Id);
    }

    [TestMethod]
    public async Task TooManyRequestsBacksOffDoublingAndHonoursRetryAfter()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var server = new FakeServer();
        var source = new OverpassBuildingSource(NewCacheDir())
        {
            Download = server.Answer,
            Clock = () => now,
            MinInterval = TimeSpan.Zero,
        };
        var (x, y) = Zurich;

        server.Responses.Enqueue(new OverpassResponse(429, null));
        Assert.IsNull(await source.GetTileAsync(x, y, CancellationToken.None));
        Assert.AreEqual(now + OverpassBuildingSource.FirstBackoff, source.BackoffUntil);

        // while backing off, nothing is sent (other tiles neither)
        Assert.IsNull(await source.GetTileAsync(x + 1, y, CancellationToken.None));
        Assert.AreEqual(1, server.Calls);

        // then a gateway timeout: twice as long
        now += OverpassBuildingSource.FirstBackoff + TimeSpan.FromSeconds(1);
        server.Responses.Enqueue(new OverpassResponse(504, null));
        Assert.IsNull(await source.GetTileAsync(x, y, CancellationToken.None));
        Assert.AreEqual(2, server.Calls);
        Assert.AreEqual(now + 2 * OverpassBuildingSource.FirstBackoff, source.BackoffUntil);

        // a server that asks for longer gets it
        now = source.BackoffUntil + TimeSpan.FromSeconds(1);
        server.Responses.Enqueue(new OverpassResponse(429, null, TimeSpan.FromMinutes(5)));
        Assert.IsNull(await source.GetTileAsync(x, y, CancellationToken.None));
        Assert.AreEqual(now + TimeSpan.FromMinutes(5), source.BackoffUntil);

        // success resets the backoff
        now = source.BackoffUntil + TimeSpan.FromSeconds(1);
        Assert.IsNotNull(await source.GetTileAsync(x, y, CancellationToken.None));
        server.Responses.Enqueue(new OverpassResponse(429, null));
        Assert.IsNull(await source.GetTileAsync(x + 2, y, CancellationToken.None));
        Assert.AreEqual(now + OverpassBuildingSource.FirstBackoff, source.BackoffUntil, "back to the first step");

        // an answer that is an Overpass error (200 with a remark) backs off too and is not cached
        now = source.BackoffUntil + TimeSpan.FromSeconds(1);
        server.Responses.Enqueue(new OverpassResponse(200, """{"elements":[],"remark":"runtime error: out of memory"}"""));
        Assert.IsNull(await source.GetTileAsync(x + 3, y, CancellationToken.None));
        Assert.IsFalse(File.Exists(source.CacheFile(x + 3, y)));
        Assert.IsTrue(source.BackoffUntil > now);
    }

    [TestMethod]
    public async Task TheBackoffNeverExceedsItsCapAndAnotherServerStartsFresh()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var server = new FakeServer();
        var source = new OverpassBuildingSource(NewCacheDir()) { Download = server.Answer, Clock = () => now, MinInterval = TimeSpan.Zero };
        for (var i = 0; i < 12; i++)
        {
            now = source.BackoffUntil > now ? source.BackoffUntil : now;
            server.Responses.Enqueue(new OverpassResponse(0, null));
            await source.GetTileAsync(1, 1, CancellationToken.None);
        }

        Assert.AreEqual(now + OverpassBuildingSource.MaxBackoff, source.BackoffUntil);
        source.Endpoint = OverpassBuildingSource.Mirrors[1];
        Assert.IsTrue(source.BackoffUntil <= now, "a mirror is asked at once");
        await source.GetTileAsync(1, 1, CancellationToken.None);
        Assert.AreEqual(OverpassBuildingSource.Mirrors[1], server.LastEndpoint);

        source.Endpoint = "not a url";
        Assert.AreEqual(OverpassBuildingSource.DefaultEndpoint, source.Endpoint);
    }

    // ---- the layer --------------------------------------------------------------------------------

    private sealed class FakeSource : IBuildingSource
    {
        public readonly List<(int X, int Y)> Asked = new();
        public int Zoom => 15;
        public string Attribution => "test";

        public Task<BuildingTile?> GetTileAsync(int x, int y, CancellationToken cancel)
        {
            lock (Asked)
                Asked.Add((x, y));
            var lat = Tiles.Lat(y + 0.5, 15);
            var lng = Tiles.Lng(x + 0.5, 15);
            return Task.FromResult<BuildingTile?>(new BuildingTile(15, x, y, [Square(lat, lng, 20, 10, id: x * 100000L + y)]));
        }
    }

    [TestMethod]
    public async Task TheLayerFetchesNearestFirstMeshesOnTheGroundAndDropsWhatIsOutOfRange()
    {
        var source = new FakeSource();
        var layer = new BuildingLayer(source) { Distance = 1000 };
        var ground = Flat(300);
        var (lat, lng) = (47.3769, 8.5417);
        layer.Update(lat, lng, ground);
        // the worker runs Step until all wanted tiles are meshed
        var wanted = BuildingLayer.WantedTiles(lat, lng, 1000, 15);
        await WaitFor(() => layer.Meshes.Count == wanted.Count);
        Assert.AreEqual(wanted[0], source.Asked[0], "the vehicle's own tile first");
        Assert.IsTrue(wanted.Count is > 4 and < 30, $"{wanted.Count} tiles for 1 km");
        Assert.IsTrue(layer.Meshes.Values.All(m => ReferenceEquals(m.GroundKey, ground.Key)));

        // a new ground (the near patch rebuilt): re-meshed from memory, no new requests
        var asked = source.Asked.Count;
        var ground2 = Flat(310);
        layer.Update(lat, lng, ground2);
        await WaitFor(() => layer.Meshes.Values.All(m => ReferenceEquals(m.GroundKey, ground2.Key)));
        Assert.AreEqual(asked, source.Asked.Count);

        // a shorter limit (smaller hi-res radius) drops the outer tiles
        layer.Update(lat, lng, ground2, limit: 300);
        var few = BuildingLayer.WantedTiles(lat, lng, 300, 15).Count;
        await WaitFor(() => layer.Meshes.Count <= BuildingLayer.WantedTiles(lat, lng, 300 + Tiles.MetresPerTile(lat, 15) * 0.5, 15).Count);
        Assert.IsTrue(layer.Meshes.Count >= few);

        layer.Enabled = false;
        layer.Update(lat, lng, ground2);
        await WaitFor(() => layer.Meshes.Count == 0);
        layer.Dispose();
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > until)
                Assert.Fail("timed out");
            await Task.Delay(20);
        }
    }
}
