using System.Numerics;
using MissionPlanner.App.Core.Synthetic;
using MissionPlanner.App.Core.Synthetic.Buildings;

namespace MissionPlanner.App.Tests.Synthetic;

/// <summary>
/// Buildings lit by the time of day through the shared environment block (OpenGL 3.3 off screen, a
/// small made-up town on flat ground, no network): warm at sunset, dark at night, hidden by fog.
/// Pictures go to the temp folder (mp3-atmosphere-renders). Inconclusive without OpenGL.
/// </summary>
[TestClass]
public class AtmosphereBuildingRenderTests
{
    private const int W = 480, H = 270;

    public TestContext TestContext { get; set; } = null!;

    // the sun's place comes from Canberra; the scene itself is a local frame at 0,0
    private const double Lat = -35.2809, Lng = 149.13;

    private static TerrainPatch Ground()
    {
        var spec = new PatchSpec(2000, 81, 11, 14, 10);
        var grid = new float[spec.GridSize * spec.GridSize];
        var drape = new DrapeImage([110, 125, 95, 255], 1, 1, 1, 0, 0, 1, 1);
        return TerrainPatch.Build(new LocalFrame(0, 0), spec, grid, drape, 0);
    }

    /// <summary>A grid of light grey blocks with brown roofs east-north-east of the camera.</summary>
    private static BuildingMesh Town()
    {
        var origin = new LocalFrame(0, 0);
        var list = new List<BuildingFootprint>();
        var id = 1;
        for (var i = 0; i < 4; i++)
        for (var j = -2; j <= 2; j++)
        {
            var east = 120 + i * 60.0 + j * 20;
            var north = 70 + i * 30.0 - j * 45;
            var size = 22.0;
            GeoPoint P(double e, double n)
            {
                var (lat, lng) = origin.ToGeo(east + e, north + n);
                return new GeoPoint(lat, lng);
            }

            var h = size / 2;
            list.Add(new BuildingFootprint
            {
                Id = id++,
                Height = 12 + (i * 7 + j * 5 + 20) % 30,
                WallColour = 0xD8D4CC,
                RoofColour = 0x8A5A44,
                Rings = [[P(-h, -h), P(h, -h), P(h, h), P(-h, h)]],
            });
        }

        var (lat0, lng0) = origin.ToGeo(200, 100);
        var tile = new BuildingTile(15, (int)Math.Floor(Tiles.X(lng0, 15)), (int)Math.Floor(Tiles.Y(lat0, 15)), list);
        return BuildingMesher.Build(tile, new BuildingGround { Key = new object(), HeightAt = (_, _) => 0 });
    }

    private byte[] Render(SceneRenderer renderer, OffscreenTarget target, SceneRenderer.GpuPatch patch, SceneRenderer.GpuBuildings? town,
        BuildingMesh mesh, SceneEnvironment env, string name)
    {
        // looking ENE (towards azimuth 61°): the sunset sun (azimuth ~241°) is behind the camera
        var eye = new Vector3(0, 25, 0);
        var look = eye + new Vector3(MathF.Sin(61 * MathF.PI / 180), -0.08f, -MathF.Cos(61 * MathF.PI / 180));
        var setup = new SceneRenderer.FrameSetup(
            Matrix4x4.CreateLookAt(eye, look, Vector3.UnitY),
            SceneCamera.Projection(MathF.PI / 3, (float)W / H, 0.5f, 12000),
            eye, 3000, null, Matrix4x4.Identity, env);
        var (e, n) = new LocalFrame(0, 0).ToLocal(mesh.Frame.Lat, mesh.Frame.Lng);
        var tiles = new List<(SceneRenderer.GpuBuildings, Vector3)>();
        if (town != null)
            tiles.Add((town, new Vector3((float)e, 0, (float)-n)));
        for (var i = 0; i < 2; i++)
        {
            target.Bind();
            renderer.Draw(setup, [(patch, Vector3.Zero)], W, H, new SceneRenderer.BuildingDraw(tiles, patch, 1500));
            target.Read();
        }

        var pixels = target.Pixels.ToArray();
        Directory.CreateDirectory(AtmosphereRenderTests.OutputDir);
        var path = Path.Combine(AtmosphereRenderTests.OutputDir, name + ".png");
        File.WriteAllBytes(path, AtmosphereRenderTests.Png(pixels, W, H));
        TestContext.WriteLine(path);
        return pixels;
    }

    /// <summary>Mean colour of the pixels that differ from the same frame without buildings.</summary>
    private static (double R, double G, double B, int N) BuildingPixels(byte[] with, byte[] without)
    {
        double r = 0, g = 0, b = 0;
        var n = 0;
        for (var i = 0; i < with.Length; i += 4)
        {
            if (Math.Abs(with[i] - without[i]) + Math.Abs(with[i + 1] - without[i + 1]) + Math.Abs(with[i + 2] - without[i + 2]) < 20)
                continue;
            b += with[i];
            g += with[i + 1];
            r += with[i + 2];
            n++;
        }

        return n == 0 ? (0, 0, 0, 0) : (r / n, g / n, b / n, n);
    }

    private static double Lum((double R, double G, double B, int N) c) => 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B;

    private static SceneEnvironment Env(DateTime utc, SceneWeather? w = null) =>
        EnvironmentModel.Build(utc, SceneTimeSource.Manual, Lat, Lng, w ?? SceneWeather.Clear, 600, new AtmosphereSettings());

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public void BuildingsFollowTheTimeOfDayAndTheWeather()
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
        var patch = renderer.Upload(Ground());
        var mesh = Town();
        var town = renderer.Upload(mesh);
        try
        {
            (double R, double G, double B, int N) Shot(SceneEnvironment env, string name)
            {
                var with = Render(renderer, target, patch, town, mesh, env, name);
                var without = Render(renderer, target, patch, null, mesh, env, name + "-empty");
                return BuildingPixels(with, without);
            }

            var noon = Shot(Env(new DateTime(2026, 12, 21, 2, 0, 0, DateTimeKind.Utc)), "buildings-noon");
            var sunset = Shot(Env(new DateTime(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc)), "buildings-sunset");
            var night = Shot(Env(new DateTime(2026, 12, 21, 14, 0, 0, DateTimeKind.Utc)), "buildings-night");
            var fog = Shot(Env(new DateTime(2026, 12, 21, 2, 0, 0, DateTimeKind.Utc), SceneWeather.Clear with { Visibility = 120 }), "buildings-fog");

            Assert.IsTrue(noon.N > 2000, $"{noon.N} building pixels");
            // the low sun behind the camera lights the walls facing it warm
            Assert.IsTrue(sunset.R > sunset.B + 25, $"sunset walls {sunset}");
            Assert.IsTrue(Lum(night) < Lum(noon) * 0.55, $"night {night} vs noon {noon}");
            Assert.IsTrue(Lum(night) > 15, $"still visible at night {night}");
            // thick fog: the town is (almost) gone
            Assert.IsTrue(fog.N < noon.N / 4, $"fog leaves {fog.N} of {noon.N} building pixels");
        }
        finally
        {
            renderer.Free(town);
            renderer.Free(patch);
        }
    }
}
