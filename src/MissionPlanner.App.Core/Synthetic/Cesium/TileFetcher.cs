using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using log4net;

namespace MissionPlanner.App.Core.Synthetic.Cesium;

/// <summary>
/// Keeps access tokens and keys out of logs and messages: query values of key, access_token, token
/// and session become "***", and every registered secret is masked wherever it appears.
/// </summary>
public static partial class Secrets
{
    private static readonly ConcurrentDictionary<string, byte> Known = new();

    /// <summary>Remembers a token (ion token, per-asset token, imagery key) to mask from now on.</summary>
    public static void Register(string? secret)
    {
        if (!string.IsNullOrEmpty(secret) && secret.Length >= 8)
            Known.TryAdd(secret, 0);
    }

    [GeneratedRegex(@"(?i)\b(access_token|key|token|session)=([^&\s""'#]+)")]
    private static partial Regex QueryValue();

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return text ?? "";
        var s = QueryValue().Replace(text, "$1=***");
        foreach (var k in Known.Keys)
            s = s.Replace(k, "***", StringComparison.Ordinal);
        return s;
    }

    public static string Redact(Uri? uri) => Redact(uri?.ToString());
}

/// <summary>URL rules of 3D Tiles and quantized-mesh: relative content resolves against its tileset and keeps its query parameters.</summary>
public static class TileUris
{
    /// <summary>
    /// <paramref name="relative"/> against <paramref name="parent"/>, carrying over the parent's query
    /// parameters the child does not set itself (Google's session and key, ion's version), as CesiumJS does.
    /// </summary>
    public static Uri Resolve(Uri parent, string relative)
    {
        var child = new Uri(parent, relative);
        var mine = ParseQuery(child.Query);
        var merged = new List<KeyValuePair<string, string>>(mine);
        foreach (var kv in ParseQuery(parent.Query))
        {
            if (!mine.Any(m => m.Key == kv.Key))
                merged.Add(kv);
        }

        var b = new UriBuilder(child) { Query = string.Join("&", merged.Select(kv => kv.Value.Length == 0 && kv.Key.Length > 0 ? kv.Key : kv.Key + "=" + kv.Value)) };
        return b.Uri;
    }

    public static List<KeyValuePair<string, string>> ParseQuery(string query)
    {
        var list = new List<KeyValuePair<string, string>>();
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            list.Add(eq < 0 ? new(part, "") : new(part[..eq], part[(eq + 1)..]));
        }

        return list;
    }

    /// <summary>The URL with one query parameter set (replaced if present).</summary>
    public static Uri WithQuery(Uri uri, string key, string value)
    {
        var q = ParseQuery(uri.Query).Where(kv => kv.Key != key).ToList();
        q.Add(new(key, Uri.EscapeDataString(value)));
        return new UriBuilder(uri) { Query = string.Join("&", q.Select(kv => kv.Key + "=" + kv.Value)) }.Uri;
    }

    /// <summary>The cache key of a URL: without credentials and session (they change, the content does not).</summary>
    public static string CacheKey(Uri uri)
    {
        var q = ParseQuery(uri.Query).Where(kv => kv.Key is not ("key" or "access_token" or "token" or "session")).ToList();
        return new UriBuilder(uri) { Query = string.Join("&", q.Select(kv => kv.Key + "=" + kv.Value)) }.Uri.ToString();
    }
}

/// <summary>One download: where, how to authorise it (sent as a header, never in the URL), what to accept, how urgent (higher first).</summary>
public sealed record TileRequest(Uri Url, string? BearerToken = null, string? Accept = null, double Priority = 0);

/// <summary>A finished download. Status 0: no answer (offline, timeout).</summary>
public sealed record TileResponse(int Status, byte[]? Body, string? Error = null, bool FromCache = false)
{
    public bool Ok => Status is >= 200 and < 300 && Body != null;
}

/// <summary>The network side of the 3D data (tests replace it).</summary>
public interface ITileFetcher
{
    Task<TileResponse> GetAsync(TileRequest request, CancellationToken cancel);
}

/// <summary>
/// HTTP for 3D tiles and terrain: a priority queue with a concurrency limit (the most urgent tile
/// waiting goes next; a cancelled one never starts), gzip/brotli, and a disk cache that keeps a
/// response only as long as its Cache-Control / Expires allow (what Google's and Cesium's terms
/// permit), capped in size. Credentials travel only as the Authorization header of their request and
/// are never part of a cache file name or a log line.
/// </summary>
public sealed class HttpTileFetcher : ITileFetcher, IDisposable
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(HttpTileFetcher));
    private readonly HttpClient _http;
    private readonly string? _cacheDir;
    private readonly long _cacheLimit;
    private readonly int _concurrency;
    private readonly object _gate = new();
    private readonly PriorityQueue<Pending, double> _queue = new();
    private int _active;
    private long _seq;
    private int _writesSinceTrim;

    private sealed record Pending(TileRequest Request, CancellationToken Cancel, TaskCompletionSource<TileResponse> Done);

    public HttpTileFetcher(HttpMessageHandler? handler = null, string? cacheDir = null, int concurrency = 8, long cacheLimitBytes = 1L << 30)
    {
        handler ??= new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            MaxConnectionsPerServer = concurrency,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("MissionPlanner/3");
        _cacheDir = cacheDir;
        _cacheLimit = cacheLimitBytes;
        _concurrency = Math.Max(1, concurrency);
    }

    /// <summary>Requests started (not from the cache), for tests and the status line.</summary>
    public int NetworkRequests;

    public Task<TileResponse> GetAsync(TileRequest request, CancellationToken cancel)
    {
        if (TryCache(request.Url) is { } cached)
            return Task.FromResult(cached);
        var p = new Pending(request, cancel, new TaskCompletionSource<TileResponse>(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_gate)
        {
            // FIFO among equal priorities
            _queue.Enqueue(p, -request.Priority + Interlocked.Increment(ref _seq) * 1e-12);
        }

        // a request dropped while it waits is answered at once (and skipped when its turn comes)
        if (cancel.CanBeCanceled)
            cancel.Register(() => p.Done.TrySetCanceled(cancel));
        Pump();
        return p.Done.Task;
    }

    private void Pump()
    {
        while (true)
        {
            Pending? next;
            lock (_gate)
            {
                if (_active >= _concurrency || !_queue.TryDequeue(out next, out _))
                    return;
                if (next.Cancel.IsCancellationRequested || next.Done.Task.IsCompleted)
                {
                    next.Done.TrySetCanceled(next.Cancel);
                    continue;
                }

                _active++;
            }

            _ = RunAsync(next);
        }
    }

    private async Task RunAsync(Pending p)
    {
        try
        {
            p.Done.TrySetResult(await SendAsync(p.Request, p.Cancel).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (p.Cancel.IsCancellationRequested)
        {
            p.Done.TrySetCanceled(p.Cancel);
        }
        catch (Exception ex)
        {
            p.Done.TrySetResult(new TileResponse(0, null, Secrets.Redact(ex.GetBaseException().Message)));
        }
        finally
        {
            lock (_gate)
                _active--;
            Pump();
        }
    }

    private async Task<TileResponse> SendAsync(TileRequest r, CancellationToken cancel)
    {
        Interlocked.Increment(ref NetworkRequests);
        using var msg = new HttpRequestMessage(HttpMethod.Get, r.Url);
        if (r.BearerToken != null)
            msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", r.BearerToken);
        if (r.Accept != null)
            msg.Headers.TryAddWithoutValidation("Accept", r.Accept);
        try
        {
            using var resp = await _http.SendAsync(msg, cancel).ConfigureAwait(false);
            var body = await resp.Content.ReadAsByteArrayAsync(cancel).ConfigureAwait(false);
            var status = (int)resp.StatusCode;
            if (!resp.IsSuccessStatusCode)
            {
                var text = body.Length < 2000 ? Encoding.UTF8.GetString(body) : "";
                return new TileResponse(status, body, Secrets.Redact($"HTTP {status} {Message(text)}".Trim()));
            }

            Store(r.Url, resp, body);
            return new TileResponse(status, body);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancel.IsCancellationRequested)
        {
            Log.Debug("3D tile " + Secrets.Redact(r.Url) + ": " + Secrets.Redact(ex.Message));
            return new TileResponse(0, null, Secrets.Redact(ex.Message));
        }
    }

    /// <summary>The "message" of a JSON error body (ion, Google), else the text itself, shortened.</summary>
    internal static string Message(string body)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("message", out var m) && m.ValueKind == System.Text.Json.JsonValueKind.String)
                return m.GetString() ?? "";
            if (root.TryGetProperty("error", out var e) && e.ValueKind == System.Text.Json.JsonValueKind.Object &&
                e.TryGetProperty("message", out var em))
                return em.GetString() ?? "";
        }
        catch (System.Text.Json.JsonException)
        {
        }

        return body.Length > 160 ? body[..160] : body;
    }

    // ---- disk cache ----------------------------------------------------------------------------

    private string? CachePath(Uri url)
    {
        if (_cacheDir == null)
            return null;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(TileUris.CacheKey(url)))).ToLowerInvariant();
        return Path.Combine(_cacheDir, hash[..2], hash);
    }

    private TileResponse? TryCache(Uri url)
    {
        var path = CachePath(url);
        if (path == null)
            return null;
        try
        {
            var meta = path + ".exp";
            if (!File.Exists(meta) || !File.Exists(path))
                return null;
            var expires = long.Parse(File.ReadAllText(meta), System.Globalization.CultureInfo.InvariantCulture);
            if (DateTime.UtcNow.Ticks > expires)
            {
                File.Delete(path);
                File.Delete(meta);
                return null;
            }

            File.SetLastAccessTimeUtc(path, DateTime.UtcNow);
            return new TileResponse(200, File.ReadAllBytes(path), FromCache: true);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>How long the server lets this response be kept: max-age (or Expires); nothing for no-store / no-cache.</summary>
    internal static TimeSpan? Lifetime(HttpResponseMessage resp)
    {
        var cc = resp.Headers.CacheControl;
        if (cc != null && (cc.NoStore || cc.NoCache))
            return null;
        if (cc?.MaxAge is { } age && age > TimeSpan.Zero)
            return age;
        if (resp.Content.Headers.Expires is { } exp && exp > DateTimeOffset.UtcNow)
            return exp - DateTimeOffset.UtcNow;
        return null;
    }

    private void Store(Uri url, HttpResponseMessage resp, byte[] body)
    {
        var path = CachePath(url);
        if (path == null || Lifetime(resp) is not { } life)
            return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, body);
            File.WriteAllText(path + ".exp", (DateTime.UtcNow + life).Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (Interlocked.Increment(ref _writesSinceTrim) % 500 == 0)
                _ = Task.Run(Trim);
        }
        catch (Exception ex)
        {
            Log.Debug("3D tile cache: " + ex.Message);
        }
    }

    /// <summary>Drops expired entries, then the least recently used, down to the size limit.</summary>
    private void Trim()
    {
        try
        {
            var files = new DirectoryInfo(_cacheDir!).EnumerateFiles("*", SearchOption.AllDirectories)
                .Where(f => f.Extension != ".exp").OrderBy(f => f.LastAccessTimeUtc).ToList();
            var total = files.Sum(f => f.Length);
            foreach (var f in files)
            {
                if (total <= _cacheLimit * 0.8)
                    break;
                total -= f.Length;
                f.Delete();
                File.Delete(f.FullName + ".exp");
            }
        }
        catch (Exception ex)
        {
            Log.Debug("3D tile cache trim: " + ex.Message);
        }
    }

    public void Dispose() => _http.Dispose();
}
