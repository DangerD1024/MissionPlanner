using System.Text;
using MissionPlanner.Antenna;
using MissionPlanner.App.Core.Services;
using MissionPlanner.App.Core.ViewModels.SetupScreens;
using MissionPlanner.App.Core.ViewModels.SetupScreens.Tracker;
using MissionPlanner.App.Tests.FlightPlan;
using MissionPlanner.ArduPilot;
using MissionPlanner.Comms;
using MissionPlanner.Utilities;

namespace MissionPlanner.App.Tests.SetupScreens.OptionalHardware;

[TestClass]
public class AntennaTrackerTests
{
    private static readonly GeoPoint Base = new(-35.363261, 149.165230, 584);

    [TestInitialize]
    [TestCleanup]
    public void ClearSettings()
    {
        foreach (var key in TrackerSettings.Keys)
            Settings.Instance.Remove(TrackerSettings.Prefix + key);
        Settings.Instance.Remove(TrackerHomeService.SettingsKey);
    }

    // ---- bearing, elevation ---------------------------------------------------------------------

    [TestMethod]
    public void BearingPointsTheCompassWay()
    {
        Assert.AreEqual(0, TrackerMath.Bearing(Base, Base with { Lat = Base.Lat + 0.01 }), 0.01, "north");
        Assert.AreEqual(90, TrackerMath.Bearing(Base, Base with { Lng = Base.Lng + 0.01 }), 0.01, "east");
        Assert.AreEqual(180, TrackerMath.Bearing(Base, Base with { Lat = Base.Lat - 0.01 }), 0.01, "south");
        Assert.AreEqual(270, TrackerMath.Bearing(Base, Base with { Lng = Base.Lng - 0.01 }), 0.01, "west");
        Assert.AreEqual(45, TrackerMath.Bearing(Base, Offset(Base, 500, 500)), 0.1, "north-east");
        Assert.AreEqual(0, TrackerMath.Bearing(Base, Base), "the same place has no direction");
    }

    [TestMethod]
    public void ElevationIsTheAngleAboveTheHorizon()
    {
        var up = TrackerMath.Aim(Base, Offset(Base, 100, 0) with { Alt = Base.Alt + 100 });
        Assert.AreEqual(100, up.Distance, 0.5);
        Assert.AreEqual(45, up.Elevation, 0.3);

        var below = TrackerMath.Aim(Base, Offset(Base, 0, 1000) with { Alt = Base.Alt - 50 });
        Assert.AreEqual(-2.86, below.Elevation, 0.05, "a vehicle below the tracker is below the horizon");
        Assert.AreEqual(90, below.Bearing, 0.1);

        Assert.AreEqual(90, TrackerMath.Aim(Base, Base with { Alt = Base.Alt + 30 }).Elevation, 1e-9, "straight overhead");
        Assert.AreEqual(0, TrackerMath.Aim(Base, Base).Elevation);
    }

    [TestMethod]
    public void AimAgreesWithMissionPlannersBearingAndElevationToTheVehicle()
    {
        var cs = new CurrentState();
        cs.TrackerLocation = new PointLatLngAlt(Base.Lat, Base.Lng, Base.Alt);
        foreach (var (north, east, up) in new[] { (800.0, 300.0, 120.0), (-400.0, 1200.0, 40.0), (-2000.0, -500.0, 300.0), (100.0, -900.0, 10.0) })
        {
            var vehicle = Offset(Base, north, east) with { Alt = Base.Alt + up };
            cs.lat = vehicle.Lat;
            cs.lng = vehicle.Lng;
            cs.altasl = (float)vehicle.Alt;
            var aim = TrackerMath.Aim(Base, vehicle);
            Assert.AreEqual(cs.AZToMAV, aim.Bearing, 0.2, $"bearing to {north},{east}");
            Assert.AreEqual(cs.ELToMAV, aim.Elevation, 0.2, $"elevation to {north},{east}");
        }
    }

    // ---- angle to pulse width ---------------------------------------------------------------------

    [TestMethod]
    public void PulseWidthFollowsTheAngleAroundTheCentre()
    {
        // 360° of pan over 1000 µs around 1500
        Assert.AreEqual(1500, TrackerMath.Pwm(0, 0, 360, 1000, 1500, false, wrap: true));
        Assert.AreEqual(1750, TrackerMath.Pwm(90, 0, 360, 1000, 1500, false, wrap: true));
        Assert.AreEqual(1250, TrackerMath.Pwm(-90, 0, 360, 1000, 1500, false, wrap: true));
        Assert.AreEqual(1472, TrackerMath.Pwm(350, 0, 360, 1000, 1500, false, wrap: true), "350° is 10° left of north");
        Assert.AreEqual(1600, TrackerMath.Pwm(45, 0, 360, 1000, 1600, false, wrap: true) - 125, "the centre moves the whole range");
    }

    [TestMethod]
    public void ReverseAndTrimTurnTheServo()
    {
        Assert.AreEqual(1250, TrackerMath.Pwm(90, 0, 360, 1000, 1500, reverse: true, wrap: true), "reversed");
        Assert.AreEqual(1500, TrackerMath.Pwm(120, 120, 360, 1000, 1500, false, wrap: true), "the trim bearing is the centre");
        Assert.AreEqual(1750, TrackerMath.Pwm(210, 120, 360, 1000, 1500, false, wrap: true), "90° right of the trim");
        Assert.AreEqual(1250, TrackerMath.Pwm(210, 120, 360, 1000, 1500, true, wrap: true), "reversed, 90° right of the trim");
        Assert.AreEqual(1750, TrackerMath.Pwm(10, -80, 360, 1000, 1500, false, wrap: true), "a negative trim");
    }

    [TestMethod]
    public void TiltIsHeldWithinItsTravel()
    {
        // 90° of tilt over 1000 µs: ±45°
        Assert.AreEqual(1500, TrackerMath.Pwm(0, 0, 90, 1000, 1500, false, wrap: false));
        Assert.AreEqual(1833, TrackerMath.Pwm(30, 0, 90, 1000, 1500, false, wrap: false));
        Assert.AreEqual(2000, TrackerMath.Pwm(80, 0, 90, 1000, 1500, false, wrap: false), "beyond the travel");
        Assert.AreEqual(1000, TrackerMath.Pwm(80, 0, 90, 1000, 1500, true, wrap: false), "reversed and beyond");
        Assert.AreEqual(1500, TrackerMath.Pwm(30, 30, 90, 1000, 1500, false, wrap: false), "trimmed");
        Assert.AreEqual(1500, TrackerMath.Pwm(30, 0, 0, 1000, 1500, false, wrap: false), "no range keeps the centre");
    }

    [TestMethod]
    public void ThePageMathsMatchWhatTheMaestroDriverSends()
    {
        var s = new TrackerSettings { PanTrim = 20, TiltTrim = 5, PanReverse = true, TiltReverse = false, PanCenter = 1520, TiltPwmRange = 800 };
        var capture = new CapturePort();
        var maestro = new Maestro { ComPort = new SerialPort { _baseport = capture } };
        s.ApplyTo(maestro);
        Assert.IsTrue(maestro.Init());

        foreach (var (pan, tilt) in new[] { (0.0, 0.0), (75.0, 12.5), (200.0, 40.0), (350.0, -10.0), (123.4, 60.0) })
        {
            capture.Bytes.Clear();
            maestro.PanAndTilt(pan, tilt);
            var sent = capture.Bytes.ToArray();
            // tilt then pan: 0x84, channel, target*4 low 7 bits, high 7 bits
            Assert.AreEqual(8, sent.Length);
            Assert.AreEqual(0x84, sent[0]);
            Assert.AreEqual(1, sent[1], "tilt is channel 1");
            Assert.AreEqual(0, sent[5], "pan is channel 0");
            Assert.AreEqual(TrackerMath.TiltPwm(tilt, s), (sent[2] | sent[3] << 7) / 4, $"tilt for {tilt}");
            Assert.AreEqual(TrackerMath.PanPwm(pan, s), (sent[6] | sent[7] << 7) / 4, $"pan for {pan}");
        }
    }

    [TestMethod]
    public void ArduTrackerGetsTheSamePulseWidthsAsText()
    {
        var s = new TrackerSettings { PanTrim = 10, TiltReverse = true };
        var capture = new CapturePort();
        var tracker = new ArduTracker { ComPort = new SerialPort { _baseport = capture } };
        s.ApplyTo(tracker);
        tracker.PanAndTilt(100, 30);
        Assert.AreEqual($"!!!PAN:{TrackerMath.PanPwm(100, s):0000},TLT:{TrackerMath.TiltPwm(30, s):0000}\n", capture.Text.ToString());
        StringAssert.StartsWith(capture.Text.ToString(), "!!!PAN:1750,TLT:1166");
    }

    // ---- settings -------------------------------------------------------------------------------

    [TestMethod]
    public void SettingsAreKeptUnderMissionPlannersKeys()
    {
        var defaults = TrackerSettings.Load();
        Assert.AreEqual(TrackerInterfaces.Maestro, defaults.Interface);
        Assert.AreEqual(360, defaults.PanRange);
        Assert.AreEqual(90, defaults.TiltRange);
        Assert.AreEqual(1500, defaults.PanCenter);
        Assert.AreEqual(1000, defaults.TiltPwmRange);

        new TrackerSettings
        {
            Interface = TrackerInterfaces.ArduTracker, Port = "COM9", Baud = 115200, PanRange = 180, TiltRange = 120,
            PanPwmRange = 900, TiltPwmRange = 700, PanCenter = 1490, TiltCenter = 1510, PanSpeed = 50, PanAccel = 3,
            TiltSpeed = 60, TiltAccel = 4, PanTrim = -35, TiltTrim = 7, PanReverse = true, TiltReverse = false,
        }.Save();

        Assert.AreEqual("ArduTracker", Settings.Instance["Tracker_CMB_interface"]);
        Assert.AreEqual("COM9", Settings.Instance["Tracker_CMB_serialport"]);
        Assert.AreEqual("180", Settings.Instance["Tracker_TXT_panrange"]);
        Assert.AreEqual("-35", Settings.Instance["Tracker_TRK_pantrim"]);
        Assert.AreEqual("True", Settings.Instance["Tracker_CHK_revpan"]);

        var back = TrackerSettings.Load();
        Assert.AreEqual(TrackerInterfaces.ArduTracker, back.Interface);
        Assert.AreEqual("COM9", back.Port);
        Assert.AreEqual(115200, back.Baud);
        Assert.AreEqual(180, back.PanRange);
        Assert.AreEqual(120, back.TiltRange);
        Assert.AreEqual(900, back.PanPwmRange);
        Assert.AreEqual(700, back.TiltPwmRange);
        Assert.AreEqual(1490, back.PanCenter);
        Assert.AreEqual(1510, back.TiltCenter);
        Assert.AreEqual(50, back.PanSpeed);
        Assert.AreEqual(3, back.PanAccel);
        Assert.AreEqual(60, back.TiltSpeed);
        Assert.AreEqual(4, back.TiltAccel);
        Assert.AreEqual(-35, back.PanTrim);
        Assert.AreEqual(7, back.TiltTrim);
        Assert.IsTrue(back.PanReverse);
        Assert.IsFalse(back.TiltReverse);
    }

    [TestMethod]
    public void TheDriverGetsHalfTheRangeEachSideAsInMissionPlanner()
    {
        var t = new RecordingTracker();
        new TrackerSettings { PanRange = 360, TiltRange = 45, PanTrim = 12, PanReverse = true }.ApplyTo(t);
        Assert.AreEqual(-180, t.PanStartRange);
        Assert.AreEqual(180, t.PanEndRange);
        Assert.AreEqual(-22, t.TiltStartRange);
        Assert.AreEqual(22, t.TiltEndRange);
        Assert.AreEqual(12, t.TrimPan);
        Assert.IsTrue(t.PanReverse);
        Assert.AreEqual("Invalid Pan Range", new TrackerSettings { Port = "COM1", PanRange = 1 }.Validate());
        Assert.AreEqual("Choose the serial port the tracker is on.", new TrackerSettings().Validate());
        Assert.IsNull(new TrackerSettings { Port = "COM1" }.Validate());
    }

    [TestMethod]
    public void ThePageKeepsWhatIsChanged()
    {
        var (vm, _) = Page(() => null);
        vm.SelectedInterface = TrackerInterfaces.DegreeTracker;
        vm.SelectedPort = "/dev/ttyTRACK";
        vm.SelectedBaud = 9600;
        vm.PanRange = 270;
        vm.TiltCenter = 1450;
        vm.PanTrim = 33;
        vm.TiltReverse = true;

        var (again, _) = Page(() => null);
        Assert.AreEqual(TrackerInterfaces.DegreeTracker, again.SelectedInterface);
        Assert.AreEqual("/dev/ttyTRACK", again.SelectedPort, "a port that is not plugged in is kept");
        Assert.AreEqual(9600, again.SelectedBaud);
        Assert.AreEqual(270m, again.PanRange);
        Assert.AreEqual(1450m, again.TiltCenter);
        Assert.AreEqual(33, again.PanTrim);
        Assert.IsTrue(again.TiltReverse);
        Assert.IsFalse(again.IsMaestro, "speed and acceleration are for the Maestro");
    }

    [TestMethod]
    public void TrackerHomeIsKeptAcrossRestarts()
    {
        var home = new TrackerHomeService();
        Assert.IsNull(home.Current);
        var changes = 0;
        home.Changed += (_, _) => changes++;
        home.Set(new TrackerHome(-35.1234567, 149.7654321, 612.5));
        Assert.AreEqual(1, changes);

        var restarted = new TrackerHomeService();
        Assert.AreEqual(new TrackerHome(-35.1234567, 149.7654321, 612.5), restarted.Current);

        home.Clear();
        Assert.AreEqual(2, changes);
        Assert.IsNull(new TrackerHomeService().Current);
        Assert.IsNull(TrackerHomeService.Parse("1,2"));
        Assert.IsNull(TrackerHomeService.Parse("north,2,3"));
        Assert.IsNull(TrackerHomeService.Parse("0,0,10"));
    }

    // ---- tracking --------------------------------------------------------------------------------

    [TestMethod]
    public void TheLoopPointsAtTheVehicleAsItMoves()
    {
        var output = new RecordingTracker();
        GeoPoint? vehicle = null;
        var loop = new TrackerLoop(output, () => vehicle is { } v ? TrackerMath.Aim(Base, v) : null);

        Assert.IsFalse(loop.Step(), "nothing is sent without a vehicle position");
        Assert.AreEqual(0, output.Calls.Count);

        vehicle = Offset(Base, 1000, 0) with { Alt = Base.Alt + 1000 };
        Assert.IsTrue(loop.Step());
        Assert.AreEqual(0, output.Calls[^1].Pan, 0.01);
        Assert.AreEqual(45, output.Calls[^1].Tilt, 0.3);

        vehicle = Offset(Base, 0, -500) with { Alt = Base.Alt };
        loop.Step();
        Assert.AreEqual(270, output.Calls[^1].Pan, 0.01);
        Assert.AreEqual(0, output.Calls[^1].Tilt, 0.05);
        Assert.AreEqual(2, loop.Updates);

        output.Fail = true;
        Assert.IsFalse(loop.Step());
        Assert.IsNotNull(loop.LastError, "a failed write is remembered");
        output.Fail = false;
        Assert.IsTrue(loop.Step());
        Assert.IsNull(loop.LastError);
    }

    [TestMethod]
    public async Task ConnectStartsTheDriverAndFollowsTheVehicle()
    {
        GeoPoint? vehicle = Offset(Base, 300, 300) with { Alt = Base.Alt + 50 };
        var output = new RecordingTracker();
        var (vm, services) = Page(() => vehicle, output);
        services.TrackerHome.Set(new TrackerHome(Base.Lat, Base.Lng, Base.Alt));
        vm.SelectedPort = "COM42";
        vm.SelectedBaud = 38400;
        vm.PanTrim = 15;

        await vm.ConnectCommand.ExecuteAsync(null);
        try
        {
            Assert.IsTrue(vm.IsTracking, vm.Status);
            Assert.IsFalse(vm.CanEdit, "the settings are locked while connected");
            Assert.AreEqual("Disconnect", vm.ConnectText);
            Assert.AreEqual("COM42", output.ComPort!.PortName);
            Assert.AreEqual(38400, output.ComPort.BaudRate);
            Assert.IsTrue(output.Initialised && output.SetUp);
            Assert.AreEqual((0.0, 0.0), output.Calls[0], "Mission Planner centres the tracker first");
            Assert.AreEqual(15, output.TrimPan);

            await WaitFor(() => output.Calls.Count > 1 && Math.Abs(output.Last.Pan - 45) < 0.2);
            Assert.AreEqual(TrackerMath.Aim(Base, vehicle.Value).Elevation, output.Last.Tilt, 0.01);

            // the vehicle flies to the south-west
            vehicle = Offset(Base, -800, -800) with { Alt = Base.Alt + 200 };
            await WaitFor(() => Math.Abs(output.Last.Pan - 225) < 0.2);

            vm.PanTrim = -20;
            vm.TiltReverse = true;
            Assert.AreEqual(-20, output.TrimPan, "the trim reaches the tracker at once");
            Assert.IsTrue(output.TiltReverse);

            vm.Tick();
            StringAssert.StartsWith(vm.BearingText, "225");
            Assert.AreNotEqual("—", vm.PanOutputText);

            // no position (link lost): the tracker stays where it was
            vehicle = null;
            await Task.Delay(100);
            var count = output.Calls.Count;
            await Task.Delay(100);
            Assert.AreEqual(count, output.Calls.Count);
        }
        finally
        {
            await vm.DisconnectAsync();
        }

        Assert.IsFalse(vm.IsTracking);
        Assert.IsTrue(output.Closed);
        Assert.IsTrue(vm.CanEdit);
        var after = output.Calls.Count;
        await Task.Delay(100);
        Assert.AreEqual(after, output.Calls.Count, "nothing is sent after Disconnect");
    }

    [TestMethod]
    public async Task WithoutATrackerHomeTheVehiclesHomeIsUsed()
    {
        var vehicle = Offset(Base, 0, 400) with { Alt = Base.Alt };
        var (vm, _) = Page(() => vehicle, vehicleHome: () => Base);
        Assert.AreEqual(90, vm.Aim()!.Value.Bearing, 0.1);
        vm.Tick();
        StringAssert.StartsWith(vm.TrackerHomeText, "Not set: the vehicle's home is used");

        var (none, _) = Page(() => vehicle, vehicleHome: () => null);
        Assert.IsNull(none.Aim(), "nowhere to point from");
        none.Tick();
        Assert.AreEqual("—", none.BearingText);
        await Task.CompletedTask;
    }

    [TestMethod]
    public async Task AMissingPortIsReportedAndNothingOpens()
    {
        var output = new RecordingTracker();
        var (vm, services) = Page(() => Base, output);
        vm.SelectedPort = "";
        await vm.ConnectCommand.ExecuteAsync(null);
        Assert.IsFalse(vm.IsTracking);
        Assert.AreEqual("Choose the serial port the tracker is on.", vm.Status);
        Assert.IsFalse(output.Initialised);
        Assert.AreEqual(1, ((ScriptedDialogs)services.Dialogs).Messages.Count);
    }

    [TestMethod]
    public async Task ADriverThatCannotOpenLeavesThePageDisconnected()
    {
        var output = new RecordingTracker { FailInit = true };
        var (vm, _) = Page(() => Base, output);
        vm.SelectedPort = "COM5";
        await vm.ConnectCommand.ExecuteAsync(null);
        Assert.IsFalse(vm.IsTracking);
        Assert.AreEqual("Could not open COM5.", vm.Status);
        Assert.IsTrue(output.Closed);
    }

    [TestMethod]
    public async Task FindTrimKeepsThePanTrimWithTheBestSignal()
    {
        var trims = new List<int>();
        var trim = 0;
        // the vehicle is heard best with the tracker trimmed to 47°
        var best = await PanTrimSearch.FindAsync(0, 360, t =>
            {
                trim = t;
                trims.Add(t);
            }, () => 60 - (float)Math.Abs(TrackerMath.Wrap180(trim - 47)),
            (_, _) => Task.CompletedTask);
        Assert.AreEqual(47, best);
        Assert.AreEqual(47, trims[^1]);
        Assert.AreEqual(-90, trims[0], "the first sweep starts a quarter turn left");
    }

    // ---- helpers ------------------------------------------------------------------------------------

    private static (AntennaTrackerViewModel Vm, AppServices Services) Page(Func<GeoPoint?> vehicle, RecordingTracker? output = null,
        Func<GeoPoint?>? vehicleHome = null)
    {
        var services = new AppServices(new InlineDispatcher(), new ScriptedDialogs(), new NoWindows());
        var vm = new AntennaTrackerViewModel(services, _ => output ?? new RecordingTracker(),
            (port, baud) => new SerialPort { _baseport = new CapturePort(), PortName = port, BaudRate = baud }, vehicle,
            vehicleHome ?? (() => null), TimeSpan.FromMilliseconds(10));
        return (vm, services);
    }

    private static GeoPoint Offset(GeoPoint p, double north, double east)
    {
        const double metresPerDegree = 6371008.8 * Math.PI / 180;
        return p with
        {
            Lat = p.Lat + north / metresPerDegree,
            Lng = p.Lng + east / (metresPerDegree * Math.Cos(p.Lat * Math.PI / 180)),
        };
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed > TimeSpan.FromSeconds(5))
                Assert.Fail("timed out");
            await Task.Delay(10);
        }
    }

    /// <summary>A driver that records what it is told.</summary>
    private sealed class RecordingTracker : ITrackerOutput
    {
        private readonly object _gate = new();
        private readonly List<(double Pan, double Tilt)> _calls = new();

        public List<(double Pan, double Tilt)> Calls
        {
            get
            {
                lock (_gate)
                    return _calls.ToList();
            }
        }

        public (double Pan, double Tilt) Last => Calls[^1];

        public bool Fail { get; set; }

        public bool FailInit { get; init; }

        public bool Initialised { get; private set; }

        public bool SetUp { get; private set; }

        public bool Closed { get; private set; }

        public SerialPort? ComPort { get; set; }
        public double TrimPan { get; set; }
        public double TrimTilt { get; set; }
        public int PanStartRange { get; set; }
        public int TiltStartRange { get; set; }
        public int PanEndRange { get; set; }
        public int TiltEndRange { get; set; }
        public int PanPWMRange { get; set; }
        public int TiltPWMRange { get; set; }
        public int PanPWMCenter { get; set; }
        public int TiltPWMCenter { get; set; }
        public int PanSpeed { get; set; }
        public int TiltSpeed { get; set; }
        public int PanAccel { get; set; }
        public int TiltAccel { get; set; }
        public bool PanReverse { get; set; }
        public bool TiltReverse { get; set; }

        public bool Init() => Initialised = !FailInit;

        public bool Setup() => SetUp = true;

        public bool Pan(double angle) => PanAndTilt(angle, 0);

        public bool Tilt(double angle) => PanAndTilt(0, angle);

        public bool PanAndTilt(double pan, double tilt)
        {
            if (Fail)
                throw new IOException("unplugged");
            lock (_gate)
                _calls.Add((pan, tilt));
            return true;
        }

        public bool Close() => Closed = true;
    }

    /// <summary>A serial port that keeps what is written to it.</summary>
    private sealed class CapturePort : ICommsSerial
    {
        public List<byte> Bytes { get; } = new();
        public StringBuilder Text { get; } = new();
        public Stream BaseStream { get; } = new MemoryStream();
        public int BaudRate { get; set; }
        public int BytesToRead => 0;
        public int BytesToWrite => 0;
        public int DataBits { get; set; } = 8;
        public bool DtrEnable { get; set; }
        public bool IsOpen { get; private set; }
        public string PortName { get; set; } = "";
        public int ReadBufferSize { get; set; }
        public int ReadTimeout { get; set; }
        public bool RtsEnable { get; set; }
        public int WriteBufferSize { get; set; }
        public int WriteTimeout { get; set; }
        public void Close() => IsOpen = false;
        public void DiscardInBuffer() { }
        public void Open() => IsOpen = true;
        public int Read(byte[] buffer, int offset, int count) => 0;
        public int ReadByte() => -1;
        public int ReadChar() => -1;
        public string ReadExisting() => "";
        public string ReadLine() => "";
        public void Write(string text) => Text.Append(text);
        public void Write(byte[] buffer, int offset, int count) => Bytes.AddRange(buffer.Skip(offset).Take(count));
        public void WriteLine(string text) => Text.Append(text).Append('\n');
        public void toggleDTR() { }
        public void Dispose() { }
    }
}
