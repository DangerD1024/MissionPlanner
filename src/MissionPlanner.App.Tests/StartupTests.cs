using MissionPlanner.App.Core;
using MissionPlanner.App.Core.Video;
using MissionPlanner.App.Core.ViewModels.Video;
using MissionPlanner.Utilities;

namespace MissionPlanner.App.Tests;

/// <summary>The first start of an installed build: its detection, the startup window's progress, the video note.</summary>
[TestClass]
public class StartupTests
{
    [TestMethod]
    public void StampNamesTheVersionAndTheExecutablesTime()
    {
        var written = new DateTime(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);
        Assert.AreEqual("3.0.10b|" + written.Ticks, FirstStart.Stamp("3.0.10b", written));
        // the same moment in local time gives the same stamp
        Assert.AreEqual(FirstStart.Stamp("3.0.10b", written), FirstStart.Stamp("3.0.10b", written.ToLocalTime()));
    }

    [TestMethod]
    public void FirstStartUntilThisBuildHasStarted()
    {
        var build = FirstStart.Stamp("3.0.10b", new DateTime(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc));
        Assert.IsTrue(FirstStart.IsFirstStart(null, build), "new install, no settings");
        Assert.IsTrue(FirstStart.IsFirstStart("", build));
        Assert.IsTrue(FirstStart.IsFirstStart(FirstStart.Stamp("3.0.9b", new DateTime(2026, 11, 29, 0, 0, 0, DateTimeKind.Utc)), build), "updated");
        Assert.IsTrue(FirstStart.IsFirstStart(FirstStart.Stamp("3.0.10b", new DateTime(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc)), build),
            "same version, other files (reinstalled, rebuilt)");
        Assert.IsFalse(FirstStart.IsFirstStart(build, build), "started before");
    }

    [TestMethod]
    public void MarkStartedEndsTheFirstStart()
    {
        var saved = Settings.Instance[FirstStart.SettingKey];
        try
        {
            Settings.Instance[FirstStart.SettingKey] = "";
            Assert.IsTrue(FirstStart.IsFirstStartOfThisBuild());
            FirstStart.MarkStarted();
            Assert.AreEqual(FirstStart.CurrentStamp(), Settings.Instance[FirstStart.SettingKey]);
            Assert.IsFalse(FirstStart.IsFirstStartOfThisBuild());
            StringAssert.StartsWith(FirstStart.CurrentStamp(), AppVersion.Display + "|");
        }
        finally
        {
            Settings.Instance[FirstStart.SettingKey] = saved ?? "";
        }
    }

    [TestMethod]
    public void ProgressStandsAtTheWeightOfTheStepsDone()
    {
        var p = new StartupProgress([("one", 1), ("two", 3), ("three", 4)]);
        Assert.AreEqual(0, p.Step);
        Assert.AreEqual("one", p.Text);
        Assert.AreEqual(0, p.Percent);

        var changes = 0;
        p.Changed += (_, _) => changes++;
        p.Next();
        Assert.AreEqual("two", p.Text);
        Assert.AreEqual(12.5, p.Percent, 1e-9);
        p.Next();
        Assert.AreEqual("three", p.Text);
        Assert.AreEqual(50, p.Percent, 1e-9);
        p.Next(); // past the end: stays on the last step
        Assert.AreEqual(2, p.Step);
        Assert.AreEqual(50, p.Percent, 1e-9);
        p.Complete();
        Assert.AreEqual(100, p.Percent);
        Assert.AreEqual(4, changes);

        p.Begin(-3);
        Assert.AreEqual(0, p.Step);
        Assert.AreEqual(0, p.Percent);
        Assert.ThrowsExactly<ArgumentException>(() => new StartupProgress([]));
    }

    [TestMethod]
    public void DesktopStepsRiseToTheFull()
    {
        var p = StartupProgress.Desktop();
        var last = -1.0;
        for (var i = 0; i < p.StepCount; i++)
        {
            p.Begin(i);
            Assert.IsTrue(p.Percent > last, $"step {i} moves the bar");
            Assert.IsFalse(string.IsNullOrWhiteSpace(p.Text));
            last = p.Percent;
        }

        Assert.IsTrue(last < 100);
        p.Complete();
        Assert.AreEqual(100, p.Percent);
    }

    [TestMethod]
    public void RegistryBuildIsDueOnlyForABundledGStreamerWithoutItsRegistry()
    {
        Assert.IsTrue(GstNative.RegistryBuildDueFor(bundled: true, registryExists: false, loaded: false));
        Assert.IsFalse(GstNative.RegistryBuildDueFor(bundled: true, registryExists: true, loaded: false), "built by an earlier start");
        Assert.IsFalse(GstNative.RegistryBuildDueFor(bundled: true, registryExists: false, loaded: true), "loaded in this run already");
        Assert.IsFalse(GstNative.RegistryBuildDueFor(bundled: false, registryExists: false, loaded: false), "system GStreamer keeps its own");
    }

    [TestMethod]
    public void VideoStatusSaysWhenThePluginScanHoldsItUp()
    {
        Assert.AreEqual("Preparing video components (first start only)…",
            VideoLayout.StatusText(VideoStreamState.Connecting, null, preparing: true));
        Assert.AreEqual("Connecting video…", VideoLayout.StatusText(VideoStreamState.Connecting, null, preparing: false));
        // once it plays (or fails) the scan is over as far as the status line is concerned
        Assert.AreEqual("", VideoLayout.StatusText(VideoStreamState.Playing, null, preparing: true));
        Assert.AreEqual("Video error: x", VideoLayout.StatusText(VideoStreamState.Failed, "x", preparing: true));
    }
}
