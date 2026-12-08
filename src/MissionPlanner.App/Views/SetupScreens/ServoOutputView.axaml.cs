using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using MissionPlanner.App.Core.ViewModels.SetupScreens;

namespace MissionPlanner.App.Views.SetupScreens;

public sealed partial class ServoOutputView : UserControl
{
    public ServoOutputView()
    {
        InitializeComponent();
        // the trim sliders: the value goes to the trim when the slider is let go or moved with the keys
        AddHandler(PointerReleasedEvent, (_, e) => CommitTrim(e.Source), RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, (_, e) => CommitTrim(e.Source), RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(KeyUpEvent, (_, e) => CommitTrim(e.Source), RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private static void CommitTrim(object? source)
    {
        var slider = source as Slider ?? (source as Visual)?.FindAncestorOfType<Slider>();
        if (slider is not { IsEnabled: true } || !slider.Classes.Contains("trim") ||
            slider.DataContext is not ServoRow { TrimSlider: { } trim })
            return;
        if (Math.Round(slider.Value) != trim.Value)
            _ = trim.CommitAsync(slider.Value);
    }
}
