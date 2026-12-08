using CommunityToolkit.Mvvm.ComponentModel;
using MissionPlanner.App.Core.ViewModels.SetupScreens.Hardware;
using MissionPlanner.App.Core.ViewModels.SetupScreens.MotorSetup;

namespace MissionPlanner.App.Core.ViewModels.SetupScreens;

/// <summary>One SERVOn output: live PWM and its parameters.</summary>
public sealed class ServoRow(int number, ParamField? reverse, ParamField? function, ParamField? min, ParamField? trim, ParamField? max)
{
    public int Number { get; } = number;

    public PwmChannel Output { get; } = new(number, number.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public ParamField? Reverse { get; } = reverse;

    public ParamField? Function { get; } = function;

    public ParamField? Min { get; } = min;

    public ParamField? Trim { get; } = trim;

    public ParamField? Max { get; } = max;

    /// <summary>The slider under the trim box (SERVOn_TRIM between SERVOn_MIN and SERVOn_MAX), or null without a trim.</summary>
    public ServoTrimSlider? TrimSlider { get; } = trim is { IsNumber: true } t ? new ServoTrimSlider(t, min, max) : null;
}

/// <summary>
/// A slider for SERVOn_TRIM, as in the Titan Dynamics fork: it moves between the output's SERVOn_MIN and SERVOn_MAX
/// and edits the same field as the number box (and its up / down arrows), so the two always agree. The view hands
/// the value over when the slider is let go (<see cref="CommitAsync"/>, written at once); <see cref="Value"/> set
/// directly writes after the field's pause, as a typed number does.
/// </summary>
public sealed class ServoTrimSlider : ObservableObject
{
    /// <summary>Mission Planner's PWM range, for an output without SERVOn_MIN / SERVOn_MAX.</summary>
    public const double DefaultMin = 800, DefaultMax = 2200, DefaultTrim = 1500;

    private readonly ParamField _trim;
    private readonly ParamField? _min;
    private readonly ParamField? _max;

    public ServoTrimSlider(ParamField trim, ParamField? min, ParamField? max)
    {
        _trim = trim;
        _min = min;
        _max = max;
        trim.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ParamField.NumberValue) or nameof(ParamField.Value))
            {
                OnPropertyChanged(nameof(Minimum));
                OnPropertyChanged(nameof(Maximum));
                OnPropertyChanged(nameof(Value));
            }
            else if (e.PropertyName is nameof(ParamField.IsReadOnly) or nameof(ParamField.Exists))
                OnPropertyChanged(nameof(IsEnabled));
        };
        if (min != null)
            min.PropertyChanged += (_, e) => OnRangeChanged(e.PropertyName);
        if (max != null)
            max.PropertyChanged += (_, e) => OnRangeChanged(e.PropertyName);
    }

    private void OnRangeChanged(string? property)
    {
        if (property is not (nameof(ParamField.NumberValue) or nameof(ParamField.Value)))
            return;
        OnPropertyChanged(nameof(Minimum));
        OnPropertyChanged(nameof(Maximum));
        OnPropertyChanged(nameof(Value));
    }

    private static double? Current(ParamField? f) => f == null ? null : f.NumberValue is { } n ? (double)n : f.Value;

    /// <summary>SERVOn_MIN as shown (an edit not yet written included); never above the trim, so the slider can show it.</summary>
    public double Minimum => Math.Min(Current(_min) ?? DefaultMin, TrimValue);

    /// <summary>SERVOn_MAX as shown; never below the trim or the minimum.</summary>
    public double Maximum => Math.Max(Math.Max(Current(_max) ?? DefaultMax, TrimValue), Minimum);

    private double TrimValue => Current(_trim) ?? DefaultTrim;

    public bool IsEnabled => _trim.IsEditable && _trim.Exists;

    /// <summary>The trim; setting it (the slider moved) edits the trim field, which writes after a short pause.</summary>
    public double Value
    {
        get => TrimValue;
        set
        {
            if (double.IsNaN(value))
                return;
            var lo = Current(_min) ?? DefaultMin;
            var hi = Current(_max) ?? DefaultMax;
            var v = Math.Round(hi >= lo ? Math.Clamp(value, lo, hi) : value);
            if (v == TrimValue)
                return;
            _trim.NumberValue = (decimal)v;
        }
    }

    /// <summary>The slider was let go: the trim takes the value and is written now, without the pause.</summary>
    public Task CommitAsync(double value)
    {
        Value = value;
        return _trim.FlushAsync();
    }
}

/// <summary>
/// Servo Output (ConfigRadioOutput): SERVO1..16, or 1..32 with SERVO_32_ENABLE, with the live
/// output, reverse, function and min/trim/max. Edits write at once (numbers after a short pause).
/// </summary>
public sealed partial class ServoOutputViewModel : HardwarePageViewModel
{
    private static readonly ParamFieldSpec Toggle = new() { Kind = ParamEditorKind.Toggle };
    private static readonly ParamFieldSpec Pwm = new() { Kind = ParamEditorKind.Number, Min = 800, Max = 2200, Increment = 1, Units = "" };

    public ServoOutputViewModel(AppServices services)
        : this(services, null)
    {
    }

    internal ServoOutputViewModel(AppServices services, IParamSource? source, MotorLayoutCatalog? layouts = null)
        : base("Servo Output", services, source)
    {
        MotorSetup = new MotorSetupViewModel(services, Source, (name, value) => WriteAsync(name, value), () => RebootRequired = true,
            null, layouts, null);
    }

    /// <summary>The motor layout, order and direction card (multirotors and QuadPlanes).</summary>
    public MotorSetupViewModel MotorSetup { get; }

    [ObservableProperty]
    private IReadOnlyList<ServoRow> _rows = [];

    protected override void Build()
    {
        var count = Source.Get("SERVO_32_ENABLE") is > 0 ? 32 : 16;
        var rows = new List<ServoRow>();
        for (var n = 1; n <= count; n++)
        {
            var p = "SERVO" + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!Source.Has(p + "_FUNCTION"))
                continue;
            rows.Add(new ServoRow(n,
                Field(p + "_REVERSED", Toggle),
                Field(p + "_FUNCTION", new ParamFieldSpec { Kind = ParamEditorKind.Options }),
                Field(p + "_MIN", Pwm),
                Field(p + "_TRIM", Pwm),
                Field(p + "_MAX", Pwm)));
        }

        Rows = rows;
        Status = rows.Count == 0 ? "This vehicle has no SERVOn_FUNCTION parameters." : null;
        MotorSetup.Build();
    }

    protected override void OnValuesRefreshed() => MotorSetup.Refresh();

    public override void OnHidden()
    {
        base.OnHidden();
        _ = MotorSetup.OnHiddenAsync();
    }

    protected override void UpdateLive()
    {
        var cs = Services.Session.Cs;
        foreach (var r in Rows)
            r.Output.Set(Channels.Out(cs, r.Number));
        MotorSetup.Tick();
    }
}
