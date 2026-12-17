using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MissionPlanner.App.Core.Links;
using MissionPlanner.App.Core.Links.Bluetooth;
using MissionPlanner.App.Core.Services;
using MissionPlanner.App.Core.Session;
using MissionPlanner.Utilities;

namespace MissionPlanner.App.Core.ViewModels;

public sealed record VehicleOption(byte SysId, byte CompId, string Name)
{
    public override string ToString() => Name;
}

/// <summary>Top-right connect controls: port, baud, vehicle and the connect button.</summary>
public sealed partial class ConnectionViewModel : ObservableObject
{
    public const string Tcp = "TCP";
    public const string Udp = "UDP";
    public const string UdpClient = "UDPCl";

    /// <summary>Bluetooth LE devices connected to before, listed beside the serial ports.</summary>
    public const string BleDevicesKey = "next_ble_devices";

    private readonly AppServices _services;
    private readonly IBluetoothHost? _bluetooth;
    private readonly BleDeviceMemory _bleDevices;
    private CancellationTokenSource? _connectCancel;

    public ConnectionViewModel(AppServices services, IBluetoothHost? bluetooth = null)
    {
        _services = services;
        // Bluetooth LE on the desktop where the platform supplies it (Windows)
        _bluetooth = bluetooth ?? LinkFactory.BluetoothHost;
        _bleDevices = BleDeviceMemory.Parse(Settings.Instance[BleDevicesKey]);
        BleScanEntry = L.Tr("Scan Bluetooth LE…");
        Bauds = [4800, 9600, 14400, 19200, 28800, 38400, 57600, 115200, 230400, 460800, 921600, 1500000, 2000000];

        _selectedBaud = int.TryParse(Settings.Instance["baudrate"], out var b) ? b : 115200;
        RefreshPorts();
        var last = Settings.Instance["comport"];
        _selectedPort = !string.IsNullOrEmpty(last) && Ports.Contains(last) ? last : Ports.FirstOrDefault(p => p.StartsWith('/') || p.StartsWith("COM")) ?? Tcp;

        _auto = new AutoConnectService(() => services.Session.State == LinkState.Disconnected);
        _auto.StatusChanged += s => services.Dispatcher.Post(() => AutoConnectStatus = s);
        _auto.Found += (spec, label) => services.Dispatcher.Post(() => _ = AutoConnectToAsync(spec, label));

        services.Session.StateChanged += (_, _) => services.Dispatcher.Post(OnStateChanged);
        services.Session.LinkLost += (_, reason) =>
        {
            // read now: a new connection may begin before the posted handler runs
            var rebooted = services.Session.LostByReboot ? services.Session.Link : null;
            services.Dispatcher.Post(() => OnLinkLost(reason, rebooted));
        };

        _autoConnect = Settings.Instance.GetBoolean(AutoConnectKey, false);
        if (_autoConnect)
            _auto.Start();

        // the parameter download after a connect (or F5) runs with the link up: its progress shows here
        services.Params.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(Params.ParamService.IsDownloading) or nameof(Params.ParamService.DownloadPercent)
                or nameof(Params.ParamService.DownloadStatus))
                ShowParamDownload();
        };
    }

    /// <summary>The parameters are downloading while the link is up: the top line and the text under the port show it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowProgress), nameof(ShowVehicles))]
    private bool _isLoadingParams;

    private void ShowParamDownload()
    {
        var p = _services.Params;
        if (State == LinkState.Connecting)
            return; // the connect's own progress is showing
        IsLoadingParams = p.IsDownloading && State == LinkState.Connected;
        if (IsLoadingParams)
        {
            ProgressText = p.DownloadPercent >= 0 ? $"{p.DownloadStatus} ({p.DownloadPercent}%)" : p.DownloadStatus;
            ProgressPercent = p.DownloadPercent;
        }
        else
        {
            ProgressText = "";
            ProgressPercent = -1;
        }
    }

    /// <summary>The top line and the progress text: connecting, or the parameter download after it.</summary>
    public bool ShowProgress => IsBusy || (IsLoadingParams && !IsStale);

    /// <summary>
    /// What runs after each connect, in the background: the parameter download, then (SETTINGS > Load waypoints on
    /// connect) the mission. Exposed for tests.
    /// </summary>
    internal Task AfterConnect { get; private set; } = Task.CompletedTask;

    private async Task AfterConnectAsync(bool quiet)
    {
        try
        {
            await _services.Params.RefreshAsync();
        }
        catch (Exception ex)
        {
            if (_services.Session.IsConnected)
                _services.Notify(L.Format("Could not get the parameters: {0}", ex.Message), MessageKind.Error);
        }

        if (!_services.Session.IsConnected)
            return;
        // SETTINGS > Load waypoints on connect; an auto-connect keeps planned points instead of asking
        await Mission.MissionOnConnect.RunAsync(_services, ask: !quiet);
    }

    public const string AutoConnectKey = "next_autoconnect";

    private readonly AutoConnectService _auto;

    private readonly RebootReconnect _rebootReconnect = new();

    /// <summary>Waiting for a rebooting board to come back (auto-connect off).</summary>
    private CancellationTokenSource? _rebootWait;

    private void OnLinkLost(string reason, LinkSpec? rebooted)
    {
        if (rebooted is { Kind: LinkKind.Serial })
        {
            // the board left USB to restart: connect again once, when it is back (one connect, not a dialog)
            AutoConnectStatus = "Autopilot restarting: connecting again when it is back…";
            if (AutoConnect)
                _auto.Resume();
            else
                _ = ReconnectAfterRebootAsync(rebooted);
            return;
        }

        if (AutoConnect)
        {
            // a pulled cable is expected with auto-connect: keep looking instead of a dialog
            AutoConnectStatus = "Link lost: " + reason;
            _auto.Resume();
        }
        else
        {
            _ = _services.Dialogs.ShowMessageAsync("Connection lost", reason, MessageKind.Warning);
        }
    }

    private async Task ReconnectAfterRebootAsync(LinkSpec link)
    {
        StopRebootWait();
        var wait = _rebootWait = new CancellationTokenSource();
        try
        {
            var ok = await _rebootReconnect.RunAsync(link, () => State == LinkState.Disconnected,
                () => ConnectSpecAsync(link, quiet: true), wait.Token);
            if (ok)
                AutoConnectStatus = "";
            else if (State == LinkState.Disconnected && !wait.IsCancellationRequested)
                AutoConnectStatus = "The autopilot did not come back after the reboot: connect when it is ready.";
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (_rebootWait == wait)
                _rebootWait = null;
            wait.Dispose();
        }
    }

    /// <summary>The user took over (Connect, Cancel, auto-connect switched on): stop waiting for the rebooted board.</summary>
    private void StopRebootWait()
    {
        _rebootWait?.Cancel();
        _rebootWait = null;
    }

    /// <summary>The link being connected, held off auto-connect if the user cancels.</summary>
    private LinkSpec? _connecting;

    /// <summary>Connect by itself to any vehicle found on USB serial or UDP 14550.</summary>
    [ObservableProperty]
    private bool _autoConnect;

    [ObservableProperty]
    private string _autoConnectStatus = "";

    partial void OnAutoConnectChanged(bool value)
    {
        Settings.Instance[AutoConnectKey] = value.ToString();
        Settings.Instance.Save();
        if (value)
        {
            // switched on: connect to whatever is there, also links disconnected earlier
            StopRebootWait();
            _auto.ReleaseAll();
            _auto.Start();
        }
        else
            _auto.Stop();
    }

    private async Task AutoConnectToAsync(LinkSpec spec, string label)
    {
        if (!AutoConnect || State != LinkState.Disconnected)
        {
            _auto.Resume();
            return;
        }

        // show what was found in the port/baud boxes, as if the user had picked it
        if (spec.Kind == LinkKind.Serial)
        {
            if (!Ports.Contains(spec.Address))
                Ports.Insert(0, spec.Address);
            SelectedPort = spec.Address;
            SelectedBaud = spec.Value;
        }
        else
        {
            SelectedPort = Udp;
        }

        var ok = await ConnectSpecAsync(spec, quiet: true);
        _auto.Resume(ok ? null : label);
    }

    public ObservableCollection<string> Ports { get; } = new();

    public IReadOnlyList<int> Bauds { get; }

    public ObservableCollection<VehicleOption> Vehicles { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSerial))]
    private string _selectedPort;

    [ObservableProperty]
    private int _selectedBaud;

    [ObservableProperty]
    private VehicleOption? _selectedVehicle;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnected), nameof(IsBusy), nameof(ConnectText), nameof(CanEditLink), nameof(ShowVehicles), nameof(ShowAutoConnect), nameof(ShowProgress))]
    private LinkState _state;

    /// <summary>Progress text while connecting (heartbeat wait, parameter download).</summary>
    [ObservableProperty]
    private string _progressText = "";

    /// <summary>Percent done of the current connect step, or -1 when unknown (waiting for heartbeats).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProgress), nameof(ProgressValue))]
    private int _progressPercent = -1;

    /// <summary>The step reports how far it is (MAVFTP, parameter download): the top line fills instead of sweeping.</summary>
    public bool HasProgress => ProgressPercent >= 0;

    public double ProgressValue => Math.Clamp(ProgressPercent, 0, 100);

    /// <summary>A port that takes a baud rate (not a network link, not Bluetooth LE).</summary>
    public bool IsSerial => SelectedPort is not (Tcp or Udp or UdpClient) && !IsBluetoothEntry(SelectedPort);

    /// <summary>The port-box entry that opens the Bluetooth LE device picker (when the platform has Bluetooth LE).</summary>
    public string BleScanEntry { get; }

    public bool HasBluetooth => _bluetooth != null;

    /// <summary>The connect bar's Bluetooth button: the device picker, then connect to the chosen device.</summary>
    [RelayCommand]
    private async Task ConnectBluetoothAsync()
    {
        if (_bluetooth == null || State != LinkState.Disconnected)
            return;
        SelectedPort = BleScanEntry;
        await ToggleConnectAsync();
    }

    private bool IsBluetoothEntry(string? port) =>
        _bluetooth != null && port != null && (port == BleScanEntry || _bleDevices.FindByLabel(port) != null);

    public bool IsConnected => State == LinkState.Connected;

    /// <summary>Connected but nothing heard from the vehicle for a while.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowVehicles), nameof(ShowProgress))]
    private bool _isStale;

    [ObservableProperty]
    private string _staleText = "";

    /// <summary>A telemetry log is loaded for playback (no link): its vehicles are listed as a live link's are.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowVehicles), nameof(ShowAutoConnect))]
    private bool _isReplaying;

    /// <summary>The vehicle list; the parameter download's progress takes its row while it runs.</summary>
    public bool ShowVehicles => (IsConnected && !IsStale && !IsLoadingParams) || IsReplaying;

    /// <summary>The auto-connect line shares the row with the vehicle list.</summary>
    public bool ShowAutoConnect => CanEditLink && !IsReplaying;

    /// <summary>Called by the shell's UI tick.</summary>
    public void Tick()
    {
        WatchPorts();
        var s = _services.Session;
        var replaying = State == LinkState.Disconnected && s.Mav.logplaybackfile != null;
        if (replaying != IsReplaying)
        {
            IsReplaying = replaying;
            RefreshVehicles();
        }

        IsStale = s.IsReconnecting || s.IsLinkStale;
        var secs = (int)s.SinceLastPacket.TotalSeconds;
        StaleText = s.IsReconnecting ? $"Reconnecting… no data for {secs} s"
            : IsStale ? $"No data from the vehicle for {secs} s" : "";
    }

    public bool IsBusy => State == LinkState.Connecting;

    public bool CanEditLink => State == LinkState.Disconnected;

    public string ConnectText => State switch
    {
        LinkState.Connected => "DISCONNECT",
        LinkState.Connecting => "CANCEL",
        _ => "CONNECT",
    };

    /// <summary>Raised on the UI thread after each successful connect.</summary>
    public event EventHandler? Connected;

    [RelayCommand]
    private void RefreshPorts()
    {
        // read the device names first: the list's item text comes from them
        SerialPortDescriptions.Refresh();
        var serial = LinkFactory.GetSerialPortNames().OrderBy(p => p, StringComparer.Ordinal).ToList();
        _portSignature = PortSignature(serial);

        var wanted = new List<string>(serial);
        if (_bluetooth != null)
        {
            foreach (var d in _bleDevices.Devices)
                wanted.Add(_bleDevices.Label(d));
            wanted.Add(BleScanEntry);
        }

        wanted.Add(Tcp);
        wanted.Add(Udp);
        wanted.Add(UdpClient);

        var current = SelectedPort;
        var added = serial.Where(p => !Ports.Contains(p)).ToList();
        SyncPorts(Ports, wanted);

        // the chosen port was unplugged and another one appeared: that is the one to connect to now
        if (current != null && !Ports.Contains(current) && added.Count > 0 && Ports.Count > 0)
            SelectedPort = added[0];
        else if (current != null && Ports.Contains(current) && SelectedPort != current)
            SelectedPort = current;
        else if (SelectedPort == null || !Ports.Contains(SelectedPort))
            SelectedPort = Ports.FirstOrDefault(p => p.StartsWith('/') || p.StartsWith("COM", StringComparison.Ordinal)) ?? Tcp;
    }

    /// <summary>
    /// Makes <paramref name="list"/> equal to <paramref name="wanted"/> by removing and inserting
    /// only what changed, so the selection and an open drop-down are left alone.
    /// </summary>
    internal static void SyncPorts(ObservableCollection<string> list, IReadOnlyList<string> wanted)
    {
        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(list[i]))
                list.RemoveAt(i);
        }

        for (var i = 0; i < wanted.Count; i++)
        {
            if (i < list.Count && list[i] == wanted[i])
                continue;
            var at = list.IndexOf(wanted[i]);
            if (at >= 0)
                list.Move(at, i);
            else
                list.Insert(i, wanted[i]);
        }
    }

    internal static string PortSignature(IEnumerable<string> ports) =>
        string.Join("\n", ports.OrderBy(p => p, StringComparer.Ordinal));

    private string _portSignature = "";
    private int _portTick;
    private int _portCheckBusy;

    /// <summary>
    /// Plugged-in and unplugged serial ports appear in and leave the list by themselves, as in
    /// Mission Planner. Once a second, while no link is open, the OS port list (names only, no
    /// port is opened) is read off the UI thread; the list is rebuilt only when it changed.
    /// </summary>
    private void WatchPorts()
    {
        if (++_portTick % 20 != 0 || State != LinkState.Disconnected || Interlocked.Exchange(ref _portCheckBusy, 1) != 0)
            return;

        var known = _portSignature;
        Task.Run(() =>
        {
            try
            {
                if (PortSignature(LinkFactory.GetSerialPortNames()) != known)
                {
                    _services.Dispatcher.Post(() =>
                    {
                        if (State == LinkState.Disconnected)
                            RefreshPorts();
                    });
                }
            }
            catch (Exception)
            {
                // the port list is read again in a second
            }
            finally
            {
                Volatile.Write(ref _portCheckBusy, 0);
            }
        });
    }

    partial void OnSelectedVehicleChanged(VehicleOption? value)
    {
        if (value != null && (value.SysId != _services.Session.Mav.sysidcurrent || value.CompId != _services.Session.Mav.compidcurrent))
            _services.Session.SelectVehicle(value.SysId, value.CompId);
    }

    // runs again while connecting: the same button is Cancel then
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleConnectAsync()
    {
        switch (State)
        {
            // the user's Disconnect / Cancel: auto-connect leaves this vehicle alone until it is
            // unplugged (USB) or stops sending (UDP/TCP), instead of connecting straight back
            case LinkState.Connecting:
                StopRebootWait();
                if (_connecting != null)
                    _auto.HoldOff(_connecting);
                _connectCancel?.Cancel();
                return;
            case LinkState.Connected:
                if (_services.Session.Link is { } link)
                    _auto.HoldOff(link);
                await _services.Session.DisconnectAsync();
                return;
        }

        StopRebootWait();
        var spec = await BuildSpecAsync();
        if (spec == null)
            return;
        _auto.Release(spec);

        Settings.Instance["comport"] = SelectedPort;
        Settings.Instance["baudrate"] = SelectedBaud.ToString();
        Settings.Instance.Save();

        await ConnectSpecAsync(spec, quiet: false);
    }

    /// <summary>Connects to a link; <paramref name="quiet"/> (auto-connect) reports failures in the status line only.</summary>
    private async Task<bool> ConnectSpecAsync(LinkSpec spec, bool quiet)
    {
        _connecting = spec;
        _connectCancel = new CancellationTokenSource();
        var progress = new Progress<OperationProgress>(p =>
        {
            ProgressText = p.Status;
            ProgressPercent = p.Percent;
        });

        try
        {
            ProgressText = "Connecting…";
            // the link is up once the vehicle answers; the parameters download after that, in the background, so
            // DATA, PLAN and the rest are usable meanwhile (the pages that need parameters appear when they arrive)
            await _services.Session.ConnectAsync(spec, getParams: false, progress, _connectCancel.Token);
            Connected?.Invoke(this, EventArgs.Empty);
            AfterConnect = AfterConnectAsync(quiet);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (ConnectException ex)
        {
            if (quiet)
                AutoConnectStatus = "Connect failed: " + ex.Message.Split('\n')[0];
            else
                await _services.Dialogs.ShowMessageAsync("Connect failed", ex.Message, MessageKind.Error);
            return false;
        }
        finally
        {
            _connecting = null;
            _connectCancel.Dispose();
            _connectCancel = null;
            ProgressText = "";
            ProgressPercent = -1;
            // the parameter download may already be reporting
            ShowParamDownload();
        }
    }

    private async Task<LinkSpec?> BuildSpecAsync()
    {
        if (_bluetooth != null && SelectedPort == BleScanEntry)
            return await PickBluetoothAsync(_bluetooth);
        if (_bluetooth != null && _bleDevices.FindByLabel(SelectedPort) is { } known)
            return BluetoothSpec(known);

        switch (SelectedPort)
        {
            case Tcp:
            {
                var last = Settings.Instance["next_tcp", "127.0.0.1:5760"];
                var text = await _services.Dialogs.PromptAsync("TCP connection", "Remote host and port (start the remote end first):", last);
                if (string.IsNullOrWhiteSpace(text))
                    return null;
                Settings.Instance["next_tcp"] = text.Trim();
                return Parse("tcp:" + text.Trim());
            }
            case Udp:
            {
                var last = Settings.Instance["next_udp", "14550"];
                var text = await _services.Dialogs.PromptAsync("UDP connection", "Local port to listen on:", last);
                if (string.IsNullOrWhiteSpace(text))
                    return null;
                Settings.Instance["next_udp"] = text.Trim();
                return Parse("udp:" + text.Trim());
            }
            case UdpClient:
            {
                var last = Settings.Instance["next_udpcl", "192.168.4.1:14550"];
                var text = await _services.Dialogs.PromptAsync("UDP client connection", "Remote host and port:", last);
                if (string.IsNullOrWhiteSpace(text))
                    return null;
                Settings.Instance["next_udpcl"] = text.Trim();
                return Parse("udpout:" + text.Trim());
            }
            default:
                return LinkSpec.Serial(SelectedPort, SelectedBaud);
        }

        LinkSpec? Parse(string text)
        {
            try
            {
                return LinkSpec.Parse(text);
            }
            catch (FormatException ex)
            {
                _ = _services.Dialogs.ShowMessageAsync("Invalid address", ex.Message, MessageKind.Error);
                return null;
            }
        }
    }

    /// <summary>Scans for Bluetooth LE serial devices in a dialog; the chosen one is remembered and selected in the port box.</summary>
    private async Task<LinkSpec?> PickBluetoothAsync(IBluetoothHost bluetooth)
    {
        using var picker = new BluetoothScanViewModel(_services, bluetooth);
        if (!await _services.Windows.ShowDialogAsync(picker, 520, 460) || picker.Result is not { } device)
            return null;
        return BluetoothSpec(device);
    }

    /// <summary>The link to a Bluetooth LE device (the baud rate means nothing to it); the device goes first in the port box.</summary>
    private LinkSpec BluetoothSpec(BluetoothDeviceInfo device)
    {
        _bleDevices.Remember(device);
        Settings.Instance[BleDevicesKey] = _bleDevices.ToString();
        RefreshPorts();
        SelectedPort = _bleDevices.Label(_bleDevices.Devices[0]);
        return LinkSpec.Serial(device.Address.ToString(), SelectedBaud);
    }

    private void OnStateChanged()
    {
        State = _services.Session.State;
        RefreshVehicles();
        ShowParamDownload();
    }

    /// <summary>
    /// "18-1 QUADROTOR" for an autopilot (its vehicle type), "18-196 OBSTACLE AVOIDANCE" for any other
    /// component (its MAV_COMPONENT name, else its number), as Mission Planner's vehicle list.
    /// </summary>
    public static string VehicleLabel(uint sysid, uint compid, MAVLink.MAV_TYPE type)
    {
        string name;
        if (compid == (uint)MAVLink.MAV_COMPONENT.MAV_COMP_ID_AUTOPILOT1)
            name = type.ToString();
        else
        {
            name = ((MAVLink.MAV_COMPONENT)compid).ToString();
            if (name.StartsWith("MAV_COMP_ID_", StringComparison.Ordinal))
                name = name["MAV_COMP_ID_".Length..];
        }

        return $"{sysid}-{compid} {name.Replace('_', ' ')}";
    }

    /// <summary>Called by the shell's telemetry tick: vehicles appear on the link over time.</summary>
    public void RefreshVehicles()
    {
        var list = State == LinkState.Connected || IsReplaying ? _services.Session.Vehicles : [];
        var options = list
            .Where(m => m.sysid != 0)
            .Select(m => new VehicleOption((byte)m.sysid, (byte)m.compid, VehicleLabel(m.sysid, m.compid, m.aptype)))
            .ToList();

        if (options.SequenceEqual(Vehicles))
            return;

        Vehicles.Clear();
        foreach (var o in options)
            Vehicles.Add(o);
        SelectedVehicle = Vehicles.FirstOrDefault(v => v.SysId == _services.Session.Mav.sysidcurrent &&
                                                       v.CompId == _services.Session.Mav.compidcurrent)
                          ?? Vehicles.FirstOrDefault();
    }
}
