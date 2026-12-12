using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using MissionPlanner.App.Core.Links.Bluetooth;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Radios;

namespace MissionPlanner.App.Windows;

/// <summary>
/// Bluetooth LE serial links on Windows through the WinRT Bluetooth APIs: an advertisement watcher
/// reports named devices and those advertising a serial service (the ESP32 BLE-USB MAVLink bridge
/// "MP-Bridge-…" with the Nordic UART service, HM-10, Microchip, SpeedyBee flight controllers); on
/// connecting, the device's services are read and the first known serial profile is used. A GATT
/// session carries the bytes: writes to the RX characteristic in pieces of the agreed MTU - 3,
/// notifications from the TX characteristic.
/// Classic Bluetooth serial devices need nothing here: paired, Windows gives them COM ports.
/// </summary>
public sealed class WindowsBluetoothHost : IBluetoothHost
{
    private static readonly log4net.ILog Log = log4net.LogManager.GetLogger(typeof(WindowsBluetoothHost));

    /// <summary>The address type each device advertised with (public or random), for connecting.</summary>
    private readonly ConcurrentDictionary<ulong, BluetoothAddressType> _addressTypes = new();

    public bool SupportsClassic => false;

    public bool IsEnabled
    {
        get
        {
            try
            {
                var state = Task.Run(ReadEnabledAsync);
                return state.Wait(TimeSpan.FromSeconds(5)) && state.Result;
            }
            catch (Exception ex)
            {
                Log.Warn("Bluetooth adapter state", ex);
                return false;
            }
        }
    }

    private static async Task<bool> ReadEnabledAsync()
    {
        var adapter = await BluetoothAdapter.GetDefaultAsync();
        if (adapter == null || !adapter.IsLowEnergySupported || !adapter.IsCentralRoleSupported)
            return false;
        var radio = await adapter.GetRadioAsync();
        return radio == null || radio.State == RadioState.On;
    }

    /// <summary>Desktop apps need no permission for Bluetooth LE.</summary>
    public Task<bool> RequestPermissionAsync() => Task.FromResult(true);

    public IReadOnlyList<BluetoothDeviceInfo> PairedDevices() => [];

    public async Task ScanAsync(Action<BluetoothDeviceInfo> found, CancellationToken cancel)
    {
        var tracker = new BleAdvertisementTracker();
        var stopped = new TaskCompletionSource<BluetoothError>(TaskCreationOptions.RunContinuationsAsynchronously);
        // active: the scan response carries the name when the advertisement is full with the service UUID
        var watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };

        void OnReceived(BluetoothLEAdvertisementWatcher w, BluetoothLEAdvertisementReceivedEventArgs e)
        {
            try
            {
                _addressTypes[e.BluetoothAddress] = e.BluetoothAddressType;
                var address = BluetoothAddress.From(BluetoothKind.Ble, FormatAddress(e.BluetoothAddress));
                var device = tracker.Add(address, e.Advertisement.LocalName, e.Advertisement.ServiceUuids);
                if (device != null)
                    found(device);
            }
            catch (Exception ex)
            {
                Log.Warn("Bluetooth LE advertisement", ex);
            }
        }

        void OnStopped(BluetoothLEAdvertisementWatcher w, BluetoothLEAdvertisementWatcherStoppedEventArgs e) =>
            stopped.TrySetResult(e.Error);

        watcher.Received += OnReceived;
        watcher.Stopped += OnStopped;
        try
        {
            watcher.Start();
            using (cancel.Register(() => stopped.TrySetCanceled(cancel)))
            {
                var error = await stopped.Task;
                // stopped by itself: the radio went off, or there is none
                if (error != BluetoothError.Success)
                    throw new IOException(Describe(error));
            }
        }
        finally
        {
            watcher.Received -= OnReceived;
            watcher.Stopped -= OnStopped;
            try
            {
                if (watcher.Status is BluetoothLEAdvertisementWatcherStatus.Started or BluetoothLEAdvertisementWatcherStatus.Created)
                    watcher.Stop();
            }
            catch (Exception)
            {
                // stopped already
            }
        }
    }

    public IBluetoothChannel Connect(BluetoothAddress address, TimeSpan timeout)
    {
        if (address.Kind != BluetoothKind.Ble)
            throw new IOException("Classic Bluetooth serial devices are COM ports on Windows: pair the device in the Windows settings and choose its port.");
        if (!TryParseAddress(address.PlatformId, out var raw))
            throw new IOException($"'{address.Id}' is not a Bluetooth address.");
        BluetoothAddressType? type = _addressTypes.TryGetValue(raw, out var seen) ? seen : null;
        // off the caller's thread: WinRT completions need no context to come back to
        return Task.Run(() => GattChannel.ConnectAsync(raw, type, timeout)).GetAwaiter().GetResult();
    }

    /// <summary>"24:0A:C4:00:11:22" for the 48-bit address WinRT reports as a number.</summary>
    public static string FormatAddress(ulong address) =>
        string.Join(":", Enumerable.Range(0, 6).Select(i => ((address >> (8 * (5 - i))) & 0xFF).ToString("X2", CultureInfo.InvariantCulture)));

    public static bool TryParseAddress(string text, out ulong address)
    {
        address = 0;
        var parts = text.Split(':', '-');
        if (parts.Length != 6)
            return false;
        foreach (var p in parts)
        {
            if (p.Length != 2 || !byte.TryParse(p, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
                return false;
            address = (address << 8) | b;
        }

        return true;
    }

    internal static string Describe(BluetoothError error) => error switch
    {
        BluetoothError.RadioNotAvailable => "Bluetooth is switched off, or this computer has no Bluetooth LE adapter.",
        BluetoothError.DisabledByPolicy => "Bluetooth is disabled by a policy on this computer.",
        BluetoothError.DisabledByUser => "Bluetooth access is turned off in the Windows privacy settings.",
        BluetoothError.ResourceInUse => "The Bluetooth adapter is busy.",
        BluetoothError.DeviceNotConnected => "The device is not connected.",
        BluetoothError.NotSupported => "The Bluetooth adapter does not support this.",
        _ => "Bluetooth error: " + error,
    };
}
