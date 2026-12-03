using System.Globalization;
using MissionPlanner.App.Core.Localization;
using MissionPlanner.Utilities;

namespace MissionPlanner.App.Core;

/// <summary>
/// The first start of an installed (or updated) build. That one is slower than every later start: Windows
/// Defender checks each newly written program file as it is first loaded and nothing is in the disk cache
/// yet. The desktop app shows a startup window with progress then (and only then).
/// </summary>
/// <remarks>
/// The build is identified by the version and the time the app's executable was written, so an update or
/// a reinstall over the same version counts as a new first start, and a rebuilt developer copy too.
/// Kept in the settings file, per user.
/// </remarks>
public static class FirstStart
{
    public const string SettingKey = "next_started_build";

    /// <summary>"3.0.10b|638...": the version and the executable's write time (UTC ticks).</summary>
    public static string Stamp(string version, DateTime writtenUtc) =>
        version + "|" + writtenUtc.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture);

    /// <summary>True unless the stamp saved by the last start is this build's.</summary>
    public static bool IsFirstStart(string? savedStamp, string currentStamp) =>
        !string.Equals(savedStamp, currentStamp, StringComparison.Ordinal);

    /// <summary>This build's stamp, from the running executable (the entry assembly as a fallback).</summary>
    public static string CurrentStamp()
    {
        var file = Environment.ProcessPath;
        if (string.IsNullOrEmpty(file) || !File.Exists(file))
            file = System.Reflection.Assembly.GetEntryAssembly()?.Location;
        var written = !string.IsNullOrEmpty(file) && File.Exists(file) ? File.GetLastWriteTimeUtc(file) : DateTime.MinValue;
        return Stamp(AppVersion.Display, written);
    }

    /// <summary>Whether this is the first start of this build for this user (settings must be loaded).</summary>
    public static bool IsFirstStartOfThisBuild() => IsFirstStart(Settings.Instance[SettingKey], CurrentStamp());

    /// <summary>Remembers that this build has started; written straight away, so a crash later does not repeat it.</summary>
    public static void MarkStarted()
    {
        Settings.Instance[SettingKey] = CurrentStamp();
        try
        {
            Settings.Instance.Save();
        }
        catch (Exception)
        {
            // saved again when the app closes
        }
    }
}

/// <summary>
/// Progress through the startup steps the startup window shows: each step has a weight (its share of a
/// slow first start, as measured) and the bar stands at the share of the steps before the current one.
/// <see cref="Text"/> is English, translated by the view.
/// </summary>
public sealed class StartupProgress
{
    private readonly IReadOnlyList<(string Text, double Weight)> _steps;
    private readonly double _total;

    public StartupProgress(IReadOnlyList<(string Text, double Weight)> steps)
    {
        if (steps.Count == 0)
            throw new ArgumentException("at least one step", nameof(steps));
        _steps = steps;
        _total = steps.Sum(s => Math.Max(0, s.Weight));
        Text = steps[0].Text;
    }

    /// <summary>The desktop app's steps after the settings are loaded, weighted by a measured first start.</summary>
    public static StartupProgress Desktop() => new([
        (L.N("Loading settings and maps"), 15),
        (L.N("Starting vehicle services"), 15),
        (L.N("Preparing the screens"), 20),
        (L.N("Building the main window"), 25),
        (L.N("Opening the main window"), 25),
    ]);

    /// <summary>The step under way (0-based).</summary>
    public int Step { get; private set; }

    public int StepCount => _steps.Count;

    /// <summary>What the current step does, in English.</summary>
    public string Text { get; private set; }

    /// <summary>0..100: the weight of the steps already done.</summary>
    public double Percent { get; private set; }

    public event EventHandler? Changed;

    /// <summary>Starts step <paramref name="step"/> (clamped to the list); the steps before it count as done.</summary>
    public void Begin(int step)
    {
        step = Math.Clamp(step, 0, _steps.Count - 1);
        Step = step;
        Text = _steps[step].Text;
        var done = 0.0;
        for (var i = 0; i < step; i++)
            done += Math.Max(0, _steps[i].Weight);
        Percent = _total > 0 ? 100.0 * done / _total : 0;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Starts the step after the current one.</summary>
    public void Next() => Begin(Step + 1);

    /// <summary>Every step done: the bar full.</summary>
    public void Complete()
    {
        Step = _steps.Count - 1;
        Percent = 100;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
