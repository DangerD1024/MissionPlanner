using System.Net;
using System.Numerics;
using System.Text;
using MissionPlanner.App.Core.Synthetic;
using MissionPlanner.App.Core.Synthetic.Cesium;

namespace MissionPlanner.App.Tests.Synthetic;

/// <summary>Tile selection by screen-space error, the ion endpoint flow and token handling, with fake servers.</summary>
[TestClass]
public class CesiumStreamingTests
{
    private const double Lat = -35.363261, Lng = 149.16523;

    /// <summary>A view from <paramref name="height"/> m above the frame's origin looking down, 1000 px high.</summary>
    private static TileView ViewFrom(double height, double maxDistance = 1e7)
    {
        var frame = new SceneFrame(Lat, Lng, 0);
        var eye = new Vector3(0, (float)height, 0);
        var view = Matrix4x4.CreateLookAt(eye, new Vector3(0, 0, -0.001f), -Vector3.UnitZ);
        var proj = SceneCamera.Projection(1f, 1.5f, 1f, 1e7f);
        return new TileView(frame, new D3(0, height, 0), new Frustum(view * proj), TileView.Factor(proj, 1000), maxDistance);
    }

    private static string Region(double halfDeg, double minH = 0, double maxH = 100)
    {
        const double d = Math.PI / 180;
        FormattableString f = $"[{(Lng - halfDeg) * d},{(Lat - halfDeg) * d},{(Lng + halfDeg) * d},{(Lat + halfDeg) * d},{minH},{maxH}]";
        return f.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static byte[] TriangleAt(double lat, double lng)
    {
        var c = Wgs84.ToEcef(lat, lng, 0);
        var glb = CesiumTestData.Glb(new float[] { 0, 0, 0, 5, 0, 0, 0, 0, 5 }, new ushort[] { 0, 1, 2 });
        return CesiumTestData.B3dm(glb, new[] { c.X, c.Y, c.Z });
    }

    /// <summary>Selects until nothing more loads (loads finish on worker threads, apply at the next selection).</summary>
    private static List<TileNode> Settle(TileTree tree, TileView view)
    {
        List<TileNode> drawn = new();
        for (var i = 0; i < 200; i++)
        {
            drawn = tree.Select(view);
            foreach (var t in tree.UploadWanted)
                t.Gpu = new object(); // stands in for the GPU upload
            if (tree.UploadWanted.Count == 0 && tree.Loaded.All(t => t.Gpu != null) && i > 5 && drawn.Count > 0 && !Loading(tree))
                break;
            Thread.Sleep(10);
        }

        return drawn;
    }

    /// <summary>Every tile with its state, for failure messages.</summary>
    private static string Describe(TileTree tree)
    {
        var sb = new StringBuilder();
        void Walk(TileNode t)
        {
            sb.Append($"{t}:{t.State}{(t.Error != null ? "(" + t.Error + ")" : "")} ");
            foreach (var c in t.Children)
                Walk(c);
        }

        if (tree.Root != null)
            Walk(tree.Root);
        return sb.ToString();
    }

    private static bool Loading(TileTree tree)
    {
        var stack = new Stack<TileNode>();
        if (tree.Root != null)
            stack.Push(tree.Root);
        while (stack.Count > 0)
        {
            var t = stack.Pop();
            if (t.State == TileContentState.Loading)
                return true;
            foreach (var c in t.Children)
                stack.Push(c);
        }

        return false;
    }

    /// <summary>A sphere a quarter of the way round the Earth: never in a view looking down here.</summary>
    private static string Away
    {
        get
        {
            var c = Wgs84.ToEcef(Lat, Lng + 90, 0);
            return FormattableString.Invariant($"[{c.X},{c.Y},{c.Z},10]");
        }
    }

    private static (Tileset Tiles, MemoryResource Server) ReplaceTree()
    {
        var root = $$$"""
            {"asset":{"version":"1.1"},"geometricError":5000,
             "root":{"boundingVolume":{"region":{{{Region(0.05)}}}},"geometricError":200,"refine":"REPLACE","content":{"uri":"root.b3dm"},
               "children":[
                 {"boundingVolume":{"region":{{{Region(0.01)}}}},"geometricError":10,"content":{"uri":"near.b3dm"},
                   "children":[{"boundingVolume":{"region":{{{Region(0.002)}}}},"geometricError":0,"content":{"uri":"leaf.b3dm"}}]},
                 {"boundingVolume":{"sphere":{{{Away}}}},"geometricError":10,"content":{"uri":"away.b3dm"}}
               ]}}
            """;
        var files = new Dictionary<string, byte[]>
        {
            ["/t/tileset.json"] = Encoding.UTF8.GetBytes(root),
            ["/t/root.b3dm"] = TriangleAt(Lat, Lng),
            ["/t/near.b3dm"] = TriangleAt(Lat, Lng),
            ["/t/leaf.b3dm"] = TriangleAt(Lat, Lng),
            ["/t/away.b3dm"] = TriangleAt(Lat, Lng + 90),
        };
        var server = new MemoryResource(new Uri("https://assets.example/t/tileset.json"), files);
        return (new Tileset(server), server);
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task FarAwayTheRootIsEnough()
    {
        var (tiles, server) = ReplaceTree();
        await tiles.LoadRootAsync(CancellationToken.None);
        // 200 m error from 2000 km: well under 16 px
        var drawn = Settle(tiles, ViewFrom(2_000_000));
        CollectionAssert.AreEqual(new[] { "/t/root.b3dm" }, drawn.Select(t => t.Content!.AbsolutePath).ToArray());
        Assert.IsFalse(server.Fetched.Any(u => u.AbsolutePath.EndsWith("leaf.b3dm")), "no detail fetched from far away");
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task CloseUpRefinesToTheLeafAndCullsWhatIsOutOfView()
    {
        var (tiles, server) = ReplaceTree();
        await tiles.LoadRootAsync(CancellationToken.None);
        var drawn = Settle(tiles, ViewFrom(300));
        // the root's 200 m error is huge from 300 m; "near" (10 m) too; the leaf (0) is final
        CollectionAssert.AreEqual(new[] { "/t/leaf.b3dm" }, drawn.Select(t => t.Content!.AbsolutePath).ToArray());
        Assert.IsFalse(server.Fetched.Any(u => u.AbsolutePath.EndsWith("away.b3dm")), "the tile at the Earth's centre is not in view");
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task ReplaceKeepsTheParentUntilTheChildrenAreReady()
    {
        var (tiles, _) = ReplaceTree();
        await tiles.LoadRootAsync(CancellationToken.None);
        // first from far: only the root is loaded and on the GPU
        Settle(tiles, ViewFrom(2_000_000));
        // then close: the very next selection still draws the root while the children load
        var first = tiles.Select(ViewFrom(300));
        CollectionAssert.AreEqual(new[] { "/t/root.b3dm" }, first.Select(t => t.Content!.AbsolutePath).ToArray());
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task ExternalTilesetKeepsTheSessionAndKey()
    {
        // Google's layout: root.json names a child tileset with a session; its glb is relative and must carry it
        var root = $$$"""
            {"asset":{"version":"1.0"},"geometricError":1e6,
             "root":{"boundingVolume":{"region":{{{Region(1)}}}},"geometricError":1e5,"refine":"REPLACE",
               "children":[{"boundingVolume":{"region":{{{Region(0.05)}}}},"geometricError":1e4,"content":{"uri":"/v1/3dtiles/datasets/x/files/a.json?session=S1"}}]}}
            """;
        var child = $$$"""
            {"asset":{"version":"1.0"},"geometricError":1e4,
             "root":{"boundingVolume":{"region":{{{Region(0.05)}}}},"geometricError":0,"content":{"uri":"b.glb"} } }
            """;
        var glb = CesiumTestData.Glb(new float[] { 0, 0, 0, 1, 0, 0, 0, 1, 0 }, new ushort[] { 0, 1, 2 });
        var requests = new List<Uri>();
        var http = new FakeHttp(r =>
        {
            var path = r.RequestUri!.AbsolutePath;
            return path switch
            {
                "/v1/3dtiles/root.json" => FakeHttp.Json(root),
                "/v1/3dtiles/datasets/x/files/a.json" => FakeHttp.Json(child),
                "/v1/3dtiles/datasets/x/files/b.glb" => FakeHttp.Bytes(glb),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        });
        using var fetcher = new HttpTileFetcher(http);
        var tiles = new Tileset(new UrlResource(new Uri("https://tile.example.com/v1/3dtiles/root.json?key=SECRETKEY123"), fetcher));
        await tiles.LoadRootAsync(CancellationToken.None);
        var drawn = Settle(tiles, ViewFrom(500));
        Assert.AreEqual(1, drawn.Count);
        var glbRequest = http.Requests.Single(r => r.Url.AbsolutePath.EndsWith("b.glb")).Url;
        StringAssert.Contains(glbRequest.Query, "session=S1");
        StringAssert.Contains(glbRequest.Query, "key=SECRETKEY123");
        Assert.AreEqual("/v1/3dtiles/datasets/x/files/b.glb", glbRequest.AbsolutePath);
        // and nothing printable carries the key
        Assert.IsFalse(Secrets.Redact(glbRequest).Contains("SECRETKEY123"));
    }

    [TestMethod]
    public void ResolveMergesQueryParameters()
    {
        var u = TileUris.Resolve(new Uri("https://h/a/root.json?key=K&session=S"), "b/c.glb?v=2");
        Assert.AreEqual("https://h/a/b/c.glb?v=2&key=K&session=S", u.ToString());
        var own = TileUris.Resolve(new Uri("https://h/a/root.json?session=OLD"), "/x.json?session=NEW");
        Assert.AreEqual("https://h/x.json?session=NEW", own.ToString());
        Assert.AreEqual("https://h/x.glb?v=1", TileUris.CacheKey(new Uri("https://h/x.glb?v=1&key=K&session=S")));
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task QuantizedTerrainRefinesFromLayerJson()
    {
        // a flat 3×3-vertex tile for any key, every level available down to 3
        byte[] Tile(GeoTileKey k)
        {
            var (w, s, e, n) = k.Rect;
            const int M = QuantizedMeshTile.MaxValue;
            var verts = new List<(int, int, int)>();
            foreach (var (i, j) in CesiumTestData.GridOrder)
                verts.Add((i * M / 2, j * M / 2, 0));
            return CesiumTestData.QuantizedMesh(Wgs84.ToEcef((s + n) / 2, (w + e) / 2, 0), 0, 10, verts.ToArray(), CesiumTestData.GridTriangles,
                CesiumTestData.GridWest, CesiumTestData.GridSouth, CesiumTestData.GridEast, CesiumTestData.GridNorth,
                sphere: BoundingSphere.FromRegion(w * Math.PI / 180, s * Math.PI / 180, e * Math.PI / 180, n * Math.PI / 180, 0, 10));
        }

        var layer = """
            {"tilejson":"2.1.0","format":"quantized-mesh-1.0","version":"1.2.0","scheme":"tms","maxzoom":3,
             "tiles":["{z}/{x}/{y}.terrain?v={version}"],"extensions":["octvertexnormals","watermask","metadata"],
             "available":[[{"startX":0,"startY":0,"endX":1,"endY":0}],[{"startX":0,"startY":0,"endX":3,"endY":1}],
                          [{"startX":0,"startY":0,"endX":7,"endY":3}],[{"startX":0,"startY":0,"endX":15,"endY":7}]]}
            """;
        var http = new FakeHttp(r =>
        {
            var p = r.RequestUri!.AbsolutePath;
            if (p.EndsWith("layer.json"))
                return FakeHttp.Json(layer);
            var parts = p.Trim('/').Split('/');
            var key = new GeoTileKey(int.Parse(parts[^3]), int.Parse(parts[^2]), int.Parse(parts[^1].Split('.')[0]));
            return FakeHttp.Bytes(Tile(key));
        });
        using var fetcher = new HttpTileFetcher(http);
        var terrain = new QuantizedTerrain(new UrlResource(new Uri("https://assets.example/1/"), fetcher), null);
        await terrain.LoadLayerAsync(CancellationToken.None);
        StringAssert.Contains(terrain.TileUrl(new GeoTileKey(2, 3, 1)).ToString(), "2/3/1.terrain?v=1.2.0&extensions=octvertexnormals-metadata");
        var drawn = Settle(terrain, ViewFrom(50_000, maxDistance: 200_000));
        Assert.IsTrue(drawn.Count > 0, Describe(terrain));
        Assert.IsTrue(drawn.All(t => t.TerrainKey!.Value.Level == 3), "refined to the deepest level near the camera: " +
                                                                      string.Join(",", drawn.Select(t => t.TerrainKey)));
        var tile = drawn.First();
        var (w, s, e, n) = tile.TerrainKey!.Value.Rect;
        Assert.IsTrue(Lat >= s && Lat <= n && Lng >= w && Lng <= e, "the tile under the camera is drawn");
        Assert.IsTrue(http.Requests.Any(r => r.Url.ToString().Contains("extensions=octvertexnormals-metadata")));
        // CesiumJS: maximumRadius · 2π · 0.25 / (65 · 2) at level 0, halving per level
        Assert.AreEqual(77067, QuantizedTerrain.LevelError(0), 1);
        Assert.AreEqual(77067 / 1024.0, QuantizedTerrain.LevelError(10), 0.01);
    }

    // ---- Cesium ion --------------------------------------------------------------------------------

    private const string UserToken = "eyJhbGciOiJIUzI1NiJ9.USER-TOKEN-abcdef123456";

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task IonEndpointFlowRefreshesAnExpiredAssetToken()
    {
        var issued = 0;
        var http = new FakeHttp(r =>
        {
            var url = r.RequestUri!;
            var auth = r.Headers.Authorization?.Parameter;
            if (url.Host == "api.cesium.com")
            {
                if (auth != UserToken)
                    return FakeHttp.Json("""{"code":"InvalidCredentials","message":"Invalid access token"}""", HttpStatusCode.Unauthorized);
                issued++;
                return FakeHttp.Json($$"""
                    {"type":"3DTILES","url":"https://assets.ion.cesium.com/96188/tileset.json?v=3","accessToken":"ASSET-TOKEN-{{issued}}-xxxxxxxx",
                     "attributions":[{"html":"<span>© <a href=\"https://openstreetmap.org\">OpenStreetMap</a> contributors</span>","collapsible":false}]}
                    """);
            }

            // the asset's server: the first per-asset token has expired
            return auth == "ASSET-TOKEN-1-xxxxxxxx"
                ? FakeHttp.Json("""{"message":"expired"}""", HttpStatusCode.Unauthorized)
                : FakeHttp.Json("""{"asset":{"version":"1.0"}}""");
        });
        using var fetcher = new HttpTileFetcher(http);
        var ion = new IonClient(UserToken, fetcher);
        var res = await IonResource.OpenAsync(ion, fetcher, IonAssets.OsmBuildings, CancellationToken.None);
        Assert.AreEqual("© OpenStreetMap contributors", res.Attributions.Single());

        var r = await res.GetAsync(res.Root, null, 0, CancellationToken.None);
        Assert.IsTrue(r.Ok, r.Error);
        Assert.AreEqual(1, res.Refreshes);
        Assert.AreEqual(2, issued);

        // the user's token went only to api.cesium.com, as a header; per-asset tokens only to the asset host
        foreach (var (url, authorization) in http.Requests)
        {
            Assert.IsFalse(url.ToString().Contains(UserToken) || url.ToString().Contains("ASSET-TOKEN"), "no token in a URL: " + url);
            if (url.Host == "api.cesium.com")
                Assert.AreEqual("Bearer " + UserToken, authorization);
            else
                StringAssert.StartsWith(authorization, "Bearer ASSET-TOKEN-");
        }
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task IonTokenIsNeverSentToAnExternalHost()
    {
        var http = new FakeHttp(r => r.RequestUri!.Host == "api.cesium.com"
            ? FakeHttp.Json("""{"type":"3DTILES","url":"https://tile.googleapis.com/v1/3dtiles/root.json?key=GOOGLEKEY-from-ion-999","accessToken":"ASSET-TOKEN-zzzzzzzz"}""")
            : FakeHttp.Json("""{"asset":{"version":"1.0"}}"""));
        using var fetcher = new HttpTileFetcher(http);
        var res = await IonResource.OpenAsync(new IonClient(UserToken, fetcher), fetcher, IonAssets.GooglePhotorealistic, CancellationToken.None);
        await res.GetAsync(res.Root, null, 0, CancellationToken.None);
        var google = http.Requests.Single(r => r.Url.Host == "tile.googleapis.com");
        Assert.IsNull(google.Authorization, "no ion token to Google");
        Assert.IsFalse(Secrets.Redact(google.Url).Contains("GOOGLEKEY-from-ion-999"));
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task TokenTestReportsInvalidTokenAndMissingAssets()
    {
        var http = new FakeHttp(r =>
        {
            if (r.Headers.Authorization?.Parameter != UserToken)
                return FakeHttp.Json($$"""{"message":"Invalid access token {{r.Headers.Authorization?.Parameter}}"}""", HttpStatusCode.Unauthorized);
            return r.RequestUri!.AbsolutePath.Contains("/2275207/")
                ? FakeHttp.Json("""{"message":"Asset not found"}""", HttpStatusCode.NotFound)
                : FakeHttp.Json("""{"type":"TERRAIN","url":"https://assets.ion.cesium.com/1/","accessToken":"ASSET-TOKEN-tttttttt"}""");
        });
        using var fetcher = new HttpTileFetcher(http);

        var (ok, lines) = await SyntheticScene.TestCesiumTokenAsync(UserToken, CancellationToken.None, fetcher);
        Assert.IsTrue(ok);
        StringAssert.Contains(lines[0], "Cesium World Terrain: OK");
        StringAssert.Contains(lines[1], "Asset Depot");

        const string wrong = "wrong-token-1234567890";
        var (bad, badLines) = await SyntheticScene.TestCesiumTokenAsync(wrong, CancellationToken.None, fetcher);
        Assert.IsFalse(bad);
        StringAssert.Contains(badLines[0], "not accepted");
        Assert.IsFalse(badLines.Any(l => l.Contains(wrong)), "the token is masked even when the server echoes it: " + string.Join(" | ", badLines));
    }

    [TestMethod]
    public void SecretsAreMaskedInUrlsAndText()
    {
        Assert.AreEqual("https://h/root.json?key=***&session=***",
            Secrets.Redact("https://h/root.json?key=AIzaSyABCDEF&session=CJ8xyz"));
        Assert.AreEqual("https://api.cesium.com/v1/assets/1/endpoint?access_token=***",
            Secrets.Redact("https://api.cesium.com/v1/assets/1/endpoint?access_token=eyJabc.def"));
        Secrets.Register("registered-secret-42");
        Assert.AreEqual("failed with *** in it", Secrets.Redact("failed with registered-secret-42 in it"));
        var cfg = new ThreeDDataConfig(ThreeDDataSource.Cesium, "my-token-value-123", CesiumBuildings.Photorealistic);
        Assert.IsFalse(cfg.ToString().Contains("my-token-value-123"));
    }

    [TestMethod]
    public void BingQuadKeys()
    {
        Assert.AreEqual("213", BingImagery.QuadKey(3, 5, 3));
        Assert.AreEqual("0", BingImagery.QuadKey(0, 0, 1));
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task DiskCacheFollowsCacheControl()
    {
        var dir = Path.Combine(TestEnvironment.DataRoot, "tilecache-" + Guid.NewGuid().ToString("N"));
        var http = new FakeHttp(r =>
        {
            var resp = FakeHttp.Bytes(new byte[] { 1, 2, 3 });
            if (r.RequestUri!.AbsolutePath == "/keep")
                resp.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { Public = true, MaxAge = TimeSpan.FromHours(1) };
            else
                resp.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoStore = true };
            return resp;
        });
        using var fetcher = new HttpTileFetcher(http, dir);
        for (var i = 0; i < 2; i++)
        {
            await fetcher.GetAsync(new TileRequest(new Uri("https://h/keep?key=SECRET-A&session=1")), CancellationToken.None);
            await fetcher.GetAsync(new TileRequest(new Uri("https://h/nostore")), CancellationToken.None);
        }

        Assert.AreEqual(1, http.Requests.Count(r => r.Url.AbsolutePath == "/keep"), "kept for its max-age");
        Assert.AreEqual(2, http.Requests.Count(r => r.Url.AbsolutePath == "/nostore"), "no-store is not kept");
        // another session, same content: still the cache; and no file name holds the key
        var again = await fetcher.GetAsync(new TileRequest(new Uri("https://h/keep?key=SECRET-A&session=2")), CancellationToken.None);
        Assert.IsTrue(again.FromCache);
        Assert.IsFalse(Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Any(f => f.Contains("SECRET")));
    }
}
