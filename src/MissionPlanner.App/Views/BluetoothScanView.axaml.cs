using Avalonia.Controls;
using Avalonia.Input;
using MissionPlanner.App.Core.ViewModels;

namespace MissionPlanner.App.Views;

public sealed partial class BluetoothScanView : UserControl
{
    public BluetoothScanView()
    {
        InitializeComponent();
        // a double-click on a device connects to it
        DeviceList.DoubleTapped += (_, e) =>
        {
            if (DataContext is BluetoothScanViewModel vm && vm.ConnectCommand.CanExecute(null))
            {
                vm.ConnectCommand.Execute(null);
                e.Handled = true;
            }
        };
    }
}
