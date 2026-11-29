using Avalonia.Controls;
using Avalonia.VisualTree;
using MissionPlanner.App.Core.Localization;
using MissionPlanner.App.Core.ViewModels;

namespace MissionPlanner.App.Views;

public sealed partial class MenuScreenView : UserControl
{
    public MenuScreenView()
    {
        InitializeComponent();
        // right-click a page in the menu: open it in a window of its own
        Menu.ContextRequested += (_, e) =>
        {
            var item = (e.Source as Control)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as MenuItemViewModel;
            if (item is not { IsPage: true } || DataContext is not MenuScreenViewModel screen)
                return;
            var open = new MenuItem { Header = L.Tr("Open in a new window") };
            open.Click += (_, _) => screen.OpenInWindowCommand.Execute(item);
            var menu = new ContextMenu { Items = { open } };
            menu.Open(e.Source as Control ?? Menu);
            e.Handled = true;
        };
    }
}
