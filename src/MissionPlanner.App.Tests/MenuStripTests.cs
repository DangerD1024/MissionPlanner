using MissionPlanner.App.Core.ViewModels;
using MissionPlanner.App.Tests.FlightData;
using MissionPlanner.Utilities;

namespace MissionPlanner.App.Tests;

/// <summary>The top menu hidden for more map, and Mission Planner's "Menu" strip that brings it back.</summary>
[TestClass]
[DoNotParallelize]
public class MenuStripTests
{
    [TestCleanup]
    public void Cleanup() => Settings.Instance.Remove(ShellViewModel.MenuHiddenKey);

    [TestMethod]
    public void HiddenMenuIsRememberedAndShownAgain()
    {
        Settings.Instance.Remove(ShellViewModel.MenuHiddenKey);
        var shell = new ShellViewModel(FakeUi.Services(out _));
        Assert.IsFalse(shell.IsMenuHidden, "shown by default");

        shell.HideMenuCommand.Execute(null);
        Assert.IsTrue(shell.IsMenuHidden);
        Assert.IsTrue(Settings.Instance.GetBoolean(ShellViewModel.MenuHiddenKey));

        // the next start keeps it hidden
        var again = new ShellViewModel(FakeUi.Services(out _));
        Assert.IsTrue(again.IsMenuHidden);

        // the strip shows it, Ctrl+M toggles it
        again.ShowMenuCommand.Execute(null);
        Assert.IsFalse(again.IsMenuHidden);
        Assert.IsFalse(Settings.Instance.GetBoolean(ShellViewModel.MenuHiddenKey));
        again.ToggleMenuCommand.Execute(null);
        Assert.IsTrue(again.IsMenuHidden);
        again.ToggleMenuCommand.Execute(null);
        Assert.IsFalse(again.IsMenuHidden);
    }

    [TestMethod]
    public void ScreensAndTheLinkStillWorkWithTheMenuHidden()
    {
        var shell = new ShellViewModel(FakeUi.Services(out _)) { IsMenuHidden = true };

        // F3 / F4 and the other hotkeys go through the same commands as the hidden buttons
        shell.NavigateCommand.Execute(Screen.Plan);
        Assert.IsTrue(shell.IsPlan);
        shell.NavigateCommand.Execute(Screen.Config);
        Assert.IsTrue(shell.IsConfig);
        shell.Tick();

        // the strip shows the link's state from the same connection bar (F12 connects)
        Assert.IsTrue(shell.Connection.CanEditLink);
        Assert.IsFalse(shell.Connection.IsConnected);
        Assert.IsTrue(shell.ConnectHotkeyCommand.CanExecute(null));
        Assert.IsTrue(shell.IsMenuHidden, "navigating leaves the menu hidden");
    }
}
