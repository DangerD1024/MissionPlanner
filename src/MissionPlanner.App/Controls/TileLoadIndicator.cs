using System.ComponentModel;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MissionPlanner.App.Core.Maps;

namespace MissionPlanner.App.Controls;

/// <summary>
/// The small "Loading tiles 12 · 3 failed" badge in a map's corner: a spinner while tiles are being fetched, the
/// count of tiles in view that failed (the last error as its tooltip), faded out when the map has all it needs.
/// <see cref="MapView"/> shows one itself; a view that turns its map (Rotate Map) places its own instead.
/// </summary>
public sealed class TileLoadIndicator : Border
{
    public static readonly StyledProperty<TileLoadActivity?> ActivityProperty =
        AvaloniaProperty.Register<TileLoadIndicator, TileLoadActivity?>(nameof(Activity));

    private static readonly IBrush Back = new SolidColorBrush(Color.Parse("#c8161a1f"));
    private static readonly IBrush Edge = new SolidColorBrush(Color.Parse("#40ffffff"));
    private static readonly IBrush Fore = new SolidColorBrush(Color.Parse("#e6e9ee"));
    private static readonly IBrush Warn = new SolidColorBrush(Color.Parse("#ffb454"));

    private readonly Spinner _spinner = new();
    private readonly TextBlock _text = new() { FontSize = 11.5, Foreground = Fore, VerticalAlignment = VerticalAlignment.Center };
    private TileLoadActivity? _subscribed;

    public TileLoadIndicator()
    {
        Background = Back;
        BorderBrush = Edge;
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(6);
        Padding = new Thickness(8, 3, 9, 3);
        Opacity = 0;
        IsHitTestVisible = false;
        Transitions = [new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(250) }];
        Child = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { _spinner, _text },
        };
    }

    public TileLoadActivity? Activity
    {
        get => GetValue(ActivityProperty);
        set => SetValue(ActivityProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ActivityProperty)
            Subscribe(IsAttached ? Activity : null);
    }

    private bool IsAttached => VisualRoot != null;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Subscribe(Activity);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Subscribe(null);
    }

    private void Subscribe(TileLoadActivity? activity)
    {
        if (_subscribed != null)
            _subscribed.PropertyChanged -= OnActivityChanged;
        _subscribed = activity;
        if (activity != null)
            activity.PropertyChanged += OnActivityChanged;
        Refresh();
    }

    private void OnActivityChanged(object? sender, PropertyChangedEventArgs e) => Refresh();

    private void Refresh()
    {
        var a = _subscribed;
        var active = a is { IsActive: true };
        if (a != null && active)
        {
            _text.Text = a.Text;
            _text.Foreground = a.HasFailures ? Warn : Fore;
            _spinner.IsSpinning = a.IsLoading;
            _spinner.IsVisible = a.IsLoading;
            ToolTip.SetTip(this, a.ToolTip);
        }
        else
        {
            _spinner.IsSpinning = false;
        }

        Opacity = active ? 1 : 0;
        // hover only for the tooltip, and only while shown (it never takes the map's clicks when hidden)
        IsHitTestVisible = active && a?.ToolTip != null;
    }

    /// <summary>A turning arc, animated only while spinning and shown.</summary>
    private sealed class Spinner : Control
    {
        private static readonly Pen Track = new(new SolidColorBrush(Color.Parse("#40ffffff")), 2);
        private static readonly Pen Arc = new(new SolidColorBrush(Color.Parse("#4fc3f7")), 2, lineCap: PenLineCap.Round);
        private bool _spinning;
        private bool _frameRequested;

        public Spinner()
        {
            Width = 12;
            Height = 12;
            VerticalAlignment = VerticalAlignment.Center;
        }

        public bool IsSpinning
        {
            get => _spinning;
            set
            {
                if (_spinning == value)
                    return;
                _spinning = value;
                InvalidateVisual();
            }
        }

        public override void Render(DrawingContext context)
        {
            var c = new Point(Bounds.Width / 2, Bounds.Height / 2);
            var r = Math.Min(Bounds.Width, Bounds.Height) / 2 - 1;
            context.DrawEllipse(null, Track, c, r, r);
            var start = Environment.TickCount64 % 900 / 900.0 * Math.PI * 2;
            var geometry = new StreamGeometry();
            using (var g = geometry.Open())
            {
                const double sweep = Math.PI * 0.6;
                g.BeginFigure(new Point(c.X + r * Math.Cos(start), c.Y + r * Math.Sin(start)), false);
                g.ArcTo(new Point(c.X + r * Math.Cos(start + sweep), c.Y + r * Math.Sin(start + sweep)), new Size(r, r), 0, false,
                    SweepDirection.Clockwise);
                g.EndFigure(false);
            }

            context.DrawGeometry(null, Arc, geometry);

            if (_spinning && !_frameRequested && IsEffectivelyVisible && TopLevel.GetTopLevel(this) is { } top)
            {
                _frameRequested = true;
                top.RequestAnimationFrame(_ =>
                {
                    _frameRequested = false;
                    if (_spinning)
                        InvalidateVisual();
                });
            }
        }
    }
}
