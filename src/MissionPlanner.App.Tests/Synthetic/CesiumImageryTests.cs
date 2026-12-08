using System.Net;
using System.Numerics;
using MissionPlanner.App.Core.Synthetic;
using MissionPlanner.App.Core.Synthetic.Cesium;

namespace MissionPlanner.App.Tests.Synthetic;

/// <summary>
/// Web Mercator imagery (Bing, the map's tiles) on Cesium's geographic terrain tiles: which Mercator tiles a
/// terrain tile needs, texture coordinates through the Mercator projection, skirts, gaps, request order; and
/// terrain tiles that do not exist (no hole where Cesium World Terrain stops).
/// </summary>
[TestClass]
public class CesiumImageryTests
{
    private const double Lat = -35.363261, Lng = 149.16523;
    private static readonly GeoTileKey Queenscliff = new(15, 60310, 10234);

    private static byte[] Png(byte r, byte g, byte b, int size = 256)
    {
        using var bmp = new SkiaSharp.SKBitmap(size, size, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Premul);
        bmp.Erase(new SkiaSharp.SKColor(r, g, b));
        using var img = SkiaSharp.SKImage.FromBitmap(bmp);
        return img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100).ToArray();
    }

    /// <summary>A 3×3-vertex flat tile over <paramref name="k"/>'s rectangle (optionally with metadata).</summary>
    private static byte[] GridTile(GeoTileKey k, string? metadata = null)
    {
        var (w, s, e, n) = k.Rect;
        const int M = QuantizedMeshTile.MaxValue;
        var verts = CesiumTestData.GridOrder.Select(p => (p.I * M / 2, p.J * M / 2, 0)).ToArray();
        return CesiumTestData.QuantizedMesh(Wgs84.ToEcef((s + n) / 2, (w + e) / 2, 0), 0, 10, verts, CesiumTestData.GridTriangles,
            CesiumTestData.GridWest, CesiumTestData.GridSouth, CesiumTestData.GridEast, CesiumTestData.GridNorth, metadata: metadata,
            sphere: BoundingSphere.FromRegion(w * Math.PI / 180, s * Math.PI / 180, e * Math.PI / 180, n * Math.PI / 180, 0, 10));
    }

    private static Vector2 Uv(GeoMesh m, int i) =>
        new(m.Vertices[i * GeoMesh.FloatsPerVertex + 6], m.Vertices[i * GeoMesh.FloatsPerVertex + 7]);

    // ---- geographic tile → Mercator tiles -----------------------------------------------------------

    [TestMethod]
    public void TerrainTileGetsTheMercatorTilesOverlappingItsLatitudes()
    {
        var rect = Queenscliff.Rect;
        var c = GeoImagery.Cover(rect, 18, 8);
        Assert.AreEqual(18, c.Zoom);
        // a level-15 geographic tile is exactly four zoom-18 Mercator columns wide: its edges are column edges
        Assert.AreEqual(60310 * 4, c.X0);
        Assert.AreEqual(4, c.TilesX);
        // rows: Mercator stretches latitude (1 / cos 33.8° ≈ 1.2), so more rows than columns, and exactly those overlapping
        var yNorth = Tiles.Y(rect.North, 18);
        var ySouth = Tiles.Y(rect.South, 18);
        Assert.IsTrue(c.Y0 <= yNorth && yNorth < c.Y0 + 1, $"north row {yNorth} in {c.Y0}");
        Assert.IsTrue(c.Y0 + c.TilesY - 1 < ySouth && ySouth <= c.Y0 + c.TilesY, $"south row {ySouth} in {c.Y0 + c.TilesY - 1}");
        Assert.IsTrue(c.TilesY is 5 or 6, $"{c.TilesY} rows");

        // too many for the budget: one zoom out
        var coarse = GeoImagery.Cover(rect, 18, 4);
        Assert.AreEqual(17, coarse.Zoom);
        Assert.AreEqual(2, coarse.TilesX);

        // the quarter of the world east of Greenwich, north of the equator, at zoom 2: column 2, rows 0–1 (the pole clamped)
        Assert.AreEqual(new MercatorCover(2, 2, 0, 1, 2), GeoImagery.Cover(new GeoTileKey(1, 2, 1).Rect, 2, 4));
    }

    [TestMethod]
    public void DeepestTerrainGetsFinerImagery()
    {
        Assert.AreEqual((18, 8), TerrainDrape.ZoomFor(new TerrainImageryRequest(Queenscliff, true, 1)));
        Assert.AreEqual((17, 4), TerrainDrape.ZoomFor(new TerrainImageryRequest(Queenscliff, false, 1)));
        Assert.AreEqual(19, TerrainDrape.ZoomFor(new TerrainImageryRequest(new GeoTileKey(18, 0, 0), true, 1)).Zoom);
    }

    [TestMethod]
    public void TextureCoordinatesFollowTheMercatorProjection()
    {
        // far south, where Mercator bends latitude most: 56°S–67°S
        var key = new GeoTileKey(4, 20, 2);
        var (_, s, _, n) = key.Rect;
        var c = GeoImagery.Cover(key.Rect, 6, 8);
        var drape = new DrapeImage(new byte[c.TilesX * 256 * c.TilesY * 256 * 4], c.TilesX * 256, c.TilesY * 256, c.Zoom, c.X0, c.Y0, c.TilesX, c.TilesY);
        var q = QuantizedMeshTile.Decode(GridTile(key));
        var mesh = q.ToMesh(key, drape, 100);

        for (var i = 0; i < q.VertexCount; i++)
        {
            var (lat, lng, _) = q.Geodetic(i, key.Rect);
            var uv = Uv(mesh, i);
            var expectU = (Tiles.X(lng, c.Zoom) - c.X0) / c.TilesX;
            var expectV = (Tiles.Y(lat, c.Zoom) - c.Y0) / c.TilesY;
            Assert.AreEqual(expectU, uv.X, 1e-5, $"u of vertex {i}");
            Assert.AreEqual(expectV, uv.Y, 1e-5, $"v of vertex {i}");
            Assert.IsTrue(uv.X is >= 0 and <= 1 && uv.Y is >= 0 and <= 1, $"inside the texture: {uv}");
        }

        // grid order: (i, j) with i east, j north; u grows east, v grows south (row 0 of the picture is north)
        var at = CesiumTestData.GridOrder.Select((p, idx) => (p, idx)).ToDictionary(x => x.p, x => Uv(mesh, x.idx));
        for (var j = 0; j < 3; j++)
            Assert.IsTrue(at[(0, j)].X < at[(1, j)].X && at[(1, j)].X < at[(2, j)].X, "u monotonic eastwards");
        for (var i = 0; i < 3; i++)
            Assert.IsTrue(at[(i, 0)].Y > at[(i, 1)].Y && at[(i, 1)].Y > at[(i, 2)].Y, "v monotonic northwards");
        // the middle latitude is not half way down the picture: Mercator, not a linear stretch of latitude
        var linear = (at[(1, 0)].Y + at[(1, 2)].Y) / 2;
        Assert.IsTrue(Math.Abs(at[(1, 1)].Y - linear) > 0.01, $"mercator {at[(1, 1)].Y} vs linear {linear}");
        // texture rows run with latitude: the picture's north edge row (from the cover) is above the tile's north edge
        Assert.IsTrue(Tiles.Y(n, c.Zoom) >= c.Y0 && Tiles.Y(s, c.Zoom) <= c.Y0 + c.TilesY);
    }

    [TestMethod]
    public void SkirtsHangStraightDownWithTheirEdgeTexel()
    {
        var key = Queenscliff;
        var c = GeoImagery.Cover(key.Rect, 18, 8);
        var drape = new DrapeImage(new byte[c.TilesX * 256 * c.TilesY * 256 * 4], c.TilesX * 256, c.TilesY * 256, c.Zoom, c.X0, c.Y0, c.TilesX, c.TilesY);
        var q = QuantizedMeshTile.Decode(GridTile(key));
        const double skirt = 50;
        var mesh = q.ToMesh(key, drape, skirt);
        var top = Enumerable.Range(0, q.VertexCount).Select(i => (Geo: Wgs84.ToGeodetic(mesh.VertexEcef(i)), Uv: Uv(mesh, i))).ToList();
        var skirts = mesh.VertexCount - q.VertexCount;
        Assert.AreEqual(12, skirts, "three per edge");
        for (var i = q.VertexCount; i < mesh.VertexCount; i++)
        {
            var g = Wgs84.ToGeodetic(mesh.VertexEcef(i));
            // the edge vertex straight above it
            var above = top.Single(t => Math.Abs(t.Geo.Lat - g.Lat) < 1e-9 && Math.Abs(t.Geo.Lng - g.Lng) < 1e-9);
            Assert.AreEqual(above.Geo.H - skirt, g.H, 0.01, "hangs straight down");
            Assert.AreEqual(above.Uv, Uv(mesh, i), "same texel as the edge above: no imagery stretched across the skirt");
        }
    }

    // ---- stitching -----------------------------------------------------------------------------------

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task MissingTilesComeFromTheNextSourceOrACoarserTileWithoutHoles()
    {
        var red = Png(200, 0, 0);
        var blue = Png(0, 0, 200);
        var green = Png(0, 200, 0);
        var rect = Queenscliff.Rect;
        var c = GeoImagery.Cover(rect, 18, 8);
        // Bing has the even columns at 18 and everything at 17; the map's provider has the odd columns' first row at 18
        MercatorTileFetch bing = (x, y, z, _, _) => Task.FromResult<byte[]?>(z == 17 ? green : z == 18 && x % 2 == 0 ? red : null);
        MercatorTileFetch map = (x, y, z, _, _) => Task.FromResult<byte[]?>(z == 18 && x % 2 == 1 && y == c.Y0 ? blue : null);
        var d = await GeoImagery.BuildAsync(rect, 18, 8, new[] { bing, map }, 1, CancellationToken.None);
        Assert.IsNotNull(d);
        Assert.AreEqual(18, d.Zoom);
        Assert.IsTrue(d.Complete);

        (int R, int G, int B, int A) Px(int tileX, int tileY)
        {
            var o = (((tileY - c.Y0) * 256 + 128) * d.Width + (tileX - c.X0) * 256 + 128) * 4;
            return (d.Rgba[o], d.Rgba[o + 1], d.Rgba[o + 2], d.Rgba[o + 3]);
        }

        var evenX = c.X0 % 2 == 0 ? c.X0 : c.X0 + 1;
        Assert.AreEqual((200, 0, 0, 255), Px(evenX, c.Y0 + 1), "Bing's own tile");
        Assert.AreEqual((0, 0, 200, 255), Px(evenX + 1, c.Y0), "the map's tile where Bing has none");
        Assert.AreEqual((0, 200, 0, 255), Px(evenX + 1, c.Y0 + 1), "Bing's coarser tile enlarged where neither has one");
        for (var i = 3; i < d.Rgba.Length; i += 4)
            Assert.AreEqual(255, d.Rgba[i], "no transparent texel: it would cut a hole in the ground");

        // nothing anywhere: plain ground, not a transparent texture
        MercatorTileFetch none = (_, _, _, _, _) => Task.FromResult<byte[]?>(null);
        Assert.IsNull(await GeoImagery.BuildAsync(rect, 18, 8, new[] { none }, 1, CancellationToken.None));
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task BingUrlsUseQuadkeysSubdomainsAndAskForNoPlaceholder()
    {
        var http = new FakeHttp(_ => FakeHttp.Bytes(Png(1, 2, 3)));
        using var fetcher = new HttpTileFetcher(http);
        var bing = new BingImagery(fetcher, "https://ecn.{subdomain}.tiles.virtualearth.net/tiles/a{quadkey}.jpeg?g=1&mkt={culture}",
            new[] { "t0", "t1" }, Array.Empty<string>(), maxZoom: 19);
        Assert.AreEqual("https://ecn.t0.tiles.virtualearth.net/tiles/a213.jpeg?g=1&mkt=en-US&n=z", bing.TileUrl(3, 5, 3).ToString());
        Assert.IsNotNull(await bing.FetchAsync(3, 5, 3, 1, CancellationToken.None));
        Assert.IsNull(await bing.FetchAsync(0, 0, 20, 1, CancellationToken.None), "past Bing's deepest zoom: not asked");
        Assert.AreEqual(1, http.Requests.Count);
    }

    /// <summary>A server that holds the first request until released and records the order of all of them.</summary>
    private sealed class GatedHttp(byte[] body) : HttpMessageHandler
    {
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<string> Order = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            bool first;
            lock (Order)
            {
                first = Order.Count == 0;
                Order.Add(request.RequestUri!.AbsolutePath);
            }

            if (first)
                await Release.Task.ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        }
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task NearTilesGetTheirImageryBeforeFarOnes()
    {
        var http = new GatedHttp(Png(9, 9, 9));
        using var fetcher = new HttpTileFetcher(http, concurrency: 1);
        var bing = new BingImagery(fetcher, "https://bing.example/tiles/a{quadkey}.jpeg", new[] { "t0" }, Array.Empty<string>());
        var drape = new TerrainDrape(() => null, bing);
        // the line is busy with one request; a far tile asks first, then a near one (larger screen-space error)
        var busy = fetcher.GetAsync(new TileRequest(new Uri("https://bing.example/busy")), CancellationToken.None);
        var far = drape.ForTileAsync(new TerrainImageryRequest(new GeoTileKey(12, 7538, 1281), false, 3), CancellationToken.None);
        var near = drape.ForTileAsync(new TerrainImageryRequest(Queenscliff, true, 2000), CancellationToken.None);
        await Task.Delay(500);
        http.Release.SetResult();
        await Task.WhenAll(busy, far, near);

        var nearKeys = Cover(Queenscliff, true);
        var farKeys = Cover(new GeoTileKey(12, 7538, 1281), false);
        var order = http.Order.Skip(1).Select(p => p[(p.LastIndexOf('/') + 2)..^5]).ToList();
        Assert.AreEqual(nearKeys.Count + farKeys.Count, order.Count, string.Join(",", order));
        CollectionAssert.AreEquivalent(nearKeys, order.Take(nearKeys.Count).ToList(), "every near tile before any far one: " + string.Join(",", order));
    }

    private static List<string> Cover(GeoTileKey key, bool deepest)
    {
        var (zoom, max) = TerrainDrape.ZoomFor(new TerrainImageryRequest(key, deepest, 0));
        var c = GeoImagery.Cover(key.Rect, zoom, max);
        var list = new List<string>();
        for (var y = c.Y0; y < c.Y0 + c.TilesY; y++)
        for (var x = c.X0; x < c.X0 + c.TilesX; x++)
            list.Add(BingImagery.QuadKey(x, y, c.Zoom));
        return list;
    }

    // ---- terrain that stops ----------------------------------------------------------------------------

    private static TileView ViewFrom(double height, double maxDistance = 200_000)
    {
        var frame = new SceneFrame(Lat, Lng, 0);
        var eye = new Vector3(0, (float)height, 0);
        var view = Matrix4x4.CreateLookAt(eye, new Vector3(0, 0, -0.001f), -Vector3.UnitZ);
        var proj = SceneCamera.Projection(1f, 1.5f, 1f, 1e7f);
        return new TileView(frame, new D3(0, height, 0), new Frustum(view * proj), TileView.Factor(proj, 1000), maxDistance);
    }

    private static List<TileNode> Settle(TileTree tree, TileView view)
    {
        List<TileNode> drawn = new();
        for (var i = 0; i < 300; i++)
        {
            drawn = tree.Select(view);
            foreach (var t in tree.UploadWanted)
                t.Gpu = new object();
            if (i > 5 && !tree.Busy && drawn.Count > 0)
                break;
            Thread.Sleep(10);
        }

        return drawn;
    }

    private static TileNode? Under(IEnumerable<TileNode> drawn) =>
        drawn.SingleOrDefault(t => t.TerrainKey!.Value.Rect is var (w, s, e, n) && w <= Lng && Lng < e && s <= Lat && Lat < n);

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task TerrainEndsWhereTheMetadataListsNoDeeperTiles()
    {
        // layer.json lists level 0; each level-0 tile's metadata speaks for 3 levels but lists only 1 and 2:
        // level 3 does not exist there (as Cesium World Terrain stops at 15 in places) and is never asked for
        const string layer = """
            {"format":"quantized-mesh-1.0","version":"1.2.0","scheme":"tms","maxzoom":8,"metadataAvailability":3,
             "tiles":["{z}/{x}/{y}.terrain?v={version}"],"extensions":["metadata"],
             "available":[[{"startX":0,"startY":0,"endX":1,"endY":0}]]}
            """;
        const string meta = """
            {"available":[[{"startX":0,"startY":0,"endX":3,"endY":1}],[{"startX":0,"startY":0,"endX":7,"endY":3}]]}
            """;
        var http = new FakeHttp(r =>
        {
            var p = r.RequestUri!.AbsolutePath;
            if (p.EndsWith("layer.json"))
                return FakeHttp.Json(layer);
            var parts = p.Trim('/').Split('/');
            var key = new GeoTileKey(int.Parse(parts[^3]), int.Parse(parts[^2]), int.Parse(parts[^1].Split('.')[0]));
            return key.Level >= 3 ? new HttpResponseMessage(HttpStatusCode.NotFound) : FakeHttp.Bytes(GridTile(key, key.Level == 0 ? meta : null));
        });
        using var fetcher = new HttpTileFetcher(http);
        var deepest = new List<bool>();
        var terrain = new QuantizedTerrain(new UrlResource(new Uri("https://assets.example/1/"), fetcher), (r, _) =>
        {
            if (r.Key.Level == 2)
                lock (deepest)
                    deepest.Add(r.Deepest);
            return Task.FromResult<DrapeImage?>(null);
        });
        await terrain.LoadLayerAsync(CancellationToken.None);
        var drawn = Settle(terrain, ViewFrom(50_000));

        Assert.IsFalse(http.Requests.Any(r => r.Url.AbsolutePath.StartsWith("/1/3/")), "no level 3 requests: " +
                                                                                     string.Join(", ", http.Requests.Select(r => r.Url.AbsolutePath)));
        // under the eastern level-0 tile (loaded, its metadata known); the western one has not loaded: still unknown, tried
        Assert.IsFalse(terrain.IsAvailable(new GeoTileKey(3, 14, 2)));
        Assert.IsTrue(terrain.IsAvailable(new GeoTileKey(2, 7, 1)));
        Assert.IsTrue(terrain.IsAvailable(new GeoTileKey(3, 0, 0)));
        Assert.AreEqual(2, Under(drawn)?.TerrainKey!.Value.Level, "the deepest there is, under the camera");
        Assert.IsTrue(deepest.Count > 0 && deepest.All(d => d), "level 2 asks for its imagery as the deepest terrain");
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task AMissingChildTileLeavesItsParentDrawnNotAHole()
    {
        // every level to 3 is listed, but the level 3 tile under the camera answers 404
        const string layer = """
            {"format":"quantized-mesh-1.0","version":"1.2.0","scheme":"tms","maxzoom":3,
             "tiles":["{z}/{x}/{y}.terrain?v={version}"],
             "available":[[{"startX":0,"startY":0,"endX":1,"endY":0}],[{"startX":0,"startY":0,"endX":3,"endY":1}],
                          [{"startX":0,"startY":0,"endX":7,"endY":3}],[{"startX":0,"startY":0,"endX":15,"endY":7}]]}
            """;
        var missing = new GeoTileKey(3, (int)((Lng + 180) / 22.5), (int)((Lat + 90) / 22.5));
        var http = new FakeHttp(r =>
        {
            var p = r.RequestUri!.AbsolutePath;
            if (p.EndsWith("layer.json"))
                return FakeHttp.Json(layer);
            var parts = p.Trim('/').Split('/');
            var key = new GeoTileKey(int.Parse(parts[^3]), int.Parse(parts[^2]), int.Parse(parts[^1].Split('.')[0]));
            return key == missing ? new HttpResponseMessage(HttpStatusCode.NotFound) : FakeHttp.Bytes(GridTile(key));
        });
        using var fetcher = new HttpTileFetcher(http);
        var terrain = new QuantizedTerrain(new UrlResource(new Uri("https://assets.example/1/"), fetcher), null);
        await terrain.LoadLayerAsync(CancellationToken.None);
        var drawn = Settle(terrain, ViewFrom(50_000));

        var under = Under(drawn);
        Assert.IsNotNull(under, "the ground under the camera is drawn: " + string.Join(", ", drawn.Select(t => t.TerrainKey)));
        Assert.AreEqual(missing.Parent, under.TerrainKey, "its parent stands in for the tile that does not exist");
        Assert.IsTrue(under.Gpu != null, "and was put on the GPU although it had been refined at once");
    }
}
