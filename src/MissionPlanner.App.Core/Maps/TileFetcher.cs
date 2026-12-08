using System.Diagnostics;
using GMap.NET.MapProviders;

namespace MissionPlanner.App.Core.Maps;

/// <summary>One tile of one provider (a single layer).</summary>
public readonly record struct TileRequest(GMapProvider Provider, long X, long Y, int Zoom);

/// <summary>
/// Where a tile comes from: the disk cache straight away (on a pool thread, never waiting behind downloads), else
/// the server through the <see cref="TileFetchQueue"/> at the caller's priority. The cache and the download are
/// passed in (<see cref="MapTiles"/> uses GMap.NET's; tests use fakes).
/// </summary>
public sealed class TileFetcher(
    TileFetchQueue downloads,
    Func<TileRequest, byte[]?> readCache,
    Func<TileRequest, (byte[]? Bytes, Exception? Error)> download,
    TileLoadStats? stats = null)
{
    private static readonly Exception NotCached = new("not in the tile cache (map set to cache only)");

    public TileFetchQueue Downloads { get; } = downloads;

    public TileLoadStats Stats { get; } = stats ?? new TileLoadStats();

    /// <summary>True: a tile missing from the cache is not downloaded (Mission Planner's "cache only").</summary>
    public Func<bool> CacheOnly { get; init; } = () => false;

    /// <summary>Runs on a pool thread before the cache is read (provider setup that may block).</summary>
    public Action<TileRequest>? Prepare { get; init; }

    /// <summary>Awaited before a download is queued (Google's version lookup).</summary>
    public Func<TileRequest, CancellationToken, Task>? BeforeDownload { get; init; }

    /// <summary>Raised on a worker thread when a tile could not be had.</summary>
    public event Action<TileRequest, Exception>? Failed;

    public async Task<(byte[]? Bytes, string? Error)> FetchAsync(TileRequest tile, double priority, CancellationToken cancel)
    {
        var started = Stopwatch.GetTimestamp();
        var cached = await Task.Run(() =>
        {
            Prepare?.Invoke(tile);
            return readCache(tile);
        }, cancel).ConfigureAwait(false);
        if (cached != null)
        {
            Stats.CacheHit(Stopwatch.GetElapsedTime(started));
            return (cached, null);
        }

        if (CacheOnly())
        {
            Failed?.Invoke(tile, NotCached);
            return (null, NotCached.Message);
        }

        if (BeforeDownload != null)
            await BeforeDownload(tile, cancel).ConfigureAwait(false);

        var queued = Stopwatch.GetTimestamp();
        try
        {
            return await Downloads.RunAsync(() =>
            {
                var begun = Stopwatch.GetTimestamp();
                Stats.Waited(Stopwatch.GetElapsedTime(queued, begun));
                var (bytes, error) = download(tile);
                Stats.Downloaded(Stopwatch.GetElapsedTime(begun), bytes != null);
                if (error != null)
                    Failed?.Invoke(tile, error);
                return (bytes, bytes == null ? error?.Message ?? "no tile" : null);
            }, priority, cancel).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            Stats.Downloaded(Stopwatch.GetElapsedTime(queued), false);
            Failed?.Invoke(tile, ex);
            return (null, ex.Message);
        }
    }
}

/// <summary>Counts and times of tile reads since start (thread-safe), for diagnostics and measurements.</summary>
public sealed class TileLoadStats
{
    private long _cacheHits, _cacheTicks, _downloads, _downloadFailures, _downloadTicks, _waits, _waitTicks, _maxWaitTicks;

    public long CacheHits => Interlocked.Read(ref _cacheHits);

    public long Downloads => Interlocked.Read(ref _downloads);

    public long DownloadFailures => Interlocked.Read(ref _downloadFailures);

    internal void CacheHit(TimeSpan took)
    {
        Interlocked.Increment(ref _cacheHits);
        Interlocked.Add(ref _cacheTicks, took.Ticks);
    }

    internal void Waited(TimeSpan took)
    {
        Interlocked.Increment(ref _waits);
        Interlocked.Add(ref _waitTicks, took.Ticks);
        long seen;
        while (took.Ticks > (seen = Interlocked.Read(ref _maxWaitTicks)) &&
               Interlocked.CompareExchange(ref _maxWaitTicks, took.Ticks, seen) != seen)
        {
        }
    }

    internal void Downloaded(TimeSpan took, bool ok)
    {
        Interlocked.Increment(ref _downloads);
        if (!ok)
            Interlocked.Increment(ref _downloadFailures);
        Interlocked.Add(ref _downloadTicks, took.Ticks);
    }

    private static double Ms(long ticks, long n) => n == 0 ? 0 : TimeSpan.FromTicks(ticks / n).TotalMilliseconds;

    public override string ToString() =>
        $"cache hits {CacheHits} (avg {Ms(Interlocked.Read(ref _cacheTicks), CacheHits):F1} ms), " +
        $"downloads {Downloads} (avg {Ms(Interlocked.Read(ref _downloadTicks), Downloads):F0} ms, {DownloadFailures} failed), " +
        $"queue wait avg {Ms(Interlocked.Read(ref _waitTicks), Interlocked.Read(ref _waits)):F0} ms, max {TimeSpan.FromTicks(Interlocked.Read(ref _maxWaitTicks)).TotalMilliseconds:F0} ms";
}
