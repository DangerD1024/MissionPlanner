using Android.App;
using Android.Content;
using Android.OS;
using AndroidX.Core.Content;
using MissionPlanner.App.Core;
using MissionPlanner.App.Core.Diagnostics;
using MissionPlanner.App.Core.Updates;

namespace MissionPlanner.Mobile.Android;

/// <summary>
/// What the shared app asks of the phone: the log file (also in logcat, tag "MissionPlanner"), the share
/// sheet for it, and the system installer for a downloaded update.
/// </summary>
internal static class AndroidPlatform
{
    public const string LogTag = "MissionPlanner";
    private const string Authority = "org.missionplanner.mp3.files";

    private static readonly log4net.ILog Log = log4net.LogManager.GetLogger(typeof(AndroidPlatform));

    public static void Start(Application app)
    {
        // the app's folder on shared storage (Android/data/org.missionplanner.mp3/files/logs): a computer
        // can copy the log from there too; the private folder where the phone has no such storage
        var root = app.GetExternalFilesDir(null)?.AbsolutePath ?? app.FilesDir!.AbsolutePath;
        var version = app.PackageManager?.GetPackageInfo(app.PackageName ?? "", 0)?.LongVersionCode ?? 0;
        AppLog.Mirror = (level, line) => global::Android.Util.Log.WriteLine(level switch
        {
            "DEBUG" => global::Android.Util.LogPriority.Debug,
            "INFO" => global::Android.Util.LogPriority.Info,
            "WARN" => global::Android.Util.LogPriority.Warn,
            _ => global::Android.Util.LogPriority.Error,
        }, LogTag, line);
        global::MissionPlanner.App.Core.Services.PlatformShare.File = file => Share(app, file);
        // sticky immersive and the cutout: MainActivity / AndroidFullScreen
        global::MissionPlanner.App.Core.ViewModels.Mobile.MobileShellViewModel.FullScreenSupported = true;
        global::MissionPlanner.Mobile.Views.MobileShellView.FullScreenInsets = () => AndroidFullScreen.Insets(MainActivity.Current?.Window);
        AppLog.Start(Path.Combine(root, "logs"),
            $"Mission Planner {AppVersion.Display} (build {version}), Android {Build.VERSION.Release} (API {(int)Build.VERSION.SdkInt}), {Build.Manufacturer} {Build.Model}");

        var updates = Path.Combine(app.CacheDir!.AbsolutePath, "updates");
        UpdateViewModel.PlatformDownloadFolder = updates;
        UpdateViewModel.PlatformInstall = file => Install(app, file);
        // a package from an earlier start is installed by now, or was given up
        try
        {
            if (Directory.Exists(updates))
            {
                foreach (var old in Directory.GetFiles(updates))
                    File.Delete(old);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn("old update", ex);
        }
    }

    /// <summary>The share sheet (mail, messengers, Drive, save to files) for the log or a saved parameter file.</summary>
    private static bool Share(Context app, string file)
    {
        try
        {
            var uri = FileProvider.GetUriForFile(app, Authority, new Java.IO.File(file))!;
            var send = new Intent(Intent.ActionSend);
            send.SetType(file.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ? "text/plain" : "application/octet-stream");
            send.PutExtra(Intent.ExtraStream, uri);
            send.PutExtra(Intent.ExtraSubject, $"Mission Planner {AppVersion.Display}: {Path.GetFileName(file)} ({Build.Manufacturer} {Build.Model})");
            // the clip carries the read grant to whichever app is picked
            send.ClipData = ClipData.NewRawUri(Path.GetFileName(file), uri);
            send.AddFlags(ActivityFlags.GrantReadUriPermission);
            var chooser = Intent.CreateChooser(send, "Send " + Path.GetFileName(file))!;
            chooser.AddFlags(ActivityFlags.GrantReadUriPermission);
            Start(app, chooser);
            return true;
        }
        catch (Exception ex) when (ex is Java.Lang.Exception or InvalidOperationException or IOException)
        {
            Log.Warn("share log", ex);
            return false;
        }
    }

    /// <summary>
    /// The system's installer for the downloaded .apk: it asks the user (and, the first time, to allow Mission
    /// Planner to install apps) and puts the new version over this one. The package must be signed with the
    /// same key as the installed app, as every release is.
    /// </summary>
    private static bool Install(Context app, string file)
    {
        try
        {
            var uri = FileProvider.GetUriForFile(app, Authority, new Java.IO.File(file))!;
            var view = new Intent(Intent.ActionView);
            view.SetDataAndType(uri, "application/vnd.android.package-archive");
            view.AddFlags(ActivityFlags.GrantReadUriPermission);
            Log.Info($"update: installer opened for {Path.GetFileName(file)} ({new FileInfo(file).Length} bytes)");
            Start(app, view);
            return true;
        }
        catch (Exception ex) when (ex is Java.Lang.Exception or InvalidOperationException or IOException)
        {
            Log.Warn("install update", ex);
            return false;
        }
    }

    private static void Start(Context app, Intent intent)
    {
        if (MainActivity.Current is { } activity)
        {
            activity.StartActivity(intent);
            return;
        }

        intent.AddFlags(ActivityFlags.NewTask);
        app.StartActivity(intent);
    }
}
