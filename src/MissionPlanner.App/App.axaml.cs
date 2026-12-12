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
            // where the time goes: cache hits, downloads, waits for a download slot
            DispatcherTimer.Run(() =>
            {
                Console.WriteLine($"[tiles] {MapTiles.Stats}; queued {MapTiles.Downloads.Queued}, in flight {MapTiles.Downloads.InFlight}");
                return true;
            }, TimeSpan.FromSeconds(10));
        }

        var windows = new WindowService();
        var themes = new ThemeService();
        themes.ApplySaved();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // closing the main window ends the app, as in Mission Planner: pop-out windows (radar, log
            // browser, EKF...) have no owner and would otherwise keep it running; they are closed with it
            desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnMainWindowClose;

            // the first start of a newly installed build is much slower (every program file is new to the
            // virus scanner and the disk cache): show what is happening instead of nothing
            if (FirstStart.IsFirstStartOfThisBuild() || Environment.GetEnvironmentVariable("MP_STARTUP_WINDOW") == "1")
            {
                _ = StartWithProgressAsync(desktop, dispatcher, dialogs, windows, themes);
            }
            else
            {
                var services = CreateServices(dispatcher, dialogs, windows, themes);
                var shell = new ShellViewModel(services);
                var window = new MainWindow { DataContext = shell };
                // set before the lifetime starts: the lifetime shows it
                OpenMainWindow(desktop, services, windows, shell, window);
            }
        }
        else
        {
            CreateServices(dispatcher, dialogs, windows, themes);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private AppServices CreateServices(AvaloniaDispatcher dispatcher, DialogService dialogs, WindowService windows, ThemeService themes)
    {
        // OS-only links (Bluetooth LE on Windows), before the connect bar lists the ports
        PlatformServices.Register();
        var services = new AppServices(dispatcher, dialogs, windows) { Themes = themes };
        _services = services;

        // Opt-in bench/SITL convenience (MP_AUTO_STREAM=1): start the HUD stream as soon
        // as the first vehicle link comes up, so a headless run needs no menu click.
        if (Environment.GetEnvironmentVariable("MP_AUTO_STREAM") == "1")
        {
            EventHandler<LinkState>? onLink = null;
            onLink = (_, state) =>
            {
                if (state != LinkState.Connected) return;
                services.Session.StateChanged -= onLink;
                dispatcher.Post(() => Core.ViewModels.Video.StreamingViewModel.For(services).Start());
            };
            services.Session.StateChanged += onLink;
        }

        return services;
    }

    /// <summary>
    /// The same start as the normal one, step by step behind <see cref="StartupWindow"/>: each step blocks the
    /// UI thread, so the window is drawn before the next one begins.
    /// </summary>
    private async Task StartWithProgressAsync(IClassicDesktopStyleApplicationLifetime desktop, AvaloniaDispatcher dispatcher,
        DialogService dialogs, WindowService windows, ThemeService themes)
    {
        var progress = StartupProgress.Desktop();
        progress.Begin(1);
        var splash = new StartupWindow(progress);
        var closing = false;
        splash.Closing += (_, e) => e.Cancel = !closing;
        try
        {
            splash.Show();
            await splash.RenderedAsync();

            var services = CreateServices(dispatcher, dialogs, windows, themes);
            progress.Next();
            await splash.RenderedAsync();

            var shell = new ShellViewModel(services);
            progress.Next();
            await splash.RenderedAsync();

            var window = new MainWindow { DataContext = shell };
            progress.Next();
            await splash.RenderedAsync();

            // the startup window goes once the main window has drawn its first frame
            window.Opened += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                progress.Complete();
                closing = true;
                splash.Close();
                FirstStart.MarkStarted();
            }, DispatcherPriority.Background);
            OpenMainWindow(desktop, services, windows, shell, window);
            // the lifetime has started already: show it here
            window.Show();
        }
        catch (Exception ex)
        {
            closing = true;
            splash.Close();
            // the same crash the normal start would have had
            Dispatcher.UIThread.Post(() => throw new InvalidOperationException("startup failed", ex));
        }
    }

    private static void OpenMainWindow(IClassicDesktopStyleApplicationLifetime desktop, AppServices services, WindowService windows,
        ShellViewModel shell, MainWindow window)
    {
        window.Opened += (_, _) =>
            Console.WriteLine($"[startup] first window shown {Program.SinceProcessStart.TotalMilliseconds:F0} ms after process start");
        desktop.MainWindow = window;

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
        window.Opened += (_, _) => services.Outputs.StartRemembered();
        // the first start asks how voice prompts speak (Kokoro, the computer's voice, or off)
        window.Opened += (_, _) => DispatcherTimer.RunOnce(() =>
        {
            if (Core.ViewModels.FlightData.VoiceSetupViewModel.ShouldAsk)
                _ = windows.ShowDialogAsync(new Core.ViewModels.FlightData.VoiceSetupViewModel(services), 560, 400);
        }, TimeSpan.FromSeconds(1));
        // a newer release is offered in a banner; the installer closes the app when it starts
        window.Opened += (_, _) => DispatcherTimer.RunOnce(() => _ = services.Updates.CheckAtStartupAsync(), TimeSpan.FromSeconds(3));
        services.Updates.ExitRequested += (_, _) => desktop.Shutdown();
        // the first start scans the bundled GStreamer's plugins in the background, so the first video starts at once
        window.Opened += (_, _) => Core.Video.VideoPreparation.Instance.StartIfDue(services.Dispatcher, TimeSpan.FromSeconds(5));
        // also when the app is closed without ShutdownRequested (an update starting): no map-cache thread left behind
        desktop.Exit += (_, _) => AppStartup.FinishTileCache();

        desktop.ShutdownRequested += (_, _) =>
        {
            shell.Shutdown();
            timer.Stop();
            services.OutputsIfCreated?.StopAllForExit();
            services.Session.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3));
            AppStartup.Shutdown();
        };
    }
}
