using System.Numerics;
using MissionPlanner.App.Core.Maps;
using MissionPlanner.App.Core.Synthetic;
using MissionPlanner.App.Core.Synthetic.Buildings;
using SkiaSharp;

namespace MissionPlanner.App.Tests.Synthetic;

/// <summary>
/// Buildings drawn for real (OpenGL 3.3 off screen): a building hides what is behind it, and a hill
/// hides a building behind it (depth shared with the terrain). Inconclusive without OpenGL. One test
/// renders a real city from OpenStreetMap and saves the picture; it talks to the internet, so it runs
/// only with MP_TEST_NETWORK=1.
/// </summary>
[TestClass]
public class BuildingRenderTests
{
    private const int W = 320, H = 240;

    public TestContext TestContext { get; set; } = null!;

    private static TerrainPatch Terrain(Func<double, double, float> height)
    {
        var spec = new PatchSpec(2000, 81, 11, 14, 10);
        var step = 2 * spec.Half / (spec.GridSize - 1);
        var grid = new float[spec.GridSize * spec.GridSize];
        for (var row = 0; row < spec.GridSize; row++)
        {
            for (var col = 0; col < spec.GridSize; col++)
                grid[row * spec.GridSize + col] = height(-spec.Half + col * step, spec.Half - row * step);
        }

        // green ground
        var drape = new DrapeImage([40, 170, 40, 255], 1, 1, 1, 0, 0, 1, 1);
        return TerrainPatch.Build(new LocalFrame(0, 0), spec, grid, drape, 0);
    }

    /// <summary>A red box of <paramref name="size"/> m standing at east/north metres from 0,0.</summary>
    private static BuildingMesh RedBox(double east, double north, double size, float height)
    {
        var origin = new LocalFrame(0, 0);
        GeoPoint P(double e, double n)
        {
            var (lat, lng) = origin.ToGeo(east + e, north + n);
            return new GeoPoint(lat, lng);
        }

        var h = size / 2;
        var b = new BuildingFootprint
        {
            Id = 7,
            Height = height,
            WallColour = 0xE01010,
            RoofColour = 0xE01010,
            Rings = [[P(-h, -h), P(h, -h), P(h, h), P(-h, h)]],
        };
        var (lat0, lng0) = origin.ToGeo(east, north);
        var tile = new BuildingTile(15, (int)Math.Floor(Tiles.X(lng0, 15)), (int)Math.Floor(Tiles.Y(lat0, 15)), [b]);
        return BuildingMesher.Build(tile, new BuildingGround { Key = new object(), HeightAt = (_, _) => 0 });
    }

    private static bool IsRed((int R, int G, int B) c) => c.R > 120 && c.R > c.G * 2 && c.R > c.B * 2;

    private static bool IsGreen((int R, int G, int B) c) => c.G > c.R * 1.5 && c.G > c.B * 1.5;

    private delegate void Frame(TerrainPatch terrain, BuildingMesh? building, Vector3 eye, Vector3 target, Action<Func<int, int, (int R, int G, int B)>, Func<Vector3, Vector2>> check);

    private static void WithGl(Action<Frame> run)
    {
        GlContext gl;
        try
        {
            gl = GlContext.Create();
        }
        catch (InvalidOperationException ex)
        {
            Assert.Inconclusive(ex.Message);
            return;
        }

        using var context = gl;
        using var renderer = new SceneRenderer(gl.Gl);
        using var target = new OffscreenTarget(gl.Gl, W, H);
        run((terrain, building, eye, look, check) =>
        {
            var patch = renderer.Upload(terrain);
            var gpu = building != null ? renderer.Upload(building) : null;
            try
            {
                var setup = new SceneRenderer.FrameSetup(
                    Matrix4x4.CreateLookAt(eye, look, Vector3.UnitY),
                    SceneCamera.Projection(MathF.PI / 3, (float)W / H, 0.5f, 12000),
                    eye, 20000, null, Matrix4x4.Identity);
                var tiles = new List<(SceneRenderer.GpuBuildings, Vector3)>();
                if (gpu != null)
                {
                    var (e, n) = new LocalFrame(0, 0).ToLocal(building!.Frame.Lat, building.Frame.Lng);
                    tiles.Add((gpu, new Vector3((float)e, 0, (float)-n)));
                }

                // readback is one frame behind: draw twice
                for (var i = 0; i < 2; i++)
                {
                    target.Bind();
                    renderer.Draw(setup, [(patch, Vector3.Zero)], W, H, new SceneRenderer.BuildingDraw(tiles, patch, 1500));
                    target.Read();
                }

                check((x, y) =>
                {
                    var i = (y * W + x) * 4;
                    return (target.Pixels[i + 2], target.Pixels[i + 1], target.Pixels[i]);
                }, p =>
                {
                    var s = SceneCamera.Project(p, setup.View, setup.Projection)!.Value;
                    return new Vector2(s.X * W, s.Y * H);
                });
            }
            finally
            {
                renderer.Free(gpu);
                renderer.Free(patch);
            }
        });
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public void ABuildingInFrontHidesTheGroundAndSkyBehindIt()
    {
        WithGl(frame =>
        {
            var flat = Terrain((_, _) => 0);
            // 40 m tall, 30 m wide, 150 m north of a camera 5 m up looking north
            frame(flat, RedBox(0, 150, 30, 40), new Vector3(0, 5, 0), new Vector3(0, 5, -100), (px, project) =>
            {
                var mid = project(new Vector3(0, 20, -135));
                Assert.IsTrue(IsRed(px((int)mid.X, (int)mid.Y)), $"wall {px((int)mid.X, (int)mid.Y)}");
                // just below the roof line it is wall where the sky would be
                var high = project(new Vector3(0, 38, -135));
                Assert.IsTrue(IsRed(px((int)high.X, (int)high.Y)), $"top of the wall {px((int)high.X, (int)high.Y)}");
                // the ground at the foot of the wall is in front of it: green, not covered
                var foot = project(new Vector3(0, 0, -100));
                Assert.IsTrue(IsGreen(px((int)foot.X, (int)foot.Y)), $"ground in front {px((int)foot.X, (int)foot.Y)}");
                // above the roof: sky
                var above = project(new Vector3(0, 60, -135));
                var sky = px((int)above.X, (int)above.Y);
                Assert.IsTrue(sky.B > sky.R, $"sky {sky}");
            });

            // walls are darker than the roof: seen from above at an angle
            frame(flat, RedBox(0, 150, 30, 40), new Vector3(0, 140, 0), new Vector3(0, 40, -150), (px, project) =>
            {
                var roof = project(new Vector3(0, 40, -150));
                var wall = project(new Vector3(0, 20, -135.5f));
                var r = px((int)roof.X, (int)roof.Y);
                var w = px((int)wall.X, (int)wall.Y);
                Assert.IsTrue(IsRed(r) && IsRed(w), $"roof {r}, wall {w}");
                Assert.IsTrue(r.R > w.R + 15, $"roof {r} should be brighter than the wall {w}");
            });
        });
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public void AHillHidesABuildingBehindIt()
    {
        WithGl(frame =>
        {
            // an 80 m ridge 150–350 m north of the camera, a 40 m building 700 m north
            var ridge = Terrain((_, n) => n is > 150 and < 350 ? 80 : 0);
            var building = RedBox(0, 700, 60, 40);
            var eye = new Vector3(0, 10, 0);
            var look = new Vector3(0, 10, -100);
            var at = new Vector3(0, 20, -700);
            frame(ridge, building, eye, look, (px, project) =>
            {
                var p = project(at);
                var c = px((int)p.X, (int)p.Y);
                Assert.IsTrue(IsGreen(c), $"the hill must cover the building: {c}");
            });

            // the same without the hill: the building shows there
            frame(Terrain((_, _) => 0), building, eye, look, (px, project) =>
            {
                var p = project(at);
                var c = px((int)p.X, (int)p.Y);
                Assert.IsTrue(IsRed(c), $"the building in the open: {c}");
            });
        });
    }

    /// <summary>
    /// Zurich's old town in the 3D chase view with real terrain, imagery and OpenStreetMap buildings;
    /// the picture is saved (MP_TEST_SCREENSHOTS, or the temp folder) for a look.
    /// </summary>
    [TestMethod]
    [TestCategory("Network")]
    [Timeout(300000, CooperativeCancellation = true)]
    public void ACityRendersWithItsBuildings()
    {
        if (Environment.GetEnvironmentVariable("MP_TEST_NETWORK") != "1")
            Assert.Inconclusive("set MP_TEST_NETWORK=1 to fetch terrain, imagery and buildings");

        MapTiles.Initialize();
        var cache = Path.Combine(Path.GetTempPath(), "mp3-test-cache");
        var terrain = new TerrainSource(Path.Combine(cache, "terrain-rgb"));
        // MP_TEST_OVERPASS picks another server when the main one is at capacity
        var source = new OverpassBuildingSource(Path.Combine(cache, "buildings-osm"), Environment.GetEnvironmentVariable("MP_TEST_OVERPASS"));
        var layer = new BuildingLayer(source) { Distance = 1200 };
        var scene = new SyntheticScene(terrain, layer) { Imagery = () => EsriWorldImageryProvider.Instance, HighresDistance = 1200 };

        // over the Limmat, by the Grossmünster, 60 m up, looking south-east
        var (lat, lng) = (47.3711, 8.5425);
        var ground = 410.0;
        var pose = new VehiclePose(lat, lng, ground + 60, 0, 0, 160, 0, 0, 0, true, true, VehicleShape.Multirotor, GroundGuessMsl: ground);
        using var view = scene.Acquire(SyntheticViewKind.Chase);
        const int w = 1280, h = 720;
        view.Width = w;
        view.Height = h;
        view.OrbitElevation = 22;
        view.Distance = 220;
        view.OrbitHeading = 160;

        byte[]? last = null;
        long seq = 0;
        var started = DateTime.UtcNow;
        var settledAt = DateTime.MaxValue;
        while (DateTime.UtcNow - started < TimeSpan.FromSeconds(240))
        {
            scene.UpdatePose(pose);
            Thread.Sleep(50);
            if (scene.Error != null)
                Assert.Inconclusive(scene.Error);
            view.Frames.TryRead(ref seq, (px, fw, fh, stride) => last = px[..(fh * stride)]);
            // all wanted tiles meshed: give the imagery a few seconds more, then take the picture
            var wanted = BuildingLayer.WantedTiles(lat, lng, layer.Distance, source.Zoom).Count;
            if (settledAt == DateTime.MaxValue && layer.Meshes.Count >= wanted && view.FrameAttribution != null)
                settledAt = DateTime.UtcNow;
            if (DateTime.UtcNow - settledAt > TimeSpan.FromSeconds(8))
                break;
        }

        TestContext.WriteLine($"tiles {layer.Meshes.Count}, buildings {layer.Meshes.Values.Sum(m => m.Buildings)}, " +
                              $"triangles {layer.Meshes.Values.Sum(m => m.Triangles)}, requests {source.Requests}, fps {scene.RenderFps:0}");
        Assert.IsNotNull(last, "no frame");
        Assert.IsTrue(layer.Meshes.Values.Sum(m => m.Buildings) > 500, "Zurich has buildings");
        Assert.AreEqual(source.Attribution, view.FrameAttribution, "the credit goes with the frame");

        var dir = Environment.GetEnvironmentVariable("MP_TEST_SCREENSHOTS") is { Length: > 0 } d ? d : Path.GetTempPath();
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "mp3-buildings-zurich.png");
        using (var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque)))
        {
            System.Runtime.InteropServices.Marshal.Copy(last, 0, bmp.GetPixels(), w * h * 4);
            using var image = SKImage.FromBitmap(bmp);
            using var png = image.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(file, png.ToArray());
        }

        TestContext.WriteLine("saved " + file);
        layer.Dispose();
    }
}
