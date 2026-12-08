using System.Globalization;
using System.Text.Json;

namespace MissionPlanner.App.Core.Synthetic.Buildings;

/// <summary>Overpass answered, but with an error (timeout, out of memory): not data to keep.</summary>
public sealed class OverpassException(string message) : Exception(message);

/// <summary>
/// Reads an Overpass API answer (<c>[out:json]</c> with <c>out geom</c>) into building footprints:
/// ways and multipolygon relations tagged <c>building</c> or <c>building:part</c>, heights from the
/// Simple 3D Buildings tags, outlines dropped where their parts are mapped.
/// </summary>
public static class OverpassParser
{
    /// <summary>Metres per storey, for <c>building:levels</c>.</summary>
    public const float LevelHeight = 3;

    /// <summary>Height of a building with no height or levels tagged.</summary>
    public const float DefaultHeight = 9;

    /// <summary>Height of a garage, shed or hut with no height tagged.</summary>
    public const float SmallHeight = 3;

    /// <summary>Height of a house with no height tagged (two storeys).</summary>
    public const float HouseHeight = 6;

    private const float MaxHeight = 1000;
    private const int MaxRingPoints = 4000;

    /// <summary>
    /// The footprints in an answer. With <paramref name="tile"/>, only those whose centre lies in that
    /// tile (Overpass returns everything crossing the box, so neighbours would draw edge buildings twice).
    /// </summary>
    public static List<BuildingFootprint> Parse(string json, (int Zoom, int X, int Y)? tile = null)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("remark", out var remark) && remark.GetString() is { } r &&
            r.Contains("error", StringComparison.OrdinalIgnoreCase))
            throw new OverpassException(r);

        var all = new List<BuildingFootprint>();
        if (!root.TryGetProperty("elements", out var elements) || elements.ValueKind != JsonValueKind.Array)
            return all;

        foreach (var e in elements.EnumerateArray())
        {
            if (!e.TryGetProperty("tags", out var tagsJson))
                continue;
            var tags = Tags(tagsJson);
            var type = e.TryGetProperty("type", out var t) ? t.GetString() : null;
            var id = e.TryGetProperty("id", out var idJson) && idJson.TryGetInt64(out var v) ? v : 0;
            if (type == "way")
            {
                if (!e.TryGetProperty("geometry", out var geom))
                    continue;
                var ring = Ring(geom, requireClosed: true);
                if (ring != null)
                    AddFootprints(all, id, tags, [ring], []);
            }
            else if (type == "relation")
            {
                if (tags.GetValueOrDefault("type") != "multipolygon" || !e.TryGetProperty("members", out var members))
                    continue;
                var outer = new List<GeoPoint[]>();
                var inner = new List<GeoPoint[]>();
                foreach (var m in members.EnumerateArray())
                {
                    if (!m.TryGetProperty("type", out var mt) || mt.GetString() != "way" || !m.TryGetProperty("geometry", out var mg))
                        continue;
                    var line = Ring(mg, requireClosed: false);
                    if (line == null)
                        continue;
                    var role = m.TryGetProperty("role", out var rr) ? rr.GetString() : "";
                    (role == "inner" ? inner : outer).Add(line);
                }

                AddFootprints(all, -id, tags, AssembleRings(outer), AssembleRings(inner));
            }
        }

        var shown = DropOutlinesWithParts(all);
        if (tile is not { } k)
            return shown;
        return shown.Where(b =>
        {
            var (lat, lng) = Centre(b.Rings[0]);
            return (int)Math.Floor(Tiles.X(lng, k.Zoom)) == k.X && (int)Math.Floor(Tiles.Y(lat, k.Zoom)) == k.Y;
        }).ToList();
    }

    private static Dictionary<string, string> Tags(JsonElement json)
    {
        var tags = new Dictionary<string, string>(StringComparer.Ordinal);
        if (json.ValueKind != JsonValueKind.Object)
            return tags;
        foreach (var p in json.EnumerateObject())
        {
            if (p.Value.ValueKind == JsonValueKind.String)
                tags[p.Name] = p.Value.GetString()!;
        }

        return tags;
    }

    /// <summary>
    /// Points of a geometry array: a closed way as an open ring (the repeated first point removed), or a
    /// relation member's line as it is. Null when unusable.
    /// </summary>
    private static GeoPoint[]? Ring(JsonElement geometry, bool requireClosed)
    {
        if (geometry.ValueKind != JsonValueKind.Array)
            return null;
        var pts = new List<GeoPoint>(geometry.GetArrayLength());
        foreach (var g in geometry.EnumerateArray())
        {
            // a member outside the query's bounding box can come back as null points
            if (g.ValueKind != JsonValueKind.Object || !g.TryGetProperty("lat", out var la) || !g.TryGetProperty("lon", out var lo))
                return null;
            pts.Add(new GeoPoint(la.GetDouble(), lo.GetDouble()));
        }

        if (pts.Count < 2 || pts.Count > MaxRingPoints)
            return null;
        if (!requireClosed)
            return pts.ToArray();
        if (pts.Count < 4 || pts[0] != pts[^1])
            return null;
        return pts.Take(pts.Count - 1).ToArray();
    }

    /// <summary>
    /// Joins way segments end to end into closed rings (a multipolygon's outline is often split over
    /// several ways). Returns open rings; segments that never close are dropped.
    /// </summary>
    public static List<GeoPoint[]> AssembleRings(List<GeoPoint[]> lines)
    {
        var rings = new List<GeoPoint[]>();
        var open = new List<List<GeoPoint>>();
        foreach (var l in lines)
        {
            if (l.Length >= 4 && l[0] == l[^1])
                rings.Add(l[..^1]);
            else
                open.Add(l.ToList());
        }

        while (open.Count > 0)
        {
            var current = open[0];
            open.RemoveAt(0);
            var joined = true;
            while (current[0] != current[^1] && joined)
            {
                joined = false;
                for (var i = 0; i < open.Count; i++)
                {
                    var o = open[i];
                    if (o[0] == current[^1])
                        current.AddRange(o.Skip(1));
                    else if (o[^1] == current[^1])
                        current.AddRange(Enumerable.Reverse(o).Skip(1));
                    else if (o[^1] == current[0])
                        current.InsertRange(0, o.Take(o.Count - 1));
                    else if (o[0] == current[0])
                        current.InsertRange(0, Enumerable.Reverse(o).Take(o.Count - 1));
                    else
                        continue;
                    open.RemoveAt(i);
                    joined = true;
                    break;
                }
            }

            if (current.Count >= 4 && current[0] == current[^1])
                rings.Add(current.Take(current.Count - 1).ToArray());
        }

        return rings;
    }

    private static void AddFootprints(List<BuildingFootprint> into, long id, Dictionary<string, string> tags, List<GeoPoint[]> outers, List<GeoPoint[]> inners)
    {
        var isPart = tags.TryGetValue("building:part", out var part) && part != "no";
        var isBuilding = tags.TryGetValue("building", out var building) && building != "no";
        if (!isPart && !isBuilding)
            return;
        if (tags.GetValueOrDefault("location") is "underground" or "underwater")
            return;
        var (height, minHeight) = Heights(tags);
        if (height is not { } h)
            return;
        uint? wall = Colour(tags.GetValueOrDefault("building:colour"));
        uint? roof = Colour(tags.GetValueOrDefault("roof:colour"));

        foreach (var outer in outers)
        {
            if (outer.Length < 3)
                continue;
            // each courtyard belongs to the outline that holds it
            var holes = inners.Where(i => i.Length >= 3 && Contains(outer, i[0])).ToArray();
            into.Add(new BuildingFootprint
            {
                Id = id,
                Rings = [outer, .. holes],
                Height = h,
                MinHeight = minHeight,
                IsPart = isPart,
                WallColour = wall,
                RoofColour = roof,
            });
        }
    }

    /// <summary>
    /// Top and bottom of the walls in metres from the tags (OSM Simple 3D Buildings): <c>height</c>,
    /// else <c>building:height</c>, else (<c>building:levels</c> + <c>roof:levels</c>) × 3 m, else a
    /// default by building type; bottom from <c>min_height</c>, else <c>building:min_level</c> × 3 m.
    /// Null height: not something to draw (e.g. <c>building=no</c>).
    /// </summary>
    public static (float? Height, float MinHeight) Heights(IReadOnlyDictionary<string, string> tags)
    {
        var type = tags.GetValueOrDefault("building") ?? tags.GetValueOrDefault("building:part") ?? "yes";
        if (type == "no")
            return (null, 0);
        var height = Length(tags.GetValueOrDefault("height")) ?? Length(tags.GetValueOrDefault("building:height"));
        if (height == null && Number(tags.GetValueOrDefault("building:levels")) is { } levels)
            height = (levels + (Number(tags.GetValueOrDefault("roof:levels")) ?? 0)) * LevelHeight;
        var min = Length(tags.GetValueOrDefault("min_height")) ?? Length(tags.GetValueOrDefault("building:min_height"))
            ?? Number(tags.GetValueOrDefault("building:min_level")) * LevelHeight;

        if (height is not > 0)
        {
            height = type switch
            {
                "garage" or "garages" or "shed" or "hut" or "kiosk" or "cabin" or "toilets" or "carport" or "bunker"
                    or "service" or "transformer_tower" or "allotment_house" => SmallHeight,
                "house" or "detached" or "semidetached_house" or "bungalow" or "terrace" or "farm" or "static_caravan" => HouseHeight,
                "roof" => 4,
                _ => DefaultHeight,
            };
            // a level count over a part with min_level only: walls from there up by one storey
            if (min is { } m0 && m0 >= height)
                height = m0 + LevelHeight;
        }

        // a free-standing roof (petrol station canopy) is a slab, not a box
        if (type == "roof" && min == null)
            min = Math.Max(0, height.Value - 1);
        var minHeight = Math.Clamp(min ?? 0, 0, MaxHeight);
        var top = Math.Min(height.Value, MaxHeight);
        if (top <= minHeight)
            top = minHeight + 1;
        return (top, minHeight);
    }

    /// <summary>A length tag in metres: "12", "12.5 m", "12,5", "40'", "40 ft", "12'6\"". Null if unreadable.</summary>
    public static float? Length(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var s = value.Trim().ToLowerInvariant();
        var feet = s.EndsWith("ft") || s.Contains('\'');
        if (s.Contains('\''))
        {
            // 12'6"
            var parts = s.Split('\'');
            var ft = Number(parts[0]);
            var inch = parts.Length > 1 ? Number(parts[1].Replace("\"", "")) ?? 0 : 0;
            return ft is { } f ? (f * 12 + inch) * 0.0254f : null;
        }

        var n = Number(s.Replace("ft", "").Replace("m", "").Trim());
        if (n is not { } v)
            return null;
        return feet ? v * 0.3048f : v;
    }

    /// <summary>The leading number of a tag ("3", "3.5", "2,5", "3;4" → 3). Null if none.</summary>
    public static float? Number(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var s = value.Trim().Replace(',', '.');
        var end = 0;
        while (end < s.Length && (char.IsDigit(s[end]) || s[end] == '.' || (end == 0 && s[end] == '-')))
            end++;
        return float.TryParse(s.AsSpan(0, end), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && float.IsFinite(v) ? v : null;
    }

    private static readonly Dictionary<string, uint> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["white"] = 0xF2F0EA, ["black"] = 0x3A3A3A, ["grey"] = 0x9A9A98, ["gray"] = 0x9A9A98, ["silver"] = 0xC0C0C0,
        ["red"] = 0xA8473A, ["darkred"] = 0x7A2E26, ["brown"] = 0x8B5E3C, ["maroon"] = 0x7A3B2E, ["orange"] = 0xD08A4A,
        ["yellow"] = 0xE3CF7A, ["beige"] = 0xE0D3B4, ["cream"] = 0xEDE3C8, ["tan"] = 0xC9A97A, ["green"] = 0x6F8F5A,
        ["darkgreen"] = 0x3F5E3A, ["blue"] = 0x5A7AA8, ["lightblue"] = 0x9DB9D8, ["darkgray"] = 0x6A6A6A, ["darkgrey"] = 0x6A6A6A,
        ["lightgray"] = 0xC8C8C6, ["lightgrey"] = 0xC8C8C6, ["pink"] = 0xD9A3A3, ["terracotta"] = 0xB65E3E,
    };

    /// <summary>A colour tag ("#c0a080", "#ca8", "red") as 0xRRGGBB, or null.</summary>
    public static uint? Colour(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var s = value.Trim();
        if (s.StartsWith('#'))
        {
            var hex = s[1..];
            if (hex.Length == 3)
                hex = string.Concat(hex.Select(c => new string(c, 2)));
            return hex.Length == 6 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb) ? rgb : null;
        }

        return Named.TryGetValue(s.Replace(" ", "").Replace("_", ""), out var named) ? named : null;
    }

    /// <summary>
    /// Where a building's parts are mapped, they describe its shape and the outline is not drawn (it
    /// would cover the parts as a box at its own height).
    /// </summary>
    private static List<BuildingFootprint> DropOutlinesWithParts(List<BuildingFootprint> all)
    {
        var parts = all.Where(b => b.IsPart).Select(b => Centre(b.Rings[0])).ToList();
        if (parts.Count == 0)
            return all;
        return all.Where(b =>
        {
            if (b.IsPart)
                return true;
            var (minLat, minLng, maxLat, maxLng) = Bounds(b.Rings[0]);
            foreach (var (lat, lng) in parts)
            {
                if (lat >= minLat && lat <= maxLat && lng >= minLng && lng <= maxLng && Contains(b.Rings[0], new GeoPoint(lat, lng)))
                    return false;
            }

            return true;
        }).ToList();
    }

    /// <summary>A point inside a ring: the area centroid if it falls inside, else the middle of the bounds.</summary>
    public static (double Lat, double Lng) Centre(GeoPoint[] ring)
    {
        double a = 0, cx = 0, cy = 0;
        var x0 = ring[0].Lng;
        var y0 = ring[0].Lat;
        for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
        {
            var xi = ring[i].Lng - x0;
            var yi = ring[i].Lat - y0;
            var xj = ring[j].Lng - x0;
            var yj = ring[j].Lat - y0;
            var f = xj * yi - xi * yj;
            a += f;
            cx += (xj + xi) * f;
            cy += (yj + yi) * f;
        }

        if (Math.Abs(a) > 1e-18)
        {
            var c = new GeoPoint(y0 + cy / (3 * a), x0 + cx / (3 * a));
            if (Contains(ring, c))
                return (c.Lat, c.Lng);
        }

        var (minLat, minLng, maxLat, maxLng) = Bounds(ring);
        return ((minLat + maxLat) / 2, (minLng + maxLng) / 2);
    }

    private static (double MinLat, double MinLng, double MaxLat, double MaxLng) Bounds(GeoPoint[] ring)
    {
        double minLat = double.MaxValue, minLng = double.MaxValue, maxLat = double.MinValue, maxLng = double.MinValue;
        foreach (var p in ring)
        {
            minLat = Math.Min(minLat, p.Lat);
            maxLat = Math.Max(maxLat, p.Lat);
            minLng = Math.Min(minLng, p.Lng);
            maxLng = Math.Max(maxLng, p.Lng);
        }

        return (minLat, minLng, maxLat, maxLng);
    }

    /// <summary>Even-odd point in ring.</summary>
    public static bool Contains(GeoPoint[] ring, GeoPoint p)
    {
        var inside = false;
        for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
        {
            var a = ring[i];
            var b = ring[j];
            if (a.Lat > p.Lat != b.Lat > p.Lat && p.Lng < (b.Lng - a.Lng) * (p.Lat - a.Lat) / (b.Lat - a.Lat) + a.Lng)
                inside = !inside;
        }

        return inside;
    }
}
