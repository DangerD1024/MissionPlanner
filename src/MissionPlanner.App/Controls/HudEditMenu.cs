using Avalonia.Controls;
using MissionPlanner.App.Controls.Video;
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
                var bg = HudVideoMenu.Item("Background box", () => HudLayout.Update(id, x => x with { Background = !x.Background }));
                bg.ToggleType = MenuItemToggleType.CheckBox;
                bg.IsChecked = element.Background;
                menu.Items.Add(bg);
                if (element.Kind != HudElementKind.Value)
                    menu.Items.Add(HudVideoMenu.Item("Bring to front", () => HudLayout.BringToFront(id)));
            }

            menu.Items.Add(HudVideoMenu.Item("Reset position and style", () =>
                HudLayout.Update(id, x => new HudElement { Id = x.Id, Kind = x.Kind, Field = x.Field })));
            menu.Items.Add(HudVideoMenu.Item(element.Kind == HudElementKind.Value ? "Remove" : "Hide", () => HudLayout.Remove(id)));
            menu.Items.Add(new Separator());
        }

        var add = new MenuItem { Header = L.Tr("Add element") };
        var hidden = HudLayout.Elements.Where(e => !e.Visible && e.Kind != HudElementKind.Value).ToList();
        foreach (var e in hidden)
        {
            var kind = e.Kind;
            add.Items.Add(HudVideoMenu.Item(e.DisplayName, () => HudLayout.Show(kind)));
        }

        if (hidden.Count > 0)
            add.Items.Add(new Separator());
        var value = HudVideoMenu.Item("Telemetry value…", () => openValuePicker?.Invoke());
        value.IsEnabled = openValuePicker != null;
        add.Items.Add(value);
        menu.Items.Add(add);

        menu.Items.Add(HudVideoMenu.Item("Show all stock elements", () =>
        {
            foreach (var k in HudLayout.StockKinds)
                HudLayout.Show(k);
        }));
        menu.Items.Add(HudVideoMenu.Item("Reset HUD layout", HudLayout.Reset));
        menu.Items.Add(new Separator());
        menu.Items.Add(HudVideoMenu.Item("Finish editing the HUD", () => HudLayout.Editable = false));
        return menu;
    }

    private static MenuItem Radio(string header, bool isChecked, string group, Action action)
    {
        var item = new MenuItem { Header = header, ToggleType = MenuItemToggleType.Radio, GroupName = group, IsChecked = isChecked };
        item.Click += (_, _) => action();
        return item;
    }
}
