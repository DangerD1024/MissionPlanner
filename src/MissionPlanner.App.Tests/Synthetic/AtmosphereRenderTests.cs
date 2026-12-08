using System.IO.Compression;
using MissionPlanner.App.Core.Synthetic;

namespace MissionPlanner.App.Tests.Synthetic;

/// <summary>
/// The 3D view at different times and weather, rendered for real (OpenGL 3.3 off screen, flat
/// stand-in terrain near Canberra). Pictures are saved as PNG under the temp folder
/// (mp3-atmosphere-renders) to look at. Inconclusive without OpenGL.
/// </summary>
[TestClass]
public class AtmosphereRenderTests
{
    private const int W = 480, H = 270;

    public TestContext TestContext { get; set; } = null!;

    public static string OutputDir { get; } = Path.Combine(Path.GetTempPath(), "mp3-atmosphere-renders");

    private static DateTime Utc(int d, int h, int mi) => new(2026, 12, d, h, mi, 0, DateTimeKind.Utc);

    private static SyntheticScene Scene(AtmosphereSettings settings)
    {
        var terrain = new TerrainSource(Path.Combine(TestEnvironment.DataRoot, "terrain-" + Guid.NewGuid().ToString("N")))
        {
            Download = (_, _, _, _) => Task.FromResult<byte[]?>(null),
        };
        var scene = new SyntheticScene(terrain);
        scene.Atmosphere.Settings = settings;
        scene.Atmosphere.Enabled = true;
        return scene;
    }

    private static AtmosphereSettings At(DateTime utc) => new() { RealTime = false, ManualTimeUtc = utc, Weather = WeatherMode.Off };

    private static VehiclePose Pose(double yaw = 0, double pitch = 0, double alt = 700) =>
        new(-35.363261, 149.16523, alt, 0, pitch, yaw, 0, 0, 0, Armed: true, HasPosition: true, VehicleShape.Plane, GroundGuessMsl: 584);

    private byte[] Render(string name, AtmosphereSettings settings, VehiclePose pose, SyntheticViewKind kind = SyntheticViewKind.FirstPerson)
    {
        var scene = Scene(settings);
        using var view = scene.Acquire(kind);
        view.Width = W;
        view.Height = H;
        view.HorizontalFov = 90;
        if (kind == SyntheticViewKind.Chase)
        {
            view.OrbitHeading = pose.Yaw;
            view.OrbitElevation = 8;
            view.Distance = 20;
        }

        byte[]? last = null;
        var frames = 0;
        long seq = 0;
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline && frames < 12)
        {
            scene.UpdatePose(pose);
            Thread.Sleep(40);
            if (scene.Error != null)
                Assert.Inconclusive(scene.Error);
            if (view.Frames.TryRead(ref seq, (px, w, h, stride) => last = px[..(h * stride)]))
                frames++;
        }

        Assert.IsNotNull(last, "no frame rendered");
        Directory.CreateDirectory(OutputDir);
        var path = Path.Combine(OutputDir, name + ".png");
        File.WriteAllBytes(path, Png(last, W, H));
        TestContext.WriteLine(path);
        return last;
    }

    private static (int R, int G, int B) Px(byte[] p, int x, int y)
    {
        var i = (y * W + x) * 4;
        return (p[i + 2], p[i + 1], p[i]);
    }

    /// <summary>Mean colour of a band of rows.</summary>
    private static (double R, double G, double B) Band(byte[] p, int y0, int y1)
    {
        double r = 0, g = 0, b = 0;
        var n = 0;
        for (var y = y0; y < y1; y++)
        for (var x = 0; x < W; x += 4)
        {
            var c = Px(p, x, y);
            r += c.R;
            g += c.G;
            b += c.B;
            n++;
        }

        return (r / n, g / n, b / n);
    }

    private static double Lum((double R, double G, double B) c) => 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B;

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public void NoonSunsetNightOvercastRainAndAboveTheClouds()
    {
        // noon, 21 Dec in Canberra (sun 78° up, to the north): a blue sky
        var noon = Render("noon", At(Utc(21, 2, 0)), Pose(yaw: 0));
        var noonSky = Band(noon, 0, 20);
        Assert.IsTrue(noonSky.B > noonSky.R + 40, $"noon sky {noonSky}");
        var noonGround = Band(noon, H - 30, H);

        // sunset (sun ~1° up, azimuth ~241°), looking at it: a warm horizon and the sun's glow
        var sunset = Render("sunset", At(Utc(21, 9, 8)), Pose(yaw: 241));
        var horizon = Band(sunset, H / 2 - 18, H / 2 - 4);
        Assert.IsTrue(horizon.R > horizon.B + 30, $"sunset horizon {horizon}");

        // night (sun far below): dark sky, the ground darker than by day yet not black
        var night = Render("night", At(Utc(21, 14, 0)), Pose(yaw: 0));
        var nightSky = Band(night, 0, 20);
        var nightGround = Band(night, H - 30, H);
        Assert.IsTrue(Lum(nightSky) < 25, $"night sky {nightSky}");
        Assert.IsTrue(Lum(nightGround) < Lum(noonGround) * 0.5, $"night ground {nightGround} vs noon {noonGround}");
        Assert.IsTrue(Lum(nightGround) > 12, $"the ground stays visible {nightGround}");

        // overcast at noon (deck 1500 m above home, we are below it): grey, not blue, overhead
        var overcastSettings = At(Utc(21, 2, 0)) with { Weather = WeatherMode.Manual, CloudCover = 100, CloudBase = 1500, VisibilityKm = 15, CloudQuality = CloudQuality.High };
        var overcast = Render("overcast", overcastSettings, Pose(pitch: 30));
        var grey = Band(overcast, 0, 30);
        Assert.IsTrue(Math.Abs(grey.B - grey.R) < 30, $"overcast sky {grey}");

        // broken cloud
        Render("broken-clouds", overcastSettings with { CloudCover = 50, CloudBase = 600 }, Pose(pitch: 10));

        // rain: streaks in front of the camera change the picture
        var rain = Render("rain", overcastSettings with { Precipitation = 90, VisibilityKm = 4 }, Pose(pitch: 30));
        var differing = 0;
        for (var y = 0; y < H; y += 2)
        for (var x = 0; x < W; x += 2)
        {
            var a = Px(rain, x, y);
            var b = Px(overcast, x, y);
            if (Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B) > 12)
                differing++;
        }

        Assert.IsTrue(differing > 100, $"{differing} pixels changed by the rain");
        Render("rain-level", overcastSettings with { Precipitation = 90, VisibilityKm = 4 }, Pose());
        Render("snow", overcastSettings with { Precipitation = 70, Snow = true, VisibilityKm = 3 }, Pose(pitch: 10));

        // above the deck: the sky is blue again and the cloud tops hide the ground
        var above = Render("above-clouds", overcastSettings with { CloudBase = 800 }, Pose(alt: 584 + 800 + 900 + 400, pitch: -20));
        var aboveSky = Band(above, 0, 15);
        Assert.IsTrue(aboveSky.B > aboveSky.R + 30, $"sky above the clouds {aboveSky}");
        var tops = Band(above, H - 40, H);
        Assert.IsTrue(Lum(tops) > Lum(noonGround) + 40, $"white cloud tops {tops} vs ground {noonGround}");

        // inside the cloud: all grey
        var inside = Render("inside-cloud", overcastSettings with { CloudBase = 300 }, Pose(alt: 584 + 300 + 400));
        var top = Band(inside, 0, 20);
        var bottom = Band(inside, H - 20, H);
        Assert.IsTrue(Math.Abs(Lum(top) - Lum(bottom)) < 25, $"inside: top {top}, bottom {bottom}");

        // the chase view at dusk with the plane lit by the low sun
        Render("chase-dusk", At(Utc(21, 9, 20)) with { Weather = WeatherMode.Manual, CloudCover = 35, CloudBase = 900 }, Pose(yaw: 241), SyntheticViewKind.Chase);
    }

    /// <summary>A minimal PNG (8-bit RGB) of BGRA rows.</summary>
    internal static byte[] Png(byte[] bgra, int w, int h)
    {
        var raw = new byte[h * (w * 3 + 1)];
        for (var y = 0; y < h; y++)
        {
            var o = y * (w * 3 + 1);
            raw[o] = 0;
            for (var x = 0; x < w; x++)
            {
                var i = (y * w + x) * 4;
                raw[o + 1 + x * 3] = bgra[i + 2];
                raw[o + 2 + x * 3] = bgra[i + 1];
                raw[o + 3 + x * 3] = bgra[i];
            }
        }

        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BigEndian(ihdr, 0, (uint)w);
        BigEndian(ihdr, 4, (uint)h);
        ihdr[8] = 8;
        ihdr[9] = 2;
        Chunk(ms, "IHDR", ihdr);
        using (var z = new MemoryStream())
        {
            using (var zl = new ZLibStream(z, CompressionLevel.Fastest, leaveOpen: true))
                zl.Write(raw);
            Chunk(ms, "IDAT", z.ToArray());
        }

        Chunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static void BigEndian(byte[] b, int at, uint v)
    {
        b[at] = (byte)(v >> 24);
        b[at + 1] = (byte)(v >> 16);
        b[at + 2] = (byte)(v >> 8);
        b[at + 3] = (byte)v;
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4];
        BigEndian(len, 0, (uint)data.Length);
        s.Write(len);
        var td = new byte[4 + data.Length];
        System.Text.Encoding.ASCII.GetBytes(type, 0, 4, td, 0);
        data.CopyTo(td, 4);
        s.Write(td);
        var crc = new byte[4];
        BigEndian(crc, 0, Crc32(td));
        s.Write(crc);
    }

    private static uint Crc32(byte[] data)
    {
        var c = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            c ^= b;
            for (var k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        }

        return c ^ 0xFFFFFFFFu;
    }
}
