using Avalonia.Controls;
using Avalonia.Threading;
using MissionPlanner.App.Core;
using MissionPlanner.App.Core.Localization;

namespace MissionPlanner.App.Views;

/// <summary>
/// A small window with the startup steps and a progress bar, shown only on the first start of a newly
/// installed build (<see cref="FirstStart"/>) while the main window is built.
/// </summary>
public sealed partial class StartupWindow : Window
{
    private readonly StartupProgress _progress;

    public StartupWindow() : this(StartupProgress.Desktop())
    {
    }

    public StartupWindow(StartupProgress progress)
    {
        _progress = progress;
        InitializeComponent();
        VersionText.Text = AppVersion.Display;
        Show(progress);
        progress.Changed += (_, _) => Show(_progress);
    }

    private void Show(StartupProgress p)
    {
        StepText.Text = L.Tr(p.Text) + "…";
        Bar.Value = p.Percent;
    }

    /// <summary>
    /// Completes once what is on screen now has been drawn: the startup steps run on the UI thread and
    /// block it, so each one waits for this before it starts.
    /// </summary>
    public Task RenderedAsync()
    {
        var done = new TaskCompletionSource();
        // the frame callback runs before the frame is committed; the Background post runs after it
        RequestAnimationFrame(_ => Dispatcher.UIThread.Post(() => done.TrySetResult(), DispatcherPriority.Background));
        // a window that is not drawing (minimised, a headless session) must not stall the start
        DispatcherTimer.RunOnce(() => done.TrySetResult(), TimeSpan.FromMilliseconds(250));
        return done.Task;
    }
}
