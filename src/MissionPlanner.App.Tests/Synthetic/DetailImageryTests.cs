using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using GMap.NET;
using GMap.NET.MapProviders;
using GMap.NET.Projections;
using MissionPlanner.App.Core.Maps;
using MissionPlanner.App.Core.Synthetic;
using SkiaSharp;

namespace MissionPlanner.App.Tests.Synthetic;

/// <summary>
/// The sharp imagery close to the 3D camera: which zoom it takes, when it moves, that it keeps the old
/// picture until the new one is ready and follows the map's provider, and (OpenGL, off screen) that fine
/// ground detail survives at close range. One test renders the reported place in rural NSW before and
/// after, with Bing hybrid as the map; it talks to the internet, so it runs only with MP_TEST_NETWORK=1.
/// </summary>
[TestClass]
public class DetailImageryTests
{
    // the place of the report: rural NSW, Bing and Google have imagery to zoom 19 and deeper
    private const double Lat = -34.904463, Lng = 148.851107;

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public void TheNearPatchIsAboutOneMetreAPixelWhichIsWhyCloseGroundWasBlurry()
    {
        // what textured the ground under the chase camera before: the near patch at its zoom
        var frame = new LocalFrame(Lat, Lng);
        var near = PatchSpec.NearFor(SyntheticScene.DefaultHighres);
        var fit = Drape.Fit(frame, near.Half, near.ImageryZoom, near.MaxImageryTiles);
        Assert.AreEqual(17, fit.Zoom);
        Assert.IsLessThanOrEqualTo(12, Math.Max(fit.TilesX, fit.TilesY));
        var nearMpp = Drape.MetresPerPixel(Lat, fit.Zoom);
        Assert.AreEqual(0.98, nearMpp, 0.02);
        // a larger hi-res preload radius trades zoom for coverage within one texture of at most 16 tiles
        // a side: 8 km gives zoom 14, about 8 m a pixel
        var wide = PatchSpec.NearFor(SyntheticScene.MaxHighres);
        var wideFit = Drape.Fit(frame, wide.Half, wide.ImageryZoom, wide.MaxImageryTiles);
        Assert.AreEqual(14, wideFit.Zoom);
        Assert.IsLessThanOrEqualTo(PatchSpec.MaxNearImageryTiles, Math.Max(wideFit.TilesX, wideFit.TilesY));
        TestContext.WriteLine($"near 1.2 km: z{fit.Zoom} {fit.TilesX}x{fit.TilesY} tiles {nearMpp:0.00} m/px; " +
                              $"near 8 km: z{wideFit.Zoom} {wideFit.TilesX}x{wideFit.TilesY} tiles {Drape.MetresPerPixel(Lat, wideFit.Zoom):0.00} m/px; " +
                              $"far: z{PatchSpec.Far.ImageryZoom} {Drape.MetresPerPixel(Lat, PatchSpec.Far.ImageryZoom):0.0} m/px; " +
                              $"2D map z19: {Drape.MetresPerPixel(Lat, 19):0.00} m/px");
    }

    [TestMethod]
    [DataRow(Lat, 20, 19)]   // Bing / Google (no MaxZoom: 20): the tile budget keeps 19
    [DataRow(Lat, 19, 19)]   // Esri World Imagery
    [DataRow(Lat, 17, 17)]   // a provider that stops at 17
    [DataRow(0.0, 20, 19)]
    [DataRow(60.0, 20, 18)]  // tiles are smaller in metres up north: one level less is the same sharpness
    [DataRow(78.0, 20, 17)]
    public void TheDetailZoomIsTheProvidersDeepestWithinTheTileBudget(double lat, int providerMax, int expected)
    {
        var zoom = DetailImagery.ZoomFor(lat, providerMax);
        Assert.AreEqual(expected, zoom);
        var fit = Drape.Fit(new LocalFrame(lat, 0.0001), DetailImagery.DefaultHalf, zoom, DetailImagery.DefaultMaxTiles);
        Assert.IsLessThanOrEqualTo(DetailImagery.DefaultMaxTiles, Math.Max(fit.TilesX, fit.TilesY));
        if (providerMax >= 19)
            Assert.IsLessThan(0.33, Drape.MetresPerPixel(lat, zoom), "about the 2D map's 0.25 m a pixel");
    }

    [TestMethod]
    public void TheMapsZoomLimitComesFromTheProvider()
    {
        Assert.AreEqual(20, MapZoom.TileMax(GMapProviders.BingHybridMap));
        Assert.AreEqual(19, MapZoom.TileMax(EsriWorldImageryProvider.Instance));
        Assert.AreEqual(19, DetailImagery.ZoomFor(Lat, MapZoom.TileMax(GMapProviders.BingHybridMap)));
    }

    [TestMethod]
    public void ItRecentresOnlyAfterMovingWellAway()
    {
        var frame = new LocalFrame(Lat, Lng);
        var d = new DetailDrape(Image(frame, 19, 2), frame, 300, null);
        Assert.IsFalse(DetailImagery.NeedsRecentre(d, Lat, Lng));
        var (lat100, lng100) = frame.ToGeo(80, 60); // 100 m
        Assert.IsFalse(DetailImagery.NeedsRecentre(d, lat100, lng100));
        var (lat130, lng130) = frame.ToGeo(0, -130);
        Assert.IsTrue(DetailImagery.NeedsRecentre(d, lat130, lng130));
        Assert.IsTrue(DetailImagery.NeedsRecentre(null, Lat, Lng));
    }

    [TestMethod]
    public void ItsTextureCoordinatesAreLinearInMetres()
    {
        var frame = new LocalFrame(Lat, Lng);
        var image = Image(frame, 19, 2);
        var d = new DetailDrape(image, frame, 300, null);
        foreach (var (e, n) in new[] { (0.0, 0.0), (250.0, -40.0), (-290.0, 290.0), (120.0, 200.0) })
        {
            var (lat, lng) = frame.ToGeo(e, n);
            var exact = Drape.Uv(image, lat, lng);
            var linear = d.Uv(e, n);
            // within a tenth of a pixel of 3072
            Assert.AreEqual(exact.U, linear.U, 0.1 / image.Width, $"u at {e},{n}");
            Assert.AreEqual(exact.V, linear.V, 0.1 / image.Height, $"v at {e},{n}");
        }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public void ItKeepsTheOldPictureUntilTheNewOneIsReadyAndFollowsTheProvider()
    {
        var gate = new ManualResetEventSlim(true);
        var requests = new List<(string Provider, int Zoom)>();
        var detail = new DetailImagery
        {
            Fetch = (provider, _, _, zoom, cancel) =>
            {
                gate.Wait(cancel);
                lock (requests)
                    requests.Add((provider.Name, zoom));
                return Task.FromResult<byte[]?>(TilePng(40, 120, 40));
            },
        };
        var bing = GMapProviders.BingHybridMap;
        var t = 0.0;

        Settle(detail, bing, Lat, Lng, ref t);
        var first = detail.Current;
        Assert.IsNotNull(first);
        Assert.AreEqual(19, first.Image.Zoom);
        Assert.IsTrue(first.Image.Complete);
        Assert.AreSame(bing, first.Provider);
        Assert.IsTrue(requests.All(r => r.Provider == bing.Name && r.Zoom == 19));

        // 100 m: still inside the hysteresis, nothing is fetched
        var frame = new LocalFrame(Lat, Lng);
        var (lat1, lng1) = frame.ToGeo(100, 0);
        Assert.IsFalse(detail.Update(bing, lat1, lng1, t += 0.1, CancellationToken.None));
        Assert.IsFalse(detail.Busy);

        // 150 m: a new one is built; the old one is shown meanwhile
        gate.Reset();
        var (lat2, lng2) = frame.ToGeo(150, 0);
        Assert.IsFalse(detail.Update(bing, lat2, lng2, t += 0.1, CancellationToken.None));
        Assert.IsTrue(detail.Busy);
        Assert.AreSame(first, detail.Current);
        gate.Set();
        Settle(detail, bing, lat2, lng2, ref t);
        Assert.AreNotSame(first, detail.Current);
        Assert.AreEqual(lat2, detail.Current!.Frame.Lat, 1e-9);

        // the user picks another map: the detail is redone with it
        var esri = EsriWorldImageryProvider.Instance;
        Settle(detail, esri, lat2, lng2, ref t);
        Assert.AreSame(esri, detail.Current!.Provider);
        Assert.AreEqual(19, detail.Current.Image.Zoom);

        // no imagery: none drawn
        Assert.IsTrue(detail.Update(null, lat2, lng2, t += 0.1, CancellationToken.None));
        Assert.IsNull(detail.Current);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public void WhereTheProviderHasNoDeepTilesItStepsUp()
    {
        var detail = new DetailImagery
        {
            Fetch = (_, _, _, zoom, _) => Task.FromResult(zoom >= 19 ? null : TilePng(90, 90, 90)),
        };
        var t = 0.0;
        var clock = Stopwatch.StartNew();
        while (detail.Current?.Image.Zoom != 18 && clock.Elapsed < TimeSpan.FromSeconds(30))
        {
            detail.Update(GMapProviders.BingSatelliteMap, Lat, Lng, t += 1, CancellationToken.None);
            Thread.Sleep(20);
        }

        Assert.AreEqual(18, detail.Current?.Image.Zoom);
        Assert.IsTrue(detail.Current!.Image.Complete);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public void ArcGisNoDataPicturesAreNotImagery()
    {
        // ArcGIS has this place to zoom 18; deeper it answers every tile with one "Map data not yet
        // available" picture (HTTP 200), which used to be draped over the ground
        var notice = NoticePng();
        var n = 0;
        var detail = new DetailImagery
        {
            Fetch = (_, x, y, zoom, _) => Task.FromResult<byte[]?>(zoom >= 19 ? notice : TilePng((byte)(x % 200), (byte)(y % 200), (byte)(Interlocked.Increment(ref n) % 200))),
        };
        var esri = EsriWorldImageryProvider.Instance;
        var t = 0.0;
        var clock = Stopwatch.StartNew();
        while (detail.Current?.Image.Zoom != 18 && clock.Elapsed < TimeSpan.FromSeconds(30))
        {
            detail.Update(esri, -35.923706, 150.080511, t += 1, CancellationToken.None);
            Thread.Sleep(20);
        }

        Assert.AreEqual(18, detail.Current?.Image.Zoom, "it steps up to the deepest zoom with real imagery");
        Assert.IsTrue(detail.Current!.Image.Complete);
    }

    // ArcGIS World Imagery's "Map data not yet available" tile, as served for any tile it lacks
    private static readonly byte[] ArcGisNoData = Convert.FromBase64String(
        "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");

    [TestMethod]
    public void ALargerHiResRadiusNeverBlursTheGroundByTheVehicle()
    {
        // the report: hi-res preload at its maximum made the ground near the vehicle coarse, because the
        // one near texture was stretched over the whole radius. The near patch now stops where its zoom
        // holds, and a ring with its own texture covers the rest.
        var frame = new LocalFrame(Lat, Lng);
        var sharpest = Drape.Fit(frame, PatchSpec.Near.Half, PatchSpec.Near.ImageryZoom, PatchSpec.Near.MaxImageryTiles).Zoom;
        var midZoom = int.MaxValue;
        foreach (var radius in new[] { SyntheticScene.MinHighres, SyntheticScene.DefaultHighres, 1600, 2400, 4000, 6000, SyntheticScene.MaxHighres })
        {
            var near = PatchSpec.NearFor(Math.Min(radius, PatchSpec.MaxNearHalf));
            Assert.AreEqual(sharpest, Drape.Fit(frame, near.Half, near.ImageryZoom, near.MaxImageryTiles).Zoom, $"near patch at {radius} m");
            if (radius <= PatchSpec.MaxNearHalf)
                continue;
            var mid = PatchSpec.MidFor(radius);
            Assert.AreEqual(radius, mid.Half);
            var fit = Drape.Fit(frame, mid.Half, mid.ImageryZoom, mid.MaxImageryTiles);
            Assert.IsLessThanOrEqualTo(PatchSpec.MaxMidImageryTiles, Math.Max(fit.TilesX, fit.TilesY));
            Assert.IsGreaterThan(PatchSpec.Far.ImageryZoom, fit.Zoom, $"the ring at {radius} m is sharper than the landscape");
            Assert.IsLessThanOrEqualTo(midZoom, fit.Zoom);
            midZoom = fit.Zoom;
            Assert.IsTrue(mid.DemZoom >= PatchSpec.Far.DemZoom && mid.DemZoom <= PatchSpec.Near.DemZoom);
            TestContext.WriteLine($"{radius} m: ring z{fit.Zoom} {fit.TilesX}x{fit.TilesY}, dem z{mid.DemZoom}");
        }
    }

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public void AViewWhereNothingMovesIsNotDrawnSixtyTimesASecond()
    {
        // the report: a lot of CPU with the 3D view open and nothing happening. Every view was drawn and
        // read back on every tick whether or not anything had changed.
        var scene = new SyntheticScene(new TerrainSource(Path.Combine(Path.GetTempPath(), "mp3-test-idle-" + Guid.NewGuid().ToString("N")))) { Imagery = () => null };
        var pose = new VehiclePose(Lat, Lng, 230, 0, 0, 60, 0, 0, 0, true, true, VehicleShape.Multirotor, GroundGuessMsl: 200);
        using var view = scene.Acquire(SyntheticViewKind.Chase);
        view.Width = 320;
        view.Height = 180;
        view.OrbitHeading = 60;
        view.OrbitElevation = 25;
        view.Distance = 60;

        long Frames(TimeSpan time, Func<int, VehiclePose> at)
        {
            var from = view.Frames.Sequence;
            var clock = Stopwatch.StartNew();
            for (var i = 0; clock.Elapsed < time; i++)
            {
                scene.UpdatePose(at(i));
                Thread.Sleep(20);
                if (scene.Error != null)
                    Assert.Inconclusive(scene.Error);
            }

            return view.Frames.Sequence - from;
        }

        Frames(TimeSpan.FromSeconds(4), _ => pose); // the ground and the first frames
        if (view.Frames.Sequence == 0)
            Assert.Inconclusive("the 3D view drew nothing here");
        var idle = Frames(TimeSpan.FromSeconds(3), _ => pose);
        var moving = Frames(TimeSpan.FromSeconds(3), i => pose with { Yaw = 60 + i * 0.5 });
        TestContext.WriteLine($"3 s still: {idle} frames; 3 s turning: {moving} frames");
        Assert.IsLessThan(30, idle, "a still picture is refreshed about once a second, not drawn every tick");
        Assert.IsGreaterThan(60, moving, "and drawn at full rate again as soon as something moves");
    }

    [TestMethod]
    public void TheArcGisNoDataTileCountsAsNoTile()
    {
        var esri = EsriWorldImageryProvider.Instance;
        Assert.IsTrue(MapTiles.IsNoDataPicture(esri, ArcGisNoData), "also when it comes from the tile cache");
        Assert.IsFalse(MapTiles.IsNoDataPicture(esri, TilePng(40, 120, 40)));
        Assert.IsFalse(MapTiles.IsNoDataPicture(GMapProviders.BingSatelliteMap, ArcGisNoData), "only ArcGIS sends it");

        // asked this way the server answers "not found" instead of sending the picture
        StringAssert.Contains(esri.GetType().GetField("UrlFormat", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .GetRawConstantValue() as string, "blankTile=false");
    }

    // a tile with writing on it, as the provider's notice has
    private static byte[] NoticePng()
    {
        using var bmp = new SKBitmap(256, 256);
        bmp.Erase(new SKColor(204, 204, 204));
        using (var canvas = new SKCanvas(bmp))
        using (var ink = new SKPaint { Color = new SKColor(120, 120, 120) })
            canvas.DrawRect(40, 110, 176, 12, ink);
        using var image = SKImage.FromBitmap(bmp);
        return image.Encode(SKEncodedImageFormat.Png, 100).ToArray();
    }

    [TestMethod]
    public void HybridLayersAreStackedNotJustTheLabels()
    {
        var ground = new byte[] { 10, 200, 30, 255, 10, 200, 30, 255 };
        var labels = new byte[] { 0, 0, 0, 0, 255, 255, 255, 255 };
        Drape.Over(ground, labels);
        CollectionAssert.AreEqual(new byte[] { 10, 200, 30, 255, 255, 255, 255, 255 }, ground);
        Assert.HasCount(2, GMapProviders.GoogleHybridMap.Overlays, "satellite + labels: the drape must draw both");
    }

    /// <summary>
    /// A checkerboard of 0.5 m squares (2 pixels at zoom 19) seen from the chase camera 40 m away: with
    /// the detail drape it keeps its contrast; with only the near patch's 1 m pixels it is grey.
    /// </summary>
    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public void FineGroundDetailSurvivesAtCloseRange()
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

        const int w = 640, h = 360;
        using var context = gl;
        using var renderer = new SceneRenderer(gl.Gl);
        using var target = new OffscreenTarget(gl.Gl, w, h);
        TestContext.WriteLine($"GL_MAX_TEXTURE_SIZE {renderer.MaxTextureSize}, anisotropy {renderer.Anisotropy}");
        Assert.IsGreaterThanOrEqualTo(4096, renderer.MaxTextureSize, "a 12-tile drape (3072 px) fits");

        var frame = new LocalFrame(Lat, Lng);
        var spec = PatchSpec.NearFor(SyntheticScene.DefaultHighres);
        var nearImage = Image(frame, 17, 0); // the checkerboard as zoom 17 sees it: grey
        var near = renderer.Upload(TerrainPatch.Build(frame, spec, Enumerable.Repeat(100f, spec.GridSize * spec.GridSize).ToArray(), nearImage, 100));
        var gd = renderer.Upload(new DetailDrape(Image(frame, 19, 2), frame, 300, null));
        try
        {
            var before = Render(null);
            var after = Render((gd, Vector3.Zero));
            Directory.CreateDirectory(AtmosphereRenderTests.OutputDir);
            File.WriteAllBytes(Path.Combine(AtmosphereRenderTests.OutputDir, "detail-checker-before.png"), AtmosphereRenderTests.Png(before, w, h));
            File.WriteAllBytes(Path.Combine(AtmosphereRenderTests.OutputDir, "detail-checker-after.png"), AtmosphereRenderTests.Png(after, w, h));

            var c0 = Contrast(before, w, h);
            var c1 = Contrast(after, w, h);
            TestContext.WriteLine($"ground contrast around the target: near patch only {c0:0.0}, with detail {c1:0.0} (0-255 luminance sd)");
            Assert.IsGreaterThan(40, c1, "the 0.5 m checkerboard is visible close up");
            Assert.IsGreaterThan(c0 * 4, c1);

            // a recentred detail drape moves with its frame: offset it 1 km away and the target goes grey again
            var away = Render((gd, new Vector3(1000, 0, 0)));
            Assert.IsLessThan(c1 / 4, Contrast(away, w, h));
        }
        finally
        {
            renderer.Free(gd);
            renderer.Free(near);
        }

        byte[] Render((SceneRenderer.GpuDetail, Vector3)? detail)
        {
            for (var i = 0; i < 2; i++)
            {
                target.Bind();
                renderer.Draw(setup0(), [(near, Vector3.Zero)], w, h, default, null, detail);
                target.Read();
            }

            return (byte[])target.Pixels.Clone();
        }

        SceneRenderer.FrameSetup setup0()
        {
            var vehicle = new Vector3(0, 130, 0);
            var eye = SceneCamera.ChasePosition(vehicle, 30, 18, 40);
            return new SceneRenderer.FrameSetup(Matrix4x4.CreateLookAt(eye, vehicle with { Y = 100 }, Vector3.UnitY),
                SceneCamera.Projection(60 * MathF.PI / 180, (float)w / h, 0.3f, 24000), eye, 9000, null, Matrix4x4.Identity);
        }
    }

    /// <summary>Luminance spread over the middle of the picture (where the camera looks at the ground).</summary>
    private static double Contrast(byte[] bgra, int w, int h)
    {
        var values = new List<double>();
        for (var y = h / 2 - 40; y < h / 2 + 40; y++)
        {
            for (var x = w / 2 - 60; x < w / 2 + 60; x++)
            {
                var i = (y * w + x) * 4;
                values.Add(0.114 * bgra[i] + 0.587 * bgra[i + 1] + 0.299 * bgra[i + 2]);
            }
        }

        var mean = values.Average();
        return Math.Sqrt(values.Sum(v => (v - mean) * (v - mean)) / values.Count);
    }

    /// <summary>
    /// The real place before and after, through the scene as the app drives it: the chase camera 60 m
    /// behind a copter 30 m up, Bing hybrid as the map. Saves both pictures and reports which imagery
    /// textured the ground.
    /// </summary>
    [TestMethod]
    [TestCategory("Network")]
    [Timeout(400000, CooperativeCancellation = true)]
    public async Task TheReportedPlaceIsSharpCloseUp()
    {
        if (Environment.GetEnvironmentVariable("MP_TEST_NETWORK") != "1")
            Assert.Inconclusive("set MP_TEST_NETWORK=1 to fetch terrain and imagery");

        MapTiles.Initialize();
        var cache = Path.Combine(Path.GetTempPath(), "mp3-test-cache");
        var terrain = new TerrainSource(Path.Combine(cache, "terrain-rgb"));
        var grid = await terrain.GridAsync(new LocalFrame(Lat, Lng), 5, 2, PatchSpec.Near.DemZoom, CancellationToken.None);
        var ground = grid.Where(float.IsFinite).DefaultIfEmpty(130).Average();
        TestContext.WriteLine($"ground {ground:0} m");
        var dir = Environment.GetEnvironmentVariable("MP_TEST_SCREENSHOTS") is { Length: > 0 } d ? d : AtmosphereRenderTests.OutputDir;
        Directory.CreateDirectory(dir);

        var sharpness = new double[2];
        foreach (var sharp in new[] { false, true })
        {
            var scene = new SyntheticScene(terrain) { Imagery = () => GMapProviders.BingHybridMap, SharpDetail = sharp };
            var pose = new VehiclePose(Lat, Lng, ground + 30, 0, 0, 60, 0, 0, 0, true, true, VehicleShape.Multirotor, GroundGuessMsl: ground);
            const int w = 1280, h = 720;
            byte[]? last = null;
            using (var view = scene.Acquire(SyntheticViewKind.Chase))
            {
                view.Width = w;
                view.Height = h;
                view.OrbitHeading = 60;
                view.OrbitElevation = 25;
                view.Distance = 60;
                long seq = 0;
                var clock = Stopwatch.StartNew();
                var settledAt = TimeSpan.MaxValue;
                while (clock.Elapsed < TimeSpan.FromSeconds(180))
                {
                    scene.UpdatePose(pose);
                    Thread.Sleep(50);
                    if (scene.Error != null)
                        Assert.Inconclusive(scene.Error);
                    view.Frames.TryRead(ref seq, (px, fw, fh, stride) => last = px[..(fh * stride)]);
                    var (nearPatch, farPatch, detail) = scene.Shown;
                    var ready = nearPatch is { ImageryComplete: true } && farPatch != null && (!sharp || detail is { Image.Complete: true });
                    if (ready && settledAt == TimeSpan.MaxValue)
                        settledAt = clock.Elapsed;
                    if (clock.Elapsed - settledAt > TimeSpan.FromSeconds(2))
                        break;
                }

                var shown = scene.Shown;
                TestContext.WriteLine($"{(sharp ? "after" : "before")}: provider {shown.Near?.Provider?.Name}; " +
                                      $"near z{shown.Near?.Drape?.Zoom} {shown.Near?.Drape?.TilesX}x{shown.Near?.Drape?.TilesY} complete {shown.Near?.ImageryComplete}; " +
                                      $"far z{shown.Far?.Drape?.Zoom}; detail z{shown.Detail?.Image.Zoom} " +
                                      $"{shown.Detail?.Image.TilesX}x{shown.Detail?.Image.TilesY} complete {shown.Detail?.Image.Complete}; fps {scene.RenderFps:0}");
                Assert.IsNotNull(shown.Near, "near terrain");
                Assert.AreSame(GMapProviders.BingHybridMap, shown.Near.Provider, "the map's provider drapes the ground");
                if (sharp)
                {
                    Assert.IsNotNull(shown.Detail);
                    Assert.AreEqual(19, shown.Detail.Image.Zoom);
                }
            }

            Assert.IsNotNull(last, "no frame");
            var file = Path.Combine(dir, $"mp3-detail-nsw-{(sharp ? "after" : "before")}.png");
            File.WriteAllBytes(file, AtmosphereRenderTests.Png(last, w, h));
            TestContext.WriteLine("saved " + file);
            sharpness[sharp ? 1 : 0] = Sharpness(last, w, h);
            // the scene's thread ends with its last view
            await Task.Delay(300);
        }

        TestContext.WriteLine($"ground sharpness around the vehicle (mean |gradient|): before {sharpness[0]:0.00}, after {sharpness[1]:0.00}");
        Assert.IsGreaterThan(sharpness[0] * 1.15, sharpness[1], "the ground near the vehicle is sharper");
    }

    /// <summary>Mean absolute luminance step between neighbouring pixels in the lower middle (the ground near the vehicle).</summary>
    private static double Sharpness(byte[] bgra, int w, int h)
    {
        double L(int x, int y) => 0.114 * bgra[(y * w + x) * 4] + 0.587 * bgra[(y * w + x) * 4 + 1] + 0.299 * bgra[(y * w + x) * 4 + 2];
        var sum = 0.0;
        var n = 0;
        for (var y = h / 2; y < h * 7 / 8; y++)
        {
            for (var x = w / 4; x < w * 3 / 4; x++)
            {
                sum += Math.Abs(L(x + 1, y) - L(x, y)) + Math.Abs(L(x, y + 1) - L(x, y));
                n++;
            }
        }

        return sum / n;
    }

    /// <summary>
    /// The live scene drapes with the map's provider and follows a switch of it without the vehicle
    /// moving: near, far and detail imagery all come from the new provider, the old shown meanwhile.
    /// </summary>
    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public void TheSceneFollowsTheMapsProvider()
    {
        MapTiles.Initialize();
        var a = new SolidProvider("Detail test A", 200, 30, 30);
        var b = new SolidProvider("Detail test B", 30, 30, 200);
        var current = (GMapProvider)a;
        var terrain = new TerrainSource(Path.Combine(TestEnvironment.DataRoot, "detail-terrain"))
        {
            Download = (_, _, _, _) => Task.FromResult<byte[]?>(null),
        };
        var scene = new SyntheticScene(terrain) { Imagery = () => Volatile.Read(ref current) };
        using var view = scene.Acquire(SyntheticViewKind.Chase);
        view.Width = 160;
        view.Height = 120;
        var pose = new VehiclePose(Lat, Lng, 300, 0, 0, 0, 0, 0, 0, true, true, VehicleShape.Multirotor, GroundGuessMsl: 270);
        var clock = Stopwatch.StartNew();

        Wait(a);
        Assert.IsGreaterThan(0, a.Zooms.Count(z => z == 19), "the detail asked the provider for zoom 19");
        Volatile.Write(ref current, b);
        Wait(b);
        var shown = scene.Shown;
        Assert.AreSame(b, shown.Near!.Provider);
        Assert.AreSame(b, shown.Far!.Provider);
        Assert.AreSame(b, shown.Detail!.Provider);
        // none of A's picture was carried into B's drapes
        Assert.AreEqual(200, shown.Near.Drape!.Rgba[2], 1, "blue");
        Assert.AreEqual(30, shown.Near.Drape.Rgba[0], 1, "red");

        void Wait(GMapProvider p)
        {
            while (clock.Elapsed < TimeSpan.FromSeconds(50))
            {
                scene.UpdatePose(pose);
                Thread.Sleep(40);
                if (scene.Error != null)
                    Assert.Inconclusive(scene.Error);
                var s = scene.Shown;
                if (ReferenceEquals(s.Near?.Provider, p) && ReferenceEquals(s.Far?.Provider, p) && ReferenceEquals(s.Detail?.Provider, p))
                    return;
            }

            Assert.Fail($"the scene did not drape with {p.Name}");
        }
    }

    private sealed class SolidProvider : GMapProvider
    {
        private readonly Guid _id = Guid.NewGuid();
        private readonly string _name;
        private readonly byte[] _png;

        public SolidProvider(string name, byte r, byte g, byte b)
        {
            _name = name;
            _png = TilePng(r, g, b);
            BypassCache = true;
            MaxZoom = null;
        }

        public ConcurrentBag<int> Zooms { get; } = new();
        public override Guid Id => _id;
        public override string Name => _name;
        public override PureProjection Projection => MercatorProjection.Instance;
        public override GMapProvider[] Overlays => [this];

        public override PureImage GetTileImage(GPoint pos, int zoom)
        {
            Zooms.Add(zoom);
            return TileImageProxy.FromArray(_png);
        }
    }

    private static void Settle(DetailImagery detail, GMapProvider provider, double lat, double lng, ref double t)
    {
        var clock = Stopwatch.StartNew();
        detail.Update(provider, lat, lng, t += 0.1, CancellationToken.None);
        while ((detail.Busy || detail.Current == null || !ReferenceEquals(detail.Current.Provider, provider)) && clock.Elapsed < TimeSpan.FromSeconds(30))
        {
            Thread.Sleep(10);
            detail.Update(provider, lat, lng, t += 0.1, CancellationToken.None);
        }
    }

    /// <summary>
    /// A drape over ±300 m (zoom 19) or ±1.2 km (17) whose picture is a checkerboard of
    /// <paramref name="cell"/>-pixel squares (0: the flat grey a checkerboard too fine for the zoom becomes).
    /// </summary>
    private static DrapeImage Image(LocalFrame frame, int zoom, int cell)
    {
        var half = zoom >= 19 ? DetailImagery.DefaultHalf : 1200;
        var (z, x0, y0, nx, ny) = Drape.Fit(frame, half, zoom, 12);
        var (w, h) = (nx * 256, ny * 256);
        var rgba = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var v = cell == 0 ? (byte)128 : ((x / cell + y / cell) % 2 == 0 ? (byte)230 : (byte)25);
                var i = (y * w + x) * 4;
                rgba[i] = rgba[i + 1] = rgba[i + 2] = v;
                rgba[i + 3] = 255;
            }
        }

        return new DrapeImage(rgba, w, h, z, x0, y0, nx, ny);
    }

    private static byte[] TilePng(byte r, byte g, byte b)
    {
        using var bmp = new SKBitmap(256, 256);
        bmp.Erase(new SKColor(r, g, b));
        using var image = SKImage.FromBitmap(bmp);
        return image.Encode(SKEncodedImageFormat.Png, 100).ToArray();
    }
}
