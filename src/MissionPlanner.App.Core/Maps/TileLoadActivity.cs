using CommunityToolkit.Mvvm.ComponentModel;
using MissionPlanner.App.Core.Localization;

namespace MissionPlanner.App.Core.Maps;

/// <summary>
/// What one map is waiting for: tiles being fetched (<see cref="Pending"/>), tiles in view that could not be had
/// (<see cref="Failed"/>, with the <see cref="LastError"/>), and whether to show the loading indicator at all
/// (<see cref="IsActive"/>: while anything is pending, and for a while after a failure). Changed on the UI thread
/// only (the map calls it as it requests and receives tiles).
/// </summary>
public sealed partial class TileLoadActivity : ObservableObject
{
    /// <summary>How long a failure keeps the indicator up once nothing is loading.</summary>
    public static readonly TimeSpan FailureShownFor = TimeSpan.FromSeconds(8);

    private readonly Func<DateTime> _now;
    private DateTime _lastFailureAt = DateTime.MinValue;

    public TileLoadActivity(Func<DateTime>? clock = null) => _now = clock ?? (() => DateTime.UtcNow);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Text), nameof(IsLoading))]
    private int _pending;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Text), nameof(HasFailures))]
    private int _failed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolTip))]
    private string? _lastError;

    [ObservableProperty]
    private bool _isActive;

    public bool IsLoading => Pending > 0;

    public bool HasFailures => Failed > 0;

    /// <summary>"Loading tiles 12", "Loading tiles 12 · 3 failed", or "3 failed" once nothing is loading.</summary>
    public string Text
    {
        get
        {
            var loading = Pending > 0 ? L.Format("Loading tiles {0}", Pending) : null;
            var failed = Failed > 0 ? L.Format("{0} failed", Failed) : null;
            return loading != null && failed != null ? loading + " · " + failed : loading ?? failed ?? "";
        }
    }

    public string? ToolTip => LastError == null ? null : L.Format("Last error: {0}", LastError);

    /// <summary>
    /// The map's counts now: requests out (<paramref name="pending"/>), tiles in view that failed
    /// (<paramref name="failed"/>), and the error of a request that just failed, if one did.
    /// </summary>
    public void Report(int pending, int failed, string? newError = null)
    {
        Pending = Math.Max(0, pending);
        Failed = Math.Max(0, failed);
        if (newError != null)
        {
            LastError = newError;
            _lastFailureAt = _now();
        }

        Update();
    }

    /// <summary>Re-evaluates <see cref="IsActive"/> (the map calls it again once a failure has been shown long enough).</summary>
    public void Update()
    {
        var recent = _now() - _lastFailureAt < FailureShownFor;
        IsActive = Pending > 0 || (Failed > 0 && recent);
        if (!IsActive && !recent)
            LastError = null;
    }

    /// <summary>When <see cref="IsActive"/> may next change by itself (a failure expiring), or null.</summary>
    public TimeSpan? NextExpiry()
    {
        if (Pending > 0 || Failed == 0)
            return null;
        var left = _lastFailureAt + FailureShownFor - _now();
        return left > TimeSpan.Zero ? left : null;
    }
}
