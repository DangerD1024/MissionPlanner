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

    /// <summary>Always written: left out, a hidden element would read back as shown.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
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
/// The HUD's layouts: named sets of elements (which ones are drawn, in drawing order, where and how), one of
/// them selected (settings key <c>next_hud_layouts</c>, JSON; <c>next_hud_layout</c> keeps the selected one's
/// elements for older versions). Shared by every HUD (DATA, the HUD window, the stream). Everything here
/// that changes elements works on the selected layout. Stock elements are hidden rather than deleted, so
/// they can be added back; values are deleted.
/// </summary>
public static class HudLayout
{
    public const string LayoutKey = "next_hud_layout";

    /// <summary>Every layout and which one is selected.</summary>
    public const string LayoutsKey = "next_hud_layouts";

    /// <summary>The built-in layouts: Mission Planner's HUD, and the essentials only for flying with video.</summary>
    public const string DefaultName = "Default";

    public const string VideoMinimalName = "Video minimal";

    public const int MaxLayouts = 20;

    /// <summary>When set, the HUD's elements can be dragged and edited (SETTINGS › HUD).</summary>
    public const string EditKey = "next_hud_edit";

    public const double MinSize = 0.5;
    public const double MaxSize = 3;

    private static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
    };

    private sealed class NamedLayout
    {
        public string Name { get; set; } = "";

        public List<HudElement> Elements { get; set; } = new();
    }

    private sealed class SavedLayouts
    {
        public string Selected { get; set; } = "";

        public List<NamedLayout> Layouts { get; set; } = new();
    }

    private static List<NamedLayout>? _layouts;
    private static int _current;
    private static string? _selected;
    private static long _version;

    /// <summary>The selected layout's elements (call with <see cref="Gate"/> held).</summary>
    private static List<HudElement> Current()
    {
        _layouts ??= LoadLayouts();
        return _layouts[_current].Elements;
    }

    /// <summary>The element selected in the editor (its frame is highlighted on the HUD), or null.</summary>
    public static string? Selected
    {
        get => _selected;
        set
        {
            if (_selected == value)
                return;
            _selected = value;
            Bump();
        }
    }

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
                return Current().ToArray();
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
            if (_layouts != null)
                Save();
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

    /// <summary>
    /// The selected layout back to how it is built in: "Video minimal" to its preset, any other to the stock
    /// layout (the values stay, in their stock places).
    /// </summary>
    public static void Reset()
    {
        var minimal = CurrentName == VideoMinimalName;
        Change(list =>
        {
            var values = list.Where(e => e.Kind == HudElementKind.Value).Select(e => e.Field ?? "").ToList();
            list.Clear();
            list.AddRange(minimal ? VideoMinimal() : Default(values));
        });
    }

    /// <summary>
    /// The essentials for flying with video: no horizon lines, roll scale or tapes; the texts on dark boxes
    /// so they read over the picture; the altitude as a value, since its tape is gone.
    /// </summary>
    public static List<HudElement> VideoMinimal()
    {
        HudElementKind[] hidden =
        [
            HudElementKind.Horizon, HudElementKind.RollScale, HudElementKind.HeadingTape, HudElementKind.SpeedTape,
            HudElementKind.AltTape, HudElementKind.Ekf, HudElementKind.Vibe,
        ];
        var list = Default().Select(e => hidden.Contains(e.Kind)
            ? e with { Visible = false }
            : e.Kind == HudElementKind.Aircraft ? e : e with { Background = true }).ToList();
        list.Add(NewValue("alt", list) with { Background = true });
        return list;
    }

    // ---- named layouts ----

    /// <summary>The layouts' names, in the order they were made.</summary>
    public static IReadOnlyList<string> LayoutNames
    {
        get
        {
            lock (Gate)
            {
                Current();
                return _layouts!.Select(l => l.Name).ToArray();
            }
        }
    }

    /// <summary>The selected layout's name.</summary>
    public static string CurrentName
    {
        get
        {
            lock (Gate)
            {
                Current();
                return _layouts![_current].Name;
            }
        }
    }

    /// <summary>Shows another layout on the HUD; false when there is none of that name.</summary>
    public static bool Select(string name)
    {
        lock (Gate)
        {
            Current();
            var i = _layouts!.FindIndex(l => l.Name == name);
            if (i < 0)
                return false;
            if (i == _current)
                return true;
            _current = i;
            _selected = null;
            Save();
        }

        Bump();
        return true;
    }

    /// <summary>
    /// Adds a layout and selects it: a copy of the selected one, or the stock layout. The name is made unique
    /// ("Racing 2"); returns it, or null when it is empty or there are <see cref="MaxLayouts"/> already.
    /// </summary>
    public static string? AddLayout(string name, bool copyCurrent = true)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0)
            return null;
        lock (Gate)
        {
            var source = Current();
            if (_layouts!.Count >= MaxLayouts)
                return null;
            name = Unique(name, null);
            _layouts.Add(new NamedLayout { Name = name, Elements = copyCurrent ? source.ToList() : Default() });
            _current = _layouts.Count - 1;
            _selected = null;
            Save();
        }

        Bump();
        return name;
    }

    /// <summary>Renames a layout; false when the new name is empty or taken.</summary>
    public static bool RenameLayout(string name, string newName)
    {
        newName = (newName ?? "").Trim();
        if (newName.Length == 0)
            return false;
        lock (Gate)
        {
            Current();
            var layout = _layouts!.Find(l => l.Name == name);
            if (layout == null || _layouts.Any(l => l != layout && string.Equals(l.Name, newName, StringComparison.OrdinalIgnoreCase)))
                return false;
            layout.Name = newName;
            Save();
        }

        Bump();
        return true;
    }

    /// <summary>Deletes a layout (the last one stays); the one before it becomes selected when it was.</summary>
    public static bool DeleteLayout(string name)
    {
        lock (Gate)
        {
            Current();
            var i = _layouts!.FindIndex(l => l.Name == name);
            if (i < 0 || _layouts.Count <= 1)
                return false;
            _layouts.RemoveAt(i);
            if (_current > i || _current >= _layouts.Count)
                _current = Math.Max(0, _current - 1);
            _selected = null;
            Save();
        }

        Bump();
        return true;
    }

    /// <summary>Every layout as text, for <see cref="Restore"/> (the editor's Cancel).</summary>
    public static string Snapshot()
    {
        lock (Gate)
        {
            Current();
            return Serialize();
        }
    }

    /// <summary>Puts back what <see cref="Snapshot"/> returned.</summary>
    public static void Restore(string snapshot)
    {
        lock (Gate)
        {
            if (Parse(snapshot) is not { } restored)
                return;
            (_layouts, _current) = restored;
            _selected = null;
            Save();
        }

        Bump();
    }

    private static string Unique(string name, NamedLayout? except)
    {
        var candidate = name;
        for (var n = 2; _layouts!.Any(l => l != except && string.Equals(l.Name, candidate, StringComparison.OrdinalIgnoreCase)); n++)
            candidate = $"{name} {n}";
        return candidate;
    }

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
        {
            _layouts = null;
            _current = 0;
            _selected = null;
        }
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
            var list = Current();
            change(list);
            if (save)
                Save();
        }

        Bump();
    }

    private static void Bump()
    {
        Interlocked.Increment(ref _version);
        Changed?.Invoke(null, EventArgs.Empty);
        HudOptions.RaiseChanged();
    }

    /// <summary>The saved layouts; before there were any, the single layout of earlier versions plus "Video minimal".</summary>
    private static List<NamedLayout> LoadLayouts()
    {
        if (Parse(Settings.Instance[LayoutsKey]) is { } saved)
        {
            _current = saved.Current;
            return saved.Layouts;
        }

        _current = 0;
        return
        [
            new NamedLayout { Name = DefaultName, Elements = Load() },
            new NamedLayout { Name = VideoMinimalName, Elements = VideoMinimal() },
        ];
    }

    private static (List<NamedLayout> Layouts, int Current)? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            var saved = JsonSerializer.Deserialize<SavedLayouts>(json, Json);
            if (saved?.Layouts == null)
                return null;
            var list = new List<NamedLayout>();
            foreach (var l in saved.Layouts)
            {
                var name = (l?.Name ?? "").Trim();
                if (name.Length == 0 || list.Count >= MaxLayouts || list.Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)))
                    continue;
                list.Add(new NamedLayout { Name = name, Elements = Complete(l!.Elements ?? new List<HudElement>()) });
            }

            if (list.Count == 0)
                return null;
            return (list, Math.Max(0, list.FindIndex(l => l.Name == saved.Selected)));
        }
        catch (JsonException)
        {
            return null; // damaged: as if there were none
        }
    }

    private static string Serialize() =>
        JsonSerializer.Serialize(new SavedLayouts { Selected = _layouts![_current].Name, Layouts = _layouts }, Json);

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

    private static void Save()
    {
        Settings.Instance[LayoutsKey] = Serialize();
        Settings.Instance[LayoutKey] = JsonSerializer.Serialize(_layouts![_current].Elements, Json);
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
