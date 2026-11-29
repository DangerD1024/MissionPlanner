using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using MissionPlanner.Utilities;

namespace MissionPlanner.App.Core.ViewModels.FlightData;

/// <summary>The HUD's elements: the stock ones Mission Planner draws, and telemetry values the user adds.</summary>
public enum HudElementKind
{
    /// <summary>Sky, ground, horizon line and pitch ladder (fills the HUD; it can be hidden or recoloured, not moved).</summary>
    Horizon,
    RollScale,
    Aircraft,
    HeadingTape,
    SpeedTape,
    AltTape,
    Armed,
    LinkStatus,
    Prearm,
    Message,
    Airspeed,
    Groundspeed,
    Mode,
    Waypoint,
    TimeInAir,
    Battery,
    Ekf,
    Vibe,
    Gps,
    LinkQuality,

    /// <summary>A telemetry value (any CurrentState field), "Label value unit".</summary>
    Value,
}

/// <summary>
/// One element on the HUD and how it looks. Its place is the stock place moved by (<see cref="Dx"/>,
/// <see cref="Dy"/>), as fractions of the HUD's width and height, so a layout fits any HUD size.
/// </summary>
public sealed record HudElement
{
    public string Id { get; init; } = "";

    public HudElementKind Kind { get; init; }

    /// <summary>The CurrentState field of a <see cref="HudElementKind.Value"/>.</summary>
    public string? Field { get; init; }

    public bool Visible { get; init; } = true;

    public double Dx { get; init; }

    public double Dy { get; init; }

    /// <summary>Size, 1 = stock.</summary>
    public double Size { get; init; } = 1;

    /// <summary>"#rrggbb"; empty = the stock colour (warnings keep their red / amber).</summary>
    public string Color { get; init; } = "";

    /// <summary>0.1 .. 1.</summary>
    public double Opacity { get; init; } = 1;

    /// <summary>A dark box behind the element, for reading it over bright video.</summary>
    public bool Background { get; init; }

    [JsonIgnore]
    public bool IsMovable => Kind != HudElementKind.Horizon;

    /// <summary>The name shown in the editor.</summary>
    [JsonIgnore]
    public string DisplayName => Kind == HudElementKind.Value ? QuickValueCatalog.Describe(Field ?? "").Label : HudLayout.KindName(Kind);
}

/// <summary>
/// The HUD's layout: which elements it draws, in drawing order, where and how (settings key
/// <c>next_hud_layout</c>, JSON). Shared by every HUD (DATA, the HUD window, the stream). Stock
/// elements are hidden rather than deleted, so they can be added back; values are deleted.
/// </summary>
public static class HudLayout
{
    public const string LayoutKey = "next_hud_layout";

    /// <summary>When set, the HUD's elements can be dragged and edited (SETTINGS › HUD).</summary>
    public const string EditKey = "next_hud_edit";

    public const double MinSize = 0.5;
    public const double MaxSize = 3;

    private static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
    };

    private static List<HudElement>? _elements;
    private static long _version;

    /// <summary>Moves on every change; the HUD redraws when it does.</summary>
    public static long Version => Interlocked.Read(ref _version);

    /// <summary>Raised after every change (on the caller's thread).</summary>
    public static event EventHandler? Changed;

    /// <summary>The stock elements, in drawing order (back to front).</summary>
    public static IReadOnlyList<HudElementKind> StockKinds { get; } =
        Enum.GetValues<HudElementKind>().Where(k => k != HudElementKind.Value).ToArray();

    public static string KindName(HudElementKind kind) => kind switch
    {
        HudElementKind.Horizon => "Horizon and pitch ladder",
        HudElementKind.RollScale => "Roll scale",
        HudElementKind.Aircraft => "Aircraft symbol",
        HudElementKind.HeadingTape => "Heading tape",
        HudElementKind.SpeedTape => "Speed tape",
        HudElementKind.AltTape => "Altitude tape",
        HudElementKind.Armed => "ARMED / DISARMED",
        HudElementKind.LinkStatus => "Link status",
        HudElementKind.Prearm => "Not Ready to Arm",
        HudElementKind.Message => "Vehicle message",
        HudElementKind.Airspeed => "Airspeed",
        HudElementKind.Groundspeed => "Ground speed",
        HudElementKind.Mode => "Flight mode",
        HudElementKind.Waypoint => "Waypoint distance",
        HudElementKind.TimeInAir => "Time in air",
        HudElementKind.Battery => "Battery",
        HudElementKind.Ekf => "EKF",
        HudElementKind.Vibe => "Vibe",
        HudElementKind.Gps => "GPS",
        HudElementKind.LinkQuality => "Link quality",
        _ => kind.ToString(),
    };

    /// <summary>The elements, back to front (a copy).</summary>
    public static IReadOnlyList<HudElement> Elements
    {
        get
        {
            lock (Gate)
                return (_elements ??= Load()).ToArray();
        }
    }

    private static readonly object Gate = new();

    public static bool Editable
    {
        get => Settings.Instance.GetBoolean(EditKey);
        set
        {
            Settings.Instance[EditKey] = value.ToString();
            Settings.Instance.Save();
            Bump();
        }
    }

    /// <summary>The stock layout, plus the values the user had added in earlier versions (HUD items).</summary>
    public static List<HudElement> Default(IEnumerable<string>? values = null)
    {
        var list = StockKinds.Select(k => new HudElement { Id = k.ToString(), Kind = k }).ToList();
        foreach (var field in values ?? [])
            list.Add(NewValue(field, list));
        return list;
    }

    public static HudElement? Find(string id) => Elements.FirstOrDefault(e => e.Id == id);

    /// <summary>Replaces one element (matched by id).</summary>
    public static void Update(HudElement element) => Change(list =>
    {
        var i = list.FindIndex(e => e.Id == element.Id);
        if (i >= 0)
            list[i] = Clamp(element);
    });

    /// <param name="save">false while dragging: <see cref="SaveNow"/> when it ends</param>
    public static void Update(string id, Func<HudElement, HudElement> change, bool save = true) => Change(list =>
    {
        var i = list.FindIndex(e => e.Id == id);
        if (i >= 0)
            list[i] = Clamp(change(list[i]));
    }, save);

    /// <summary>Writes the layout to the settings (after a drag).</summary>
    public static void SaveNow()
    {
        lock (Gate)
        {
            if (_elements != null)
                Save(_elements);
        }
    }

    /// <summary>Hides a stock element, deletes a value.</summary>
    public static void Remove(string id) => Change(list =>
    {
        var i = list.FindIndex(e => e.Id == id);
        if (i < 0)
            return;
        if (list[i].Kind == HudElementKind.Value)
            list.RemoveAt(i);
        else
            list[i] = list[i] with { Visible = false };
    });

    /// <summary>Shows a hidden stock element again (where it was).</summary>
    public static void Show(HudElementKind kind) => Change(list =>
    {
        var i = list.FindIndex(e => e.Kind == kind);
        if (i >= 0)
            list[i] = list[i] with { Visible = true };
    });

    /// <summary>Adds a telemetry value, moved by (<paramref name="dx"/>, <paramref name="dy"/>) from its stock place under the others.</summary>
    public static HudElement AddValue(string field, double dx = 0, double dy = 0)
    {
        HudElement added = null!;
        Change(list =>
        {
            added = Clamp(NewValue(field, list) with { Dx = dx, Dy = dy });
            list.Add(added);
        });
        return added;
    }

    /// <summary>Draws the element last (on top of the others).</summary>
    public static void BringToFront(string id) => Change(list =>
    {
        var i = list.FindIndex(e => e.Id == id);
        if (i < 0 || list[i].Kind == HudElementKind.Value)
            return; // values keep their order: it is their stacking order
        var e = list[i];
        list.RemoveAt(i);
        var firstValue = list.FindIndex(x => x.Kind == HudElementKind.Value);
        list.Insert(firstValue < 0 ? list.Count : firstValue, e);
    });

    /// <summary>Back to the stock layout (the values stay, in their stock places).</summary>
    public static void Reset() => Change(list =>
    {
        var values = list.Where(e => e.Kind == HudElementKind.Value).Select(e => e.Field ?? "").ToList();
        list.Clear();
        list.AddRange(Default(values));
    });

    /// <summary>The values' fields in order (Mission Planner's HUD user items).</summary>
    public static IReadOnlyList<string> Values =>
        Elements.Where(e => e.Kind == HudElementKind.Value && !string.IsNullOrEmpty(e.Field)).Select(e => e.Field!).ToArray();

    /// <summary>Makes the values exactly these fields (the HUD options dialog), keeping how the existing ones look.</summary>
    public static void SetValues(IReadOnlyList<string> fields) => Change(list =>
    {
        list.RemoveAll(e => e.Kind == HudElementKind.Value && !fields.Contains(e.Field ?? ""));
        foreach (var f in fields.Where(f => !list.Any(e => e.Kind == HudElementKind.Value && e.Field == f)))
            list.Add(NewValue(f, list));
    });

    /// <summary>The position of a value among the values (its stacking slot).</summary>
    public static int ValueIndex(IReadOnlyList<HudElement> list, HudElement value)
    {
        var n = 0;
        foreach (var e in list)
        {
            if (e.Id == value.Id)
                return n;
            if (e.Kind == HudElementKind.Value)
                n++;
        }

        return n;
    }

    internal static void ResetForTests()
    {
        lock (Gate)
            _elements = null;
    }

    private static HudElement NewValue(string field, List<HudElement> list)
    {
        var n = 1;
        while (list.Any(e => e.Id == "value" + n))
            n++;
        return new HudElement { Id = "value" + n, Kind = HudElementKind.Value, Field = field };
    }

    private static HudElement Clamp(HudElement e) => e with
    {
        Dx = Math.Clamp(e.Dx, -1, 1),
        Dy = Math.Clamp(e.Dy, -1, 1),
        Size = Math.Clamp(e.Size, MinSize, MaxSize),
        Opacity = Math.Clamp(e.Opacity, 0.1, 1),
        Color = e.Color ?? "",
    };

    private static void Change(Action<List<HudElement>> change, bool save = true)
    {
        lock (Gate)
        {
            var list = _elements ??= Load();
            change(list);
            if (save)
                Save(list);
        }

        Bump();
    }

    private static void Bump()
    {
        Interlocked.Increment(ref _version);
        Changed?.Invoke(null, EventArgs.Empty);
        HudOptions.RaiseChanged();
    }

    private static List<HudElement> Load()
    {
        var json = Settings.Instance[LayoutKey];
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                var saved = JsonSerializer.Deserialize<List<HudElement>>(json, Json);
                if (saved != null)
                    return Complete(saved);
            }
            catch (JsonException)
            {
                // a damaged layout: the stock one
            }
        }

        return Default(HudOptions.LegacyUserItems);
    }

    /// <summary>Drops unknown or duplicate entries and adds stock elements a newer version introduced.</summary>
    private static List<HudElement> Complete(List<HudElement> saved)
    {
        var list = new List<HudElement>();
        foreach (var e in saved)
        {
            if (!Enum.IsDefined(e.Kind) || string.IsNullOrEmpty(e.Id) || list.Any(x => x.Id == e.Id))
                continue;
            if (e.Kind == HudElementKind.Value ? string.IsNullOrEmpty(e.Field) : list.Any(x => x.Kind == e.Kind))
                continue;
            list.Add(Clamp(e));
        }

        foreach (var k in StockKinds.Where(k => list.All(e => e.Kind != k)))
        {
            var firstValue = list.FindIndex(x => x.Kind == HudElementKind.Value);
            list.Insert(firstValue < 0 ? list.Count : firstValue, new HudElement { Id = k.ToString(), Kind = k });
        }

        return list;
    }

    private static void Save(List<HudElement> list)
    {
        Settings.Instance[LayoutKey] = JsonSerializer.Serialize(list, Json);
        Settings.Instance.Save();
    }

    /// <summary>Colours offered in the editor.</summary>
    public static IReadOnlyList<(string Name, string Color)> Colors { get; } =
    [
        ("Default", ""), ("White", "#ffffff"), ("Yellow", "#ffd21f"), ("Green", "#7ddc3a"), ("Cyan", "#3ad7ff"),
        ("Orange", "#ff8c1a"), ("Red", "#ff4d4d"), ("Magenta", "#ff5cd6"), ("Black", "#000000"),
    ];

    public static IReadOnlyList<double> Sizes { get; } = [0.5, 0.75, 1, 1.25, 1.5, 2, 2.5, 3];

    public static IReadOnlyList<double> Opacities { get; } = [0.25, 0.5, 0.75, 1];

    public static string Percent(double v) => (v * 100).ToString("0", CultureInfo.InvariantCulture) + " %";
}
