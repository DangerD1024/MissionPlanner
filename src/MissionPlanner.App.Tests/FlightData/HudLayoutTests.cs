using MissionPlanner.App.Core.ViewModels.FlightData;
using MissionPlanner.Utilities;

namespace MissionPlanner.App.Tests.FlightData;

/// <summary>The HUD editor's layout: every element movable, restyled, hidden or added, saved in the settings.</summary>
[TestClass]
[DoNotParallelize]
public class HudLayoutTests
{
    private static readonly string[] Keys = [HudLayout.LayoutKey, HudLayout.EditKey, HudOptions.UserItemsKey];
    private readonly Dictionary<string, string?> _saved = new();

    [TestInitialize]
    public void Init()
    {
        foreach (var k in Keys)
        {
            _saved[k] = Settings.Instance[k];
            Settings.Instance.Remove(k);
        }

        HudLayout.ResetForTests();
    }

    [TestCleanup]
    public void Cleanup()
    {
        foreach (var (k, v) in _saved)
        {
            if (v == null)
                Settings.Instance.Remove(k);
            else
                Settings.Instance[k] = v;
        }

        HudLayout.ResetForTests();
    }

    [TestMethod]
    public void TheStockLayoutHasEveryElementVisibleInItsPlace()
    {
        var all = HudLayout.Elements;
        CollectionAssert.AreEquivalent(HudLayout.StockKinds.ToArray(), all.Select(e => e.Kind).ToArray());
        Assert.IsTrue(all.All(e => e.Visible && e.Dx == 0 && e.Dy == 0 && e.Size == 1 && e.Color == "" && e.Opacity == 1));
        Assert.IsFalse(all.Single(e => e.Kind == HudElementKind.Horizon).IsMovable, "the horizon fills the HUD");
        Assert.IsFalse(HudLayout.Editable);
    }

    [TestMethod]
    public void MovesAndStylesAreSavedAndComeBack()
    {
        var version = HudLayout.Version;
        HudLayout.Update("Mode", e => e with { Dx = 0.25, Dy = -0.1, Size = 1.5, Color = "#3ad7ff", Opacity = 0.5, Background = true });
        Assert.IsTrue(HudLayout.Version > version, "the HUD redraws");

        HudLayout.ResetForTests(); // as on the next start
        var mode = HudLayout.Find("Mode")!;
        Assert.AreEqual(0.25, mode.Dx, 1e-9);
        Assert.AreEqual(-0.1, mode.Dy, 1e-9);
        Assert.AreEqual(1.5, mode.Size);
        Assert.AreEqual("#3ad7ff", mode.Color);
        Assert.AreEqual(0.5, mode.Opacity);
        Assert.IsTrue(mode.Background);
    }

    [TestMethod]
    public void ValuesAreClampedSoAnElementStaysReachable()
    {
        HudLayout.Update("Gps", e => e with { Dx = 9, Dy = -9, Size = 40, Opacity = 0 });
        var gps = HudLayout.Find("Gps")!;
        Assert.AreEqual(1, gps.Dx);
        Assert.AreEqual(-1, gps.Dy);
        Assert.AreEqual(HudLayout.MaxSize, gps.Size);
        Assert.AreEqual(0.1, gps.Opacity, 1e-9);
    }

    [TestMethod]
    public void DraggingSavesOnlyWhenItEnds()
    {
        HudLayout.Update("Battery", e => e with { Dx = 0.3 }, save: false);
        Assert.AreEqual(0.3, HudLayout.Find("Battery")!.Dx, 1e-9, "the HUD follows the mouse");
        Assert.IsTrue(string.IsNullOrEmpty(Settings.Instance[HudLayout.LayoutKey]), "not written on every mouse move");
        HudLayout.SaveNow();
        HudLayout.ResetForTests();
        Assert.AreEqual(0.3, HudLayout.Find("Battery")!.Dx, 1e-9);
    }

    [TestMethod]
    public void StockElementsAreHiddenAndShownAgainValuesAreDeleted()
    {
        HudLayout.Remove("HeadingTape");
        var tape = HudLayout.Find("HeadingTape")!;
        Assert.IsFalse(tape.Visible, "a stock element can be added back");

        HudLayout.Show(HudElementKind.HeadingTape);
        Assert.IsTrue(HudLayout.Find("HeadingTape")!.Visible);

        var value = HudLayout.AddValue("alt", 0.1, 0.2);
        Assert.AreEqual(HudElementKind.Value, value.Kind);
        CollectionAssert.AreEqual(new[] { "alt" }, HudLayout.Values.ToArray());
        HudLayout.Remove(value.Id);
        Assert.IsNull(HudLayout.Find(value.Id));
        Assert.AreEqual(0, HudLayout.Values.Count);
    }

    [TestMethod]
    public void TheHudOptionsListAndTheLayoutAreTheSameValues()
    {
        HudOptions.UserItems = ["alt", "groundspeed"];
        CollectionAssert.AreEqual(new[] { "alt", "groundspeed" }, HudLayout.Values.ToArray());
        var alt = HudLayout.Elements.First(e => e.Field == "alt");
        HudLayout.Update(alt.Id, e => e with { Color = "#ff4d4d" });

        HudOptions.UserItems = ["alt", "battery_voltage"];
        CollectionAssert.AreEqual(new[] { "alt", "battery_voltage" }, HudOptions.UserItems.ToArray());
        Assert.AreEqual("#ff4d4d", HudLayout.Find(alt.Id)!.Color, "a value that stays keeps its look");
    }

    [TestMethod]
    public void EarlierHudItemsBecomeValues()
    {
        Settings.Instance[HudOptions.UserItemsKey] = "alt,climbrate";
        HudLayout.ResetForTests();
        CollectionAssert.AreEqual(new[] { "alt", "climbrate" }, HudLayout.Values.ToArray());
    }

    [TestMethod]
    public void ResetBringsTheStockLayoutBackAndKeepsTheValues()
    {
        HudOptions.UserItems = ["alt"];
        HudLayout.Update("Armed", e => e with { Dx = 0.4, Visible = false });
        HudLayout.Reset();
        Assert.IsTrue(HudLayout.Elements.Where(e => e.Kind != HudElementKind.Value).All(e => e.Visible && e.Dx == 0));
        CollectionAssert.AreEqual(new[] { "alt" }, HudLayout.Values.ToArray());
    }

    [TestMethod]
    public void ADamagedOrOlderLayoutIsCompleted()
    {
        Settings.Instance[HudLayout.LayoutKey] = "not json";
        HudLayout.ResetForTests();
        Assert.AreEqual(HudLayout.StockKinds.Count, HudLayout.Elements.Count);

        // an older version without some elements: they are added, visible
        Settings.Instance[HudLayout.LayoutKey] = """[{"Id":"Mode","Kind":"Mode","Dx":0.2},{"Id":"Mode","Kind":"Mode"}]""";
        HudLayout.ResetForTests();
        Assert.AreEqual(HudLayout.StockKinds.Count, HudLayout.Elements.Count);
        Assert.AreEqual(0.2, HudLayout.Find("Mode")!.Dx, 1e-9, "the duplicate is dropped");
    }

    [TestMethod]
    public void BringToFrontDrawsTheElementLastBeforeTheValues()
    {
        HudOptions.UserItems = ["alt"];
        HudLayout.BringToFront("Horizon");
        var list = HudLayout.Elements;
        Assert.AreEqual(HudElementKind.Horizon, list[^2].Kind);
        Assert.AreEqual(HudElementKind.Value, list[^1].Kind);
    }

    [TestMethod]
    public void EditingIsASetting()
    {
        HudLayout.Editable = true;
        Assert.IsTrue(HudLayout.Editable);
        HudLayout.Editable = false;
        Assert.IsFalse(HudLayout.Editable);
    }
}
