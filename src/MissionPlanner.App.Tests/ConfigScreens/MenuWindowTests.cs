using MissionPlanner.App.Core.ViewModels.ConfigScreens;

namespace MissionPlanner.App.Tests.ConfigScreens;

/// <summary>Right-click a menu page › Open in a new window.</summary>
[TestClass]
public class MenuWindowTests
{
    [TestMethod]
    public void APageOpensInItsOwnWindowAsANewCopy()
    {
        var (services, _, windows) = ParamTestSupport.CreateServices();
        var config = new ConfigViewModel(services);
        config.OnShown();
        var item = config.SelectedItem!;
        var inMenu = item.GetPage();

        config.OpenInWindowCommand.Execute(item);
        config.OpenInWindowCommand.Execute(item);

        Assert.AreEqual(2, windows.Shown.Count, "the same page can be open in several windows");
        Assert.AreNotSame(inMenu, windows.Shown[0], "the window has its own copy; the menu keeps showing its page");
        Assert.AreNotSame(windows.Shown[0], windows.Shown[1]);
        Assert.AreEqual(item.Title, windows.Shown[0].Title);
        Assert.AreSame(inMenu, config.Content, "the main window's page is unchanged");

        var header = config.Items.FirstOrDefault(i => i.IsHeader);
        if (header != null)
        {
            config.OpenInWindowCommand.Execute(header);
            Assert.AreEqual(2, windows.Shown.Count, "a section header is not a page");
        }
    }
}
