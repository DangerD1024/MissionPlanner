using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using MissionPlanner.App.Core.Services;
using MissionPlanner.App.Core.Session;
using MissionPlanner.App.Core.ViewModels;
using MissionPlanner.App.Core.ViewModels.SetupScreens;
using MissionPlanner.App.Tests.ConfigScreens;
using MissionPlanner.App.Tests.FlightData;

namespace MissionPlanner.App.Tests;

/// <summary>
/// Connect does not wait for the parameters (as in the Titan Dynamics fork): the link is up as soon as the vehicle
/// answers, the list downloads in the background with its progress in the connection bar, and the pages that need
/// parameters appear when it arrives.
/// </summary>
[TestClass]
public class BackgroundParamDownloadTests
{
    private static readonly (string, float)[] Params =
        [("BATT_CAPACITY", 3300), ("SERVO1_FUNCTION", 33), ("SERVO1_MIN", 1100), ("SERVO1_TRIM", 1500), ("SERVO1_MAX", 1900)];

    private static async Task WaitFor(Func<bool> condition, string what, int ms = 15000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > ms)
                Assert.Fail("timed out waiting for " + what);
            await Task.Delay(20);
        }
    }

    private static async Task<(AppServices Services, ConnectionViewModel Bar, ParamVehicle Vehicle, TcpClient Client)> ConnectSlowAsync(
        TaskCompletionSource gate)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var services = FakeUi.Services(out var ui);
        ui.PromptAnswer = "127.0.0.1:" + port;
        var bar = new ConnectionViewModel(services) { SelectedPort = ConnectionViewModel.Tcp };

        var accept = listener.AcceptTcpClientAsync();
        var connecting = bar.ToggleConnectCommand.ExecuteAsync(null);
        var client = await accept;
        listener.Stop();
        var vehicle = new ParamVehicle(client.GetStream(), Params) { ListGate = gate };
        await connecting;
        return (services, bar, vehicle, client);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task TheLinkIsUsableWhileTheParametersDownload()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (services, bar, vehicle, client) = await ConnectSlowAsync(gate);
        await using var _ = vehicle;
        using var __ = client;
        try
        {
            // connected before a single parameter has arrived
            Assert.IsTrue(services.Session.IsConnected);
            Assert.AreEqual(LinkState.Connected, bar.State);
            Assert.AreEqual("DISCONNECT", bar.ConnectText);
            await WaitFor(() => vehicle.ListRequests > 0, "the parameter list request");
            Assert.AreEqual(0, services.Params.Count);
            Assert.IsFalse(bar.AfterConnect.IsCompleted, "the download runs behind the connect");

            // the download shows in the connection bar instead of the vehicle list
            await WaitFor(() => services.Params.IsDownloading, "the download to show");
            Assert.IsTrue(bar.IsLoadingParams);
            Assert.IsTrue(bar.ShowProgress);
            Assert.IsFalse(bar.IsBusy, "not connecting any more");
            Assert.IsFalse(bar.ShowVehicles);
            Assert.IsFalse(string.IsNullOrEmpty(bar.ProgressText));

            // the screens work meanwhile: SETUP offers what needs only the link, the parameter pages come later
            var setup = new SetupViewModel(services);
            setup.OnShown();
            Assert.IsTrue(setup.VisibleItems.Any(i => i.Title == "RTK/GPS Inject"));
            Assert.IsFalse(setup.VisibleItems.Any(i => i.Title == "Servo Output"));

            // and the link carries commands while the list is still coming
            var v = services.Session.Vehicle;
            await Task.Run(() => services.Session.Mav.doCommand(v.sysid, v.compid, MAVLink.MAV_CMD.REQUEST_MESSAGE,
                (float)MAVLink.MAVLINK_MSG_ID.AUTOPILOT_VERSION, 0, 0, 0, 0, 0, 0, false));
            Assert.IsTrue(services.Session.IsConnected);

            gate.SetResult();
            await bar.AfterConnect.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.AreEqual(Params.Length, services.Params.Count);
            Assert.AreEqual(1500.0, services.Params.Get("SERVO1_TRIM"));
            Assert.IsFalse(services.Params.IsDownloading);
            Assert.IsFalse(bar.IsLoadingParams);
            Assert.IsFalse(bar.ShowProgress);
            Assert.IsTrue(bar.ShowVehicles, "the vehicle list is back");
            Assert.AreEqual("", bar.ProgressText);
            Assert.IsTrue(setup.VisibleItems.Any(i => i.Title == "Servo Output"), "the parameter pages appear when the list arrives");
        }
        finally
        {
            gate.TrySetResult();
            await services.Session.DisconnectAsync();
        }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task DisconnectStopsTheDownload()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (services, bar, vehicle, client) = await ConnectSlowAsync(gate);
        await using var _ = vehicle;
        using var __ = client;
        try
        {
            await WaitFor(() => services.Params.IsDownloading, "the download to start");

            var sw = Stopwatch.StartNew();
            await bar.ToggleConnectCommand.ExecuteAsync(null);
            var disconnected = sw.ElapsedMilliseconds;
            await bar.AfterConnect.WaitAsync(TimeSpan.FromSeconds(30));
            // the library notices the cancel between packet reads (about 2 s when nothing arrives); never the 4 s
            // retries of a whole list
            Assert.IsTrue(sw.ElapsedMilliseconds < 20000, $"disconnected after {disconnected} ms, the download stopped after {sw.ElapsedMilliseconds} ms");

            Assert.AreEqual(LinkState.Disconnected, services.Session.State);
            Assert.IsFalse(services.Params.IsDownloading);
            Assert.IsFalse(bar.IsLoadingParams);
            Assert.IsFalse(bar.ShowProgress);
        }
        finally
        {
            gate.TrySetResult();
            await services.Session.DisconnectAsync();
        }
    }
}
