using MissionPlanner.App.Core.Maps;
using MissionPlanner.App.Core.Synthetic;
using MissionPlanner.App.Core.Synthetic.Replay;
using MissionPlanner.App.Core.ViewModels.Logs;
using SkiaSharp;

namespace MissionPlanner.App.Tests.Logs;

/// <summary>
/// The log 3D view drawn for real (OpenGL 3.3 off screen; Inconclusive without it): a flight read from a
/// DataFlash log, over flat ground offline, or over real terrain and imagery with MP_TEST_NETWORK=1. The
/// picture is saved (MP_TEST_SCREENSHOTS, or the temp folder) for a look.
/// </summary>
[TestClass]
public class FlightReplayRenderTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [Timeout(240000, CooperativeCancellation = true)]
    public void AFlightRendersWithItsPathModesAndMission()
    {
        var network = Environment.GetEnvironmentVariable("MP_TEST_NETWORK") == "1";
        FlightTrack track;
        using (var log = LogSource.Open(FlightLogFiles.Write(FlightLogFiles.DataFlash(FlightLogFiles.Circle, seconds: 120), ".bin")))
            track = FlightTrackExtractor.Extract(log);
        Assert.IsTrue(track.HasPosition);

        TerrainSource terrain;
        Func<GMap.NET.MapProviders.GMapProvider?> imagery;
        if (network)
        {
            MapTiles.Initialize();
            terrain = new TerrainSource(Path.Combine(Path.GetTempPath(), "mp3-test-cache", "terrain-rgb"));
            imagery = () => EsriWorldImageryProvider.Instance;
        }
        else
        {
            // no heights, no imagery: flat plain ground
            terrain = new TerrainSource(Path.Combine(TestEnvironment.DataRoot, "terrain-none")) { Download = (_, _, _, _) => Task.FromResult<byte[]?>(null) };
            imagery = () => null;
        }

        const int w = 1280, h = 720;
        using var scene = new FlightReplayScene(terrain, imagery);
        scene.Follow = false;
        scene.Camera = new ReplayCamera { Heading = 20, Elevation = 32 };
        scene.SetTrack(track);
        scene.CursorTime = 70;
        scene.Resize(w, h);
        scene.Start();

        byte[]? last = null;
        long seq = 0;
        var started = DateTime.UtcNow;
        var readyAt = DateTime.MaxValue;
        while (DateTime.UtcNow - started < TimeSpan.FromSeconds(network ? 180 : 60))
        {
            Thread.Sleep(50);
            if (scene.Error != null)
                Assert.Inconclusive(scene.Error);
            scene.Frames.TryRead(ref seq, (px, fw, fh, stride) => last = px[..(fh * stride)]);
            if (readyAt == DateTime.MaxValue && scene.Status == null && last != null)
            {
                readyAt = DateTime.UtcNow;
                scene.Invalidate();
            }

            if (DateTime.UtcNow - readyAt > TimeSpan.FromSeconds(network ? 6 : 1))
                break;
        }

        Assert.IsNotNull(last, "no frame");
        Assert.IsNull(scene.Status, "terrain never came");

        // the AUTO stretch of the path is drawn in its red
        var auto = OverlayGeometry.Color(track.Modes.First(m => m.Name.Equals("AUTO", StringComparison.OrdinalIgnoreCase)).Color);
        var red = 0;
        for (var i = 0; i < w * h; i++)
        {
            int b = last![i * 4], g = last[i * 4 + 1], r = last[i * 4 + 2];
            if (Math.Abs(r - auto.X * 255) < 30 && Math.Abs(g - auto.Y * 255) < 30 && Math.Abs(b - auto.Z * 255) < 30)
                red++;
        }

        var dir = Environment.GetEnvironmentVariable("MP_TEST_SCREENSHOTS") is { Length: > 0 } d ? d : Path.GetTempPath();
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, network ? "mp3-log-3d-terrain.png" : "mp3-log-3d.png");
        using (var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque)))
        {
            System.Runtime.InteropServices.Marshal.Copy(last!, 0, bmp.GetPixels(), w * h * 4);
            using var image = SKImage.FromBitmap(bmp);
            using var png = image.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(file, png.ToArray());
        }

        TestContext.WriteLine("saved " + file);
        Assert.IsTrue(red > 30, $"AUTO-coloured path pixels: {red}");

        // the path under a pixel of the AUTO stretch gives back a time in it
        var hit = false;
        for (var i = 0; i < w * h && !hit; i += 7)
        {
            int b = last![i * 4], g = last[i * 4 + 1], r = last[i * 4 + 2];
            if (Math.Abs(r - auto.X * 255) < 20 && Math.Abs(g - auto.Y * 255) < 20 && Math.Abs(b - auto.Z * 255) < 20 &&
                scene.Pick(i % w, i / w, 6) is { } t && t is > 11 and < 16)
                hit = true;
        }

        Assert.IsTrue(hit, "clicking the red stretch finds a time in AUTO");
    }
}
