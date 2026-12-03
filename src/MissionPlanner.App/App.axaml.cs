using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using MissionPlanner.App.Core;
using MissionPlanner.App.Core.Maps;
using MissionPlanner.App.Core.Services;
using MissionPlanner.App.Core.Session;
using MissionPlanner.App.Core.ViewModels;
using MissionPlanner.App.Localization;
using MissionPlanner.App.Services;
using MissionPlanner.App.Views;

namespace MissionPlanner.App;

public sealed class App : Application
{
    private AppServices? _services;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        var dispatcher = new AvaloniaDispatcher();
        var dialogs = new DialogService();

        // settings, library hooks and the map cache, before anything reads them
        LocalizationSetup.AddBuiltInTables();
        AppStartup.Initialize(dispatcher, dialogs);
        LocalizationSetup.Attach(this);

        if (Environment.GetEnvironmentVariable("MP_LOG_TILES") == "1")
        {
            MapTiles.TileFailed += (provider, zoom, error) =>
                Console.WriteLine($"[tiles] {provider.Name} z{zoom}: {error.GetType().Name}: {error.Message}");
        }

        var windows = new WindowService();
        var themes = new ThemeService();
        themes.ApplySaved();
        _services = new AppServices(dispatcher, dialogs, windows) { Themes = themes };

        // Opt-in bench/SITL convenience (MP_AUTO_STREAM=1): start the HUD stream as soon
        // as the first vehicle link comes up, so a headless run needs no menu click.
        if (Environment.GetEnvironmentVariable("MP_AUTO_STREAM") == "1")
        {
            var services = _services;
            EventHandler<LinkState>? onLink = null;
            onLink = (_, state) =>
            {
                if (state != LinkState.Connected) return;
                services.Session.StateChanged -= onLink;
                dispatcher.Post(() => Core.ViewModels.Video.StreamingViewModel.For(services).Start());
            };
            services.Session.StateChanged += onLink;
        }

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var shell = new ShellViewModel(_services);
            var window = new MainWindow { DataContext = shell };
            window.Opened += (_, _) =>
                Console.WriteLine($"[startup] first window shown {Program.SinceProcessStart.TotalMilliseconds:F0} ms after process start");
            desktop.MainWindow = window;
            // closing the main window ends the app, as in Mission Planner: pop-out windows (radar, log
            // browser, EKF...) have no owner and would otherwise keep it running; they are closed with it
            desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnMainWindowClose;

            // one UI tick drives every on-screen telemetry readout (20 Hz)
            // a fault in one page's tick is logged, not let out of the timer: unhandled there, it would
            // take the whole app down (the window frozen while the crash is reported, the voice going on)
            var tickFaults = new HashSet<string>();
            void Guarded(Action tick)
            {
                try
                {
                    tick();
                }
                catch (Exception ex)
                {
                    if (tickFaults.Add(ex.GetType().Name + ex.StackTrace))
                        log4net.LogManager.GetLogger(typeof(App)).Error("UI tick", ex);
                }
            }

            var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, (_, _) =>
            {
                Guarded(shell.Tick);
                Guarded(windows.Tick);
            });
            timer.Start();

            // outputs (TOOLS > Outputs) that were running when the app closed start again
            window.Opened += (_, _) => _services.Outputs.StartRemembered();
            // the first start asks how voice prompts speak (Kokoro, the computer's voice, or off)
            window.Opened += (_, _) => DispatcherTimer.RunOnce(() =>
            {
                if (Core.ViewModels.FlightData.VoiceSetupViewModel.ShouldAsk)
                    _ = windows.ShowDialogAsync(new Core.ViewModels.FlightData.VoiceSetupViewModel(_services), 560, 400);
            }, TimeSpan.FromSeconds(1));
            // a newer release is offered in a banner; the installer closes the app when it starts
            window.Opened += (_, _) => DispatcherTimer.RunOnce(() => _ = _services.Updates.CheckAtStartupAsync(), TimeSpan.FromSeconds(3));
            _services.Updates.ExitRequested += (_, _) => desktop.Shutdown();

            desktop.ShutdownRequested += (_, _) =>
            {
                shell.Shutdown();
                timer.Stop();
                _services.OutputsIfCreated?.StopAllForExit();
                _services.Session.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3));
                AppStartup.Shutdown();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
