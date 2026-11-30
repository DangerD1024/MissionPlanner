using System.Globalization;
using MissionPlanner.Utilities;

namespace MissionPlanner.App.Core.ViewModels.FlightData;

/// <summary>
/// Where the DATA screen's dividers were left: the width of the left side (HUD over the tabs; the HUD's
/// height follows it) and the 2D / 3D map split. The screen's view is built again each time DATA is
/// shown, so the positions live here, in the settings, and also come back after a restart.
/// </summary>
public static class DataLayout
{
    public const string LeftWidthKey = "next_data_left_width";
    public const string MapSplitKey = "next_data_map_split";

    public const double MinLeftWidth = 320;
    public const double MaxLeftWidth = 960;
    public const double DefaultLeftWidth = 480;

    /// <summary>Width of the HUD / tabs side in pixels (the stock 480 until a divider is moved).</summary>
    public static double LeftWidth
    {
        get => Math.Clamp(Read(LeftWidthKey, DefaultLeftWidth), MinLeftWidth, MaxLeftWidth);
        set => Save(LeftWidthKey, Math.Clamp(value, MinLeftWidth, MaxLeftWidth));
    }

    /// <summary>The 2D map's share of the height when both maps show (0.1 .. 0.9, half by default).</summary>
    public static double MapSplit
    {
        get => Math.Clamp(Read(MapSplitKey, 0.5), 0.1, 0.9);
        set => Save(MapSplitKey, Math.Clamp(value, 0.1, 0.9));
    }

    // invariant: the settings' own GetDouble reads with the current culture ("480.5" fails in German)
    private static double Read(string key, double fallback) =>
        double.TryParse(Settings.Instance[key], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && !double.IsNaN(v) ? v : fallback;

    private static void Save(string key, double value)
    {
        if (double.IsNaN(value))
            return;
        Settings.Instance[key] = Math.Round(value, 3).ToString(CultureInfo.InvariantCulture);
        Settings.Instance.Save();
    }
}
