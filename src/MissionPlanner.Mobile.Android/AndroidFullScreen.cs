using Android.OS;
using Android.Views;

namespace MissionPlanner.Mobile.Android;

/// <summary>
/// Full screen ("sticky immersive"): the status and navigation bars are hidden, a swipe in from the edge shows
/// them for a moment and they hide again. The window also goes into the camera cutout in landscape (the shared
/// view keeps its controls out of it through Avalonia's safe area). Android drops the state when the app goes to
/// the background, a dialog takes the focus or the phone turns, so the activity applies it again then.
/// </summary>
internal static class AndroidFullScreen
{
    // Android 8-10: hidden bars, sticky (they come back on a swipe and go again), the layout under them
    private const SystemUiFlags LegacyFlags =
        SystemUiFlags.ImmersiveSticky | SystemUiFlags.Fullscreen | SystemUiFlags.HideNavigation |
        SystemUiFlags.LayoutStable | SystemUiFlags.LayoutFullscreen | SystemUiFlags.LayoutHideNavigation;

    /// <param name="window">The activity's window.</param>
    /// <param name="on">Full screen, or the normal bars.</param>
    /// <param name="wasOn">Full screen was applied before (switching it off then restores the bars; otherwise the
    /// window is left as it is).</param>
    public static void Apply(Window window, bool on, bool wasOn)
    {
        if (!on && !wasOn)
            return;

        if (OperatingSystem.IsAndroidVersionAtLeast(28) && window.Attributes is { } attributes)
        {
            var mode = on ? LayoutInDisplayCutoutMode.ShortEdges : LayoutInDisplayCutoutMode.Default;
            if (attributes.LayoutInDisplayCutoutMode != mode)
            {
                attributes.LayoutInDisplayCutoutMode = mode;
                window.Attributes = attributes;
            }
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            // Android 15+ (targeting 35+) is always edge to edge; there this only hides the bars
            if (Build.VERSION.SdkInt < (BuildVersionCodes)35)
                window.SetDecorFitsSystemWindows(!on);
            var controller = window.InsetsController;
            if (controller == null)
                return;
            var bars = WindowInsets.Type.StatusBars() | WindowInsets.Type.NavigationBars();
            if (on)
            {
                controller.SystemBarsBehavior = (int)WindowInsetsControllerBehavior.ShowTransientBarsBySwipe;
                controller.Hide(bars);
            }
            else
            {
                controller.Show(bars);
            }

            return;
        }

#pragma warning disable CA1422, CS0618 // the only way before Android 11
        var view = window.DecorView;
        var flags = (SystemUiFlags)(int)view.SystemUiVisibility;
        flags = on ? flags | LegacyFlags : flags & ~LegacyFlags;
        view.SystemUiVisibility = (StatusBarVisibility)(int)flags;
#pragma warning restore CA1422, CS0618
    }

    private static readonly log4net.ILog Log = log4net.LogManager.GetLogger(typeof(AndroidFullScreen));
    private static string? _logged;

    /// <summary>
    /// Before Android 11 the hidden bars still report their size (the layout is "stable"), and Avalonia would
    /// keep the app clear of bars that are not there. In full screen only the camera cutout is kept clear
    /// (device pixels); null on Android 11+, where Avalonia's safe area is right.
    /// </summary>
    public static (int Left, int Top, int Right, int Bottom)? Insets(Window? window)
    {
        if (window == null || OperatingSystem.IsAndroidVersionAtLeast(30))
            return null;
        var result = (Left: 0, Top: 0, Right: 0, Bottom: 0);
        var root = window.DecorView.RootWindowInsets;
        if (OperatingSystem.IsAndroidVersionAtLeast(28) && root?.DisplayCutout is { } cutout)
            result = (cutout.SafeInsetLeft, cutout.SafeInsetTop, cutout.SafeInsetRight, cutout.SafeInsetBottom);

        // once per change, for a log sent from a device where it still looks wrong
        var line = $"full screen: window {window.DecorView.Width}x{window.DecorView.Height}, " +
#pragma warning disable CA1422, CS0618
                   $"system insets {root?.SystemWindowInsetLeft},{root?.SystemWindowInsetTop},{root?.SystemWindowInsetRight},{root?.SystemWindowInsetBottom}, " +
                   $"flags 0x{(int)window.DecorView.SystemUiVisibility:X}, " +
#pragma warning restore CA1422, CS0618
                   $"kept clear {result.Left},{result.Top},{result.Right},{result.Bottom}";
        if (line != _logged)
        {
            _logged = line;
            Log.Info(line);
        }

        return result;
    }
}
