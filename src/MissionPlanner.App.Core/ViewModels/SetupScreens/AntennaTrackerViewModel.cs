using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MissionPlanner.Antenna;
using MissionPlanner.App.Core.Links;
using MissionPlanner.App.Core.Localization;
using MissionPlanner.App.Core.Services;
using MissionPlanner.App.Core.ViewModels.SetupScreens.Tracker;
using MissionPlanner.ArduPilot;

namespace MissionPlanner.App.Core.ViewModels.SetupScreens;

/// <summary>
/// SETUP > Antenna Tracker (Mission Planner's Antenna/TrackerUI + TrackerGeneric): drives a pan/tilt antenna
/// tracker on a serial port of this computer (Pololu Maestro servo controller, ArduTracker or DegreeTracker,
/// the library's drivers in ExtLibs/Antenna) so it points from the tracker home at the vehicle. The tracking
/// keeps running when another page is shown, as in Mission Planner, until Disconnect.
/// </summary>
public sealed partial class AntennaTrackerViewModel : PageViewModel
{
    private static readonly HashSet<string> Saved =
    [
        nameof(SelectedInterface), nameof(SelectedPort), nameof(SelectedBaud), nameof(PanRange), nameof(TiltRange),
        nameof(PanPwmRange), nameof(TiltPwmRange), nameof(PanCenter), nameof(TiltCenter), nameof(PanSpeed), nameof(PanAccel),
        nameof(TiltSpeed), nameof(TiltAccel), nameof(PanTrim), nameof(TiltTrim), nameof(PanReverse), nameof(TiltReverse),
    ];

    private readonly Func<string, ITrackerOutput> _newOutput;
    private readonly Func<string, int, MissionPlanner.Comms.SerialPort> _openPort;
    private readonly Func<GeoPoint?> _vehicle;
    private readonly Func<GeoPoint?> _vehicleHome;
    private readonly TimeSpan _period;
    private TrackerLoop? _loop;
    private CancellationTokenSource? _findTrim;
    private bool _loading;

    public AntennaTrackerViewModel(AppServices services)
        : this(services, TrackerInterfaces.Create, (port, baud) => new LinkFactory.SerialLink(port, baud), null, null, null)
    {
    }

    /// <summary>Tests pass a fake driver and port, and the vehicle's position.</summary>
    internal AntennaTrackerViewModel(AppServices services, Func<string, ITrackerOutput> newOutput,
        Func<string, int, MissionPlanner.Comms.SerialPort> openPort, Func<GeoPoint?>? vehicle, Func<GeoPoint?>? vehicleHome,
        TimeSpan? period)
        : base("Antenna Tracker")
    {
        Services = services;
        _newOutput = newOutput;
        _openPort = openPort;
        _vehicle = vehicle ?? VehiclePosition;
        _vehicleHome = vehicleHome ?? VehicleHome;
        _period = period ?? TrackerLoop.DefaultPeriod;

        RefreshPorts();
        Load(TrackerSettings.Load());
        PropertyChanged += OnAnyPropertyChanged;
    }

    public AppServices Services { get; }

    public IReadOnlyList<string> Interfaces => TrackerInterfaces.All;

    public ObservableCollection<string> Ports { get; } = new();

    public IReadOnlyList<int> Bauds { get; } = [4800, 9600, 14400, 19200, 28800, 38400, 57600, 115200];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMaestro))]
    private string _selectedInterface = TrackerInterfaces.Maestro;

    [ObservableProperty]
    private string? _selectedPort;

    [ObservableProperty]
    private int _selectedBaud = 57600;

    // the numbers are decimal? for NumericUpDown (empty while typing)
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PanTrimMinimum), nameof(PanTrimMaximum))]
    private decimal? _panRange;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TiltTrimMinimum), nameof(TiltTrimMaximum))]
    private decimal? _tiltRange;

    [ObservableProperty]
    private decimal? _panPwmRange;

    [ObservableProperty]
    private decimal? _tiltPwmRange;

    [ObservableProperty]
    private decimal? _panCenter;

    [ObservableProperty]
    private decimal? _tiltCenter;

    [ObservableProperty]
    private decimal? _panSpeed;

    [ObservableProperty]
    private decimal? _panAccel;

    [ObservableProperty]
    private decimal? _tiltSpeed;

    [ObservableProperty]
    private decimal? _tiltAccel;

    [ObservableProperty]
    private double _panTrim;

    [ObservableProperty]
    private double _tiltTrim;

    [ObservableProperty]
    private bool _panReverse;

    [ObservableProperty]
    private bool _tiltReverse;

    /// <summary>Connected to the tracker and pointing it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit), nameof(ConnectText), nameof(IsMaestro))]
    [NotifyCanExecuteChangedFor(nameof(FindTrimCommand))]
    private bool _isTracking;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FindTrimText))]
    private bool _isFindingTrim;

    [ObservableProperty]
    private string _status = "";

    [ObservableProperty]
    private string _trackerHomeText = "";

    [ObservableProperty]
    private bool _hasTrackerHome;

    [ObservableProperty]
    private string _bearingText = "—";

    [ObservableProperty]
    private string _elevationText = "—";

    [ObservableProperty]
    private string _distanceText = "—";

    [ObservableProperty]
    private string _panOutputText = "—";

    [ObservableProperty]
    private string _tiltOutputText = "—";

    /// <summary>The port, interface and servo numbers can change while not connected (as Mission Planner's text boxes).</summary>
    public bool CanEdit => !IsTracking && !IsBusy;

    /// <summary>Speed and acceleration are set on the Maestro only.</summary>
    public bool IsMaestro => SelectedInterface == TrackerInterfaces.Maestro && CanEdit;

    public string ConnectText => IsTracking ? "Disconnect" : "Connect";

    public string FindTrimText => IsFindingTrim ? "Stop finding trim" : "Find Trim Pan (Sik Radio)";

    // Mission Planner always gives the pan trim a full turn, and the tilt trim the tilt range
    public double PanTrimMinimum => -180;

    public double PanTrimMaximum => 180;

    public double TiltTrimMaximum => Math.Max(1, Int(TiltRange, 90) / 2);

    public double TiltTrimMinimum => -TiltTrimMaximum;

    /// <summary>The driver while connected (tests look at it).</summary>
    internal ITrackerOutput? Output => _loop?.Output;

    internal TrackerLoop? Loop => _loop;

    /// <summary>Settle times of the trim search; tests make them instant.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    // ---- settings ---------------------------------------------------------------------------

    /// <summary>The settings as they stand on the page.</summary>
    public TrackerSettings CurrentSettings()
    {
        var d = new TrackerSettings();
        return new TrackerSettings
        {
            Interface = SelectedInterface,
            Port = SelectedPort,
            Baud = SelectedBaud,
            PanRange = Int(PanRange, d.PanRange),
            TiltRange = Int(TiltRange, d.TiltRange),
            PanPwmRange = Int(PanPwmRange, d.PanPwmRange),
            TiltPwmRange = Int(TiltPwmRange, d.TiltPwmRange),
            PanCenter = Int(PanCenter, d.PanCenter),
            TiltCenter = Int(TiltCenter, d.TiltCenter),
            PanSpeed = Int(PanSpeed, d.PanSpeed),
            PanAccel = Int(PanAccel, d.PanAccel),
            TiltSpeed = Int(TiltSpeed, d.TiltSpeed),
            TiltAccel = Int(TiltAccel, d.TiltAccel),
            PanTrim = (int)Math.Round(PanTrim),
            TiltTrim = (int)Math.Round(TiltTrim),
            PanReverse = PanReverse,
            TiltReverse = TiltReverse,
        };
    }

    private void Load(TrackerSettings s)
    {
        _loading = true;
        try
        {
            SelectedInterface = s.Interface;
            if (!string.IsNullOrEmpty(s.Port))
            {
                if (!Ports.Contains(s.Port))
                    Ports.Insert(0, s.Port);
                SelectedPort = s.Port;
            }
            else
            {
                SelectedPort = Ports.FirstOrDefault();
            }

            SelectedBaud = s.Baud;
            PanRange = s.PanRange;
            TiltRange = s.TiltRange;
            PanPwmRange = s.PanPwmRange;
            TiltPwmRange = s.TiltPwmRange;
            PanCenter = s.PanCenter;
            TiltCenter = s.TiltCenter;
            PanSpeed = s.PanSpeed;
            PanAccel = s.PanAccel;
            TiltSpeed = s.TiltSpeed;
            TiltAccel = s.TiltAccel;
            PanTrim = Math.Clamp(s.PanTrim, PanTrimMinimum, PanTrimMaximum);
            TiltTrim = Math.Clamp(s.TiltTrim, TiltTrimMinimum, TiltTrimMaximum);
            PanReverse = s.PanReverse;
            TiltReverse = s.TiltReverse;
        }
        finally
        {
            _loading = false;
        }
    }

    private void OnAnyPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_loading && e.PropertyName != null && Saved.Contains(e.PropertyName))
            CurrentSettings().Save();
    }

    private static int Int(decimal? value, int fallback) => value is { } v ? (int)Math.Round(v) : fallback;

    // trim and reverse reach a connected tracker at once (Mission Planner: the trim sliders)
    partial void OnPanTrimChanged(double value)
    {
        if (Output is { } o)
            o.TrimPan = Math.Round(value);
    }

    partial void OnTiltTrimChanged(double value)
    {
        if (Output is { } o)
            o.TrimTilt = Math.Round(value);
    }

    partial void OnPanReverseChanged(bool value)
    {
        if (Output is { } o)
            o.PanReverse = value;
    }

    partial void OnTiltReverseChanged(bool value)
    {
        if (Output is { } o)
            o.TiltReverse = value;
    }

    partial void OnTiltRangeChanged(decimal? value)
    {
        if (!_loading)
            TiltTrim = Math.Clamp(TiltTrim, TiltTrimMinimum, TiltTrimMaximum);
    }

    [RelayCommand]
    private void RefreshPorts()
    {
        var current = SelectedPort;
        Ports.Clear();
        foreach (var p in LinkFactory.GetSerialPortNames().OrderBy(p => p, StringComparer.Ordinal))
            Ports.Add(p);
        if (current != null && !Ports.Contains(current))
            Ports.Insert(0, current);
        if (current != null)
            SelectedPort = current;
    }

    // ---- connect ----------------------------------------------------------------------------

    private bool CanConnect() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync()
    {
        if (IsTracking)
        {
            await DisconnectAsync();
            return;
        }

        var settings = CurrentSettings();
        settings.Save();
        if (settings.Validate() is { } problem)
        {
            Status = problem;
            await Services.Dialogs.ShowMessageAsync("Antenna Tracker", problem, MessageKind.Error);
            return;
        }

        IsBusy = true;
        Status = L.Format("Opening {0}…", settings.Port);
        ITrackerOutput? output = null;
        try
        {
            output = _newOutput(settings.Interface);
            output.ComPort = _openPort(settings.Port!, settings.Baud);
            settings.ApplyTo(output);
            var started = output;
            var failure = await Task.Run(() =>
            {
                // the drivers report their own errors (through the app's message box) and answer false
                if (!started.Init())
                    return L.Format("Could not open {0}.", settings.Port);
                if (!started.Setup())
                    return L.Tr("The tracker did not accept its settings.");
                try
                {
                    started.PanAndTilt(0, 0);
                }
                catch (Exception ex)
                {
                    return L.Tr("Failed to set initial pan and tilt") + ": " + ex.Message;
                }

                return null;
            });
            if (failure != null)
            {
                await CloseAsync(output);
                Status = failure;
                return;
            }

            _loop = new TrackerLoop(output, Aim, _period);
            _loop.Start();
            IsTracking = true;
            Status = L.Format("Tracking with the {0} on {1}.", settings.Interface, settings.Port);
        }
        catch (Exception ex)
        {
            if (output != null)
                await CloseAsync(output);
            Status = L.Tr("Error Connecting") + ": " + ex.Message;
            await Services.Dialogs.ShowMessageAsync("Antenna Tracker", Status, MessageKind.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Stops pointing the tracker and closes its port.</summary>
    public async Task DisconnectAsync()
    {
        _findTrim?.Cancel();
        var loop = _loop;
        _loop = null;
        if (loop != null)
        {
            await loop.StopAsync();
            await CloseAsync(loop.Output);
        }

        IsTracking = false;
        Status = "Disconnected";
    }

    // closing a vanished USB device can hang; it is given a second
    private static Task CloseAsync(ITrackerOutput output) =>
        Task.WhenAny(Task.Run(() =>
        {
            try
            {
                output.Close();
            }
            catch (Exception)
            {
                // gone either way
            }
        }), Task.Delay(TimeSpan.FromSeconds(1)));

    // ---- where to point ---------------------------------------------------------------------

    /// <summary>The tracker's position: the tracker home, or else the vehicle's home (as Mission Planner).</summary>
    internal GeoPoint? TrackerPosition() =>
        Services.TrackerHome.Current is { } h ? new GeoPoint(h.Lat, h.Lng, h.Alt) : _vehicleHome();

    /// <summary>Where the tracker has to point now, or null without a vehicle position or a tracker position.</summary>
    internal TrackerAim? Aim()
    {
        if (_vehicle() is not { } vehicle || TrackerPosition() is not { } tracker)
            return null;
        return TrackerMath.Aim(tracker, vehicle);
    }

    private GeoPoint? VehiclePosition()
    {
        var session = Services.Session;
        if (!session.IsConnected)
            return null;
        var cs = session.Cs;
        if (cs.lat == 0 && cs.lng == 0)
            return null;
        var metres = CurrentState.multiplieralt != 0 ? cs.altasl / CurrentState.multiplieralt : cs.altasl;
        return new GeoPoint(cs.lat, cs.lng, metres);
    }

    private GeoPoint? VehicleHome()
    {
        var session = Services.Session;
        if (!session.IsConnected)
            return null;
        var home = session.Cs.HomeLocation;
        if (home == null || home.Lat == 0 && home.Lng == 0)
            return null;
        return new GeoPoint(home.Lat, home.Lng, home.Alt);
    }

    public override void Tick()
    {
        var home = Services.TrackerHome.Current;
        HasTrackerHome = home != null;
        TrackerHomeText = home != null
            ? string.Format(CultureInfo.InvariantCulture, "{0:0.000000}, {1:0.000000}, {2:0.0} m", home.Lat, home.Lng, home.Alt)
            : _vehicleHome() != null
                ? L.Tr("Not set: the vehicle's home is used. Set it on the PLAN map (right-click > Tracker Home).")
                : L.Tr("Not set. Set it on the PLAN map (right-click > Tracker Home).");

        var aim = _loop?.LastAim ?? Aim();
        if (aim is not { } a)
        {
            BearingText = ElevationText = DistanceText = PanOutputText = TiltOutputText = "—";
        }
        else
        {
            var s = CurrentSettings();
            BearingText = a.Bearing.ToString("0.0", CultureInfo.InvariantCulture) + "°";
            ElevationText = a.Elevation.ToString("0.0", CultureInfo.InvariantCulture) + "°";
            DistanceText = a.Distance.ToString("0", CultureInfo.InvariantCulture) + " m";
            PanOutputText = TrackerMath.PanPwm(a.Bearing, s).ToString(CultureInfo.InvariantCulture) + " µs";
            TiltOutputText = TrackerMath.TiltPwm(a.Elevation, s).ToString(CultureInfo.InvariantCulture) + " µs";
        }

        if (_loop?.LastError is { } error && IsTracking)
            Status = L.Tr("The tracker did not take the last position") + ": " + error.Message;
    }

    [RelayCommand]
    private void ClearTrackerHome() => Services.TrackerHome.Clear();

    // ---- find trim ----------------------------------------------------------------------------

    private bool CanFindTrim() => IsTracking;

    [RelayCommand(CanExecute = nameof(CanFindTrim))]
    private async Task FindTrimAsync()
    {
        if (_findTrim != null)
        {
            _findTrim.Cancel();
            return;
        }

        var session = Services.Session;
        if (!session.IsConnected || session.Cs.localsnrdb == 0)
        {
            await Services.Dialogs.ShowMessageAsync("Antenna Tracker", "No valid sik radio", MessageKind.Error);
            return;
        }

        using var cts = new CancellationTokenSource();
        _findTrim = cts;
        IsFindingTrim = true;
        Status = "Finding the pan trim with the best radio signal…";
        try
        {
            var best = await PanTrimSearch.FindAsync((int)Math.Round(PanTrim), Int(PanRange, 360),
                t => PanTrim = TrackerMath.Wrap180(t), () => session.Cs.localsnrdb, Delay, cts.Token);
            Status = L.Format("Pan trim set to {0}°.", TrackerMath.Wrap180(best).ToString("0", CultureInfo.InvariantCulture));
        }
        catch (OperationCanceledException)
        {
            Status = "Finding the pan trim was stopped.";
        }
        finally
        {
            _findTrim = null;
            IsFindingTrim = false;
        }
    }

    public override void OnShown() => RefreshPorts();

    public override void OnShutdown()
    {
        CurrentSettings().Save();
        if (_loop is { } loop)
        {
            _loop = null;
            _ = loop.StopAsync();
            _ = CloseAsync(loop.Output);
        }
    }
}
