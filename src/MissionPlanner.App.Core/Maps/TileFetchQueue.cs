namespace MissionPlanner.App.Core.Maps;

/// <summary>
/// Tile downloads waiting for a connection, run a few at a time, lowest <c>priority</c> first (the map passes
/// each tile's distance from the middle of the view, so the middle loads first), ties in the order asked.
/// A request whose token is cancelled while it waits is dropped at once (the map cancels tiles that scrolled
/// out of view); one already downloading finishes, so its tile still lands in the disk cache. A download
/// that takes longer than <see cref="Timeout"/> gives its slot back (and fails with a <see cref="TimeoutException"/>)
/// so a stalled server cannot hold the queue up.
/// </summary>
public sealed class TileFetchQueue
{
    private readonly object _lock = new();
    private readonly PriorityQueue<Item, (double Priority, long Seq)> _waiting = new();
    private long _seq;
    private int _queued;
    private int _running;
    private int _peak;

    public TileFetchQueue(int maxConcurrent, TimeSpan? timeout = null)
    {
        MaxConcurrent = Math.Max(1, maxConcurrent);
        Timeout = timeout ?? TimeSpan.FromSeconds(20);
    }

    public int MaxConcurrent { get; }

    public TimeSpan Timeout { get; }

    /// <summary>Requests waiting for a slot.</summary>
    public int Queued => Volatile.Read(ref _queued);

    /// <summary>Requests downloading now.</summary>
    public int InFlight => Volatile.Read(ref _running);

    /// <summary>The most that ever ran at once (tests check the limit holds).</summary>
    public int PeakInFlight => Volatile.Read(ref _peak);

    /// <summary>Raised on any thread when <see cref="Queued"/> or <see cref="InFlight"/> changed.</summary>
    public event Action? Changed;

    /// <summary>Runs <paramref name="work"/> (blocking is fine: it runs on a pool thread) when a slot is free.</summary>
    public Task<T> RunAsync<T>(Func<T> work, double priority, CancellationToken cancel = default)
    {
        if (cancel.IsCancellationRequested)
            return Task.FromCanceled<T>(cancel);

        var item = new Item<T>(this, work);
        // registered before it is queued, so the queue never starts an item without its registration
        if (cancel.CanBeCanceled)
            item.Registration = cancel.Register(() => CancelWaiting(item, cancel));
        lock (_lock)
        {
            if (item.State == ItemState.Cancelled)
                return item.Completion.Task;
            _waiting.Enqueue(item, (priority, _seq++));
            item.Queued = true;
            _queued++;
        }

        Changed?.Invoke();
        Pump();
        return item.Completion.Task;
    }

    private void CancelWaiting(Item item, CancellationToken cancel)
    {
        lock (_lock)
        {
            // one already started finishes (its tile is still worth caching)
            if (item.State != ItemState.Waiting)
                return;
            item.State = ItemState.Cancelled;
            if (item.Queued)
                _queued--;
        }

        item.SetCancelled(cancel);
        Changed?.Invoke();
        // a cancelled item stays in the heap and is skipped when it comes up
    }

    private void Pump()
    {
        List<Item>? start = null;
        lock (_lock)
        {
            while (_running < MaxConcurrent && _waiting.TryDequeue(out var item, out _))
            {
                if (item.State != ItemState.Waiting)
                    continue;
                item.State = ItemState.Running;
                _queued--;
                _running++;
                _peak = Math.Max(_peak, _running);
                (start ??= []).Add(item);
            }
        }

        if (start == null)
            return;
        foreach (var item in start)
        {
            item.Registration.Dispose();
            _ = Task.Run(item.Execute);
            _ = WatchAsync(item);
        }

        Changed?.Invoke();
    }

    private async Task WatchAsync(Item item)
    {
        try
        {
            await item.Done.WaitAsync(Timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // the download goes on in the background (its thread cannot be stopped), but the slot is free again
            item.SetTimedOut(Timeout);
            Release(item);
        }
    }

    private void Release(Item item)
    {
        if (Interlocked.Exchange(ref item.Released, 1) != 0)
            return;
        lock (_lock)
            _running--;
        Changed?.Invoke();
        Pump();
    }

    private enum ItemState
    {
        Waiting,
        Running,
        Cancelled,
    }

    private abstract class Item(TileFetchQueue owner)
    {
        public ItemState State;
        public bool Queued;
        public int Released;
        public CancellationTokenRegistration Registration;
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Done => _done.Task;

        public void Execute()
        {
            try
            {
                Run();
            }
            finally
            {
                _done.TrySetResult();
                owner.Release(this);
            }
        }

        protected abstract void Run();

        public abstract void SetCancelled(CancellationToken cancel);

        public abstract void SetTimedOut(TimeSpan after);
    }

    private sealed class Item<T>(TileFetchQueue owner, Func<T> work) : Item(owner)
    {
        public readonly TaskCompletionSource<T> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override void Run()
        {
            try
            {
                Completion.TrySetResult(work());
            }
            catch (Exception ex)
            {
                Completion.TrySetException(ex);
            }
        }

        public override void SetCancelled(CancellationToken cancel) => Completion.TrySetCanceled(cancel);

        public override void SetTimedOut(TimeSpan after) =>
            Completion.TrySetException(new TimeoutException($"no answer in {after.TotalSeconds:0} s"));
    }
}
