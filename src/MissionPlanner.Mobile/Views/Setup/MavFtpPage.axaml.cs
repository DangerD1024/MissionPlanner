using Avalonia.Controls;
using MissionPlanner.App.Core.ViewModels.ConfigScreens;

namespace MissionPlanner.Mobile.Views.Setup;

/// <summary>MAVFTP on a phone: one list; a tap on a folder opens it, taps on files select them.</summary>
public sealed partial class MavFtpPage : UserControl
{
    private bool _opening;

    public MavFtpPage()
    {
        InitializeComponent();
        Files.SelectionChanged += OnSelectionChanged;
    }

    private async void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not MavFtpViewModel vm || _opening)
            return;
        // a folder is not selected, it is opened (Rename and Delete take it from the folder above: select it there by a long list?)
        if (e.AddedItems.OfType<FtpEntry>().FirstOrDefault(x => x.IsDirectory) is { } folder && Files.SelectedItems?.Count == 1 && vm.IsIdle)
        {
            _opening = true;
            try
            {
                Files.SelectedItems?.Clear();
                vm.SetSelection([]);
                await vm.OpenEntryAsync(folder);
            }
            finally
            {
                _opening = false;
            }

            return;
        }

        vm.SetSelection(Files.SelectedItems?.OfType<FtpEntry>() ?? []);
    }
}
