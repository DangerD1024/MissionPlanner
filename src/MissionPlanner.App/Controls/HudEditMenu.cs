using Avalonia.Controls;
using MissionPlanner.App.Core.Localization;
using MissionPlanner.App.Core.ViewModels.FlightData;

namespace MissionPlanner.App.Controls;

/// <summary>
/// The HUD's right-click menu while its layout is edited: the clicked element's size, colour, opacity,
/// background, order and removal; adding elements (hidden stock ones, telemetry values); resetting;
/// leaving the editor.
/// </summary>
public static class HudEditMenu
{
    public static ContextMenu Create(Hud hud, HudElement? element, Action? openValuePicker)
    {
        var menu = new ContextMenu();
        if (element != null)
        {
            var id = element.Id;
            menu.Items.Add(new MenuItem { Header = L.Tr(element.DisplayName), IsEnabled = false, FontWeight = Avalonia.Media.FontWeight.SemiBold });

            var size = new MenuItem { Header = L.Tr("Size") };
            foreach (var v in HudLayout.Sizes)
                size.Items.Add(Radio(HudLayout.Percent(v), Math.Abs(element.Size - v) < 0.01, "hud-size", () => HudLayout.Update(id, x => x with { Size = v })));
            menu.Items.Add(size);

            var color = new MenuItem { Header = L.Tr("Colour") };
            foreach (var (name, c) in HudLayout.Colors)
            {
                var item = Radio(L.Tr(name), string.Equals(element.Color, c, StringComparison.OrdinalIgnoreCase), "hud-color", () => HudLayout.Update(id, x => x with { Color = c }));
                if (c.Length > 0)
                    item.Icon = new Avalonia.Controls.Shapes.Rectangle
                    {
                        Width = 12, Height = 12, Fill = Avalonia.Media.Brush.Parse(c),
                        Stroke = Avalonia.Media.Brushes.Gray, StrokeThickness = 1,
                    };
                color.Items.Add(item);
            }

            menu.Items.Add(color);

            var opacity = new MenuItem { Header = L.Tr("Opacity") };
            foreach (var v in HudLayout.Opacities)
                opacity.Items.Add(Radio(HudLayout.Percent(v), Math.Abs(element.Opacity - v) < 0.01, "hud-opacity", () => HudLayout.Update(id, x => x with { Opacity = v })));
            menu.Items.Add(opacity);

            if (element.IsMovable)
            {
                var bg = Item("Background box", () => HudLayout.Update(id, x => x with { Background = !x.Background }));
                bg.ToggleType = MenuItemToggleType.CheckBox;
                bg.IsChecked = element.Background;
                menu.Items.Add(bg);
                if (element.Kind != HudElementKind.Value)
                    menu.Items.Add(Item("Bring to front", () => HudLayout.BringToFront(id)));
            }

            menu.Items.Add(Item("Reset position and style", () =>
                HudLayout.Update(id, x => new HudElement { Id = x.Id, Kind = x.Kind, Field = x.Field })));
            menu.Items.Add(Item(element.Kind == HudElementKind.Value ? "Remove" : "Hide", () => HudLayout.Remove(id)));
            menu.Items.Add(new Separator());
        }

        var add = new MenuItem { Header = L.Tr("Add element") };
        var hidden = HudLayout.Elements.Where(e => !e.Visible && e.Kind != HudElementKind.Value).ToList();
        foreach (var e in hidden)
        {
            var kind = e.Kind;
            add.Items.Add(Item(e.DisplayName, () => HudLayout.Show(kind)));
        }

        if (hidden.Count > 0)
            add.Items.Add(new Separator());
        var value = Item("Telemetry value…", () => openValuePicker?.Invoke());
        value.IsEnabled = openValuePicker != null;
        add.Items.Add(value);
        menu.Items.Add(add);

        menu.Items.Add(Item("Show all stock elements", () =>
        {
            foreach (var k in HudLayout.StockKinds)
                HudLayout.Show(k);
        }));
        menu.Items.Add(Item("Reset HUD layout", HudLayout.Reset));
        menu.Items.Add(ThemeMenu());
        menu.Items.Add(BuildLayoutMenu());
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Finish editing the HUD", () => HudLayout.Editable = false));
        return menu;
    }

    /// <summary>The HUD layouts, to switch between them without opening the editor.</summary>
    internal static MenuItem BuildLayoutMenu()
    {
        var root = new MenuItem { Header = L.Tr("HUD layout") };
        var current = HudLayout.CurrentName;
        foreach (var name in HudLayout.LayoutNames)
        {
            var item = new MenuItem
            {
                Header = L.Tr(name), ToggleType = MenuItemToggleType.Radio, GroupName = "hud-layout", IsChecked = name == current,
            };
            item.Click += (_, _) => HudLayout.Select(name);
            root.Items.Add(item);
        }

        return root;
    }

    /// <summary>"HUD theme": the themes, the one in use checked; picking one redraws every HUD.</summary>
    public static MenuItem ThemeMenu()
    {
        var root = new MenuItem { Header = L.Tr("HUD theme") };
        var current = HudThemes.Current;
        foreach (var theme in HudThemes.All)
        {
            var t = theme;
            var item = Radio(L.Tr(t.Name), ReferenceEquals(t, current), "hud-theme", () => HudThemes.Current = t);
            ToolTip.SetTip(item, L.Tr(t.Description));
            root.Items.Add(item);
        }

        return root;
    }

    /// <summary>A menu entry with its English text translated (own copy: the mobile app has no video menu).</summary>
    private static MenuItem Item(string header, Action action)
    {
        var item = new MenuItem { Header = L.Tr(header) };
        item.Click += (_, _) => action();
        return item;
    }

    private static MenuItem Radio(string header, bool isChecked, string group, Action action)
    {
        var item = new MenuItem { Header = header, ToggleType = MenuItemToggleType.Radio, GroupName = group, IsChecked = isChecked };
        item.Click += (_, _) => action();
        return item;
    }
}
