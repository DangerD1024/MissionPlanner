using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MissionPlanner.App.Core.ViewModels.Logs;

/// <summary>
/// The log browser's time cursor and 3D replay: the flight read from the log (<see cref="FlightTrack"/>),
/// a cursor time shared by the graph, the map and the 3D view, playback at a chosen speed, and the
/// 3D view's camera mode. The view advances playback with <see cref="Advance"/>.
/// </summary>
public sealed partial class LogReplayViewModel : ObservableObject
{
    public static IReadOnlyList<double> Speeds { get; } = [0.25, 0.5, 1, 2, 5, 10, 20, 50, 100];

    private int _loadVersion;

    /// <summary>The flight, null before a log is read (or while reading).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFlight), nameof(Legend), nameof(Start), nameof(End), nameof(HasMission))]
    private FlightTrack? _track;

    /// <summary>Why there is nothing to show in 3D (no GPS), or "Reading the flight…"; null when there is.</summary>
    [ObservableProperty]
    private string? _message;

    /// <summary>The cursor, seconds on the log's clock (the graphs' time axis); NaN when none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CursorText), nameof(CurrentMode), nameof(CursorDetail))]
    private double _cursorTime = double.NaN;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayGlyph))]
    private bool _isPlaying;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SpeedText))]
    private double _speed = 1;

    /// <summary>The 3D camera follows the vehicle; off after the user pans.</summary>
    [ObservableProperty]
    private bool _follow = true;

    public bool HasFlight => Track is { HasPosition: true };

    public bool HasMission => Track is { Mission.Count: > 0 };

    public IReadOnlyList<ModeLegendItem> Legend => Track?.Legend ?? [];

    public double Start => Track?.Start ?? 0;

    public double End => Track?.End ?? 0;

    public string PlayGlyph => IsPlaying ? "❚❚" : "▶";

    public string SpeedText => Speed.ToString("0.##", CultureInfo.InvariantCulture) + "×";

    public string CursorText => double.IsNaN(CursorTime) ? "" : LogEvent.FormatTime(CursorTime) + " / " + LogEvent.FormatTime(End);

    public string? CurrentMode => double.IsNaN(CursorTime) ? null : Track?.ModeAt(CursorTime)?.Name;

    /// <summary>"LOITER · 123 m" at the cursor.</summary>
    public string CursorDetail
    {
        get
        {
            if (double.IsNaN(CursorTime) || Track?.StateAt(CursorTime) is not { } s)
                return "";
            var alt = string.Create(CultureInfo.InvariantCulture, $"{s.Alt:0} m") +
                      (Track.AltitudeReference == FlightAltitudeReference.Amsl ? " AMSL" : "");
            return CurrentMode is { } mode ? mode + "  ·  " + alt : alt;
        }
    }

    /// <summary>Reads the flight of a log (off the UI thread) and puts the cursor at its start.</summary>
    public async Task LoadAsync(LogSource source)
    {
        var version = ++_loadVersion;
        IsPlaying = false;
        Track = null;
        Message = "Reading the flight…";
        FlightTrack track;
        try
        {
            track = await Task.Run(() => FlightTrackExtractor.Extract(source));
        }
        catch (Exception ex)
        {
            if (version == _loadVersion)
                Message = "Could not read the flight: " + ex.Message;
            return;
        }

        if (version != _loadVersion)
            return;
        Track = track;
        Message = track.HasPosition ? null : "No position in this log (no GPS fix): nothing to show in 3D.";
        CursorTime = track.HasPosition ? track.Start : double.NaN;
    }

    public void Clear()
    {
        _loadVersion++;
        IsPlaying = false;
        Track = null;
        Message = null;
        CursorTime = double.NaN;
    }

    /// <summary>Moves the cursor on by <paramref name="realSeconds"/> of playback; stops at the end. Returns whether it moved.</summary>
    public bool Advance(double realSeconds)
    {
        if (!IsPlaying || !HasFlight || realSeconds <= 0)
            return false;
        var t = (double.IsNaN(CursorTime) ? Start : CursorTime) + realSeconds * Speed;
        if (t >= End)
        {
            t = End;
            IsPlaying = false;
        }

        CursorTime = t;
        return true;
    }

    /// <summary>Puts the cursor at a time (clamped to the flight).</summary>
    public void Seek(double time)
    {
        if (!double.IsFinite(time))
            return;
        CursorTime = HasFlight ? Math.Clamp(time, Start, End) : time;
    }

    [RelayCommand]
    private void PlayPause()
    {
        if (!HasFlight)
            return;
        // at the end: from the start again
        if (!IsPlaying && (double.IsNaN(CursorTime) || CursorTime >= End))
            CursorTime = Start;
        IsPlaying = !IsPlaying;
    }

    [RelayCommand]
    private void Faster() => Speed = Speeds.FirstOrDefault(s => s > Speed + 1e-9, Speeds[^1]);

    [RelayCommand]
    private void Slower() => Speed = Speeds.LastOrDefault(s => s < Speed - 1e-9, Speeds[0]);

    [RelayCommand]
    private void ToStart() => Seek(Start);

    [RelayCommand]
    private void ToEnd() => Seek(End);
}
