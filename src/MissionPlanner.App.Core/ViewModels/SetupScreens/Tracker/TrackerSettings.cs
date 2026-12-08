using System.Globalization;
using MissionPlanner.Antenna;
using MissionPlanner.Utilities;

namespace MissionPlanner.App.Core.ViewModels.SetupScreens.Tracker;

/// <summary>The kinds of tracker Mission Planner drives (Antenna/TrackerGeneric.cs).</summary>
public static class TrackerInterfaces
{
    public const string Maestro = "Maestro";
    public const string ArduTracker = "ArduTracker";
    public const string DegreeTracker = "DegreeTracker";

    public static IReadOnlyList<string> All { get; } = [Maestro, ArduTracker, DegreeTracker];

    /// <summary>The library's driver for an interface name.</summary>
    public static ITrackerOutput Create(string name) => name switch
    {
        ArduTracker => new ArduTracker(),
        DegreeTracker => new DegreeTracker(),
        _ => new Maestro(),
    };
}

/// <summary>
/// SETUP > Antenna Tracker's settings, kept under Mission Planner's keys ("Tracker_" + the control's name in
/// Antenna/TrackerUI), and handed to a driver the way TrackerGeneric's Connect does.
/// </summary>
public sealed class TrackerSettings
{
    public const string Prefix = "Tracker_";

    public string Interface { get; set; } = TrackerInterfaces.Maestro;

    public string? Port { get; set; }

    public int Baud { get; set; } = 57600;

    /// <summary>Angle the pan servo turns over its whole travel, degrees.</summary>
    public int PanRange { get; set; } = 360;

    public int TiltRange { get; set; } = 90;

    public int PanPwmRange { get; set; } = 1000;

    public int TiltPwmRange { get; set; } = 1000;

    public int PanCenter { get; set; } = 1500;

    public int TiltCenter { get; set; } = 1500;

    public int PanSpeed { get; set; } = 100;

    public int PanAccel { get; set; } = 5;

    public int TiltSpeed { get; set; } = 100;

    public int TiltAccel { get; set; } = 5;

    /// <summary>Bearing the tracker faces with the pan servo centred, degrees (-180 to 180).</summary>
    public int PanTrim { get; set; }

    /// <summary>Elevation the tracker points at with the tilt servo centred, degrees.</summary>
    public int TiltTrim { get; set; }

    public bool PanReverse { get; set; }

    public bool TiltReverse { get; set; }

    // the driver's ranges: half each side of centre, as Mission Planner sets them
    public int PanStartRange => PanRange / 2 * -1;

    public int PanEndRange => PanRange / 2;

    public int TiltStartRange => TiltRange / 2 * -1;

    public int TiltEndRange => TiltRange / 2;

    /// <summary>What is wrong with the settings for connecting (English), or null.</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Port))
            return "Choose the serial port the tracker is on.";
        if (Baud <= 0)
            return "Choose the tracker's baud rate.";
        if (Interface != TrackerInterfaces.DegreeTracker)
        {
            if (PanEndRange - PanStartRange == 0)
                return "Invalid Pan Range";
            if (TiltEndRange - TiltStartRange == 0)
                return "Invalid Tilt Range";
            if (PanPwmRange <= 0 || TiltPwmRange <= 0)
                return "The PWM ranges must be above 0.";
        }

        return null;
    }

    /// <summary>Copies the settings into a driver, as Mission Planner's Connect does.</summary>
    public void ApplyTo(ITrackerOutput t)
    {
        t.PanStartRange = PanStartRange;
        t.PanEndRange = PanEndRange;
        t.TrimPan = PanTrim;
        t.TiltStartRange = TiltStartRange;
        t.TiltEndRange = TiltEndRange;
        t.TrimTilt = TiltTrim;
        t.PanReverse = PanReverse;
        t.TiltReverse = TiltReverse;
        t.PanPWMRange = PanPwmRange;
        t.TiltPWMRange = TiltPwmRange;
        t.PanPWMCenter = PanCenter;
        t.TiltPWMCenter = TiltCenter;
        t.PanSpeed = PanSpeed;
        t.PanAccel = PanAccel;
        t.TiltSpeed = TiltSpeed;
        t.TiltAccel = TiltAccel;
    }

    public static TrackerSettings Load()
    {
        var s = Settings.Instance;
        var d = new TrackerSettings();
        string? Text(string key) => s[Prefix + key] is { Length: > 0 } v ? v : null;
        int Int(string key, int fallback) =>
            double.TryParse(Text(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v)
                ? (int)Math.Round(v)
                : fallback;
        bool Bool(string key) => bool.TryParse(Text(key), out var v) && v;

        var iface = Text("CMB_interface");
        return new TrackerSettings
        {
            Interface = iface != null && TrackerInterfaces.All.Contains(iface) ? iface : d.Interface,
            Port = Text("CMB_serialport"),
            Baud = Int("CMB_baudrate", d.Baud),
            PanRange = Int("TXT_panrange", d.PanRange),
            TiltRange = Int("TXT_tiltrange", d.TiltRange),
            PanPwmRange = Int("TXT_pwmrangepan", d.PanPwmRange),
            TiltPwmRange = Int("TXT_pwmrangetilt", d.TiltPwmRange),
            PanCenter = Int("TXT_centerpan", d.PanCenter),
            TiltCenter = Int("TXT_centertilt", d.TiltCenter),
            PanSpeed = Int("TXT_panspeed", d.PanSpeed),
            PanAccel = Int("TXT_panaccel", d.PanAccel),
            TiltSpeed = Int("TXT_tiltspeed", d.TiltSpeed),
            TiltAccel = Int("TXT_tiltaccel", d.TiltAccel),
            PanTrim = Int("TRK_pantrim", 0),
            TiltTrim = Int("TRK_tilttrim", 0),
            PanReverse = Bool("CHK_revpan"),
            TiltReverse = Bool("CHK_revtilt"),
        };
    }

    public void Save()
    {
        var s = Settings.Instance;
        void Put(string key, int value) => s[Prefix + key] = value.ToString(CultureInfo.InvariantCulture);

        s[Prefix + "CMB_interface"] = Interface;
        if (!string.IsNullOrEmpty(Port))
            s[Prefix + "CMB_serialport"] = Port;
        Put("CMB_baudrate", Baud);
        Put("TXT_panrange", PanRange);
        Put("TXT_tiltrange", TiltRange);
        Put("TXT_pwmrangepan", PanPwmRange);
        Put("TXT_pwmrangetilt", TiltPwmRange);
        Put("TXT_centerpan", PanCenter);
        Put("TXT_centertilt", TiltCenter);
        Put("TXT_panspeed", PanSpeed);
        Put("TXT_panaccel", PanAccel);
        Put("TXT_tiltspeed", TiltSpeed);
        Put("TXT_tiltaccel", TiltAccel);
        Put("TRK_pantrim", PanTrim);
        Put("TRK_tilttrim", TiltTrim);
        // Mission Planner writes CheckBox.Checked.ToString()
        s[Prefix + "CHK_revpan"] = PanReverse.ToString();
        s[Prefix + "CHK_revtilt"] = TiltReverse.ToString();
    }

    /// <summary>Every key the page keeps (tests clean up with it).</summary>
    public static IReadOnlyList<string> Keys { get; } =
    [
        "CMB_interface", "CMB_serialport", "CMB_baudrate", "TXT_panrange", "TXT_tiltrange", "TXT_pwmrangepan", "TXT_pwmrangetilt",
        "TXT_centerpan", "TXT_centertilt", "TXT_panspeed", "TXT_panaccel", "TXT_tiltspeed", "TXT_tiltaccel", "TRK_pantrim",
        "TRK_tilttrim", "CHK_revpan", "CHK_revtilt",
    ];
}
