using System.Globalization;
using System.Text;
using log4net;
using log4net.Appender;
using log4net.Core;
using log4net.Repository.Hierarchy;

namespace MissionPlanner.App.Core.Diagnostics;

/// <summary>
/// The app's own log file (the phone app has no console): everything the app and the shared libraries
/// log at Info and above goes to "missionplanner.log" in a folder the platform chooses, with the
/// previous file kept as "missionplanner.1.log". The Link tab's "Send log" hands both to the system's
/// share sheet (<see cref="Services.PlatformShare"/>).
/// </summary>
public static class AppLog
{
    public const string FileName = "missionplanner.log";
    public const string PreviousName = "missionplanner.1.log";

    /// <summary>The file starts again (the old one becomes the previous) once it is this long.</summary>
    public const long MaxBytes = 2 * 1024 * 1024;

    private static readonly object Gate = new();
    private static readonly ILog Log = LogManager.GetLogger(typeof(AppLog));
    private static StreamWriter? _writer;
    private static Sink? _sink;
    private static long _length;
    private static string? _directory;
    private static string _header = "";

    /// <summary>The log file being written; null until <see cref="Start"/>.</summary>
    public static string? FilePath { get; private set; }

    /// <summary>The platform's own log as well (Android's logcat): level name and the line.</summary>
    public static Action<string, string>? Mirror { get; set; }

    public static bool IsStarted => FilePath != null;

    /// <summary>Starts logging into <paramref name="directory"/>; <paramref name="header"/> (version, device) opens every file.</summary>
    public static void Start(string directory, string header)
    {
        lock (Gate)
        {
            if (_sink != null)
                return;
            _directory = directory;
            _header = header;
            try
            {
                Directory.CreateDirectory(directory);
                Open(rotate: File.Exists(Path.Combine(directory, FileName)) && new FileInfo(Path.Combine(directory, FileName)).Length > MaxBytes / 2);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // no file: the platform's log still gets the lines
                _writer = null;
            }

            _sink = new Sink();
            var hierarchy = (Hierarchy)LogManager.GetRepository(typeof(AppLog).Assembly);
            hierarchy.Root.AddAppender(_sink);
            hierarchy.Root.Level = Level.Info;
            hierarchy.Configured = true;
        }

        AppDomain.CurrentDomain.UnhandledException += OnUnhandled;
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        Log.Info("==== " + header);
    }

    private static Timer? _watch;
    private static long _posted;
    private static long _lastStall;
    private static int _stalls;

    /// <summary>What the UI thread was doing last (set by the app's tick), for the stall report.</summary>
    public static string UiActivity { get; set; } = "";

    /// <summary>
    /// Watches the UI thread: a marker is posted to it ten times a second, and when it answers more than
    /// <paramref name="limitMs"/> late the log says for how long it was busy, the garbage collections meanwhile
    /// and the last activity. At most one line every two seconds, and a hundred in all.
    /// </summary>
    public static void WatchUi(Action<Action> post, int limitMs = 250)
    {
        if (_watch != null)
            return;
        var gc = (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
        _watch = new Timer(_ =>
        {
            if (Interlocked.Read(ref _posted) != 0)
                return; // still waiting for the last one
            var sent = Environment.TickCount64;
            Interlocked.Exchange(ref _posted, sent);
            var before = gc;
            try
            {
                post(() =>
                {
                    var late = Environment.TickCount64 - sent;
                    Interlocked.Exchange(ref _posted, 0);
                    var now = (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
                    gc = now;
                    if (late < limitMs || sent - _lastStall < 2000 || _stalls >= 100)
                        return;
                    _lastStall = sent;
                    _stalls++;
                    Log.Warn($"UI thread busy for {late} ms (collections gen0 +{now.Item1 - before.Item1}, gen1 +{now.Item2 - before.Item2}, " +
                             $"gen2 +{now.Item3 - before.Item3}; heap {GC.GetTotalMemory(false) / 1048576} MB; last: {UiActivity})");
                });
            }
            catch (Exception)
            {
                Interlocked.Exchange(ref _posted, 0);
            }
        }, null, 1000, 100);
    }

    /// <summary>Stops logging and closes the file (tests).</summary>
    public static void Stop()
    {
        AppDomain.CurrentDomain.UnhandledException -= OnUnhandled;
        TaskScheduler.UnobservedTaskException -= OnUnobserved;
        _watch?.Dispose();
        _watch = null;
        Interlocked.Exchange(ref _posted, 0);
        lock (Gate)
        {
            if (_sink != null)
                ((Hierarchy)LogManager.GetRepository(typeof(AppLog).Assembly)).Root.RemoveAppender(_sink);
            _sink = null;
            _writer?.Dispose();
            _writer = null;
            FilePath = null;
        }
    }

    /// <summary>
    /// One file to send: the previous log and the current one, under a name with the time in it.
    /// Null when nothing has been logged.
    /// </summary>
    public static string? Export(DateTime now)
    {
        lock (Gate)
        {
            if (_directory == null || FilePath == null)
                return null;
            _writer?.Flush();
            var target = Path.Combine(_directory, $"missionplanner-log-{now:yyyyMMdd-HHmmss}.txt");
            foreach (var old in Directory.GetFiles(_directory, "missionplanner-log-*.txt"))
                TryDelete(old);
            using var dst = File.Create(target);
            foreach (var part in new[] { Path.Combine(_directory, PreviousName), FilePath })
            {
                if (!File.Exists(part))
                    continue;
                using var src = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                src.CopyTo(dst);
            }

            return target;
        }
    }

    /// <summary>Exports the log and opens the share sheet; false when there is no log or no way to share.</summary>
    public static bool Send()
    {
        if (Services.PlatformShare.File is not { } share || Export(DateTime.Now) is not { } file)
            return false;
        Log.Info("log shared: " + Path.GetFileName(file));
        return share(file);
    }

    /// <summary>"12-01 14:42:40.497 WARN  VehicleSession: link lost" and the exception under it.</summary>
    internal static string Format(DateTime time, string level, string logger, string message, Exception? ex)
    {
        var dot = logger.LastIndexOf('.');
        var line = string.Create(CultureInfo.InvariantCulture,
            $"{time:MM-dd HH:mm:ss.fff} {level,-5} {(dot >= 0 ? logger[(dot + 1)..] : logger)}: {message}");
        return ex == null ? line : line + Environment.NewLine + ex;
    }

    private static void Open(bool rotate)
    {
        var path = Path.Combine(_directory!, FileName);
        if (rotate)
            File.Move(path, Path.Combine(_directory!, PreviousName), overwrite: true);
        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        _length = stream.Length;
        _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
        FilePath = path;
    }

    private static void Write(string level, string line)
    {
        lock (Gate)
        {
            try
            {
                if (_writer != null)
                {
                    if (_length > MaxBytes)
                    {
                        _writer.Dispose();
                        _writer = null;
                        Open(rotate: true);
                        _writer!.WriteLine("==== " + _header);
                    }

                    _writer.WriteLine(line);
                    _length += line.Length + 1;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                // a full or removed disk must not take the app down
            }
        }

        try
        {
            Mirror?.Invoke(level, line);
        }
        catch (Exception)
        {
            // logging never throws
        }
    }

    private static void OnUnhandled(object sender, UnhandledExceptionEventArgs e) =>
        Log.Fatal("unhandled exception" + (e.IsTerminating ? " (the app closes)" : ""), e.ExceptionObject as Exception);

    private static void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e) =>
        Log.Error("unobserved task exception", e.Exception);

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed class Sink : AppenderSkeleton
    {
        // the libraries repeat some lines twice a second for as long as they hold (the EKF state, the HUD warning):
        // the same line from the same place is kept once a minute
        private readonly Dictionary<string, long> _recent = new(StringComparer.Ordinal);

        protected override void Append(LoggingEvent e)
        {
            var message = e.RenderedMessage ?? "";
            if (e.ExceptionObject == null && e.Level != null && e.Level <= Level.Info)
            {
                var key = e.LoggerName + "|" + message;
                var now = Environment.TickCount64;
                lock (_recent)
                {
                    if (_recent.TryGetValue(key, out var last) && now - last < 60_000)
                        return;
                    if (_recent.Count > 256)
                        _recent.Clear();
                    _recent[key] = now;
                }
            }

            Write(e.Level?.Name ?? "INFO", Format(e.TimeStamp, e.Level?.Name ?? "INFO", e.LoggerName ?? "", message, e.ExceptionObject));
        }
    }
}
