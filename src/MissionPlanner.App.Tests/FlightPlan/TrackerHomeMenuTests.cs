using MissionPlanner.App.Core.Services;
using MissionPlanner.Utilities;
using static MissionPlanner.App.Tests.FlightPlan.PlanTestSupport;

namespace MissionPlanner.App.Tests.FlightPlan;

/// <summary>PLAN map menu > Tracker Home: where the antenna tracker stands.</summary>
[TestClass]
public class TrackerHomeMenuTests
{
    [TestInitialize]
    [TestCleanup]
    public void Clear() => Settings.Instance.Remove(TrackerHomeService.SettingsKey);

    [TestMethod]
    public async Task TrackerHomeIsSetWhereClickedAtTheGroundHeight()
    {
        var (vm, dialogs, _) = CreatePage();
        var changed = 0;
        vm.Services.TrackerHome.Changed += (_, _) => changed++;

        // the altitude prompt offers the terrain there (600 m in these tests); accepted as offered
        await vm.SetTrackerHomeHereAsync(P(-35.36, 149.16));
        Assert.AreEqual(new TrackerHome(-35.36, 149.16, 600), vm.Services.TrackerHome.Current);
        Assert.AreEqual(1, changed);
        StringAssert.Contains(vm.Status, "Tracker home set");
        Assert.AreEqual(new TrackerHome(-35.36, 149.16, 600), new TrackerHomeService().Current, "kept in the settings");

        // a typed altitude wins
        dialogs.Prompts.Enqueue("612.5");
        await vm.SetTrackerHomeHereAsync(P(-35.37, 149.17));
        Assert.AreEqual(new TrackerHome(-35.37, 149.17, 612.5), vm.Services.TrackerHome.Current);

        // cancelled: nothing changes
        dialogs.Prompts.Enqueue(null);
        await vm.SetTrackerHomeHereAsync(P(-35.0, 149.0));
        Assert.AreEqual(-35.37, vm.Services.TrackerHome.Current!.Lat);
    }
}
