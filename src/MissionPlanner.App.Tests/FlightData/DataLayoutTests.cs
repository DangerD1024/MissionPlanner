using System.Globalization;
using MissionPlanner.App.Core.ViewModels.FlightData;
using MissionPlanner.Utilities;

namespace MissionPlanner.App.Tests.FlightData;

/// <summary>The DATA screen's dividers are kept when DATA is shown again (and after a restart).</summary>
[TestClass]
[DoNotParallelize]
public class DataLayoutTests
{
    private string? _width;
    private string? _split;

    [TestInitialize]
    public void Init()
    {
        _width = Settings.Instance[DataLayout.LeftWidthKey];
        _split = Settings.Instance[DataLayout.MapSplitKey];
        Settings.Instance.Remove(DataLayout.LeftWidthKey);
        Settings.Instance.Remove(DataLayout.MapSplitKey);
    }

    [TestCleanup]
    public void Cleanup()
    {
        Restore(DataLayout.LeftWidthKey, _width);
        Restore(DataLayout.MapSplitKey, _split);
    }

    private static void Restore(string key, string? value)
    {
        if (value == null)
            Settings.Instance.Remove(key);
        else
            Settings.Instance[key] = value;
    }

    [TestMethod]
    public void StockPositionsUntilADividerIsMoved()
    {
        Assert.AreEqual(DataLayout.DefaultLeftWidth, DataLayout.LeftWidth);
        Assert.AreEqual(0.5, DataLayout.MapSplit);
    }

    [TestMethod]
    public void MovedDividersAreRemembered()
    {
        DataLayout.LeftWidth = 612.4;
        DataLayout.MapSplit = 0.3;
        Assert.AreEqual(612.4, DataLayout.LeftWidth, 1e-9);
        Assert.AreEqual(0.3, DataLayout.MapSplit, 1e-9);
    }

    [TestMethod]
    public void PositionsStayWithinTheScreensLimits()
    {
        DataLayout.LeftWidth = 5000;
        Assert.AreEqual(DataLayout.MaxLeftWidth, DataLayout.LeftWidth);
        DataLayout.LeftWidth = 10;
        Assert.AreEqual(DataLayout.MinLeftWidth, DataLayout.LeftWidth);
        DataLayout.MapSplit = 0;
        Assert.AreEqual(0.1, DataLayout.MapSplit, 1e-9);
        DataLayout.MapSplit = double.NaN;
        Assert.AreEqual(0.1, DataLayout.MapSplit, 1e-9, "NaN is not saved");
    }

    [TestMethod]
    public void SavedWithAPointWhateverTheLanguage()
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE"); // decimal comma
            DataLayout.LeftWidth = 600.5;
            Assert.AreEqual("600.5", Settings.Instance[DataLayout.LeftWidthKey]);
            Assert.AreEqual(600.5, DataLayout.LeftWidth, 1e-9);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }
}
