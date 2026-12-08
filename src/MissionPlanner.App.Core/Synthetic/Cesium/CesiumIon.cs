using System.Text.Json;
using System.Text.RegularExpressions;

namespace MissionPlanner.App.Core.Synthetic.Cesium;

/// <summary>Cesium ion assets the 3D view uses (all in ion's Asset Depot; add them to "My Assets").</summary>
public static class IonAssets
{
    public const int WorldTerrain = 1;
    public const int BingAerial = 2;
    public const int OsmBuildings = 96188;
    public const int GooglePhotorealistic = 2275207;
}

/// <summary>Why ion said no.</summary>
public enum IonFailure
{
    None,

    /// <summary>401: the token is wrong, revoked or expired.</summary>
    InvalidToken,

    /// <summary>403: the token lacks a scope or the asset is not allowed for it.</summary>
    Forbidden,

    /// <summary>404: the asset is not in the account ("My Assets").</summary>
    AssetNotFound,

    /// <summary>429 / 402: usage quota or rate limit.</summary>
    Quota,

    /// <summary>No answer: offline, DNS, timeout.</summary>
    Offline,

    Other,
}

public sealed class IonException : Exception
{
    public IonException(IonFailure failure, string message) : base(message) => Failure = failure;

    public IonFailure Failure { get; }

    public static IonFailure Classify(int status) => status switch
    {
        0 => IonFailure.Offline,
        401 => IonFailure.InvalidToken,
        403 => IonFailure.Forbidden,
        404 => IonFailure.AssetNotFound,
        402 or 429 => IonFailure.Quota,
        _ => IonFailure.Other,
    };
}

/// <summary>
/// What <c>GET /v1/assets/{id}/endpoint</c> answers: where the asset's data is and the short-lived token to
/// fetch it with, or for an external asset (Bing imagery, Google's tiles) the provider's own URL and options.
/// </summary>
public sealed record IonEndpoint(int AssetId, string Type, Uri Url, string? AccessToken, string? ExternalType,
    IReadOnlyDictionary<string, string> Options, IReadOnlyList<string> Attributions)
{
    public static IonEndpoint Parse(int assetId, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        var type = r.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
        var external = r.TryGetProperty("externalType", out var e) ? e.GetString() : null;
        var options = new Dictionary<string, string>();
        if (r.TryGetProperty("options", out var o) && o.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in o.EnumerateObject())
                options[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : p.Value.GetRawText();
        }

        var url = r.TryGetProperty("url", out var u) ? u.GetString() : null;
        url ??= options.GetValueOrDefault("url");
        if (string.IsNullOrEmpty(url))
            throw new IonException(IonFailure.Other, $"ion asset {assetId}: no URL in the endpoint");
        var token = r.TryGetProperty("accessToken", out var a) ? a.GetString() : null;
        Secrets.Register(token);
        Secrets.Register(options.GetValueOrDefault("key"));
        var attributions = new List<string>();
        if (r.TryGetProperty("attributions", out var at) && at.ValueKind == JsonValueKind.Array)
        {
            foreach (var x in at.EnumerateArray())
            {
                if (x.TryGetProperty("html", out var h) && PlainText(h.GetString()) is { Length: > 0 } text)
                    attributions.Add(text);
            }
        }

        return new IonEndpoint(assetId, type, new Uri(url), token, external, options, attributions);
    }

    /// <summary>Attribution HTML as one line of text (tags dropped, entities decoded).</summary>
    public static string PlainText(string? html) =>
        System.Net.WebUtility.HtmlDecode(Regex.Replace(Regex.Replace(html ?? "", "<[^>]+>", " "), @"\s+", " ")).Trim();
}

/// <summary>
/// The user's Cesium ion account, through their own access token: asset endpoints (cached, refreshed when
/// the per-asset token expires). The token is sent only to api.cesium.com, as an Authorization header.
/// </summary>
public sealed class IonClient
{
    public static readonly Uri DefaultApi = new("https://api.cesium.com/");
    private readonly string _token;
    private readonly ITileFetcher _fetcher;
    private readonly Uri _api;
    private readonly Dictionary<int, Task<IonEndpoint>> _endpoints = new();
    private readonly object _gate = new();

    public IonClient(string token, ITileFetcher fetcher, Uri? api = null)
    {
        _token = token.Trim();
        _fetcher = fetcher;
        _api = api ?? DefaultApi;
        Secrets.Register(_token);
    }

    /// <summary>The asset's endpoint: cached, or asked again when <paramref name="refresh"/> (after a 401 from its data).</summary>
    public Task<IonEndpoint> EndpointAsync(int assetId, CancellationToken cancel, Task<IonEndpoint>? stale = null)
    {
        lock (_gate)
        {
            // one refresh for everybody who saw the same expired token
            if (_endpoints.TryGetValue(assetId, out var t) && (stale == null || !ReferenceEquals(t, stale)) && !t.IsFaulted && !t.IsCanceled)
                return t;
            t = FetchAsync(assetId, cancel);
            _endpoints[assetId] = t;
            return t;
        }
    }

    private async Task<IonEndpoint> FetchAsync(int assetId, CancellationToken cancel)
    {
        var url = new Uri(_api, $"v1/assets/{assetId}/endpoint");
        var r = await _fetcher.GetAsync(new TileRequest(url, _token, "application/json", 1000), cancel).ConfigureAwait(false);
        if (!r.Ok)
            throw new IonException(IonException.Classify(r.Status), Describe(assetId, r));
        return IonEndpoint.Parse(assetId, System.Text.Encoding.UTF8.GetString(r.Body!));
    }

    /// <summary>A line for the user about a failed endpoint request (token masked).</summary>
    public static string Describe(int assetId, TileResponse r)
    {
        var what = assetId switch
        {
            IonAssets.WorldTerrain => "Cesium World Terrain",
            IonAssets.GooglePhotorealistic => "Google Photorealistic 3D Tiles",
            IonAssets.OsmBuildings => "Cesium OSM Buildings",
            IonAssets.BingAerial => "Bing Maps Aerial",
            _ => $"asset {assetId}",
        };
        var reason = IonException.Classify(r.Status) switch
        {
            IonFailure.InvalidToken => "the Cesium ion token was not accepted (wrong, revoked or expired)",
            IonFailure.Forbidden => "the token is not allowed this asset (it needs the assets:read scope)",
            IonFailure.AssetNotFound => "not in your ion account: add it from the Asset Depot",
            IonFailure.Quota => "ion usage limit reached",
            IonFailure.Offline => "no connection to Cesium ion",
            _ => "ion error",
        };
        var detail = r.Error is { Length: > 0 } e ? " (" + Secrets.Redact(e) + ")" : "";
        return $"{what}: {reason}{detail}";
    }

    /// <summary>
    /// Checks the token: the endpoint of each asset the view uses. Each line says OK or what is wrong
    /// (invalid token, scope, asset not added); the first value is whether the token itself works.
    /// </summary>
    public async Task<(bool TokenOk, IReadOnlyList<string> Lines)> TestAsync(CancellationToken cancel)
    {
        var lines = new List<string>();
        var tokenOk = false;
        foreach (var id in new[] { IonAssets.WorldTerrain, IonAssets.GooglePhotorealistic, IonAssets.OsmBuildings, IonAssets.BingAerial })
        {
            var url = new Uri(_api, $"v1/assets/{id}/endpoint");
            var r = await _fetcher.GetAsync(new TileRequest(url, _token, "application/json", 1000), cancel).ConfigureAwait(false);
            if (r.Ok)
            {
                tokenOk = true;
                lines.Add(Describe(id, r).Split(':')[0] + ": OK");
            }
            else
            {
                if (IonException.Classify(r.Status) is IonFailure.Forbidden or IonFailure.AssetNotFound)
                    tokenOk = true; // the token was understood; this asset is the problem
                lines.Add(Describe(id, r));
                if (IonException.Classify(r.Status) is IonFailure.InvalidToken or IonFailure.Offline)
                    break;
            }
        }

        return (tokenOk, lines);
    }
}

/// <summary>Where a tileset or terrain's data comes from and how requests to it are authorised.</summary>
public interface ITileResource
{
    /// <summary>The root (tileset.json / layer.json).</summary>
    Uri Root { get; }

    IReadOnlyList<string> Attributions { get; }

    Task<TileResponse> GetAsync(Uri url, string? accept, double priority, CancellationToken cancel);
}

/// <summary>Plain URLs (a key in the query already, or no credentials at all).</summary>
public sealed class UrlResource(Uri root, ITileFetcher fetcher, IReadOnlyList<string>? attributions = null) : ITileResource
{
    public Uri Root { get; } = root;
    public IReadOnlyList<string> Attributions { get; } = attributions ?? Array.Empty<string>();

    public Task<TileResponse> GetAsync(Uri url, string? accept, double priority, CancellationToken cancel) =>
        fetcher.GetAsync(new TileRequest(url, null, accept, priority), cancel);
}

/// <summary>
/// An ion asset's data. Requests to the asset's host carry its per-asset token (never to another host);
/// a 401 means that token expired: the endpoint is asked again once and the request repeated.
/// </summary>
public sealed class IonResource : ITileResource
{
    private readonly IonClient _client;
    private readonly ITileFetcher _fetcher;
    private Task<IonEndpoint> _endpoint;

    private IonResource(IonClient client, ITileFetcher fetcher, Task<IonEndpoint> endpoint, IonEndpoint value)
    {
        _client = client;
        _fetcher = fetcher;
        _endpoint = endpoint;
        Endpoint = value;
    }

    public static async Task<IonResource> OpenAsync(IonClient client, ITileFetcher fetcher, int assetId, CancellationToken cancel)
    {
        var t = client.EndpointAsync(assetId, cancel);
        var e = await t.ConfigureAwait(false);
        return new IonResource(client, fetcher, t, e);
    }

    public IonEndpoint Endpoint { get; private set; }

    public Uri Root => Endpoint.Url;

    public IReadOnlyList<string> Attributions => Endpoint.Attributions;

    /// <summary>Per-asset token refreshes so far (tests).</summary>
    public int Refreshes { get; private set; }

    public async Task<TileResponse> GetAsync(Uri url, string? accept, double priority, CancellationToken cancel)
    {
        for (var attempt = 0; ; attempt++)
        {
            var e = Endpoint;
            var token = e.ExternalType == null && e.AccessToken != null && SameHost(url, e.Url) ? e.AccessToken : null;
            var r = await _fetcher.GetAsync(new TileRequest(url, token, accept, priority), cancel).ConfigureAwait(false);
            if (r.Status != 401 || attempt > 0 || token == null)
                return r;
            var stale = _endpoint;
            _endpoint = _client.EndpointAsync(e.AssetId, cancel, stale);
            Endpoint = await _endpoint.ConfigureAwait(false);
            Refreshes++;
        }
    }

    /// <summary>ion's token goes to ion's own servers only (an external asset's URL is somebody else's).</summary>
    private static bool SameHost(Uri a, Uri b) =>
        string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) && a.Scheme == Uri.UriSchemeHttps && b.Scheme == Uri.UriSchemeHttps &&
        a.Host.EndsWith(".cesium.com", StringComparison.OrdinalIgnoreCase);
}
