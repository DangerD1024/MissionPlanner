using System.Numerics;
using MissionPlanner.App.Core.Synthetic;
using MissionPlanner.App.Core.Synthetic.Cesium;

namespace MissionPlanner.App.Tests.Synthetic;

/// <summary>
/// Against the real Cesium ion, with the tester's own token in MP_CESIUM_TOKEN (Inconclusive without it):
/// the token check, Cesium World Terrain tiles, and Google Photorealistic 3D Tiles (Draco + JPEG) above Sydney.
/// </summary>
[TestClass]
[TestCategory("Network")]
public class CesiumLiveTests
{
    private static string Token()
    {
        var t = Environment.GetEnvironmentVariable("MP_CESIUM_TOKEN");
        if (string.IsNullOrWhiteSpace(t))
            Assert.Inconclusive("set MP_CESIUM_TOKEN to a Cesium ion access token to run against the real service");
        return t!.Trim();
    }

    private static TileView Above(double lat, double lng, double height)
    {
        var frame = new SceneFrame(lat, lng, 0);
        var eye = new Vector3(0, (float)height, 0);
        // looking north and down 30°
        var view = Matrix4x4.CreateLookAt(eye, eye + new Vector3(0, -0.5f, -0.87f), Vector3.UnitY);
        var proj = SceneCamera.Projection(1f, 1.5f, 1f, 50000f);
        return new TileView(frame, new D3(0, height, 0), new Frustum(view * proj), TileView.Factor(proj, 720), 20000);
    }

    private static List<TileNode> Settle(TileTree tree, TileView view, int seconds = 60)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        List<TileNode> drawn = new();
        var quiet = 0;
        while (DateTime.UtcNow < until && quiet < 20)
        {
            drawn = tree.Select(view);
            foreach (var t in tree.UploadWanted)
                t.Gpu = new object();
            if (tree.Fatal != null)
                Assert.Fail(tree.Fatal.Message);
            quiet = tree.UploadWanted.Count == 0 && drawn.Count > 0 ? quiet + 1 : 0;
            Thread.Sleep(100);
        }

        return drawn;
    }

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public async Task TokenTest()
    {
        var (ok, lines) = await SyntheticScene.TestCesiumTokenAsync(Token(), CancellationToken.None);
        Console.WriteLine(string.Join(Environment.NewLine, lines));
        Assert.IsTrue(ok, string.Join(" | ", lines));
    }

    [TestMethod]
    [Timeout(180000, CooperativeCancellation = true)]
    public async Task WorldTerrainTilesDecode()
    {
        using var fetcher = new HttpTileFetcher();
        var ion = new IonClient(Token(), fetcher);
        var res = await IonResource.OpenAsync(ion, fetcher, IonAssets.WorldTerrain, CancellationToken.None);
        var terrain = new QuantizedTerrain(res, null);
        await terrain.LoadLayerAsync(CancellationToken.None);
        var drawn = Settle(terrain, Above(-35.363261, 149.16523, 1500));
        Assert.IsTrue(drawn.Count > 0);
        var deepest = drawn.Max(t => t.TerrainKey!.Value.Level);
        Console.WriteLine($"{drawn.Count} terrain tiles, deepest level {deepest}, {fetcher.NetworkRequests} requests");
        Assert.IsTrue(deepest >= 10, $"refined to level {deepest}");
        // the ground near Canberra airport is 550–650 m above the ellipsoid (geoid ≈ +20 m)
        var mesh = drawn.OrderByDescending(t => t.TerrainKey!.Value.Level).First().Meshes![0];
        var h = Wgs84.ToGeodetic(mesh.VertexEcef(0)).H;
        Assert.IsTrue(h is > 400 and < 900, $"height {h}");
    }

    [TestMethod]
    [Timeout(240000, CooperativeCancellation = true)]
    public async Task GooglePhotorealisticTilesDecode()
    {
        using var fetcher = new HttpTileFetcher();
        var ion = new IonClient(Token(), fetcher);
        IonResource res;
        try
        {
            res = await IonResource.OpenAsync(ion, fetcher, IonAssets.GooglePhotorealistic, CancellationToken.None);
        }
        catch (IonException ex) when (ex.Failure is IonFailure.AssetNotFound or IonFailure.Forbidden)
        {
            Assert.Inconclusive(ex.Message);
            return;
        }

        var tiles = new Tileset(res);
        await tiles.LoadRootAsync(CancellationToken.None);
        // Sydney Opera House from 400 m
        var drawn = Settle(tiles, Above(-33.8568, 151.2153, 400), 150);
        var meshes = drawn.SelectMany(t => t.Meshes!).ToList();
        Console.WriteLine($"{drawn.Count} tiles, {meshes.Sum(m => m.VertexCount)} vertices, {fetcher.NetworkRequests} requests; © {Tileset.Copyrights(drawn)}");
        Console.WriteLine("images: " + string.Join(", ", GltfReader.ImageTypes.Select(kv => $"{kv.Key} ×{kv.Value}")));
        Assert.IsTrue(meshes.Count > 0);
        Assert.IsTrue(meshes.Any(m => m.Parts.Any(p => p.Texture >= 0)), "textured photogrammetry (JPEG decoded)");
        StringAssert.Contains(Tileset.Copyrights(drawn), "Google");
    }

    // ---- rendered off screen, saved as PNG (render-output/ next to the tests) --------------------

    [TestMethod]
    [Timeout(180000, CooperativeCancellation = true)]
    public void RendersGooglePhotorealisticOverSydney() =>
        // south of the Opera House, looking north across Circular Quay to the Harbour Bridge
        RenderLive(CesiumBuildings.Photorealistic, -33.8618, 151.2135, 140, "live-google-sydney");

    [TestMethod]
    [Timeout(180000, CooperativeCancellation = true)]
    public void RendersWorldTerrainWithOsmBuildingsOverZurich() =>
        // above Zurich's old town, looking north over the Limmat towards the hills
        RenderLive(CesiumBuildings.OsmBuildings, 47.3690, 8.5410, 620, "live-terrain-osm-zurich");

    private static void RenderLive(CesiumBuildings buildings, double lat, double lng, double altMsl, string name)
    {
        var token = Token();
        var root = Path.Combine(TestEnvironment.DataRoot, "cesium-live-" + Guid.NewGuid().ToString("N"));
        var scene = new SyntheticScene(new TerrainSource(Path.Combine(root, "terrain")))
        {
            TileCacheDirectory = Path.Combine(root, "tiles"),
            Data = new ThreeDDataConfig(ThreeDDataSource.Cesium, token, buildings),
        };
        const int w = 960, h = 540;
        using var view = scene.Acquire(SyntheticViewKind.Chase);
        view.Width = w;
        view.Height = h;
        view.OrbitHeading = 0;
        view.OrbitElevation = 22;
        view.Distance = 300;
        var pose = new VehiclePose(lat, lng, altMsl, 0, 0, 0, 0, 0, 0, true, true, VehicleShape.Multirotor, altMsl - 100);
        byte[]? last = null;
        long seq = 0;
        var started = DateTime.UtcNow;
        var quietSince = DateTime.MaxValue;
        string? credit = null;
        while (DateTime.UtcNow - started < TimeSpan.FromSeconds(120))
        {
            scene.UpdatePose(pose);
            Thread.Sleep(50);
            if (scene.Error != null)
                Assert.Inconclusive(scene.Error);
            if (view.Frames.TryRead(ref seq, (px, fw, fh, stride) => last = px[..(fh * stride)]))
                credit = view.FrameAttribution ?? credit;
            var quiet = !scene.CesiumBusy && scene.DataStatus == null && last != null;
            if (!quiet)
                quietSince = DateTime.MaxValue;
            else if (quietSince == DateTime.MaxValue)
                quietSince = DateTime.UtcNow;
            // everything in and settled for two seconds
            if (DateTime.UtcNow - started > TimeSpan.FromSeconds(5) && DateTime.UtcNow - quietSince > TimeSpan.FromSeconds(2))
                break;
        }

        Assert.IsNotNull(last, "no frame");
        var dir = Path.Combine(AppContext.BaseDirectory, "render-output");
        Directory.CreateDirectory(dir);
        using (var bmp = new SkiaSharp.SKBitmap(new SkiaSharp.SKImageInfo(w, h, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Opaque)))
        {
            System.Runtime.InteropServices.Marshal.Copy(last, 0, bmp.GetPixels(), w * h * 4);
            using var image = SkiaSharp.SKImage.FromBitmap(bmp);
            File.WriteAllBytes(Path.Combine(dir, name + ".png"), image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100).ToArray());
        }

        Console.WriteLine($"{name}: {(DateTime.UtcNow - started).TotalSeconds:0} s, status: {scene.DataStatus ?? "none"}, credit: {credit}");
        Console.WriteLine("images: " + string.Join(", ", GltfReader.ImageTypes.Select(kv => $"{kv.Key} ×{kv.Value}")));
        Assert.IsNull(scene.DataStatus, scene.DataStatus);
        Assert.IsNotNull(credit, "credits shown with the frame");
        // a real scene has detail: the lower half is not one flat colour
        var lum = new List<int>();
        for (var y = h / 2; y < h; y += 7)
        for (var x = 0; x < w; x += 7)
        {
            var i = (y * w + x) * 4;
            lum.Add(last[i] + last[i + 1] + last[i + 2]);
        }

        var mean = lum.Average();
        var sd = Math.Sqrt(lum.Average(v => (v - mean) * (v - mean)));
        Assert.IsTrue(sd > 15, $"lower half too uniform (sd {sd:0.0})");
    }
}