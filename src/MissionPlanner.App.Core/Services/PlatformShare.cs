namespace MissionPlanner.App.Core.Services;

/// <summary>
/// The phone's share sheet (mail, messengers, Drive, "save to files") for a file the app wrote: the log, a
/// saved parameter file. Null where there is none (the desktop saves where the user says).
/// </summary>
public static class PlatformShare
{
    /// <summary>Opens the share sheet for the file; false when it could not be shown.</summary>
    public static Func<string, bool>? File { get; set; }
}
