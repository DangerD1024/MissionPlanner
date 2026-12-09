using Avalonia.Controls;
using MissionPlanner.App.Core.ViewModels.FlightData;

namespace MissionPlanner.App.Views.FlightData;

public sealed partial class HudEditorView : UserControl
{
    public HudEditorView()
    {
        InitializeComponent();
        Picker.DoubleTapped += (_, _) => (DataContext as HudEditorViewModel)?.AddValueCommand.Execute(null);
    }
}
