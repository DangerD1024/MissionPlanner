using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MissionPlanner.App.Core.Links.Bluetooth;

namespace MissionPlanner.App.Core.ViewModels;

/// <summary>
/// The desktop's Bluetooth LE device picker, opened from the connect bar ("Scan Bluetooth LE…"):
/// scans while it is open and lists the devices offering a serial service (the ESP32 BLE-USB
/// MAVLink bridge "MP-Bridge-…", Nordic UART, HM-10, Microchip, SpeedyBee) or named as such modules and
/// flight controllers with Bluetooth are (many do not advertise their service); "Show all" lists every
/// named device. Connect closes it with the choice; the services are looked up when connecting.
/// </summary>
public sealed partial class BluetoothScanViewModel : PageViewModel, IDialogPage, IDisposable
{
    /// <summary>A scan stops by itself after this long (Rescan starts another).</summary>
    public static readonly TimeSpan ScanTime = TimeSpan.FromSeconds(30);

    private static readonly log4net.ILog Log = log4net.LogManager.GetLogger(typeof(BluetoothScanViewModel));

    private readonly AppServices _services;
    private readonly IBluetoothHost _host;
    private readonly List<BluetoothDeviceInfo> _all = new();
    private CancellationTokenSource? _scan;
    private bool _closed;

    public BluetoothScanViewModel(AppServices services, IBluetoothHost host)
        : base("Bluetooth LE devices")
    {
        _services = services;
        _host = host;
    }

    public event EventHandler<bool>? CloseRequested;

    /// <summary>Every named Bluetooth LE device is listed, not only those that look like telemetry modules.</summary>
    [ObservableProperty]
    private bool _showAll;

    partial void OnShowAllChanged(bool value)
    {
        var selected = Selected;
        Devices.Clear();
        foreach (var d in _all.Where(Shown))
            Devices.Add(d);
        Selected = selected != null && Devices.Contains(selected) ? selected : Devices.FirstOrDefault();
    }

    private bool Shown(BluetoothDeviceInfo d) => d.LooksLikeSerial || (ShowAll && !string.IsNullOrWhiteSpace(d.Name));

    /// <summary>Devices heard so far (serial ones, or all named ones with <see cref="ShowAll"/>), in the order they were found.</summary>
    public ObservableCollection<BluetoothDeviceInfo> Devices { get; } = new();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    private BluetoothDeviceInfo? _selected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScanText))]
    private bool _isScanning;

    [ObservableProperty]
    private string _status = "";

    /// <summary>The device chosen with Connect.</summary>
    public BluetoothDeviceInfo? Result { get; private set; }

    public string ScanText => IsScanning ? L.Tr("Stop scanning") : L.Tr("Scan again");

    public string Hint { get; } = L.Tr("Switch the Bluetooth LE telemetry bridge or the flight controller's Bluetooth on near this computer. Devices offering a serial service (MP-Bridge, Nordic UART, HM-10, SpeedyBee) appear here; tick Show all if yours is not listed.");

    /// <summary>The scan, run by the window while it is open; awaited by tests.</summary>
    internal Task Scanning { get; private set; } = Task.CompletedTask;

    public override void OnShown()
    {
        if (!IsScanning)
            Scanning = ScanAsync();
    }

    public override void OnHidden() => Dispose();

    [RelayCommand]
    private void ToggleScan()
    {
        if (IsScanning)
            StopScan();
        else
            Scanning = ScanAsync();
    }

    private bool CanConnect() => Selected != null;

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private void Connect()
    {
        if (Selected == null)
            return;
        Result = Selected;
        StopScan();
        CloseRequested?.Invoke(this, true);
    }

    [RelayCommand]
    private void Cancel()
    {
        StopScan();
        CloseRequested?.Invoke(this, false);
    }

    /// <summary>Scans until stopped, closed or <see cref="ScanTime"/> is up.</summary>
    public async Task ScanAsync()
    {
        if (IsScanning || _closed)
            return;
        IsScanning = true;
        Status = L.Tr("Scanning for Bluetooth LE devices…");
        var scan = _scan = new CancellationTokenSource(ScanTime);
        try
        {
            // the radio's state can take a moment to read: not on the UI thread
            var enabled = await Task.Run(() => _host.IsEnabled);
            if (!enabled)
            {
                Status = L.Tr("Bluetooth is switched off, or this computer has no Bluetooth LE adapter.");
                return;
            }

            await _host.ScanAsync(d => _services.Dispatcher.Post(() => Add(d)), scan.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Warn("Bluetooth LE scan", ex);
            Status = L.Format("Bluetooth scan failed: {0}", ex.Message);
            return;
        }
        finally
        {
            if (_scan == scan)
                _scan = null;
            scan.Dispose();
            IsScanning = false;
        }

        Status = Devices.Count == 0
            ? L.Tr("No Bluetooth LE telemetry device found. Check that it is powered and not connected to another device (a phone), then scan again, or tick Show all.")
            : "";
    }

    /// <summary>Lists a device, or updates one already listed when its name or service arrives.</summary>
    internal void Add(BluetoothDeviceInfo device)
    {
        if (device.Address.Kind != BluetoothKind.Ble)
            return;
        var old = _all.FirstOrDefault(d => d.Address == device.Address);
        if (old != null)
        {
            // keep what was known: a later packet may carry only part of it
            device = device with
            {
                Name = string.IsNullOrWhiteSpace(device.Name) ? old.Name : device.Name,
                HasSerialService = device.HasSerialService || old.HasSerialService,
            };
            if (device == old)
                return;
            _all[_all.IndexOf(old)] = device;
        }
        else
        {
            _all.Add(device);
        }

        var listed = Devices.FirstOrDefault(d => d.Address == device.Address);
        if (listed != null)
        {
            Devices[Devices.IndexOf(listed)] = device;
            if (Selected == listed)
                Selected = device;
        }
        else if (Shown(device))
        {
            Devices.Add(device);
        }

        Selected ??= Devices.FirstOrDefault();
        if (IsScanning)
            Status = L.Format("Scanning… {0} found", Devices.Count);
    }

    private void StopScan()
    {
        try
        {
            _scan?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        _closed = true;
        StopScan();
    }
}
