using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using MissionPlanner.App.Core.ViewModels.SetupScreens.Firmware;

namespace MissionPlanner.App.Core.Links;

/// <summary>
/// What the OS calls the device behind each serial port ("ArduPilot MAVLink", "Standard Serial over
/// Bluetooth link"), so port lists can show more than a bare COM49. Windows reads the device
/// manager names through SetupAPI; Linux reads the USB product string from sysfs; elsewhere, and
/// for any port the OS says nothing about, there is no description and the bare name is shown.
/// The last scan is kept for <see cref="Label"/>; nothing is opened.
/// </summary>
public static partial class SerialPortDescriptions
{
    private static volatile IReadOnlyDictionary<string, string> _last = new Dictionary<string, string>();

    /// <summary>The descriptions from the last <see cref="Refresh"/>, by port name.</summary>
    public static IReadOnlyDictionary<string, string> Current => _last;

    /// <summary>Scans again and keeps the result for <see cref="Label"/>.</summary>
    public static IReadOnlyDictionary<string, string> Refresh()
    {
        IReadOnlyDictionary<string, string> found;
        try
        {
            if (OperatingSystem.IsWindows())
                found = ScanWindows();
            else if (OperatingSystem.IsLinux())
                found = ScanLinux();
            else
                found = new Dictionary<string, string>();
        }
        catch (Exception)
        {
            found = new Dictionary<string, string>();
        }

        _last = found;
        return found;
    }

    /// <summary>The port's description, or null when the OS gave none.</summary>
    public static string? Describe(string? port) =>
        port != null && _last.TryGetValue(port, out var d) ? d : null;

    /// <summary>"COM49 — ArduPilot MAVLink", or the bare port name when there is no description.</summary>
    public static string Label(string? port) => Format(port ?? "", Describe(port));

    public static string Format(string port, string? description) =>
        string.IsNullOrWhiteSpace(description) ? port : port + " — " + description;

    /// <summary>
    /// The name to show for a device: Windows' friendly name without its " (COM49)" suffix, but the
    /// USB interface/product string the device reports itself when the generic CDC driver (usbser)
    /// drives it, since that friendly name is only "USB Serial Device" while the device's own
    /// string tells ArduPilot's MAVLink and SLCAN ports apart.
    /// </summary>
    internal static string? Choose(string? friendlyName, string? busReported, string? service, string port)
    {
        var friendly = StripPort(friendlyName, port);
        var bus = string.IsNullOrWhiteSpace(busReported) ? null : busReported.Trim();
        if (bus != null && (friendly == null || string.Equals(service, "usbser", StringComparison.OrdinalIgnoreCase)))
            return bus;
        return friendly;
    }

    internal static string? StripPort(string? friendlyName, string port)
    {
        if (string.IsNullOrWhiteSpace(friendlyName))
            return null;
        var s = friendlyName.Trim();
        var suffix = " (" + port + ")";
        if (s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            s = s[..^suffix.Length].TrimEnd();
        return s.Length == 0 || string.Equals(s, port, StringComparison.OrdinalIgnoreCase) ? null : s;
    }

    [GeneratedRegex(@"\((COM\d+)\)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex ComSuffix();

    // ---------------------------------------------------------------- Linux

    private static IReadOnlyDictionary<string, string> ScanLinux()
    {
        var byDevice = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var d in SerialDeviceScanner.ScanSysfs("/sys/class/tty", "/dev"))
        {
            var text = d.Product ?? d.Manufacturer;
            if (!string.IsNullOrWhiteSpace(text))
                byDevice[d.PortName] = text;
        }

        var result = new Dictionary<string, string>(byDevice, StringComparer.Ordinal);
        // /dev/serial/by-id links name the same device
        foreach (var name in LinkFactory.GetSerialPortNames())
        {
            if (!result.ContainsKey(name) && byDevice.TryGetValue(SerialDeviceScanner.RealPath(name), out var text))
                result[name] = text;
        }

        return result;
    }

    // ---------------------------------------------------------------- Windows

    private static readonly Guid[] PortClasses =
    [
        new("4D36E978-E325-11CE-BFC1-08002BE10318"), // Ports (COM & LPT)
        new("4D36E96D-E325-11CE-BFC1-08002BE10318"), // Modem
    ];

    private const uint DIGCF_PRESENT = 0x2;
    private const uint SPDRP_FRIENDLYNAME = 0x0C;
    private const uint SPDRP_DEVICEDESC = 0x00;
    private const uint SPDRP_SERVICE = 0x04;
    private const uint DICS_FLAG_GLOBAL = 1;
    private const uint DIREG_DEV = 1;
    private const uint KEY_READ = 0x20019;

    // DEVPKEY_Device_BusReportedDeviceDesc: the USB interface (or product) string
    private static readonly DevPropKey BusReportedDeviceDesc = new()
    {
        fmtid = new Guid("540b947e-8b40-45bc-a8a2-6a0b894cbda2"),
        pid = 4,
    };

    /// <summary>Windows device-manager names; <paramref name="includeAbsent"/> also lists devices seen before but unplugged now (tests).</summary>
    internal static IReadOnlyDictionary<string, string> ScanWindows(bool includeAbsent = false)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var cls in PortClasses)
        {
            var g = cls;
            var set = SetupDiGetClassDevsW(ref g, IntPtr.Zero, IntPtr.Zero, includeAbsent ? 0 : DIGCF_PRESENT);
            if (set == IntPtr.Zero || set == new IntPtr(-1))
                continue;
            try
            {
                for (uint i = 0; ; i++)
                {
                    var data = new SpDevInfoData { cbSize = (uint)Marshal.SizeOf<SpDevInfoData>() };
                    if (!SetupDiEnumDeviceInfo(set, i, ref data))
                        break;

                    var friendly = RegistryString(set, ref data, SPDRP_FRIENDLYNAME) ?? RegistryString(set, ref data, SPDRP_DEVICEDESC);
                    var port = PortName(set, ref data) ?? (friendly != null ? ComSuffix().Match(friendly) is { Success: true } m ? m.Groups[1].Value : null : null);
                    if (string.IsNullOrEmpty(port) || !port.StartsWith("COM", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var text = Choose(friendly, PropertyString(set, ref data, BusReportedDeviceDesc), RegistryString(set, ref data, SPDRP_SERVICE), port);
                    if (text != null)
                        result[port] = text;
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(set);
            }
        }

        return result;
    }

    private static string? PortName(IntPtr set, ref SpDevInfoData data)
    {
        var h = SetupDiOpenDevRegKey(set, ref data, DICS_FLAG_GLOBAL, 0, DIREG_DEV, KEY_READ);
        if (h == IntPtr.Zero || h == new IntPtr(-1))
            return null;
        if (!OperatingSystem.IsWindows())
            return null;
        using var key = RegistryKey.FromHandle(new SafeRegistryHandle(h, ownsHandle: true));
        return key.GetValue("PortName") as string;
    }

    private static string? RegistryString(IntPtr set, ref SpDevInfoData data, uint property)
    {
        SetupDiGetDeviceRegistryPropertyW(set, ref data, property, out _, null, 0, out var size);
        if (size == 0 || size > 4096)
            return null;
        var buf = new byte[size];
        if (!SetupDiGetDeviceRegistryPropertyW(set, ref data, property, out _, buf, size, out _))
            return null;
        return Text(buf);
    }

    private static string? PropertyString(IntPtr set, ref SpDevInfoData data, DevPropKey key)
    {
        var k = key;
        SetupDiGetDevicePropertyW(set, ref data, ref k, out _, null, 0, out var size, 0);
        if (size == 0 || size > 4096)
            return null;
        var buf = new byte[size];
        if (!SetupDiGetDevicePropertyW(set, ref data, ref k, out var type, buf, size, out _, 0) || type != 0x12 /* DEVPROP_TYPE_STRING */)
            return null;
        return Text(buf);
    }

    private static string? Text(byte[] buf)
    {
        var s = Encoding.Unicode.GetString(buf).TrimEnd('\0').Trim();
        return s.Length == 0 ? null : s;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevInfoData
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DevPropKey
    {
        public Guid fmtid;
        public uint pid;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, uint memberIndex, ref SpDevInfoData deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(IntPtr deviceInfoSet, ref SpDevInfoData deviceInfoData, uint property,
        out uint propertyRegDataType, byte[]? propertyBuffer, uint propertyBufferSize, out uint requiredSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDevicePropertyW(IntPtr deviceInfoSet, ref SpDevInfoData deviceInfoData, ref DevPropKey propertyKey,
        out uint propertyType, byte[]? propertyBuffer, uint propertyBufferSize, out uint requiredSize, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiOpenDevRegKey(IntPtr deviceInfoSet, ref SpDevInfoData deviceInfoData, uint scope, uint hwProfile,
        uint keyType, uint samDesired);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);
}
