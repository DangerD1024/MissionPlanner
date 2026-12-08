using System.Net;
using System.Net.Sockets;
using MissionPlanner.App.Core.Links;
using MissionPlanner.App.Core.Services;
using MissionPlanner.App.Core.ViewModels.ConfigScreens;
using MissionPlanner.App.Core.ViewModels.SetupScreens.Calibration;
using ParamOption = MissionPlanner.App.Core.ViewModels.SetupScreens.Calibration.ParamOption;

namespace MissionPlanner.App.Tests.ConfigScreens;

/// <summary>
/// SETTINGS > Ask before writing parameters: on (the default) every parameter page asks before writing, off they
/// write straight away, against a scripted vehicle over TCP.
/// </summary>
[TestClass]
public class AskBeforeWritingTests
{
    private bool _saved;

    [TestInitialize]
    public void Init() => _saved = ParamWriteFlow.ConfirmWrites;

    [TestCleanup]
    public void Cleanup() => ParamWriteFlow.ConfirmWrites = _saved;

    private static async Task<(AppServices Services, FakeDialogs Dialogs, ParamVehicle Vehicle, TcpClient Client)> ConnectAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var (services, dialogs, _) = ParamTestSupport.CreateServices();

        var accept = listener.AcceptTcpClientAsync();
        var connecting = services.Session.ConnectAsync(LinkSpec.Tcp("127.0.0.1", port), getParams: false);
        var client = await accept;
        listener.Stop();
        var vehicle = new ParamVehicle(client.GetStream(), [("BATT_CAPACITY", 3300), ("WPNAV_SPEED", 1000), ("FENCE_ENABLE", 0)]);
        await connecting;
        await services.Params.RefreshAsync();
        return (services, dialogs, vehicle, client);
    }

    [TestMethod]
    public void IsOnByDefault()
    {
        MissionPlanner.Utilities.Settings.Instance.Remove(ParamWriteFlow.ConfirmKey);
        Assert.IsTrue(ParamWriteFlow.ConfirmWrites);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task OnTheParameterPagesAskAndACancelWritesNothing()
    {
        var (services, dialogs, vehicle, client) = await ConnectAsync();
        await using var _ = vehicle;
        using var __ = client;
        try
        {
            ParamWriteFlow.ConfirmWrites = true;
            var edits = new ParamEditBuffer();
            edits.Set("BATT_CAPACITY", 5200, 3300);

            // standard / advanced params and tuning: the plain question
            dialogs.ConfirmAnswer = false;
            Assert.AreEqual(0, (await ParamWriteFlow.WriteAsync(services, edits)).Count);
            Assert.AreEqual(1, dialogs.Confirms.Count);
            Assert.AreEqual("Confirm Parameter Changes", dialogs.Confirms[0].Title);
            Assert.IsTrue(vehicle.Sets.IsEmpty);
            Assert.AreEqual(1, edits.Count, "the edit stays queued");

            dialogs.ConfirmAnswer = true;
            CollectionAssert.AreEqual(new[] { "BATT_CAPACITY" }, (await ParamWriteFlow.WriteAsync(services, edits)).ToArray());
            Assert.AreEqual(2, dialogs.Confirms.Count);
            Assert.AreEqual(5200f, vehicle.Value("BATT_CAPACITY"));

            // a setup page's list of values asks too
            var status = new StatusLine();
            var choice = new ParamChoiceViewModel(services, status, "Fence", "FENCE_ENABLE",
                [new ParamOption(0, "Disabled"), new ParamOption(1, "Enabled")]);
            choice.Refresh();
            dialogs.ConfirmAnswer = false;
            choice.Selected = choice.Options.Single(o => o.Value == 1);
            Assert.AreEqual(3, dialogs.Confirms.Count);
            Assert.AreEqual(0f, vehicle.Value("FENCE_ENABLE"));
        }
        finally
        {
            await services.Session.DisconnectAsync();
        }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task OffEveryParameterPageWritesWithoutAsking()
    {
        var (services, dialogs, vehicle, client) = await ConnectAsync();
        await using var _ = vehicle;
        using var __ = client;
        try
        {
            ParamWriteFlow.ConfirmWrites = false;
            dialogs.ConfirmAnswer = false; // a question would stop the write

            // standard / advanced params and tuning
            var edits = new ParamEditBuffer();
            edits.Set("BATT_CAPACITY", 5200, 3300);
            CollectionAssert.AreEqual(new[] { "BATT_CAPACITY" }, (await ParamWriteFlow.WriteAsync(services, edits)).ToArray());
            Assert.AreEqual(5200f, vehicle.Value("BATT_CAPACITY"));
            Assert.AreEqual(0, edits.Count);

            // the full list and tree
            edits.Set("WPNAV_SPEED", 800, 1000);
            CollectionAssert.AreEqual(new[] { "WPNAV_SPEED" }, (await ParamWriteFlow.WriteAsync(services, edits, canSkipConfirm: true)).ToArray());
            Assert.AreEqual(800f, vehicle.Value("WPNAV_SPEED"));

            // a setup page's list of values
            var status = new StatusLine();
            var choice = new ParamChoiceViewModel(services, status, "Fence", "FENCE_ENABLE",
                [new ParamOption(0, "Disabled"), new ParamOption(1, "Enabled")]);
            choice.Refresh();
            choice.Selected = choice.Options.Single(o => o.Value == 1);
            for (var i = 0; i < 200 && vehicle.Value("FENCE_ENABLE") != 1f; i++)
                await Task.Delay(20);
            Assert.AreEqual(1f, vehicle.Value("FENCE_ENABLE"));

            Assert.AreEqual(0, dialogs.Confirms.Count, "nothing asked");
            Assert.AreEqual(0, dialogs.Options.Count);
            Assert.IsFalse(dialogs.Messages.Any(m => m.Kind == MessageKind.Error), string.Join("; ", dialogs.Messages));
        }
        finally
        {
            await services.Session.DisconnectAsync();
        }
    }

    [TestMethod]
    public void TheSettingsPageSwitchesIt()
    {
        var (services, _, _) = ParamTestSupport.CreateServices();
        ParamWriteFlow.ConfirmWrites = true;
        var page = new PlannerSettingsViewModel(services);
        Assert.IsTrue(page.ConfirmParamWrites);

        page.ConfirmParamWrites = false;
        Assert.IsFalse(ParamWriteFlow.ConfirmWrites);

        page.ConfirmParamWrites = true;
        Assert.IsTrue(ParamWriteFlow.ConfirmWrites);
    }
}
