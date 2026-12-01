using log4net;
using MissionPlanner.App.Core.Diagnostics;

namespace MissionPlanner.App.Tests;

/// <summary>The phone app's log file: what the app and the libraries log, kept for "Send log".</summary>
[TestClass]
[DoNotParallelize]
public class AppLogTests
{
    private string _folder = "";

    [TestInitialize]
    public void Init() => _folder = Path.Combine(TestEnvironment.DataRoot, "applog-" + Guid.NewGuid().ToString("N"));

    [TestCleanup]
    public void Cleanup()
    {
        AppLog.Stop();
        AppLog.Mirror = null;
        MissionPlanner.App.Core.Services.PlatformShare.File = null;
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, true);
    }

    [TestMethod]
    public void LinesHaveTimeLevelAndShortLoggerName()
    {
        var line = AppLog.Format(new DateTime(2026, 12, 1, 14, 42, 40, 497), "WARN", "MissionPlanner.App.Core.Session.VehicleSession", "link lost", null);
        Assert.AreEqual("12-01 14:42:40.497 WARN  VehicleSession: link lost", line);
        StringAssert.Contains(AppLog.Format(DateTime.Now, "ERROR", "X", "failed", new IOException("gone")), "IOException: gone");
    }

    [TestMethod]
    public void LogsToTheFileAndThePlatformAndSharesBothFiles()
    {
        var mirrored = new List<string>();
        string? shared = null;
        AppLog.Mirror = (level, line) =>
        {
            lock (mirrored)
                mirrored.Add(level + "|" + line);
        };
        Assert.IsFalse(AppLog.Send(), "nothing to send before the log starts");

        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, AppLog.PreviousName), "the start before\n");
        AppLog.Start(_folder, "Mission Planner test, a phone");
        Assert.IsTrue(AppLog.IsStarted);
        var log = LogManager.GetLogger(typeof(AppLogTests));
        log.Info("connect usb:1209:5741:0");
        log.Warn("link lost", new IOException("device gone"));
        log.Debug("not kept");
        for (var i = 0; i < 5; i++)
            log.Info("EKF red uninit"); // a line the library repeats twice a second

        var text = ReadShared(AppLog.FilePath!);
        StringAssert.Contains(text, "==== Mission Planner test, a phone");
        StringAssert.Contains(text, "INFO  AppLogTests: connect usb:1209:5741:0");
        StringAssert.Contains(text, "WARN  AppLogTests: link lost");
        StringAssert.Contains(text, "IOException: device gone");
        Assert.IsFalse(text.Contains("not kept"), "Info and above");
        Assert.AreEqual(1, text.Split("EKF red uninit").Length - 1, "a repeated line is kept once a minute");
        lock (mirrored)
            Assert.IsTrue(mirrored.Any(m => m.StartsWith("WARN|", StringComparison.Ordinal) && m.Contains("link lost")));

        Assert.IsFalse(AppLog.Send(), "no share sheet on this platform");
        MissionPlanner.App.Core.Services.PlatformShare.File = file =>
        {
            shared = file;
            return true;
        };
        Assert.IsTrue(AppLog.Send());
        StringAssert.StartsWith(Path.GetFileName(shared!), "missionplanner-log-");
        var sent = File.ReadAllText(shared!);
        StringAssert.StartsWith(sent, "the start before");
        StringAssert.Contains(sent, "connect usb:1209:5741:0");

        // sending again leaves one export behind, not a pile
        Assert.IsNotNull(AppLog.Export(DateTime.Now.AddSeconds(5)));
        Assert.AreEqual(1, Directory.GetFiles(_folder, "missionplanner-log-*.txt").Length);
    }

    [TestMethod]
    public void LongLogStartsAgainAndKeepsThePreviousFile()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, AppLog.FileName), new string('x', (int)AppLog.MaxBytes));
        AppLog.Start(_folder, "header");
        LogManager.GetLogger(typeof(AppLogTests)).Info("fresh");
        Assert.AreEqual(AppLog.MaxBytes, new FileInfo(Path.Combine(_folder, AppLog.PreviousName)).Length);
        var text = ReadShared(AppLog.FilePath!);
        Assert.IsTrue(text.Length < 2000);
        StringAssert.Contains(text, "fresh");
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
