using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using MissionPlanner.App.Core.ViewModels.SetupScreens;

namespace MissionPlanner.App.Views.SetupScreens;

public sealed partial class ServoOutputView : UserControl
{
    /// <summary>The trim slider under the pointer button, from press to release.</summary>
    private Slider? _held;

    public ServoOutputView()
    {
        InitializeComponent();
        // the trim sliders: while one is held or moved with the keys, each step goes to the trim box and the autopilot;
        // letting go writes the last value. A thumb moved by a new minimum or maximum is not the user's, and writes nothing
        AddHandler(PointerPressedEvent, (_, e) => _held = TrimSlider(e.Source), RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(RangeBase.ValueChangedEvent, OnSliderMoved, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, (_, e) => Release(e.Source), RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, (_, e) => Release(e.Source), RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(KeyUpEvent, (_, e) => CommitTrim(TrimSlider(e.Source)), RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private static Slider? TrimSlider(object? source)
    {
        var slider = source as Slider ?? (source as Visual)?.FindAncestorOfType<Slider>();
        return slider is { IsEnabled: true } && slider.Classes.Contains("trim") ? slider : null;
    }

    private void OnSliderMoved(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (TrimSlider(e.Source) is not { } slider || slider.DataContext is not ServoRow { TrimSlider: { } trim })
            return;
        if (!ReferenceEquals(slider, _held) && !slider.IsKeyboardFocusWithin)
            return;
        if (Math.Round(slider.Value) != trim.Value)
            trim.Drag(slider.Value);
    }

    private void Release(object? source)
    {
        var slider = _held ?? TrimSlider(source);
        _held = null;
        CommitTrim(slider);
    }

    private static void CommitTrim(Slider? slider)
    {
        if (slider?.DataContext is ServoRow { TrimSlider: { } trim })
            _ = trim.CommitAsync(slider.Value);
    }
}
