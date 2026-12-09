using MissionPlanner.App.Core.ViewModels.SetupScreens;
using MissionPlanner.App.Core.ViewModels.SetupScreens.Hardware;
using MissionPlanner.App.Tests.ConfigScreens;

namespace MissionPlanner.App.Tests.SetupScreens;

/// <summary>SETUP > Servo Output: the trim slider under each output's min / trim / max boxes.</summary>
[TestClass]
public class ServoTrimSliderTests
{
    private static (ServoOutputViewModel Page, FakeParamSource Source) Page()
    {
        var src = new FakeParamSource();
        foreach (var (n, min, trim, max) in new[] { (1, 1100, 1500, 1900), (2, 1000, 1520, 2000) })
        {
            src.Values[$"SERVO{n}_FUNCTION"] = 0;
            src.Values[$"SERVO{n}_REVERSED"] = 0;
            src.Values[$"SERVO{n}_MIN"] = min;
            src.Values[$"SERVO{n}_TRIM"] = trim;
            src.Values[$"SERVO{n}_MAX"] = max;
            src.Integers.UnionWith([$"SERVO{n}_MIN", $"SERVO{n}_TRIM", $"SERVO{n}_MAX"]);
        }

        var (services, _, _) = ParamTestSupport.CreateServices();
        var page = new ServoOutputViewModel(services, src);
        page.OnShown();
        return (page, src);
    }

    [TestMethod]
    public void EachOutputHasASliderBetweenItsMinAndMax()
    {
        var (page, src) = Page();
        Assert.AreEqual(2, page.Rows.Count);
        var s1 = page.Rows[0].TrimSlider!;
        Assert.AreEqual(1100.0, s1.Minimum);
        Assert.AreEqual(1900.0, s1.Maximum);
        Assert.AreEqual(1500.0, s1.Value);
        Assert.IsTrue(s1.IsEnabled);
        var s2 = page.Rows[1].TrimSlider!;
        Assert.AreEqual(1000.0, s2.Minimum);
        Assert.AreEqual(2000.0, s2.Maximum);
        Assert.AreEqual(1520.0, s2.Value);
        Assert.IsEmpty(src.Writes, "showing the page writes nothing");
    }

    [TestMethod]
    public void TheArrowsAndTheSliderShowTheSameTrim()
    {
        var (page, _) = Page();
        var row = page.Rows[0];
        var changed = new List<string?>();
        row.TrimSlider!.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        // the box's up arrow
        row.Trim!.NumberValue = 1501;
        Assert.AreEqual(1501.0, row.TrimSlider.Value);
        CollectionAssert.Contains(changed, nameof(ServoTrimSlider.Value));

        // the slider
        row.TrimSlider.Value = 1620.4;
        Assert.AreEqual(1620m, row.Trim.NumberValue, "whole microseconds");

        // a new minimum or maximum moves the slider's ends
        row.Min!.NumberValue = 1200;
        Assert.AreEqual(1200.0, row.TrimSlider.Minimum);
        row.Max!.NumberValue = 1800;
        Assert.AreEqual(1800.0, row.TrimSlider.Maximum);
    }

    [TestMethod]
    public async Task LettingGoWritesTheTrimOnce()
    {
        var (page, src) = Page();
        var slider = page.Rows[0].TrimSlider!;

        await slider.CommitAsync(1650);
        CollectionAssert.AreEqual(new[] { ("SERVO1_TRIM", 1650.0) }, src.Writes);
        Assert.AreEqual(1650.0, src.Values["SERVO1_TRIM"]);
        Assert.AreEqual(1650.0, slider.Value);

        // past the ends: held to SERVOn_MIN / SERVOn_MAX
        await slider.CommitAsync(2400);
        Assert.AreEqual(1900.0, src.Values["SERVO1_TRIM"]);
        await slider.CommitAsync(300);
        Assert.AreEqual(1100.0, src.Values["SERVO1_TRIM"]);
        Assert.AreEqual(3, src.Writes.Count);
    }

    [TestMethod]
    public async Task DraggingWritesOnlyWhenItRests()
    {
        var (page, src) = Page();
        var slider = page.Rows[1].TrimSlider!;

        foreach (var v in new[] { 1530.0, 1560, 1590, 1610 })
            slider.Value = v;
        Assert.IsEmpty(src.Writes, "not on every step");

        for (var i = 0; i < 150 && src.Writes.Count == 0; i++)
            await Task.Delay(20);
        await Task.Delay(100);
        CollectionAssert.AreEqual(new[] { ("SERVO2_TRIM", 1610.0) }, src.Writes);
    }

    [TestMethod]
    public async Task DraggingShowsTheNumberAtOnceAndTheAutopilotFollows()
    {
        var (page, src) = Page();
        var row = page.Rows[0];
        var slider = row.TrimSlider!;

        // the hand keeps moving for longer than the pause a typed number waits for
        var shown = new List<decimal?>();
        for (var v = 1510; v <= 1700; v += 10)
        {
            slider.Drag(v);
            shown.Add(row.Trim!.NumberValue);
            await Task.Delay(15);
        }

        Assert.AreEqual(1510m, shown[0], "the trim box follows the slider, not the mouse button");
        Assert.AreEqual(1700m, shown[^1]);
        Assert.IsTrue(src.Writes.Count >= 2, $"written while still dragging, got {src.Writes.Count}");
        Assert.IsTrue(src.Writes.Count < shown.Count, "one write at a time: steps passed over meanwhile are skipped");
        Assert.IsTrue(src.Writes.All(w => w.Item1 == "SERVO1_TRIM"));

        await slider.CommitAsync(1700);
        for (var i = 0; i < 100 && src.Values["SERVO1_TRIM"] != 1700; i++)
            await Task.Delay(10);
        Assert.AreEqual(1700.0, src.Values["SERVO1_TRIM"], "letting go leaves the last value on the autopilot");
    }

    [TestMethod]
    public void TheSlidersAreHiddenUntilAskedForAndThatIsRemembered()
    {
        var settings = MissionPlanner.Utilities.Settings.Instance;
        var before = settings[ServoOutputViewModel.TrimSlidersKey];
        try
        {
            settings.Remove(ServoOutputViewModel.TrimSlidersKey);
            var (page, _) = Page();
            Assert.IsFalse(page.ShowTrimSliders, "hidden by default");

            page.ShowTrimSliders = true;
            Assert.IsTrue(Page().Page.ShowTrimSliders, "shown again the next time the page is made");
        }
        finally
        {
            if (before == null)
                settings.Remove(ServoOutputViewModel.TrimSlidersKey);
            else
                settings[ServoOutputViewModel.TrimSlidersKey] = before;
        }
    }

    [TestMethod]
    public void ATrimOutsideTheRangeStaysVisible()
    {
        var src = new FakeParamSource();
        src.Values["SERVO3_TRIM"] = 2100;
        src.Values["SERVO3_MIN"] = 1100;
        src.Values["SERVO3_MAX"] = 1900;
        var spec = new ParamFieldSpec { Kind = ParamEditorKind.Number };
        var slider = new ServoTrimSlider(new ParamField(src, "SERVO3_TRIM", spec), new ParamField(src, "SERVO3_MIN", spec),
            new ParamField(src, "SERVO3_MAX", spec));
        Assert.AreEqual(2100.0, slider.Value);
        Assert.AreEqual(2100.0, slider.Maximum, "the slider widens rather than move the trim by itself");
        Assert.AreEqual(1100.0, slider.Minimum);

        // no SERVOn_MIN / SERVOn_MAX: Mission Planner's PWM range
        var alone = new ServoTrimSlider(new ParamField(src, "SERVO3_TRIM", spec), null, null);
        Assert.AreEqual(ServoTrimSlider.DefaultMin, alone.Minimum);
        Assert.AreEqual(2200.0, alone.Maximum);
        Assert.IsEmpty(src.Writes);
    }
}
