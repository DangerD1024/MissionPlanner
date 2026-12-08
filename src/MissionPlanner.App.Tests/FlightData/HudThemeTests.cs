using MissionPlanner.App.Core.ViewModels.FlightData;
using MissionPlanner.Utilities;

namespace MissionPlanner.App.Tests.FlightData;

/// <summary>HUD themes: every one complete, the chosen one saved and drawn by every HUD.</summary>
[TestClass]
[DoNotParallelize]
public class HudThemeTests
{
    private string? _saved;

    [TestInitialize]
    public void Init()
    {
        _saved = Settings.Instance[HudThemes.Key];
        Settings.Instance.Remove(HudThemes.Key);
        HudThemes.Reload();
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (_saved == null)
            Settings.Instance.Remove(HudThemes.Key);
        else
            Settings.Instance[HudThemes.Key] = _saved;
        HudThemes.Reload();
    }

    [TestMethod]
    public void ClassicIsTheDefaultAndUnknownThemesFallBackToIt()
    {
        Assert.AreSame(HudThemes.Classic, HudThemes.Current);
        Assert.AreSame(HudThemes.Classic, HudThemes.Find("no-such-theme"));
        Assert.AreSame(HudThemes.Classic, HudThemes.Find(null));
        Assert.AreSame(HudThemes.Glass, HudThemes.Find("GLASS"), "ids match whatever the case");
    }

    [TestMethod]
    public void TheChosenThemeIsSavedAndComesBackOnTheNextStart()
    {
        var version = HudThemes.Version;
        var raised = 0;
        EventHandler onChanged = (_, _) => raised++;
        HudThemes.Changed += onChanged;
        try
        {
            HudThemes.Current = HudThemes.Military;
        }
        finally
        {
            HudThemes.Changed -= onChanged;
        }

        Assert.AreEqual(1, raised, "the HUDs redraw");
        Assert.IsTrue(HudThemes.Version > version);
        Assert.AreEqual("military", Settings.Instance[HudThemes.Key]);

        HudThemes.Reload(); // as on the next start
        Assert.AreSame(HudThemes.Military, HudThemes.Current);
    }

    [TestMethod]
    public void ChoosingTheSameThemeAgainDoesNotRedraw()
    {
        HudThemes.Current = HudThemes.Glass;
        var version = HudThemes.Version;
        HudThemes.Current = HudThemes.Glass;
        Assert.AreEqual(version, HudThemes.Version);
    }

    [TestMethod]
    public void EveryThemeProvidesEverythingTheHudDraws()
    {
        Assert.IsTrue(HudThemes.All.Count >= 4);
        Assert.AreEqual(HudThemes.All.Count, HudThemes.All.Select(t => t.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count(), "ids are unique");
        foreach (var t in HudThemes.All)
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(t.Id), "id");
            Assert.IsFalse(string.IsNullOrWhiteSpace(t.Name), t.Id + " name");
            Assert.IsFalse(string.IsNullOrWhiteSpace(t.Description), t.Id + " description");
            foreach (var (name, value) in t.Colors())
            {
                if (value.Length == 0)
                    Assert.IsFalse(HudTheme.RequiredColors.Contains(name), $"{t.Id}: {name} must be set");
                else
                    Assert.IsTrue(HudTheme.IsColor(value), $"{t.Id}: {name} '{value}' is not a colour");
            }

            if (t.SkyFill)
                Assert.IsTrue(new[] { t.SkyTop, t.SkyBottom, t.GroundTop, t.GroundBottom }.All(c => c.Length > 0), t.Id + " sky and ground");
            else
                Assert.IsTrue(t.Backdrop.Length > 0, t.Id + ": without a sky the HUD needs a backdrop when there is no video");

            Assert.IsTrue(t.LineScale is > 0.3 and < 3, t.Id + " line scale");
            Assert.IsTrue(t.TextScale is >= 0.8 and < 2, t.Id + " text scale");
            Assert.IsTrue(t.PanelRadius >= 0, t.Id + " radius");
            Assert.IsTrue(t.RollTicks.Contains(0) && t.RollTicks.All(d => Math.Abs(d) <= 90), t.Id + " roll ticks");
            Assert.IsTrue(Enum.IsDefined(t.Gauges) && Enum.IsDefined(t.Heading) && Enum.IsDefined(t.Ladder) && Enum.IsDefined(t.Aircraft) &&
                          Enum.IsDefined(t.TextEdge), t.Id + " styles");
        }
    }

    [TestMethod]
    public void ClassicIsMissionPlannersHud()
    {
        var c = HudThemes.Classic;
        Assert.AreEqual(HudGaugeStyle.Tape, c.Gauges);
        Assert.AreEqual(HudHeadingStyle.Tape, c.Heading);
        Assert.AreEqual(HudLadderStyle.Classic, c.Ladder);
        Assert.AreEqual(HudAircraftStyle.Wings, c.Aircraft);
        Assert.AreEqual(HudTextEdge.Shadow, c.TextEdge);
        Assert.IsTrue(c.SkyFill && c.UsesGroundOption);
        Assert.IsFalse(c.Icons);
        Assert.AreEqual(1, c.LineScale);
        Assert.AreEqual(1, c.TextScale);
        Assert.AreEqual(("#1f5f9e", "#6fb3e6", "#7c9a33", "#4b621c"), (c.SkyTop, c.SkyBottom, c.GroundTop, c.GroundBottom));
        Assert.AreEqual("#ffffff", c.Foreground);
        Assert.AreEqual("#ffd21f", c.Accent);
    }

    [TestMethod]
    public void TheThemesLookClearlyDifferent()
    {
        // every style of every instrument is used by some theme
        foreach (var g in Enum.GetValues<HudGaugeStyle>())
            Assert.IsTrue(HudThemes.All.Any(t => t.Gauges == g), g.ToString());
        foreach (var h in Enum.GetValues<HudHeadingStyle>())
            Assert.IsTrue(HudThemes.All.Any(t => t.Heading == h), h.ToString());
        foreach (var l in Enum.GetValues<HudLadderStyle>())
            Assert.IsTrue(HudThemes.All.Any(t => t.Ladder == l), l.ToString());
        foreach (var a in Enum.GetValues<HudAircraftStyle>())
            Assert.IsTrue(HudThemes.All.Any(t => t.Aircraft == a), a.ToString());

        Assert.IsFalse(HudThemes.Military.SkyFill, "the green HUD draws no sky");
        Assert.AreEqual(HudTextEdge.Outline, HudThemes.HighContrast.TextEdge);
        Assert.IsTrue(HudThemes.HighContrast.TextScale > 1, "large text for sunlight");
        Assert.IsTrue(HudThemes.Glass.LabelPanel.Length > 0 && HudThemes.Glass.LineScale < 1, "glass: panels, thin lines");
        Assert.IsTrue(HudThemes.All.Where(t => t != HudThemes.Classic).All(t => t.Icons), "the new themes have icons");
    }

    [TestMethod]
    public void TheHudOptionsDialogAppliesTheThemeOnSave()
    {
        var vm = new HudOptionsViewModel();
        Assert.AreSame(HudThemes.Classic, vm.SelectedTheme);
        CollectionAssert.AreEqual(HudThemes.All.ToArray(), vm.Themes.ToArray());

        vm.SelectedTheme = HudThemes.HighContrast;
        Assert.AreSame(HudThemes.Classic, HudThemes.Current, "nothing changes before Save");
        vm.SaveCommand.Execute(null);
        Assert.AreSame(HudThemes.HighContrast, HudThemes.Current);
        Assert.AreEqual("contrast", Settings.Instance[HudThemes.Key]);

        vm = new HudOptionsViewModel();
        Assert.AreSame(HudThemes.HighContrast, vm.SelectedTheme, "the dialog opens on the theme in use");
    }
}
