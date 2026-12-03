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
}
