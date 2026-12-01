using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MissionPlanner.App.Core.Links;
using MissionPlanner.App.Core.Links.Bluetooth;
using MissionPlanner.App.Core.Links.Usb;
using MissionPlanner.App.Core.Services;
using MissionPlanner.App.Core.Session;
using MissionPlanner.Utilities;

namespace MissionPlanner.App.Core.ViewModels.Mobile;

/// <summary>
/// A way to reach the vehicle from a phone: a USB radio or board, Bluetooth, Wi-Fi telemetry
/// (UDP), a TCP bridge, or SITL. USB and Bluetooth are both serial links.
/// </summary>
public sealed record MobileLinkChoice(LinkKind Kind, string Title, string Hint, bool IsBluetooth = false);

/// <summary>
/// The phone's connect page: pick USB (a telemetry radio or the flight controller on an OTG
/// cable, when the phone has a USB host), UDP (listen; ESP8266 / ELRS / Herelink Wi-Fi bridges
/// send to 14550), UDP to a host, or TCP; recent links one tap away; connect at start if wanted.
/// </summary>
public sealed partial class MobileLinkViewModel : ObservableObject
{
    public const string RecentKey = "next_mobile_links";
    public const string AutoKey = "next_mobile_autoconnect";
    public const string UsbAutoKey = "next_mobile_usb_autoconnect";
    public const string BluetoothNamesKey = "next_mobile_bt_names";
    private const int MaxRecent = 6;

    private static readonly log4net.ILog Log = log4net.LogManager.GetLogger(typeof(MobileLinkViewModel));

    private readonly AppServices _services;
    private readonly IUsbHost? _usb;
    private readonly IBluetoothHost? _bt;
    private readonly Dictionary<string, string> _btNames = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _cancel;
    private CancellationTokenSource? _scan;
    private bool _fillingUsb;
    private bool _usbListed;

    public MobileLinkViewModel(AppServices services, IUsbHost? usb = null, IBluetoothHost? bluetooth = null)
    {
        _services = services;
        _usb = usb ?? LinkFactory.UsbHost;
        _bt = bluetooth ?? LinkFactory.BluetoothHost;
        LoadBluetoothNames();
        var kinds = new List<MobileLinkChoice>();
        if (_usb != null)
            kinds.Add(new(LinkKind.Serial, "USB (radio or flight controller)", "A telemetry radio or the flight controller's own USB port, on an OTG adapter or a USB-C cable."));
        if (_bt != null)
            kinds.Add(new(LinkKind.Serial, "Bluetooth", _bt.SupportsClassic
                ? "A Bluetooth telemetry module: classic (HC-05/HC-06, pair it in the phone's settings first) or Bluetooth LE (ESP32 bridges, HM-10)."
                : "A Bluetooth LE telemetry module or bridge (ESP32, HM-10, Nordic UART).", IsBluetooth: true));
        kinds.Add(new(LinkKind.UdpListen, "UDP (Wi-Fi telemetry)", "Listens for the vehicle on this port: Wi-Fi bridges and SITL send to 14550."));
        kinds.Add(new(LinkKind.Tcp, "TCP", "Connects to a host and port, e.g. a TCP telemetry bridge or SITL on 5760."));
        kinds.Add(new(LinkKind.UdpConnect, "UDP to host", "Sends to and receives from a host and port."));
        Kinds = kinds;
        _selectedKind = Kinds[0];
        _autoConnect = Settings.Instance.GetBoolean(AutoKey, false);
        _autoConnectUsb = Settings.Instance.GetBoolean(UsbAutoKey, true);
        RefreshUsb();
        foreach (var r in (Settings.Instance[RecentKey] ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var spec = LinkSpec.Parse(r);
                // USB and Bluetooth links mean nothing where the phone has no such host
                if (spec.Kind != LinkKind.Serial
                    || (_usb != null && UsbSerialAddress.IsUsb(spec.Address))
                    || (_bt != null && BluetoothAddress.TryParse(spec.Address) is { } a && (_bt.SupportsClassic || a.Kind == BluetoothKind.Ble)))
                    Recent.Add(spec);
            }
            catch (FormatException)
            {
            }
        }

        if (Recent.FirstOrDefault() is { } last)
            Fill(last);
        services.Session.StateChanged += (_, _) => services.Dispatcher.Post(OnStateChanged);
        // the link went by itself (USB unplugged, Bluetooth out of reach): say why under the Connect button
        services.Session.LinkLost += (_, reason) => services.Dispatcher.Post(() => Error = reason);
        if (_usb != null)
            _usb.DevicesChanged += (_, _) => services.Dispatcher.Post(RefreshUsb);
    }

    public IReadOnlyList<MobileLinkChoice> Kinds { get; }

    /// <summary>The update check; the phone app downloads the new package and hands it to the system's installer.</summary>
    public Updates.UpdateViewModel Updates => _services.Updates;

    /// <summary>The phone can update itself (Android; the iPhone app comes from the App Store).</summary>
    public bool CanUpdate => Updates.InstallsPackage;

    public string VersionText => AppVersion.ProductName;

    /// <summary>The app keeps a log file and the phone can share it.</summary>
    public bool CanSendLog => Diagnostics.AppLog.IsStarted && PlatformShare.File != null;

    public bool ShowAppCard => CanUpdate || CanSendLog;

    [ObservableProperty]
    private string _logStatus = "";

    /// <summary>The app's log (this start and the one before) through the phone's share sheet.</summary>
    [RelayCommand]
    private void SendLog() => LogStatus = Diagnostics.AppLog.Send() ? "" : "The log could not be shared.";

    [RelayCommand]
    private Task CheckUpdate() => Updates.OfferAsync(manual: true);

    /// <summary>At start: asks once when a newer version is out (unless the check is switched off).</summary>
    public Task OfferUpdateAtStartAsync() => CanUpdate ? Updates.OfferAsync(manual: false) : Task.CompletedTask;

    public ObservableCollection<LinkSpec> Recent { get; } = new();

    /// <summary>Serial ports on the USB devices plugged in now.</summary>
    public ObservableCollection<UsbSerialPortInfo> UsbPorts { get; } = new();

    public static IReadOnlyList<string> BaudOptions { get; } =
        ["57600", "115200", "921600", "1500000", "460800", "230400", "38400", "19200", "9600"];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsHost), nameof(NeedsPort), nameof(IsUsb), nameof(ShowNoUsb), nameof(KindHint),
        nameof(IsBluetooth), nameof(ShowNoBluetooth))]
    private MobileLinkChoice _selectedKind;

    /// <summary>Paired classic devices and LE devices found by the scan.</summary>
    public ObservableCollection<BluetoothDeviceInfo> BluetoothDevices { get; } = new();

    [ObservableProperty]
    private BluetoothDeviceInfo? _selectedBluetoothDevice;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScanButtonText))]
    private bool _isScanning;

    public string ScanButtonText => IsScanning ? "Stop scanning" : "Scan for Bluetooth LE";

    public bool IsBluetooth => SelectedKind.IsBluetooth;

    public bool HasBluetoothDevices => BluetoothDevices.Count > 0;

    public bool ShowNoBluetooth => IsBluetooth && BluetoothDevices.Count == 0 && !IsScanning;

    public bool SupportsClassicBluetooth => _bt?.SupportsClassic == true;

    /// <summary>The phone can open USB serial devices (Android); the iPhone cannot.</summary>
    public bool HasUsb => _usb != null;

    public bool HasBluetooth => _bt != null;

    public string BluetoothTip => SupportsClassicBluetooth
        ? "Bluetooth: pair a classic module (HC-05, HC-06) in the phone settings first; Bluetooth LE modules (HM-10, ESP32 BLE UART) appear when you scan. Use the baud rate the module is set to."
        : "Bluetooth LE: a BLE serial module (HM-10, ESP32 BLE UART) on a telemetry port of the flight controller appears when you scan. The iPhone cannot use USB serial or classic Bluetooth modules (HC-05, HC-06).";

    /// <summary>What to do when the list is empty (the iPhone has no classic Bluetooth to pair).</summary>
    public string NoBluetoothText => SupportsClassicBluetooth
        ? "No Bluetooth device yet. Pair a classic module (HC-05, HC-06) in the phone settings, or scan for Bluetooth LE."
        : "No Bluetooth device yet. Switch the telemetry module on and scan for Bluetooth LE.";

    [ObservableProperty]
    private UsbSerialPortInfo? _selectedUsbPort;

    [ObservableProperty]
    private string _baud = "57600";

    [ObservableProperty]
    private string _host = "192.168.4.1";

    [ObservableProperty]
    private string _port = "14550";

    [ObservableProperty]
    private bool _autoConnect;

    partial void OnAutoConnectChanged(bool value) => Settings.Instance[AutoKey] = value.ToString();

    /// <summary>
    /// A radio or flight controller that is plugged in is connected to at once (also after the autopilot
    /// restarts, when its USB port comes back).
    /// </summary>
    [ObservableProperty]
    private bool _autoConnectUsb;

    partial void OnAutoConnectUsbChanged(bool value) => Settings.Instance[UsbAutoKey] = value.ToString();

    /// <summary>A port that was plugged in while another connection was still open or being made.</summary>
    private UsbSerialAddress? _usbWaiting;

    /// <summary>The link to a USB port: at the baud rate used for it last, or the usual one for its chip.</summary>
    private LinkSpec UsbSpec(UsbSerialPortInfo port)
    {
        var address = port.Address.ToString();
        var known = Recent.FirstOrDefault(r => r.Kind == LinkKind.Serial && string.Equals(r.Address, address, StringComparison.OrdinalIgnoreCase));
        return LinkSpec.Serial(address, known?.Value ?? port.DefaultBaud);
    }

    private void AutoConnectUsbTo(UsbSerialPortInfo port)
    {
        if (!AutoConnectUsb)
            return;
        if (State != LinkState.Disconnected)
        {
            // an autopilot restarting shows its bootloader first: the attempt on that ends, then this port is tried
            _usbWaiting = port.Address;
            return;
        }

        _usbWaiting = null;
        var spec = UsbSpec(port);
        Log.Info($"USB {port.Address} plugged in: connecting ({port.Title}, {spec.Value} baud)");
        Fill(spec);
        _ = ConnectAsync(spec);
    }

    [ObservableProperty]
    private string _progressText = "";

    [ObservableProperty]
    private string _error = "";

    public bool IsUsb => SelectedKind.Kind == LinkKind.Serial && !SelectedKind.IsBluetooth;

    public bool NeedsHost => SelectedKind.Kind is LinkKind.Tcp or LinkKind.UdpConnect;

    public bool NeedsPort => SelectedKind.Kind != LinkKind.Serial;

    public bool HasUsbPorts => UsbPorts.Count > 0;

    /// <summary>USB chosen and nothing plugged in.</summary>
    public bool ShowNoUsb => IsUsb && UsbPorts.Count == 0;

    public string KindHint => SelectedKind.Hint;

    public LinkState State => _services.Session.State;

    public bool IsConnected => State == LinkState.Connected;

    public bool IsConnecting => State == LinkState.Connecting;

    public string ButtonText => State switch
    {
        LinkState.Connected => "Disconnect",
        LinkState.Connecting => "Cancel",
        _ => "Connect",
    };

    /// <summary>What the link is, once connected ("udp:14550 · ArduCopter V4.6.2").</summary>
    public string ConnectedText => _services.Session is { IsConnected: true } s
        ? $"{Describe(s.Link)} · {FirmwareName(s.Cs.firmware)} {s.Cs.version?.ToString(3)}".Trim()
        : "";

    /// <summary>"ArduCopter" rather than the library's ArduCopter2.</summary>
    public static string FirmwareName(MissionPlanner.ArduPilot.Firmwares fw) =>
        fw == MissionPlanner.ArduPilot.Firmwares.ArduCopter2 ? "ArduCopter" : fw.ToString();

    /// <summary>"FT231X USB UART (FTDI) · 57600" for a USB link, the link itself otherwise.</summary>
    public string Describe(LinkSpec? spec)
    {
        if (spec == null)
            return "";
        if (spec.Kind == LinkKind.Serial && BluetoothAddress.TryParse(spec.Address) is { } bt)
            return (BluetoothDevices.FirstOrDefault(d => d.Address == bt) ?? new BluetoothDeviceInfo(bt, BluetoothName(bt), false)).Title;
        if (spec.Kind != LinkKind.Serial || UsbSerialAddress.TryParse(spec.Address) is not { } address)
            return spec.ToString();
        var name = UsbSerialProbe.Find(UsbPorts, address)?.Title
                   ?? string.Create(CultureInfo.InvariantCulture, $"USB {address.VendorId:x4}:{address.ProductId:x4}");
        return string.Create(CultureInfo.InvariantCulture, $"{name} · {spec.Value}");
    }

    partial void OnSelectedKindChanged(MobileLinkChoice value)
    {
        if (value.IsBluetooth)
            _ = RefreshBluetoothAsync();
        else
            StopScan();
        if (value.Kind == LinkKind.Tcp && Port == "14550")
            Port = "5760";
        else if (value.Kind != LinkKind.Tcp && Port == "5760")
            Port = "14550";
    }

    partial void OnSelectedUsbPortChanged(UsbSerialPortInfo? value)
    {
        // radios at 57600, a board's own USB at 115200 (where it does not matter)
        if (value != null && !_fillingUsb)
            Baud = value.DefaultBaud.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Lists the USB serial ports again; one just plugged in is chosen.</summary>
    public void RefreshUsb()
    {
        if (_usb == null)
            return;
        IReadOnlyList<UsbSerialPortInfo> ports;
        try
        {
            ports = UsbSerialProbe.Ports(_usb.Devices());
        }
        catch (Exception ex)
        {
            Log.Warn("listing USB devices", ex);
            ports = [];
        }

        var before = UsbPorts.Select(p => p.Address).ToHashSet();
        var selected = SelectedUsbPort?.Address;
        _fillingUsb = true;
        try
        {
            UsbPorts.Clear();
            foreach (var p in ports)
                UsbPorts.Add(p);
            SelectedUsbPort = (selected == null ? null : UsbSerialProbe.Find(UsbPorts, selected)) ?? UsbPorts.FirstOrDefault();
        }
        finally
        {
            _fillingUsb = false;
        }

        var added = UsbPorts.FirstOrDefault(p => !before.Contains(p.Address));
        if (added != null && (_usbListed || before.Count > 0))
        {
            // plugged in while the app runs: that is what the user wants to connect to
            SelectedUsbPort = added;
            if (State == LinkState.Disconnected)
                SelectedKind = Kinds.First(k => k.Kind == LinkKind.Serial && !k.IsBluetooth);
            AutoConnectUsbTo(added);
        }

        if (_usbWaiting != null && UsbSerialProbe.Find(UsbPorts, _usbWaiting) == null)
            _usbWaiting = null; // unplugged again

        _usbListed = true;
        OnPropertyChanged(nameof(HasUsbPorts));
        OnPropertyChanged(nameof(ShowNoUsb));
    }

    /// <summary>Asks for the Bluetooth permission and lists the paired devices.</summary>
    public async Task RefreshBluetoothAsync()
    {
        if (_bt == null)
            return;
        if (!await _bt.RequestPermissionAsync())
        {
            Error = "Mission Planner needs the Bluetooth (nearby devices) permission.";
            return;
        }

        if (!_bt.IsEnabled)
            Error = "Bluetooth is switched off.";
        else if (Error.StartsWith("Bluetooth", StringComparison.Ordinal) || Error.StartsWith("Mission Planner needs the Bluetooth", StringComparison.Ordinal))
            Error = "";
        IReadOnlyList<BluetoothDeviceInfo> paired;
        try
        {
            paired = _bt.SupportsClassic ? _bt.PairedDevices() : [];
        }
        catch (Exception ex)
        {
            Log.Warn("paired Bluetooth devices", ex);
            paired = [];
        }

        var selected = SelectedBluetoothDevice?.Address;
        // keep LE devices found earlier, take the paired list as it is now
        foreach (var old in BluetoothDevices.Where(d => d.Paired).ToList())
            BluetoothDevices.Remove(old);
        foreach (var d in paired)
            AddBluetooth(d);
        if (selected != null)
            SelectedBluetoothDevice = BluetoothDevices.FirstOrDefault(d => d.Address == selected) ?? SelectedBluetoothDevice;
        SelectedBluetoothDevice ??= BluetoothDevices.FirstOrDefault();
        BluetoothListChanged();
    }

    /// <summary>Scans for Bluetooth LE serial devices for 15 s, or stops a running scan.</summary>
    [RelayCommand]
    private async Task ToggleScan()
    {
        if (_bt == null)
            return;
        if (IsScanning)
        {
            StopScan();
            return;
        }

        if (!await _bt.RequestPermissionAsync())
        {
            Error = "Mission Planner needs the Bluetooth (nearby devices) permission.";
            return;
        }

        if (!_bt.IsEnabled)
        {
            Error = "Bluetooth is switched off.";
            return;
        }

        Error = "";
        _scan = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        IsScanning = true;
        BluetoothListChanged();
        try
        {
            await _bt.ScanAsync(d => _services.Dispatcher.Post(() =>
            {
                AddBluetooth(d);
                SelectedBluetoothDevice ??= d;
                BluetoothListChanged();
            }), _scan.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Error = "Bluetooth scan failed: " + ex.Message;
        }
        finally
        {
            _scan?.Dispose();
            _scan = null;
            IsScanning = false;
            BluetoothListChanged();
        }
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

    private void AddBluetooth(BluetoothDeviceInfo device)
    {
        var existing = BluetoothDevices.FirstOrDefault(d => d.Address == device.Address);
        if (existing != null)
        {
            if (string.IsNullOrWhiteSpace(device.Name) || existing.Name == device.Name)
                return;
            var index = BluetoothDevices.IndexOf(existing);
            BluetoothDevices[index] = device;
            if (SelectedBluetoothDevice == existing)
                SelectedBluetoothDevice = device;
        }
        else
        {
            BluetoothDevices.Add(device);
        }

        if (!string.IsNullOrWhiteSpace(device.Name))
            _btNames[device.Address.ToString()] = device.Name!;
    }

    private void BluetoothListChanged()
    {
        OnPropertyChanged(nameof(HasBluetoothDevices));
        OnPropertyChanged(nameof(ShowNoBluetooth));
    }

    private string? BluetoothName(BluetoothAddress address) =>
        _btNames.TryGetValue(address.ToString(), out var name) ? name : null;

    private void LoadBluetoothNames()
    {
        foreach (var pair in (Settings.Instance[BluetoothNamesKey] ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq > 0)
                _btNames[pair[..eq]] = pair[(eq + 1)..];
        }
    }

    private void SaveBluetoothName(BluetoothAddress address)
    {
        if (BluetoothName(address) is not { } name)
            return;
        var saved = (Settings.Instance[BluetoothNamesKey] ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => !p.StartsWith(address + "=", StringComparison.OrdinalIgnoreCase))
            .Take(20)
            .Prepend($"{address}={name.Replace('|', ' ')}");
        Settings.Instance[BluetoothNamesKey] = string.Join("|", saved);
    }

    private void OnStateChanged()
    {
        OnPropertyChanged(nameof(State));
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(IsConnecting));
        OnPropertyChanged(nameof(ButtonText));
        OnPropertyChanged(nameof(ConnectedText));
        if (State == LinkState.Disconnected && _usbWaiting is { } waiting && UsbSerialProbe.Find(UsbPorts, waiting) is { } port)
            AutoConnectUsbTo(port);
    }

    /// <summary>The link the fields describe, or null with <see cref="Error"/> set.</summary>
    public LinkSpec? BuildSpec()
    {
        Error = "";
        if (IsBluetooth)
        {
            if (SelectedBluetoothDevice == null)
            {
                Error = SupportsClassicBluetooth
                    ? "Choose a Bluetooth device: pair a classic module in the phone's settings, or scan for Bluetooth LE."
                    : "Choose a Bluetooth device: scan for Bluetooth LE.";
                return null;
            }

            // the baud rate is the module's business; kept for the saved link
            return LinkSpec.Serial(SelectedBluetoothDevice.Address.ToString(), 57600);
        }

        if (IsUsb)
        {
            if (SelectedUsbPort == null)
            {
                Error = "Plug in the telemetry radio or the flight controller (an OTG adapter may be needed).";
                return null;
            }

            if (!int.TryParse(Baud.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var baud) || baud <= 0)
            {
                Error = $"\"{Baud}\" is not a baud rate.";
                return null;
            }

            return LinkSpec.Serial(SelectedUsbPort.Address.ToString(), baud);
        }

        if (!int.TryParse(Port.Trim(), out var port) || port is < 1 or > 65535)
        {
            Error = $"\"{Port}\" is not a port number (1–65535).";
            return null;
        }

        var host = Host.Trim();
        if (NeedsHost && host.Length == 0)
        {
            Error = "Enter the host (IP address or name).";
            return null;
        }

        return SelectedKind.Kind switch
        {
            LinkKind.Tcp => LinkSpec.Tcp(host, port),
            LinkKind.UdpConnect => LinkSpec.UdpConnect(host, port),
            _ => LinkSpec.UdpListen(port),
        };
    }

    // runs again while connecting: the same button is Cancel then
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task Toggle()
    {
        switch (State)
        {
            case LinkState.Connecting:
                _cancel?.Cancel();
                return;
            case LinkState.Connected:
                await _services.Session.DisconnectAsync();
                return;
        }

        if (BuildSpec() is { } spec)
            await ConnectAsync(spec);
    }

    [RelayCommand]
    private Task ConnectRecent(LinkSpec? spec)
    {
        if (spec == null || State != LinkState.Disconnected)
            return Task.CompletedTask;
        Fill(spec);
        return ConnectAsync(spec);
    }

    /// <summary>At start: the last link again, if the user asked for that.</summary>
    public Task ConnectAtStartAsync()
    {
        if (State != LinkState.Disconnected)
            return Task.CompletedTask;
        // the app was opened by plugging the device in (or it was in already): that is the link wanted
        if (AutoConnectUsb && UsbPorts.FirstOrDefault() is { } port)
        {
            var spec = UsbSpec(port);
            Log.Info($"USB {port.Address} is plugged in at start: connecting");
            Fill(spec);
            return ConnectAsync(spec);
        }

        return AutoConnect && Recent.FirstOrDefault() is { } last ? ConnectAsync(last) : Task.CompletedTask;
    }

    public async Task<bool> ConnectAsync(LinkSpec spec)
    {
        Error = "";
        if (!await AllowUsbAsync(spec) || !await AllowBluetoothAsync(spec))
        {
            ProgressText = "";
            return false;
        }

        StopScan();

        _cancel = new CancellationTokenSource();
        var progress = new Progress<OperationProgress>(p => ProgressText = p.Status);
        try
        {
            ProgressText = "Connecting…";
            await _services.Session.ConnectAsync(spec, getParams: true, progress, _cancel.Token);
            Remember(spec);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (ConnectException ex)
        {
            Error = ex.Message.Split('\n')[0];
            return false;
        }
        finally
        {
            _cancel.Dispose();
            _cancel = null;
            ProgressText = "";
            OnStateChanged();
        }
    }

    /// <summary>A USB link needs the device plugged in and the user's permission (Android asks once per device).</summary>
    private async Task<bool> AllowUsbAsync(LinkSpec spec)
    {
        if (spec.Kind != LinkKind.Serial || _usb == null || UsbSerialAddress.TryParse(spec.Address) is not { } address)
            return true;
        RefreshUsb();
        var port = UsbSerialProbe.Find(UsbPorts, address);
        if (port == null)
        {
            Log.Warn($"USB {address}: not among the {UsbPorts.Count} port(s) plugged in");
            Error = "The USB device is not plugged in.";
            ProgressText = "";
            return false;
        }

        if (_usb.HasPermission(port.Device))
            return true;
        ProgressText = "Waiting for USB permission…";
        var allowed = await _usb.RequestPermissionAsync(port.Device);
        Log.Info($"USB {address}: permission {(allowed ? "given" : "refused")}");
        if (allowed)
            return true;
        Error = "Mission Planner was not allowed to use the USB device.";
        return false;
    }

    /// <summary>A Bluetooth link needs the permission and Bluetooth switched on.</summary>
    private async Task<bool> AllowBluetoothAsync(LinkSpec spec)
    {
        if (spec.Kind != LinkKind.Serial || BluetoothAddress.TryParse(spec.Address) is not { } address)
            return true;
        if (_bt == null)
        {
            Error = "This device has no Bluetooth.";
            return false;
        }

        if (!await _bt.RequestPermissionAsync())
        {
            Error = "Mission Planner needs the Bluetooth (nearby devices) permission.";
            return false;
        }

        if (!_bt.IsEnabled)
        {
            Error = "Bluetooth is switched off.";
            return false;
        }

        SaveBluetoothName(address);
        return true;
    }

    private void Remember(LinkSpec spec)
    {
        var existing = Recent.FirstOrDefault(r => r == spec);
        if (existing != null)
            Recent.Remove(existing);
        Recent.Insert(0, spec);
        while (Recent.Count > MaxRecent)
            Recent.RemoveAt(Recent.Count - 1);
        Settings.Instance[RecentKey] = string.Join("|", Recent.Select(r => r.ToString()));
        Settings.Instance.Save();
    }

    private void Fill(LinkSpec spec)
    {
        if (spec.Kind == LinkKind.Serial && BluetoothAddress.TryParse(spec.Address) is { } bt)
        {
            SelectedKind = Kinds.FirstOrDefault(k => k.IsBluetooth) ?? Kinds[0];
            var device = BluetoothDevices.FirstOrDefault(d => d.Address == bt);
            if (device == null)
            {
                device = new BluetoothDeviceInfo(bt, BluetoothName(bt), false);
                BluetoothDevices.Add(device);
                BluetoothListChanged();
            }

            SelectedBluetoothDevice = device;
            return;
        }

        SelectedKind = Kinds.FirstOrDefault(k => k.Kind == spec.Kind && !k.IsBluetooth) ?? Kinds[0];
        if (spec.Kind == LinkKind.Serial)
        {
            if (UsbSerialAddress.TryParse(spec.Address) is { } address && UsbSerialProbe.Find(UsbPorts, address) is { } port)
            {
                _fillingUsb = true;
                SelectedUsbPort = port;
                _fillingUsb = false;
            }

            Baud = spec.Value.ToString(CultureInfo.InvariantCulture);
            return;
        }

        if (spec.Kind != LinkKind.UdpListen)
            Host = spec.Address;
        Port = spec.Value.ToString(CultureInfo.InvariantCulture);
    }
}
