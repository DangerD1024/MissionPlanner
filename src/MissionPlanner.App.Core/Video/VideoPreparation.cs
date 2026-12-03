using CommunityToolkit.Mvvm.ComponentModel;
using log4net;
using MissionPlanner.App.Core.Services;

namespace MissionPlanner.App.Core.Video;

/// <summary>
/// The bundled GStreamer's one-time plugin scan (<see cref="GstNative.IsBuildingRegistry"/>): started in the
/// background a little after the first start of the app, so that the first video later starts at once, and
/// shown in the main window while it runs (also when a video start triggers it). Nothing happens once the
/// registry exists, or without a bundled GStreamer.
/// </summary>
public sealed partial class VideoPreparation : ObservableObject
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(VideoPreparation));

    public static VideoPreparation Instance { get; } = new();

    /// <summary>English; the view translates it.</summary>
    public const string RunningText = "Preparing video components (first start only)";

    private IUiDispatcher? _dispatcher;
    private int _started;

    private VideoPreparation()
    {
        GstNative.BuildingRegistryChanged += () =>
        {
            var dispatcher = _dispatcher;
            if (dispatcher == null)
                return;
            var on = GstNative.IsBuildingRegistry;
            dispatcher.Post(() => IsRunning = on);
        };
    }

    /// <summary>True while GStreamer scans its plugins (seconds, once).</summary>
    [ObservableProperty]
    private bool _isRunning;

    /// <summary>
    /// Shows the scan on <paramref name="dispatcher"/>'s thread from now on, and when it is still due runs it
    /// after <paramref name="delay"/> (the window is up and the start has settled by then).
    /// </summary>
    public void StartIfDue(IUiDispatcher dispatcher, TimeSpan delay)
    {
        _dispatcher = dispatcher;
        // a video started with the window may be scanning already
        dispatcher.Post(() => IsRunning = GstNative.IsBuildingRegistry);
        if (!GstNative.RegistryBuildDue || Interlocked.Exchange(ref _started, 1) == 1)
            return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(delay).ConfigureAwait(false);
            if (!GstNative.RegistryBuildDue)
                return;
            try
            {
                Log.Info("building the GStreamer plugin registry in the background");
                GstNative.TryInitialize(out _);
            }
            catch (Exception ex)
            {
                Log.Warn("GStreamer preparation", ex);
            }
        });
    }
}
