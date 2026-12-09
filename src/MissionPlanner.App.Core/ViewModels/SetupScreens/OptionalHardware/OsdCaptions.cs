using System.Reflection;
using System.Text.RegularExpressions;

namespace MissionPlanner.App.Core.ViewModels.SetupScreens.OptionalHardware;

/// <summary>What the layout editor draws for an element: characters of the OSD font, and where they start.</summary>
/// <param name="Text">Character codes of the OSD font (0..255), one per cell.</param>
/// <param name="Offset">
/// Cells left of the element's X where the text starts (Mission Planner's xOffset): the compass and the
/// horizon are centred on their position (4), right-aligned numbers start after their padding (negative).
/// </param>
public readonly record struct OsdSample(string Text, int Offset);

/// <summary>
/// Sample output of the OSD elements for the layout editor, in the characters of ArduPilot's OSD font and
/// at the cells ArduPilot draws them (Mission Planner's OsdItemCaptionProvider and Symbols).
/// </summary>
public static partial class OsdCaptions
{
    // ArduPilot's OSD symbols (AP_OSD_Screen / Mission Planner's Symbols.cs)
    private const char M = '\u00B9', Km = '\u00BA', AltM = '\u00B1', Batt = '\u0091', Rssi = '\u0001', Volt = '\u0006',
        Amp = '\u009A', Mah = '\u0007', Ms = '\u009F', Kmh = '\u00A1', Degr = '\u00A8', Rpm = '\u00E0', Aspd = '\u00E1',
        Gspd = '\u00E2', WpNo = '\u00E5', WpDst = '\u00E7', SatL = '\u001E', SatR = '\u001F', HdopL = '\u00BD',
        HdopR = '\u00BE', Home = '\u00BF', Wind = '\u0016', Arrow = '`', AhBar = '\u0084', AhLeft = '&',
        AhRight = (char)0x27, AhCentre = '~', HeadN = '\u0018', HeadS = '\u0019', HeadE = '\u001A',
        HeadDiv = '\u001C', HeadLine = '\u001D', Up = '\u00A3', DegC = '\u000E', GpsLat = '\u00A6', GpsLong = '\u00A7',
        Disarmed = '\u00E9', RollL = '\u00EB', PitchUp = '\u00EC', PitchDown = '\u00ED', XErr = '\u00EE', Dist = '"',
        Fly = '\u009C', Eff = '\u00F2', Mw = '\u00F4', Clk = '\u00BC', TerAlt = '\u00EF', Fence = '\u00F5',
        Rngfd = '\u00F7', Lq = '\u00F8', SideBar = '\u0013';

    private static readonly Dictionary<string, OsdSample> Samples = new(StringComparer.Ordinal)
    {
        ["ALTITUDE"] = new($"11{AltM}", -2),
        ["ASPEED"] = new($"{Aspd}10{Ms}", 0),
        ["ASPD1"] = new($"{Aspd}10{Ms}", 0),
        ["ASPD2"] = new($"{Aspd}10{Ms}", 0),
        ["ACRVOLT"] = new($"12.6{Volt}", 0),
        ["ATEMP"] = new($"25{DegC}", 0),
        ["AVGCELLV"] = new($"{Batt}3.85{Volt}", 0),
        ["BAT2_VLT"] = new($"{Batt}11.8{Volt}", 0),
        ["BAT2USED"] = new($"125{Mah}", -1),
        ["BATUSED"] = new($"125{Mah}", -1),
        ["BAT_VOLT"] = new($"{Batt}11.8{Volt}", 0),
        ["BTEMP"] = new($"25{DegC}", 0),
        ["CALLSIGN"] = new("TOPGUN", 0),
        ["CELLVOLT"] = new($"{Batt}3.85{Volt}", 0),
        ["CLIMBEFF"] = new($"{PitchUp}{Eff}2.1{M}", 0),
        ["CLK"] = new($"{Clk}12:00", 0),
        ["COMPASS"] = new($"{HeadN}{HeadLine}{HeadDiv}{HeadLine}{HeadE}{HeadLine}{HeadDiv}{HeadLine}{HeadS}", 4),
        ["CRSSHAIR"] = new($"{AhLeft}{AhCentre}{AhRight}", 0),
        ["CURRENT"] = new($"8.3{Amp}", 0),
        ["CURRENT2"] = new($"8.3{Amp}", 0),
        ["DIST"] = new($"{Dist}", 0),
        ["EFF"] = new($"{Eff}100{Mah}", 0),
        ["ESCAMPS"] = new($"8.3{Amp}", 0),
        ["ESCRPM"] = new($"10K{Rpm}", 0),
        ["ESCTEMP"] = new($"25{DegC}", 0),
        ["FENCE"] = new($"{Fence}", 0),
        ["FLTIME"] = new($"{Fly}03:00", 0),
        ["FLTMODE"] = new($"STAB{Disarmed}", 0),
        ["GPSLAT"] = new($"{GpsLat}  50.3534305", 0),
        ["GPSLONG"] = new($"{GpsLong}  30.5003901", 0),
        ["GSPEED"] = new($"{Gspd}{Arrow} 17{Kmh}", 0),
        ["HDOP"] = new($"{HdopL}{HdopR}10.2", 0),
        ["HEADING"] = new($"32{Degr}", -1),
        ["HGT_ABVTERR"] = new($"{TerAlt} 25{M}", 0),
        ["HOME"] = new($"{Home}{Arrow} 101{M}", 0),
        ["HOMEDIR"] = new($"{Arrow}", 0),
        ["HOMEDIST"] = new($"{Home} 101{M}", 0),
        ["HORIZON"] = new($"{AhBar}{AhBar}{AhBar}{AhLeft}{AhCentre}{AhRight}{AhBar}{AhBar}{AhBar}", 4),
        ["LINK_Q"] = new($"99{Lq}", 0),
        ["PITCH"] = new($"{PitchDown} 10{Degr}", 0),
        ["PLUSCODE"] = new("MP97+Q6H", 0),
        ["POWER"] = new("100W", 0),
        ["RC_LQ"] = new($"99{Lq}", 0),
        ["RC_PWR"] = new($"25{Mw}", 0),
        ["RESTVOLT"] = new($"{Batt}11.8{Volt}", 0),
        ["RNGF"] = new($"{Rngfd} 1.23{M}", 0),
        ["ROLL"] = new($"{RollL}  3{Degr}", 0),
        ["RPM"] = new($"8000{Rpm}", 0),
        ["RSSI"] = new($"{Rssi}93", 0),
        ["RSSIDBM"] = new($"{Rssi}-70", 0),
        ["SATS"] = new($"{SatL}{SatR}13", 0),
        ["SIDEBARS"] = new($"{SideBar}           {SideBar}", -4),
        ["TEMP"] = new($"25{DegC}", 0),
        ["TER_HGT"] = new($"{TerAlt} 25{M}", 0),
        ["THROTTLE"] = new("0%", -2),
        ["VSPEED"] = new($"{Up} 0{Ms}", 0),
        ["VTX_PWR"] = new($"25{Mw}", 0),
        ["WAYPOINT"] = new($"{WpNo} 1{Arrow} 120{M}", 0),
        ["WIND"] = new($"{Wind}{Arrow} 5{Ms}", 0),
        ["XTRACK"] = new($"{XErr}", 0),
    };

    [GeneratedRegex(@"(\d)\.(\d)", RegexOptions.CultureInvariant)]
    private static partial Regex DigitPoint();

    /// <summary>The element as the OSD draws it, or its name (<paramref name="names"/>, and elements without a sample).</summary>
    public static OsdSample Sample(string name, bool names = false)
    {
        if (!names && Samples.TryGetValue(name, out var s))
            return s with { Text = WithDecimalGlyphs(s.Text) };
        if (!names && name.StartsWith("PARAM", StringComparison.Ordinal))
            return new OsdSample(WithDecimalGlyphs(name + " 0.00"), 0);
        return new OsdSample(name, 0);
    }

    /// <summary>The sample's characters (OSD font codes), or the element's name.</summary>
    public static string For(string name, bool names = false) => Sample(name, names).Text;

    // the OSD font has no full stop between digits: "1.2" is the two glyphs "1." and ".2"
    private static string WithDecimalGlyphs(string text) =>
        DigitPoint().Replace(text, m => string.Concat((char)(192 + (m.Groups[1].Value[0] - '0')), (char)(208 + (m.Groups[2].Value[0] - '0'))));

    /// <summary>
    /// The OSD font sheet (ArduPilot's "clarity", as Mission Planner ships it): 16 × 16 characters of 12 × 18
    /// pixels with a 1 pixel gap, character code = row × 16 + column; grey is the see-through background.
    /// </summary>
    public static Stream OpenFont() =>
        Assembly.GetExecutingAssembly().GetManifestResourceStream("osd-clarity.png")
        ?? throw new InvalidOperationException("The OSD font is missing from the build.");

    public const int FontColumns = 16, FontCellWidth = 12, FontCellHeight = 18, FontGap = 1;
}
