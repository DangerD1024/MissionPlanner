using System.Net;
using MissionPlanner.App.Core.Synthetic;
using MissionPlanner.App.Core.Synthetic.Cesium;
using SkiaSharp;

namespace MissionPlanner.App.Tests.Synthetic;

/// <summary>
/// The Cesium pass rendered for real (OpenGL off screen) against a fake ion: tiles replace the free terrain
/// under the vehicle; a rejected token falls back to the free terrain with a message. Frames are saved as
/// PNG next to the test assembly (render-output/). Inconclusive without OpenGL.
/// </summary>
[TestClass]
public class CesiumRenderTests
{
    private const int W = 320, H = 240;
    private const double Lat = -35.363261, Lng = 149.16523, Ground = 584;
    private const string Token = "test-user-token-0123456789";

    private static VehiclePose Pose() => new(Lat, Lng, 700, 0, 0, 0, 0, 0, 0, Armed: true, HasPosition: true, VehicleShape.Multirotor, GroundGuessMsl: Ground);

    /// <summary>A 3 km square slab just above the stand-in ground, as a b3dm (positions in glTF axes around RTC_CENTER).</summary>
    private static byte[] Slab()
    {
        var n = GeoidHeightsDotNet.GeoidHeights.undulation(Lat, Lng);
        var centre = Wgs84.ToEcef(Lat, Lng, Ground + n + 2);
        var f = new SceneFrame(Lat, Lng, n);
        var corners = new[] { (-1500, -1500), (1500, -1500), (1500, 1500), (-1500, 1500) }
            .Select(c => f.ToEcef(new D3(c.Item1, Ground + 2, c.Item2)) - centre)
            // glTF is y-up: ECEF (x, y, z) is glTF (x, z, −y)
            .SelectMany(p => new[] { (float)p.X, (float)p.Z, (float)-p.Y }).ToArray();
        var glb = CesiumTestData.Glb(corners, new ushort[] { 0, 1, 2, 0, 2, 3 }, copyright: "Test Imagery Co");
        return CesiumTestData.B3dm(glb, new[] { centre.X, centre.Y, centre.Z });
    }

    private static FakeHttp Ion(bool acceptToken)
    {
        const double d = Math.PI / 180;
        var region = FormattableString.Invariant($"[{(Lng - 0.05) * d},{(Lat - 0.05) * d},{(Lng + 0.05) * d},{(Lat + 0.05) * d},0,1000]");
        var tileset = $$"""{"asset":{"version":"1.1"},"geometricError":100,"root":{"boundingVolume":{"region":{{region}}},"geometricError":0,"refine":"REPLACE","content":{"uri":"slab.b3dm"} } }""";
        var slab = Slab();
        return new FakeHttp(r =>
        {
            var url = r.RequestUri!;
            if (url.Host == "api.cesium.com")
            {
                return acceptToken && r.Headers.Authorization?.Parameter == Token
                    ? FakeHttp.Json("""{"type":"3DTILES","url":"https://assets.ion.cesium.com/2275207/tileset.json","accessToken":"asset-token-abcdefgh","attributions":[{"html":"<b>Google</b>"}]}""")
                    : FakeHttp.Json("""{"message":"Invalid access token"}""", HttpStatusCode.Unauthorized);
            }

            return url.AbsolutePath.EndsWith("tileset.json") ? FakeHttp.Json(tileset)
                : url.AbsolutePath.EndsWith("slab.b3dm") ? FakeHttp.Bytes(slab)
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        });
    }

    private static SyntheticScene Scene(FakeHttp http)
    {
        var terrain = new TerrainSource(Path.Combine(TestEnvironment.DataRoot, "terrain-" + Guid.NewGuid().ToString("N")))
        {
            Download = (_, _, _, _) => Task.FromResult<byte[]?>(null),
        };
        return new SyntheticScene(terrain)
        {
            TileFetcher = new HttpTileFetcher(http),
            Data = new ThreeDDataConfig(ThreeDDataSource.Cesium, Token, CesiumBuildings.Photorealistic),
        };
    }

    /// <summary>Renders until <paramref name="done"/> holds for a frame (or time runs out); BGRA rows top-down.</summary>
    private static byte[] Render(SyntheticScene scene, Func<byte[], SyntheticView, bool> done, string name, Action<SyntheticView>? after = null)
    {
        using var view = scene.Acquire(SyntheticViewKind.Chase);
        view.Width = W;
        view.Height = H;
        view.OrbitElevation = 30;
        view.Distance = 60;
        byte[]? last = null;
        long seq = 0;
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            scene.UpdatePose(Pose());
            Thread.Sleep(40);
            if (scene.Error != null)
                Assert.Inconclusive(scene.Error);
            if (view.Frames.TryRead(ref seq, (px, w, h, stride) => last = px[..(h * stride)]) && done(last!, view))
                break;
        }

        Assert.IsNotNull(last, "no frame rendered");
        after?.Invoke(view);
        Save(last, name);
        return last;
    }

    private static void Save(byte[] bgra, string name)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "render-output");
        Directory.CreateDirectory(dir);
        using var bmp = new SKBitmap(new SKImageInfo(W, H, SKColorType.Bgra8888, SKAlphaType.Opaque));
        System.Runtime.InteropServices.Marshal.Copy(bgra, 0, bmp.GetPixels(), W * H * 4);
        using var image = SKImage.FromBitmap(bmp);
        File.WriteAllBytes(Path.Combine(dir, name + ".png"), image.Encode(SKEncodedImageFormat.Png, 100).ToArray());
    }

    private static (int B, int G, int R) Px(byte[] p, int x, int y)
    {
        var i = (y * W + x) * 4;
        return (p[i], p[i + 1], p[i + 2]);
    }

    /// <summary>The slab's untextured stone colour (≈ 0.82, 0.8, 0.76 lit): grey, red at least green.</summary>
    private static bool IsStone((int B, int G, int R) c) => c.R >= c.G - 4 && c.R > 110 && Math.Abs(c.R - c.B) < 60;

    /// <summary>The free terrain's plain ground (no imagery): olive, green above red and blue.</summary>
    private static bool IsFreeGround((int B, int G, int R) c) => c.G > c.R && c.G > c.B + 10;

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public void CesiumTilesReplaceTheFreeTerrain()
    {
        var scene = Scene(Ion(acceptToken: true));
        string? credit = null;
        var p = Render(scene, (px, v) => IsStone(Px(px, W / 2, H - 20)) && v.FrameAttribution != null, "cesium-tiles", v => credit = v.FrameAttribution);
        var below = Px(p, W / 2, H - 20);
        Assert.IsTrue(IsStone(below), $"tile under the vehicle, got {below}; status {scene.DataStatus}");
        Assert.IsNull(scene.DataStatus, scene.DataStatus);
        // the credits travel with the frame, as the OpenStreetMap buildings' do
        StringAssert.StartsWith(credit, "Google");
        StringAssert.Contains(credit, "Test Imagery Co");
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public void RejectedTokenFallsBackToTheFreeTerrainWithAMessage()
    {
        var scene = Scene(Ion(acceptToken: false));
        var p = Render(scene, (px, _) => scene.DataStatus?.Contains("token") == true && IsFreeGround(Px(px, W / 2, H - 20)), "cesium-fallback");
        Assert.IsTrue(IsFreeGround(Px(p, W / 2, H - 20)), $"free terrain expected, got {Px(p, W / 2, H - 20)}");
        StringAssert.Contains(scene.DataStatus, "terrain only");
        StringAssert.Contains(scene.DataStatus, "token");
        Assert.IsFalse(scene.DataStatus!.Contains(Token), "token masked");
    }
}
