using System.Text;
using System.Text.Json;
using GMap.NET.MapProviders;

namespace MissionPlanner.App.Core.Synthetic.Cesium;

/// <summary>
/// ion's default imagery (asset 2, Bing Maps Aerial): the endpoint is external ("BING", a Bing key and URL
/// from ion); Bing's imagery metadata gives the tile URL template (quadkeys). Tiles are Web Mercator, so they
/// drape through <see cref="Drape"/> like the map's own tiles.
/// </summary>
public sealed class BingImagery
{
    private readonly ITileFetcher _fetcher;
    private readonly string _template;
    private readonly string[] _subdomains;

    private BingImagery(ITileFetcher fetcher, string template, string[] subdomains, IReadOnlyList<string> attributions)
    {
        _fetcher = fetcher;
        _template = template;
        _subdomains = subdomains.Length > 0 ? subdomains : new[] { "t0" };
        Attributions = attributions;
    }

    public IReadOnlyList<string> Attributions { get; }

    /// <summary>Null when ion's asset 2 is not a Bing one (the map's imagery is used then).</summary>
    public static async Task<BingImagery?> OpenAsync(IonClient ion, ITileFetcher fetcher, CancellationToken cancel)
    {
        var e = await ion.EndpointAsync(IonAssets.BingAerial, cancel).ConfigureAwait(false);
        if (!string.Equals(e.ExternalType, "BING", StringComparison.OrdinalIgnoreCase) || !e.Options.TryGetValue("key", out var key))
            return null;
        var baseUrl = e.Options.GetValueOrDefault("url", "https://dev.virtualearth.net").TrimEnd('/');
        var style = e.Options.GetValueOrDefault("mapStyle", "Aerial");
        var meta = new Uri($"{baseUrl}/REST/v1/Imagery/Metadata/{Uri.EscapeDataString(style)}?incl=ImageryProviders&uriScheme=https&key={Uri.EscapeDataString(key)}");
        var r = await fetcher.GetAsync(new TileRequest(meta, null, "application/json", 900), cancel).ConfigureAwait(false);
        if (!r.Ok)
            return null;
        using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(r.Body!));
        var res = doc.RootElement.GetProperty("resourceSets")[0].GetProperty("resources")[0];
        var template = res.GetProperty("imageUrl").GetString();
        if (string.IsNullOrEmpty(template))
            return null;
        var subs = res.TryGetProperty("imageUrlSubdomains", out var s) ? s.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() : Array.Empty<string>();
        // ion's Bing credit is mostly a logo picture: name the provider in words as well
        var attributions = e.Attributions.Any(a => a.Contains("Microsoft", StringComparison.OrdinalIgnoreCase))
            ? e.Attributions
            : e.Attributions.Append("Bing Maps © Microsoft").ToList();
        return new BingImagery(fetcher, template, subs, attributions);
    }

    public static string QuadKey(long x, long y, int zoom)
    {
        var sb = new StringBuilder(zoom);
        for (var i = zoom; i > 0; i--)
        {
            var digit = 0;
            var mask = 1L << (i - 1);
            if ((x & mask) != 0)
                digit++;
            if ((y & mask) != 0)
                digit += 2;
            sb.Append((char)('0' + digit));
        }

        return sb.ToString();
    }

    /// <summary>One tile's bytes (the <see cref="Drape.BuildAsync"/> fetch signature).</summary>
    public async Task<byte[]?> FetchAsync(GMapProvider _, long x, long y, int zoom, CancellationToken cancel)
    {
        var q = QuadKey(x, y, zoom);
        var url = _template.Replace("{quadkey}", q).Replace("{subdomain}", _subdomains[(int)((x + y) % _subdomains.Length)])
            .Replace("{culture}", "en-US");
        var r = await _fetcher.GetAsync(new TileRequest(new Uri(url), null, "image/*", 10), cancel).ConfigureAwait(false);
        return r.Ok ? r.Body : null;
    }
}

/// <summary>Imagery for terrain tiles: ion's Bing when available, else the map's own provider (its cache).</summary>
public sealed class TerrainDrape(Func<GMapProvider?> mapProvider, BingImagery? bing)
{
    public async Task<DrapeImage?> ForTileAsync(GeoTileKey key, CancellationToken cancel)
    {
        var provider = bing != null ? GMapProviders.EmptyProvider : mapProvider();
        if (provider == null)
            return null;
        var (w, s, e, n) = key.Rect;
        var lat = Math.Clamp((s + n) / 2, -85, 85);
        var frame = new LocalFrame(lat, (w + e) / 2);
        var (east, _) = frame.ToLocal(lat, e);
        var (_, north) = frame.ToLocal(n, (w + e) / 2);
        var half = Math.Max(Math.Abs(east), Math.Abs(north));
        var zoom = Math.Min(key.Level + 2, 19);
        return await Drape.BuildAsync(provider, frame, half, zoom, 4, cancel, bing != null ? bing.FetchAsync : null).ConfigureAwait(false);
    }
}
