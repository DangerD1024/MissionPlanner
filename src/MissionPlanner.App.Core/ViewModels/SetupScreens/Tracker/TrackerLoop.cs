using MissionPlanner.Antenna;

namespace MissionPlanner.App.Core.ViewModels.SetupScreens.Tracker;

/// <summary>
/// Points a tracker at the vehicle while it is connected: ten times a second (TrackerGeneric's mainloop) it asks
/// where to point and hands the bearing and elevation to the driver. A missing aim (no vehicle position, no
/// tracker home) leaves the tracker where it is; a failed write is remembered and the loop carries on.
/// </summary>
public sealed class TrackerLoop
{
    public static readonly TimeSpan DefaultPeriod = TimeSpan.FromMilliseconds(100);

    private readonly ITrackerOutput _output;
    private readonly Func<TrackerAim?> _aim;
    private readonly TimeSpan _period;
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _task;
    private TrackerAim? _lastAim;
    private Exception? _lastError;
    private int _updates;

    public TrackerLoop(ITrackerOutput output, Func<TrackerAim?> aim, TimeSpan? period = null)
    {
        _output = output;
        _aim = aim;
        _period = period ?? DefaultPeriod;
    }

    public ITrackerOutput Output => _output;

    /// <summary>The direction last sent to the tracker.</summary>
    public TrackerAim? LastAim
    {
        get
        {
            lock (_gate)
                return _lastAim;
        }
    }

    /// <summary>The last write that failed (cleared by the next one that works).</summary>
    public Exception? LastError
    {
        get
        {
            lock (_gate)
                return _lastError;
        }
    }

    /// <summary>How many directions were sent.</summary>
    public int Updates => Volatile.Read(ref _updates);

    public bool IsRunning => _task is { IsCompleted: false };

    /// <summary>One update: works out the direction and sends it. True when one was sent.</summary>
    public bool Step()
    {
        TrackerAim? aim;
        try
        {
            aim = _aim();
            if (aim is not { } a)
                return false;
            _output.PanAndTilt(a.Bearing, a.Elevation);
        }
        catch (Exception ex)
        {
            lock (_gate)
                _lastError = ex;
            return false;
        }

        lock (_gate)
        {
            _lastAim = aim;
            _lastError = null;
        }

        Interlocked.Increment(ref _updates);
        return true;
    }

    public void Start()
    {
        if (IsRunning)
            return;
        var cts = new CancellationTokenSource();
        _cts = cts;
        _task = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                Step();
                try
                {
                    await Task.Delay(_period, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        });
    }

    /// <summary>Stops the updates (the port stays as it is; the owner closes it).</summary>
    public async Task StopAsync()
    {
        var cts = _cts;
        var task = _task;
        _cts = null;
        _task = null;
        if (cts == null || task == null)
            return;
        cts.Cancel();
        await task.ConfigureAwait(false);
        cts.Dispose();
    }
}
