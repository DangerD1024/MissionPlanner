using GMap.NET.MapProviders;
using MissionPlanner.App.Core.Maps;

namespace MissionPlanner.App.Tests.Maps;

/// <summary>The tile download queue, the cache-first fetcher and the map's loading counts, with fake downloads.</summary>
[TestClass]
public class TileLoadingTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [TestMethod]
    [Timeout(20000, CooperativeCancellation = true)]
    public async Task NoMoreThanTheLimitDownloadAtOnce()
    {
        var queue = new TileFetchQueue(3);
        using var gate = new ManualResetEventSlim();
        var running = 0;
        var peak = 0;
        var tasks = Enumerable.Range(0, 20).Select(i => queue.RunAsync(() =>
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref peak, now);
            gate.Wait(Wait);
            Interlocked.Decrement(ref running);
            return i;
        }, 0)).ToList();

        await WaitUntil(() => queue.InFlight == 3);
        Assert.AreEqual(17, queue.Queued);
        gate.Set();
        var results = await Task.WhenAll(tasks);

        CollectionAssert.AreEquivalent(Enumerable.Range(0, 20).ToArray(), results);
        Assert.IsLessThanOrEqualTo(3, peak);
        Assert.AreEqual(3, queue.PeakInFlight);
        Assert.AreEqual(0, queue.Queued);
        await WaitUntil(() => queue.InFlight == 0);
    }

    [TestMethod]
    [Timeout(20000, CooperativeCancellation = true)]
    public async Task TheMiddleOfTheViewDownloadsFirst()
    {
        var queue = new TileFetchQueue(1);
        using var gate = new ManualResetEventSlim();
        var blocker = queue.RunAsync(() => gate.Wait(Wait), 0);
        await WaitUntil(() => queue.InFlight == 1);

        // asked in screen order (top left first); priority is the distance from the middle
        var order = new List<string>();
        var asked = new (string Name, double Distance)[] { ("corner", 3.2), ("edge", 2.1), ("middle", 0.3), ("near", 1.0), ("near-2", 1.0) };
        var tasks = asked.Select(t => queue.RunAsync(() =>
        {
            lock (order)
                order.Add(t.Name);
            return t.Name;
        }, t.Distance)).ToList();
        Assert.AreEqual(5, queue.Queued);

        gate.Set();
        await blocker;
        await Task.WhenAll(tasks);
        // equal distances keep the order they were asked in
        CollectionAssert.AreEqual(new[] { "middle", "near", "near-2", "edge", "corner" }, order);
    }

    [TestMethod]
    [Timeout(20000, CooperativeCancellation = true)]
    public async Task ACancelledWaitingRequestIsDroppedAndNeverDownloaded()
    {
        var queue = new TileFetchQueue(1);
        using var gate = new ManualResetEventSlim();
        var blocker = queue.RunAsync(() => gate.Wait(Wait), 0);
        await WaitUntil(() => queue.InFlight == 1);

        using var panned = new CancellationTokenSource();
        var staleRan = false;
        var stale = queue.RunAsync(() => staleRan = true, 0, panned.Token);
        var current = queue.RunAsync(() => "now in view", 5);
        Assert.AreEqual(2, queue.Queued);

        // the map scrolled away from the stale tile before its turn
        panned.Cancel();
        Assert.AreEqual(1, queue.Queued, "dropped from the queue at once");
        await Assert.ThrowsAsync<TaskCanceledException>(() => stale);

        gate.Set();
        Assert.AreEqual("now in view", await current);
        Assert.IsFalse(staleRan, "the stale tile was never downloaded");
        await blocker;
    }

    [TestMethod]
    [Timeout(20000, CooperativeCancellation = true)]
    public async Task ADownloadAlreadyRunningFinishesWhenCancelled()
    {
        var queue = new TileFetchQueue(2);
        using var gate = new ManualResetEventSlim();
        using var cancel = new CancellationTokenSource();
        var running = queue.RunAsync(() =>
        {
            gate.Wait(Wait);
            return 42;
        }, 0, cancel.Token);
        await WaitUntil(() => queue.InFlight == 1);

        cancel.Cancel();
        gate.Set();
        // its tile still lands in the cache and is handed back
        Assert.AreEqual(42, await running);
    }

    [TestMethod]
    [Timeout(20000, CooperativeCancellation = true)]
    public async Task AStalledDownloadGivesItsSlotBack()
    {
        var queue = new TileFetchQueue(1, TimeSpan.FromMilliseconds(200));
        using var gate = new ManualResetEventSlim();
        var stalled = queue.RunAsync(() => gate.Wait(Wait), 0);
        var next = queue.RunAsync(() => "next", 1);

        var error = await Assert.ThrowsAsync<TimeoutException>(() => stalled);
        StringAssert.Contains(error.Message, "no answer");
        // the next one ran while the stalled one is still hanging
        Assert.AreEqual("next", await next.WaitAsync(Wait));
        gate.Set();
    }

    [TestMethod]
    [Timeout(20000, CooperativeCancellation = true)]
    public async Task ACachedTileDoesNotWaitBehindDownloads()
    {
        var queue = new TileFetchQueue(1);
        using var gate = new ManualResetEventSlim();
        var downloaded = new List<long>();
        var cached = new byte[] { 1, 2, 3 };
        var fetcher = new TileFetcher(queue,
            t => t.X == 7 ? cached : null,
            t =>
            {
                lock (downloaded)
                    downloaded.Add(t.X);
                gate.Wait(Wait);
                return (new byte[] { 9 }, null);
            });
        var osm = GMapProviders.OpenStreetMap;

        // the one download slot is taken and more wait behind it
        var slow = fetcher.FetchAsync(new TileRequest(osm, 1, 0, 17), 0, CancellationToken.None);
        var waiting = fetcher.FetchAsync(new TileRequest(osm, 2, 0, 17), 0, CancellationToken.None);
        await WaitUntil(() => queue.InFlight == 1 && queue.Queued == 1);

        var hit = await fetcher.FetchAsync(new TileRequest(osm, 7, 0, 17), 0, CancellationToken.None).WaitAsync(Wait);
        CollectionAssert.AreEqual(cached, hit.Bytes);
        Assert.IsNull(hit.Error);
        Assert.AreEqual(1, fetcher.Stats.CacheHits);
        lock (downloaded)
            CollectionAssert.DoesNotContain(downloaded, 7L, "a cached tile is not downloaded");

        gate.Set();
        await Task.WhenAll(slow, waiting);
        Assert.AreEqual(2, fetcher.Stats.Downloads);
    }

    [TestMethod]
    [Timeout(20000, CooperativeCancellation = true)]
    public async Task AFailedDownloadSaysWhy()
    {
        var fetcher = new TileFetcher(new TileFetchQueue(2), _ => null, _ => (null, new Exception("403 Forbidden")));
        Exception? raised = null;
        fetcher.Failed += (_, e) => raised = e;

        var result = await fetcher.FetchAsync(new TileRequest(GMapProviders.OpenStreetMap, 1, 1, 18), 0, CancellationToken.None);
        Assert.IsNull(result.Bytes);
        Assert.AreEqual("403 Forbidden", result.Error);
        Assert.AreEqual("403 Forbidden", raised?.Message);
        Assert.AreEqual(1, fetcher.Stats.DownloadFailures);
    }

    [TestMethod]
    [Timeout(20000, CooperativeCancellation = true)]
    public async Task CacheOnlyNeverDownloads()
    {
        var downloads = 0;
        var fetcher = new TileFetcher(new TileFetchQueue(2), _ => null, _ =>
        {
            Interlocked.Increment(ref downloads);
            return (new byte[] { 1 }, null);
        }) { CacheOnly = () => true };

        var result = await fetcher.FetchAsync(new TileRequest(GMapProviders.OpenStreetMap, 1, 1, 18), 0, CancellationToken.None);
        Assert.IsNull(result.Bytes);
        StringAssert.Contains(result.Error, "cache");
        Assert.AreEqual(0, downloads);
    }

    [TestMethod]
    public void TheBadgeShowsTilesLoadingThenFadesWhenIdle()
    {
        var activity = new TileLoadActivity();
        Assert.IsFalse(activity.IsActive, "hidden at first");

        activity.Report(12, 0);
        Assert.IsTrue(activity.IsActive);
        Assert.IsTrue(activity.IsLoading);
        Assert.AreEqual("Loading tiles 12", activity.Text);

        activity.Report(0, 0);
        Assert.IsFalse(activity.IsActive, "idle: hidden");
        Assert.IsNull(activity.NextExpiry());
    }

    [TestMethod]
    public void FailuresAreCountedWithTheLastErrorAndShownForAWhile()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var activity = new TileLoadActivity(() => now);
        var changed = new List<string?>();
        activity.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        activity.Report(4, 0);
        activity.Report(3, 0, "HTTP 403 Forbidden");
        activity.Report(3, 1);
        Assert.AreEqual("Loading tiles 3 · 1 failed", activity.Text);
        Assert.IsTrue(activity.HasFailures);
        StringAssert.Contains(activity.ToolTip, "403");
        CollectionAssert.Contains(changed, nameof(TileLoadActivity.Text));

        // nothing loading, a tile in view failed: shown for a while, then hidden
        activity.Report(0, 1);
        Assert.AreEqual("1 failed", activity.Text);
        Assert.IsTrue(activity.IsActive);
        Assert.IsNotNull(activity.NextExpiry());

        now += TileLoadActivity.FailureShownFor + TimeSpan.FromSeconds(1);
        activity.Update();
        Assert.IsFalse(activity.IsActive);
        Assert.IsNull(activity.LastError, "the old error is forgotten once hidden");

        // the failed tile retried and loaded: nothing failed any more
        activity.Report(1, 1);
        activity.Report(0, 0);
        Assert.IsFalse(activity.IsActive);
        Assert.AreEqual("", activity.Text);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while (value > (seen = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var until = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > until)
                Assert.Fail("timed out waiting");
            await Task.Delay(5);
        }
    }
}
