using System.Collections.ObjectModel;
using MissionPlanner.App.Core.Links;
using MissionPlanner.App.Core.ViewModels;

namespace MissionPlanner.App.Tests;

/// <summary>Device names in the port list (issue #7).</summary>
[TestClass]
public class SerialPortDescriptionTests
{
    [TestMethod]
    [DataRow("Standard Serial over Bluetooth link (COM3)", null, "BTHMODEM", "COM3", "Standard Serial over Bluetooth link")]
    // the generic CDC driver's name says nothing; the device's own interface string does
    [DataRow("USB Serial Device (COM49)", "ArduPilot MAVLink", "usbser", "COM49", "ArduPilot MAVLink")]
    [DataRow("USB Serial Device (COM48)", "ArduPilot SLCAN", "usbser", "COM48", "ArduPilot SLCAN")]
    // a vendor driver's own name is kept
    [DataRow("Silicon Labs CP210x USB to UART Bridge (COM5)", "CP2102 USB to UART Bridge Controller", "silabser", "COM5", "Silicon Labs CP210x USB to UART Bridge")]
    [DataRow(null, "ArduPilot MAVLink", "usbser", "COM9", "ArduPilot MAVLink")]
    [DataRow("COM7", null, null, "COM7", null)]
    [DataRow(null, null, null, "COM8", null)]
    [DataRow("Communications Port", null, "Serial", "COM1", "Communications Port")]
    public void ChoosesTheMostTellingName(string? friendly, string? bus, string? service, string port, string? expected) =>
        Assert.AreEqual(expected, SerialPortDescriptions.Choose(friendly, bus, service, port));

    [TestMethod]
    public void LabelShowsPortAndDevice()
    {
        Assert.AreEqual("COM49 — ArduPilot MAVLink", SerialPortDescriptions.Format("COM49", "ArduPilot MAVLink"));
        Assert.AreEqual("COM4", SerialPortDescriptions.Format("COM4", null));
        Assert.AreEqual("TCP", SerialPortDescriptions.Format("TCP", " "));
    }

    [TestMethod]
    public void NetworkEntriesAndUnknownPortsStayBare()
    {
        SerialPortDescriptions.Refresh();
        Assert.AreEqual("TCP", SerialPortDescriptions.Label("TCP"));
        Assert.AreEqual("UDPCl", SerialPortDescriptions.Label("UDPCl"));
        Assert.AreEqual("COM250", SerialPortDescriptions.Label("COM250"));
        Assert.AreEqual("", SerialPortDescriptions.Label(null));
    }

    [TestMethod]
    public void ScanNeverThrowsAndNamesOnlyPorts()
    {
        var found = SerialPortDescriptions.Refresh();
        foreach (var (port, text) in found)
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(text), port);
            if (OperatingSystem.IsWindows())
                StringAssert.StartsWith(port, "COM");
        }
    }

    [TestMethod]
    public void WindowsNamesEveryKnownComPort()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Inconclusive("Windows only");
        // devices plugged in before count too, so this checks the SetupAPI reading without hardware attached
        var all = SerialPortDescriptions.ScanWindows(includeAbsent: true);
        foreach (var (port, text) in all)
        {
            Console.WriteLine(SerialPortDescriptions.Format(port, text));
            StringAssert.StartsWith(port, "COM");
            Assert.IsFalse(text.EndsWith("(" + port + ")", StringComparison.OrdinalIgnoreCase), text);
        }
    }

    [TestMethod]
    public void PluggedInPortsJoinTheListInPlace()
    {
        var list = new ObservableCollection<string> { "COM3", "COM4", "TCP", "UDP", "UDPCl" };
        var com4 = list[1];
        var changes = 0;
        list.CollectionChanged += (_, _) => changes++;

        ConnectionViewModel.SyncPorts(list, ["COM3", "COM4", "COM49", "TCP", "UDP", "UDPCl"]);
        CollectionAssert.AreEqual(new[] { "COM3", "COM4", "COM49", "TCP", "UDP", "UDPCl" }, list);
        Assert.AreEqual(1, changes, "only the new port is inserted; the others (and the selection) stay");
        Assert.AreSame(com4, list[1]);

        ConnectionViewModel.SyncPorts(list, ["COM4", "COM49", "TCP", "UDP", "UDPCl"]);
        CollectionAssert.AreEqual(new[] { "COM4", "COM49", "TCP", "UDP", "UDPCl" }, list);

        ConnectionViewModel.SyncPorts(list, ["COM10", "TCP", "UDP", "UDPCl"]);
        CollectionAssert.AreEqual(new[] { "COM10", "TCP", "UDP", "UDPCl" }, list);
    }

    [TestMethod]
    public void PortSignatureIgnoresOrder() =>
        Assert.AreEqual(ConnectionViewModel.PortSignature(["COM4", "COM3"]), ConnectionViewModel.PortSignature(["COM3", "COM4"]));
}
