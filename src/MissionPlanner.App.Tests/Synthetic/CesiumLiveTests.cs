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
        Assert.IsTrue(meshes.Count > 0);
        Assert.IsTrue(meshes.Any(m => m.Parts.Any(p => p.Texture >= 0)), "textured photogrammetry (JPEG decoded)");
        StringAssert.Contains(Tileset.Copyrights(drawn), "Google");
    }
}
