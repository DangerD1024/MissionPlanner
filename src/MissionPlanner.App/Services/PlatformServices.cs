using System.Reflection;
using MissionPlanner.App.Core.Links;
using MissionPlanner.App.Core.Links.Bluetooth;

namespace MissionPlanner.App.Services;

/// <summary>
/// Services only one OS has, from an assembly beside the app built for that OS. On Windows that is
/// MissionPlanner.App.Windows (WinRT, net10.0-windows): Bluetooth LE links, listed in the connect bar's
/// port box ("Scan Bluetooth LE…"). Without the assembly (Linux, macOS, or a build without it) nothing
/// changes.
/// </summary>
internal static class PlatformServices
{
    private const string WindowsAssembly = "MissionPlanner.App.Windows.dll";
    private const string WindowsBluetoothType = "MissionPlanner.App.Windows.WindowsBluetoothHost";

    private static readonly log4net.ILog Log = log4net.LogManager.GetLogger(typeof(PlatformServices));

    public static void Register()
    {
        // the WinRT Bluetooth LE APIs it uses arrived in Windows 10 2004
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) || LinkFactory.BluetoothHost != null)
            return;
        var path = Path.Combine(AppContext.BaseDirectory, WindowsAssembly);
        if (!File.Exists(path))
            return;
        try
        {
            // LoadFrom: its WinRT projection (Microsoft.Windows.SDK.NET, WinRT.Runtime) loads from the same folder
            var assembly = Assembly.LoadFrom(path);
            if (assembly.GetType(WindowsBluetoothType) is { } type && Activator.CreateInstance(type) is IBluetoothHost host)
            {
                LinkFactory.BluetoothHost = host;
                Log.Info("Bluetooth LE links through Windows");
            }
        }
        catch (Exception ex)
        {
            Log.Warn("Windows services (Bluetooth LE) not available", ex);
        }
    }
}
