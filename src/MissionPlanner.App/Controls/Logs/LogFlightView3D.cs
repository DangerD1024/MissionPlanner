using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using MissionPlanner.App.Core.Localization;
using MissionPlanner.App.Core.Services;
using MissionPlanner.App.Core.Synthetic.Replay;
using MissionPlanner.App.Core.Video;
using MissionPlanner.App.Core.ViewModels.Logs;

namespace MissionPlanner.App.Controls.Logs;

/// <summary>
/// The log browser's 3D view: frames of a <see cref="FlightReplayScene"/> (which exists only while this
/// control is on screen). Drag to orbit, right-drag (or Shift+drag) to pan, wheel to zoom, click the
/// path to move the cursor there, double-click to see the whole flight.
/// </summary>
public sealed class LogFlightView3D : Control
{
    private static readonly IBrush Background = new SolidColorBrush(Color.Parse("#0b0d10"));
    private static readonly IBrush HintBg = new SolidColorBrush(Color.FromArgb(150, 10, 14, 18));
    private static readonly Typeface Face = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);

    private readonly FrameReader _reader;
    private FlightReplayScene? _scene;
    private LogReplayViewModel? _replay;
    private WriteableBitmap? _bitmap;
    private long _sequence;
    private int _pending;
    private bool _onScreen;
    private Point? _press;
    private Point? _drag;
    private bool _panning;
    private bool _moved;

    public LogFlightView3D()
    {
        _reader = CopyFrame;
        ClipToBounds = true;
        Focusable = true;
    }

    /// <summary>The app's services (for the 3D settings and the shared terrain cache).</summary>
    public AppServices? Services { get; set; }

    public LogReplayViewModel? Replay
    {
        get => _replay;
        set
        {
            if (ReferenceEquals(_replay, value))
                return;
            if (_replay != null)
                _replay.PropertyChanged -= OnReplayChanged;
            _replay = value;
            if (_replay != null)
                _replay.PropertyChanged += OnReplayChanged;
            Sync();
            if (_scene != null && _replay != null)
                Push(_scene, _replay);
            InvalidateVisual();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _onScreen = true;
        Sync();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _onScreen = false;
        Sync();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty || change.Property == BoundsProperty)
            Sync();
    }

    /// <summary>A scene while visible with a flight to show, at this control's pixel size; none otherwise.</summary>
    private void Sync()
    {
        var want = _onScreen && IsEffectivelyVisible && _replay is { HasFlight: true } && Bounds.Width > 16 && Bounds.Height > 16;
        if (!want)
        {
            if (_scene != null)
            {
                _scene.FrameArrived -= OnFrame;
                _scene.Dispose();
                _scene = null;
                _bitmap?.Dispose();
                _bitmap = null;
                InvalidateVisual();
            }

            return;
        }

        if (_scene == null)
        {
            _scene = FlightReplayScene.FromSettings(Services);
            _scene.FrameArrived += OnFrame;
            _sequence = 0;
            Push(_scene, _replay!);
            _scene.Start();
        }

        var px = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        _scene.Resize((int)Math.Round(Bounds.Width * px), (int)Math.Round(Bounds.Height * px));
    }

    private static void Push(FlightReplayScene scene, LogReplayViewModel replay)
    {
        scene.SetTrack(replay.Track);
        scene.Follow = replay.Follow;
        if (!double.IsNaN(replay.CursorTime))
            scene.CursorTime = replay.CursorTime;
    }

    private void OnReplayChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(LogReplayViewModel.Track):
                Sync();
                _scene?.SetTrack(_replay?.Track);
                InvalidateVisual();
                break;
            case nameof(LogReplayViewModel.CursorTime):
                if (_scene != null && _replay != null && !double.IsNaN(_replay.CursorTime))
                    _scene.CursorTime = _replay.CursorTime;
                break;
            case nameof(LogReplayViewModel.Follow):
                if (_scene != null && _replay != null)
                    _scene.Follow = _replay.Follow;
                break;
            case nameof(LogReplayViewModel.Message):
                InvalidateVisual();
                break;
        }
    }

    /// <summary>Puts the camera back over the whole flight (and stops following).</summary>
    public void FitFlight()
    {
        if (_replay != null)
            _replay.Follow = false;
        _scene?.FitTrack();
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _pending, 1) == 0)
            Dispatcher.UIThread.Post(ShowFrame, DispatcherPriority.Render);
    }

    private void ShowFrame()
    {
        Volatile.Write(ref _pending, 0);
        if (_scene == null)
            return;
        _scene.Frames.TryRead(ref _sequence, _reader);
        InvalidateVisual();
    }

    private void CopyFrame(byte[] pixels, int width, int height, int stride)
    {
        if (_bitmap == null || _bitmap.PixelSize.Width != width || _bitmap.PixelSize.Height != height)
        {
            _bitmap?.Dispose();
            _bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        }

        using var fb = _bitmap.Lock();
        var row = Math.Min(stride, fb.RowBytes);
        for (var y = 0; y < height; y++)
            Marshal.Copy(pixels, y * stride, fb.Address + y * fb.RowBytes, row);
    }

    public override void Render(DrawingContext ctx)
    {
        var r = new Rect(Bounds.Size);
        ctx.FillRectangle(Background, r);
        if (_bitmap != null)
            ctx.DrawImage(_bitmap, new Rect(_bitmap.Size), r);

        // the log's own message (no GPS...) is shown by the page; here the scene's state
        var message = _scene?.Error ?? _scene?.Status ??
                      (_replay is { HasFlight: true } && _bitmap == null ? L.Tr("Starting the 3D view…") : null);
        if (message != null)
        {
            var t = Text(message, 13);
            var at = new Point(Math.Max(10, (Bounds.Width - t.Width) / 2), Math.Max(10, (Bounds.Height - t.Height) / 2));
            if (_bitmap != null)
                at = new Point(Bounds.Width - t.Width - 14, 12);
            DrawLabel(ctx, t, at);
        }

        if (_replay is { HasFlight: true })
            DrawLabel(ctx, Text(L.Tr("Drag to orbit · right-drag to pan · wheel to zoom · click the path to go there · double-click: whole flight"), 11),
                new Point(10, Bounds.Height - 28));

        // the data credits, wrapped to the panel's width (Cesium/Google credits run long), above the hint
        if (_bitmap != null && _scene?.Attribution is { Length: > 0 } credit)
        {
            var t = Text(credit, 9);
            t.MaxTextWidth = Math.Max(120, Bounds.Width - 32);
            t.TextAlignment = TextAlignment.Right;
            t.MaxLineCount = 3;
            t.Trimming = TextTrimming.CharacterEllipsis;
            DrawLabel(ctx, t, new Point(Math.Max(10, Bounds.Width - t.Width - 12), Bounds.Height - 36 - t.Height));
        }
    }

    private static FormattedText Text(string text, double size) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, size, Brushes.White);

    private static void DrawLabel(DrawingContext ctx, FormattedText t, Point at)
    {
        ctx.FillRectangle(HintBg, new Rect(at.X - 6, at.Y - 3, t.Width + 12, t.Height + 6), 4);
        ctx.DrawText(t, at);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_scene == null)
            return;
        if (e.ClickCount == 2)
        {
            FitFlight();
            e.Handled = true;
            return;
        }

        var props = e.GetCurrentPoint(this).Properties;
        if (!props.IsLeftButtonPressed && !props.IsRightButtonPressed && !props.IsMiddleButtonPressed)
            return;
        _press = _drag = e.GetPosition(this);
        _panning = !props.IsLeftButtonPressed || e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        _moved = false;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_drag is not { } from || _scene == null)
            return;
        var at = e.GetPosition(this);
        if (!_moved && _press is { } p && Point.Distance(p, at) < 4)
            return;
        _moved = true;
        var d = at - from;
        _drag = at;
        if (_panning)
        {
            // moving the scene by hand stops following the vehicle
            if (_replay != null)
                _replay.Follow = false;
            var height = Bounds.Height;
            _scene.UpdateCamera(c => c.Pan(d.X, d.Y, height));
        }
        else
        {
            _scene.UpdateCamera(c => c.Orbit(d.X, d.Y));
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        var click = !_moved && _press != null && e.InitialPressMouseButton == MouseButton.Left;
        _press = _drag = null;
        e.Pointer.Capture(null);
        if (!click || _scene == null || _replay == null)
            return;

        // a click on the path moves the cursor there
        var at = e.GetPosition(this);
        var px = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        if (_scene.Pick((float)(at.X * px), (float)(at.Y * px), (float)(10 * px)) is { } time)
            _replay.Seek(time);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (_scene == null)
            return;
        var factor = Math.Pow(0.85, e.Delta.Y);
        _scene.UpdateCamera(c => c.Zoom(factor));
        e.Handled = true;
    }
}
