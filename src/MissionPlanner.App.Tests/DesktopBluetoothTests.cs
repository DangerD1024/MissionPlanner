using MissionPlanner.App.Core.Links;
using MissionPlanner.App.Core.Links.Bluetooth;
using MissionPlanner.App.Core.ViewModels;
using MissionPlanner.App.Tests.FlightData;
using MissionPlanner.Utilities;

namespace MissionPlanner.App.Tests;

/// <summary>
/// Bluetooth LE on the desktop (Windows): the scan merging advertisements and scan responses, writes cut to
/// the MTU, the device picker, and BLE devices in the connect bar's port box.
/// </summary>
[TestClass]
public class DesktopBluetoothTests
{
    private static readonly Guid Nus = Guid.Parse("6E400001-B5A3-F393-E0A9-E50E24DCCA9E");
    private static readonly Guid Battery = Guid.Parse("0000180F-0000-1000-8000-00805F9B34FB");
    private static readonly BluetoothAddress BridgeAddress = BluetoothAddress.From(BluetoothKind.Ble, "24:0A:C4:00:11:22");
    private static readonly BluetoothDeviceInfo Bridge = new(BridgeAddress, "MP-Bridge-1A2B", false);

    [TestCleanup]
    public void Cleanup()
    {
        Settings.Instance.Remove(ConnectionViewModel.BleDevicesKey);
        Settings.Instance.Remove("comport");
        LinkFactory.BluetoothHost = null;
    }

    [TestMethod]
    public void TheNameAndTheServiceMayArriveInDifferentPackets()
    {
        var tracker = new BleAdvertisementTracker();
        // the advertisement: the 128-bit Nordic UART UUID fills it, no name
        var first = tracker.Add(BridgeAddress, null, [Nus]);
        Assert.IsNotNull(first, "a serial service is enough to list it");
        Assert.IsNull(first.Name);
        Assert.IsNull(tracker.Add(BridgeAddress, null, [Nus]), "heard again: not listed twice");

        // the scan response: the name
        var named = tracker.Add(BridgeAddress, "MP-Bridge-1A2B", null);
        Assert.AreEqual("MP-Bridge-1A2B", named!.Name);
        Assert.IsNull(tracker.Add(BridgeAddress, "MP-Bridge-1A2B", []));
        Assert.AreEqual("Nordic UART", tracker.ProfileOf(BridgeAddress)!.Name);

        Assert.IsTrue(named.HasSerialService);

        // a named device without a known service is reported (a flight controller may not advertise it), marked as such
        var other = BluetoothAddress.From(BluetoothKind.Ble, "11:22:33:44:55:66");
        var headphones = tracker.Add(other, "Headphones", [Battery])!;
        Assert.IsFalse(headphones.HasSerialService);
        Assert.IsFalse(headphones.LooksLikeSerial, "not listed unless Show all");
        Assert.IsNull(tracker.Add(other, null, null));

        // nameless and without a serial service (beacons, random addresses): never
        Assert.IsNull(tracker.Add(BluetoothAddress.From(BluetoothKind.Ble, "77:22:33:44:55:66"), null, [Battery]));

        // a SpeedyBee flight controller: its name first, its service (if ever) later
        var fc = BluetoothAddress.From(BluetoothKind.Ble, "24:0A:C4:00:11:99");
        var speedy = tracker.Add(fc, "SpeedyBee F405 Wing", null)!;
        Assert.IsFalse(speedy.HasSerialService);
        Assert.IsTrue(speedy.LooksLikeSerial, "listed by its name");
        Assert.IsTrue(tracker.Add(fc, null, [Guid.Parse("0000ABF0-0000-1000-8000-00805F9B34FB")])!.HasSerialService);
        Assert.IsNull(tracker.Add(fc, null, [Guid.Parse("0000ABF0-0000-1000-8000-00805F9B34FB")]));
    }

    [TestMethod]
    public void FlightControllerModulesAreKnownByServiceOrName()
    {
        Assert.AreEqual("SpeedyBee Type 2", BleSerialProfile.Find([Guid.Parse("0000ABF0-0000-1000-8000-00805F9B34FB")])!.Name);
        var type1 = BleSerialProfile.Find([Guid.Parse("00001000-0000-1000-8000-00805F9B34FB")])!;
        Assert.AreEqual("SpeedyBee Type 1", type1.Name);
        Assert.AreEqual(Guid.Parse("00001001-0000-1000-8000-00805F9B34FB"), type1.Write);
        Assert.AreEqual(Guid.Parse("00001002-0000-1000-8000-00805F9B34FB"), type1.Notify);
        StringAssert.Contains(BleSerialProfile.KnownNames, "SpeedyBee Type 2");

        foreach (var name in new[] { "MP-Bridge-1A2B", "SpeedyBee F7", "Mamba MK4", "HC-08", "JDY-23", "HMSoft", "BT05", "ESP32-MAV" })
            Assert.IsTrue(BleSerialProfile.IsSerialName(name), name);
        foreach (var name in new[] { "Galaxy Buds", "LE-Bose", "", null })
            Assert.IsFalse(BleSerialProfile.IsSerialName(name), name ?? "null");
    }

    [TestMethod]
    public void SmallWriteModulesGetTwentyBytesApart()
    {
        var nus = BleSerialProfile.Find([Nus])!;
        Assert.AreEqual((512, TimeSpan.Zero), BleWrites.Plan(nus, 517), "an attribute holds 512 bytes at most");
        Assert.AreEqual((20, TimeSpan.Zero), BleWrites.Plan(nus, 23), "no MTU agreed: 20 bytes");
        Assert.AreEqual((20, TimeSpan.Zero), BleWrites.Plan(null, 0));
        var hm10 = BleSerialProfile.Find([Guid.Parse("0000FFE0-0000-1000-8000-00805F9B34FB")])!;
        Assert.IsTrue(hm10.SmallWrites);
        Assert.AreEqual((20, BleWrites.SmallWritePause), BleWrites.Plan(hm10, 247), "CC2541: 20 bytes, paced, whatever the MTU");
        Assert.AreEqual(TimeSpan.FromMilliseconds(30), BleWrites.SmallWritePause);
    }

    [TestMethod]
    public void WritesAreCutToTheMtuLessTheAttHeader()
    {
        Assert.AreEqual(512, BleWrites.PayloadSize(517), "the bridge asks for MTU 517; an attribute holds 512");
        Assert.AreEqual(20, BleWrites.PayloadSize(23));
        Assert.AreEqual(20, BleWrites.PayloadSize(0), "an unknown MTU is the default 23");
        Assert.AreEqual(244, BleWrites.PayloadSize(247));

        CollectionAssert.AreEqual(new[] { (10, 514), (524, 486) }, BleWrites.Split(10, 1000, 514).ToArray());
        CollectionAssert.AreEqual(new[] { (0, 20), (20, 20), (40, 5) }, BleWrites.Split(0, 45, 20).ToArray());
        Assert.AreEqual(0, BleWrites.Split(0, 0, 20).Count());
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => BleWrites.Split(0, 10, 0).ToList());
    }

    [TestMethod]
    public void RememberedDevicesKeepTheirNamesAndOrder()
    {
        var memory = BleDeviceMemory.Parse(null);
        Assert.AreEqual(0, memory.Devices.Count);
        memory.Remember(Bridge);
        var hm10 = new BluetoothDeviceInfo(BluetoothAddress.From(BluetoothKind.Ble, "A4:C1:38:00:00:01"), "HMSoft", false);
        memory.Remember(hm10);
        Assert.AreEqual(hm10, memory.Devices[0], "the last one used comes first");

        // seen again without a name: it keeps the one it had
        memory.Remember(new BluetoothDeviceInfo(BridgeAddress, null, false));
        Assert.AreEqual("MP-Bridge-1A2B", memory.Devices[0].Name);
        Assert.AreEqual(2, memory.Devices.Count);

        var back = BleDeviceMemory.Parse(memory.ToString());
        CollectionAssert.AreEqual(memory.Devices.ToList(), back.Devices.ToList());
        Assert.AreEqual("MP-Bridge-1A2B · Bluetooth LE", back.Label(back.Devices[0]));
        Assert.AreEqual(BridgeAddress, back.FindByLabel("MP-Bridge-1A2B · Bluetooth LE")!.Address);
        Assert.IsNull(back.FindByLabel("COM3"));

        // two bridges with the same name are told apart by address
        var twin = new BluetoothDeviceInfo(BluetoothAddress.From(BluetoothKind.Ble, "24:0A:C4:00:11:33"), "MP-Bridge-1A2B", false);
        back.Remember(twin);
        Assert.AreEqual("MP-Bridge-1A2B · Bluetooth LE (24-0A-C4-00-11-33)", back.Label(twin));
        Assert.AreEqual(twin, back.FindByLabel(back.Label(twin)));

        for (var i = 0; i < 10; i++)
            back.Remember(new BluetoothDeviceInfo(BluetoothAddress.From(BluetoothKind.Ble, $"00:00:00:00:00:{i:X2}"), "x" + i, false));
        Assert.AreEqual(BleDeviceMemory.Max, back.Devices.Count);

        // a name with the separators does not break the saved list
        var odd = BleDeviceMemory.Parse("");
        odd.Remember(new BluetoothDeviceInfo(BridgeAddress, "a|b=c", false));
        Assert.AreEqual("a b c", BleDeviceMemory.Parse(odd.ToString()).Devices.Single().Name);
    }

    [TestMethod]
    [Timeout(10000)]
    public async Task ThePickerListsSerialDevicesAndClosesWithTheChoice()
    {
        var host = new DesktopBle();
        var picker = new BluetoothScanViewModel(FakeUi.Services(out _), host);
        var closed = (bool?)null;
        picker.CloseRequested += (_, ok) => closed = ok;
        Assert.IsFalse(picker.ConnectCommand.CanExecute(null), "nothing to connect to yet");

        picker.OnShown();
        await host.Scanning.Task;
        Assert.IsTrue(picker.IsScanning);
        host.Found(new BluetoothDeviceInfo(BridgeAddress, null, false) { HasSerialService = true });
        host.Found(Bridge); // its name arrived (in a packet without the service)
        host.Found(new BluetoothDeviceInfo(BluetoothAddress.From(BluetoothKind.Classic, "98:D3:31:FB:12:34"), "HC-06", true));
        var headphones = new BluetoothDeviceInfo(BluetoothAddress.From(BluetoothKind.Ble, "11:22:33:44:55:66"), "Headphones", false);
        host.Found(headphones);
        var fc = new BluetoothDeviceInfo(BluetoothAddress.From(BluetoothKind.Ble, "24:0A:C4:00:11:99"), "SpeedyBee F405 Wing", false);
        host.Found(fc);
        CollectionAssert.AreEqual(new[] { Bridge with { HasSerialService = true }, fc }, picker.Devices.ToList(),
            "the bridge (renamed when its name came, still known to offer the service) and the flight controller by its name; " +
            "classic devices are COM ports here, headphones are hidden");
        Assert.AreEqual(Bridge with { HasSerialService = true }, picker.Selected);
        Assert.IsTrue(picker.ConnectCommand.CanExecute(null));

        picker.ShowAll = true;
        CollectionAssert.Contains(picker.Devices.ToList(), headphones, "Show all lists every named device");
        Assert.AreEqual(Bridge with { HasSerialService = true }, picker.Selected, "the choice stays");
        picker.ShowAll = false;
        Assert.AreEqual(2, picker.Devices.Count);

        picker.ConnectCommand.Execute(null);
        Assert.IsTrue(closed);
        Assert.AreEqual(BridgeAddress, picker.Result!.Address);
        await picker.Scanning;
        Assert.IsFalse(picker.IsScanning, "the scan stops when the picker closes");
        Assert.IsTrue(host.ScanCancelled);
    }

    [TestMethod]
    [Timeout(10000)]
    public async Task ThePickerSaysWhenBluetoothIsOff()
    {
        var host = new DesktopBle { Enabled = false };
        var picker = new BluetoothScanViewModel(FakeUi.Services(out _), host);
        await picker.ScanAsync();
        Assert.IsFalse(picker.IsScanning);
        StringAssert.Contains(picker.Status, "switched off");
        Assert.IsFalse(host.Scanning.Task.IsCompleted, "no scan started");

        picker.CancelCommand.Execute(null);
    }

    [TestMethod]
    public void WithoutBluetoothThePortBoxIsUnchanged()
    {
        var vm = new ConnectionViewModel(FakeUi.Services(out _));
        Assert.IsFalse(vm.HasBluetooth);
        Assert.IsFalse(vm.Ports.Contains(vm.BleScanEntry));
        CollectionAssert.IsSubsetOf(new[] { ConnectionViewModel.Tcp, ConnectionViewModel.Udp, ConnectionViewModel.UdpClient }, vm.Ports.ToList());
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task ThePortBoxScansForBluetoothLeAndRemembersTheDevice()
    {
        var host = new DesktopBle();
        LinkFactory.BluetoothHost = host;
        var services = FakeUi.Services(out var ui);
        var vm = new ConnectionViewModel(services, host);
        Assert.IsTrue(vm.HasBluetooth);
        Assert.IsTrue(vm.Ports.Contains(vm.BleScanEntry), string.Join(", ", vm.Ports));
        Assert.IsTrue(vm.Ports.IndexOf(vm.BleScanEntry) < vm.Ports.IndexOf(ConnectionViewModel.Tcp), "beside the serial ports, before the network links");

        vm.SelectedPort = vm.BleScanEntry;
        Assert.IsFalse(vm.IsSerial, "no baud rate for Bluetooth LE");

        // the picker opens, finds the bridge, the user picks it
        ui.DialogAnswer = async page =>
        {
            var picker = (BluetoothScanViewModel)page;
            picker.OnShown();
            await host.Scanning.Task;
            host.Found(Bridge);
            picker.ConnectCommand.Execute(null);
            return true;
        };
        await vm.ToggleConnectCommand.ExecuteAsync(null);
        Assert.AreEqual(1, ui.Dialogs.Count);
        Assert.AreEqual(BridgeAddress, host.Connected, "the link opened through the Bluetooth host");

        // the device stays in the port box, selected, for the next connect without a scan
        const string label = "MP-Bridge-1A2B · Bluetooth LE";
        Assert.AreEqual(label, vm.SelectedPort);
        Assert.IsTrue(vm.Ports.Contains(label));
        Assert.IsFalse(vm.IsSerial);
        Assert.AreEqual(label, Settings.Instance["comport"]);
        StringAssert.Contains(Settings.Instance[ConnectionViewModel.BleDevicesKey], "24-0A-C4-00-11-22=MP-Bridge-1A2B");

        var again = new ConnectionViewModel(services, host);
        Assert.AreEqual(label, again.SelectedPort, "listed and chosen again after a restart");
        host.Connected = null;
        await again.ToggleConnectCommand.ExecuteAsync(null);
        Assert.AreEqual(1, ui.Dialogs.Count, "a remembered device connects without the picker");
        Assert.AreEqual(BridgeAddress, host.Connected);

        // the connect bar's Bluetooth button opens the picker whatever port is chosen
        again.SelectedPort = ConnectionViewModel.Tcp;
        host.Connected = null;
        var fc = new BluetoothDeviceInfo(BluetoothAddress.From(BluetoothKind.Ble, "24:0A:C4:00:11:99"), "SpeedyBee F405 Wing", false);
        ui.DialogAnswer = page =>
        {
            var picker = (BluetoothScanViewModel)page;
            picker.Add(fc);
            picker.ConnectCommand.Execute(null);
            return Task.FromResult(true);
        };
        await again.ConnectBluetoothCommand.ExecuteAsync(null);
        Assert.AreEqual(2, ui.Dialogs.Count);
        Assert.AreEqual(fc.Address, host.Connected);
        Assert.AreEqual("SpeedyBee F405 Wing · Bluetooth LE", again.SelectedPort);
    }

    /// <summary>A Windows-like Bluetooth LE host: no classic devices; scans until cancelled; connecting fails (no vehicle here).</summary>
    private sealed class DesktopBle : IBluetoothHost
    {
        private Action<BluetoothDeviceInfo>? _found;

        public bool Enabled { get; set; } = true;

        public TaskCompletionSource Scanning { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool ScanCancelled { get; private set; }

        public BluetoothAddress? Connected { get; set; }

        public bool SupportsClassic => false;

        public bool IsEnabled => Enabled;

        public Task<bool> RequestPermissionAsync() => Task.FromResult(true);

        public IReadOnlyList<BluetoothDeviceInfo> PairedDevices() => [];

        public async Task ScanAsync(Action<BluetoothDeviceInfo> found, CancellationToken cancel)
        {
            _found = found;
            Scanning.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancel);
            }
            finally
            {
                ScanCancelled = cancel.IsCancellationRequested;
            }
        }

        public void Found(BluetoothDeviceInfo device) => _found!(device);

        public IBluetoothChannel Connect(BluetoothAddress address, TimeSpan timeout)
        {
            Connected = address;
            throw new IOException("Bluetooth LE: no answer from the device.");
        }
    }
}
