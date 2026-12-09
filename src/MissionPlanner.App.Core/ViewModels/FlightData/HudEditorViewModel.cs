using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MissionPlanner.App.Core.Localization;
using MissionPlanner.App.Core.Services;

namespace MissionPlanner.App.Core.ViewModels.FlightData;

/// <summary>A colour choice in the editor.</summary>
public sealed record HudColorChoice(string Name, string Color)
{
    /// <summary>What the swatch shows; the default colour has none.</summary>
    public string Swatch => Color.Length == 0 ? "#00000000" : Color;

    public override string ToString() => Name;
}

/// <summary>A size or opacity step in the editor ("125 %").</summary>
public sealed record HudStep(double Value)
{
    public override string ToString() => HudLayout.Percent(Value);
}

/// <summary>One element in the editor's list: its name and whether the HUD draws it.</summary>
public sealed partial class HudElementRow : ObservableObject
{
    private readonly HudEditorViewModel _owner;

    internal HudElementRow(HudEditorViewModel owner, HudElement element)
    {
        _owner = owner;
        Id = element.Id;
        Kind = element.Kind;
        Name = element.DisplayName;
        _isVisible = element.Visible;
    }

    public string Id { get; }

    public HudElementKind Kind { get; }

    /// <summary>English; the view translates it.</summary>
    public string Name { get; }

    [ObservableProperty]
    private bool _isVisible;

    partial void OnIsVisibleChanged(bool value) => _owner.SetVisible(this, value);

    internal void SetVisibleQuietly(bool value) => SetProperty(ref _isVisible, value, nameof(IsVisible));
}

/// <summary>
/// The HUD editor ("Edit HUD…"), in its own window beside the HUD: picks, adds, renames, deletes and resets
/// layouts; lists the selected layout's elements with their on/off switches; restyles the element selected
/// here or on the HUD; adds telemetry values. Elements are dragged on the HUD itself. Every change shows at
/// once; Cancel puts all layouts back as they were when the editor opened, Done keeps them.
/// </summary>
public sealed partial class HudEditorViewModel : PageViewModel, IDialogPage
{
    private static HudEditorViewModel? _open;

    private readonly AppServices _services;
    private readonly string _snapshot;
    private readonly bool _wasEditable;
    private bool _loading;
    private bool _closed;

    /// <summary>Opens the editor, or does nothing when it is open already.</summary>
    public static void Open(AppServices services)
    {
        if (_open != null)
            return;
        services.Windows.Show(new HudEditorViewModel(services), 400, 780);
    }

    public HudEditorViewModel(AppServices services)
        : base("Edit HUD")
    {
        _services = services;
        _snapshot = HudLayout.Snapshot();
        _wasEditable = HudLayout.Editable;
        _open = this;
        if (!_wasEditable)
            HudLayout.Editable = true;
        HudLayout.Changed += OnLayoutChanged;
        Reload();
        FilterFields();
    }

    public event EventHandler<bool>? CloseRequested;

    public static IReadOnlyList<HudColorChoice> Colors { get; } = HudLayout.Colors.Select(c => new HudColorChoice(c.Name, c.Color)).ToList();

    public static IReadOnlyList<HudStep> Sizes { get; } = HudLayout.Sizes.Select(v => new HudStep(v)).ToList();

    public static IReadOnlyList<HudStep> Opacities { get; } = HudLayout.Opacities.Select(v => new HudStep(v)).ToList();

    // ---- layouts ----

    public ObservableCollection<string> LayoutNames { get; } = new();

    [ObservableProperty]
    private string? _selectedLayoutName;

    partial void OnSelectedLayoutNameChanged(string? value)
    {
        if (!_loading && value != null)
            HudLayout.Select(value);
    }

    public bool CanDeleteLayout => LayoutNames.Count > 1;

    [RelayCommand]
    private async Task NewLayoutAsync()
    {
        var name = await _services.Dialogs.PromptAsync("New HUD layout", "Name of the new layout (a copy of this one):", HudLayout.CurrentName + " 2");
        if (string.IsNullOrWhiteSpace(name))
            return;
        if (HudLayout.AddLayout(name) == null)
            await _services.Dialogs.ShowMessageAsync("New HUD layout", "There are too many layouts; delete one first.", MessageKind.Warning);
    }

    [RelayCommand]
    private async Task RenameLayoutAsync()
    {
        var old = HudLayout.CurrentName;
        var name = await _services.Dialogs.PromptAsync("Rename HUD layout", "New name:", old);
        if (string.IsNullOrWhiteSpace(name) || name.Trim() == old)
            return;
        if (!HudLayout.RenameLayout(old, name))
            await _services.Dialogs.ShowMessageAsync("Rename HUD layout", "There is a layout of that name already.", MessageKind.Warning);
    }

    [RelayCommand]
    private async Task DeleteLayoutAsync()
    {
        var name = HudLayout.CurrentName;
        if (!CanDeleteLayout ||
            !await _services.Dialogs.ConfirmAsync("Delete HUD layout", L.Format("Delete the layout \"{0}\"?", name), "Delete"))
            return;
        HudLayout.DeleteLayout(name);
    }

    [RelayCommand]
    private async Task ResetLayoutAsync()
    {
        if (await _services.Dialogs.ConfirmAsync("Reset HUD layout",
                L.Format("Put the layout \"{0}\" back as it is built in? Every element returns to its place and style.", HudLayout.CurrentName), "Reset"))
            HudLayout.Reset();
    }

    // ---- elements ----

    public ObservableCollection<HudElementRow> Elements { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(SelectedTitle), nameof(CanMove), nameof(IsValue), nameof(RemoveText))]
    private HudElementRow? _selectedElement;

    partial void OnSelectedElementChanged(HudElementRow? value)
    {
        if (_loading)
            return;
        HudLayout.Selected = value?.Id;
        LoadStyle();
    }

    public bool HasSelection => SelectedElement != null;

    public string SelectedTitle => SelectedElement?.Name ?? "";

    /// <summary>Everything but the horizon, which fills the HUD.</summary>
    public bool CanMove => SelectedElement is { Kind: not HudElementKind.Horizon };

    public bool IsValue => SelectedElement?.Kind == HudElementKind.Value;

    public string RemoveText => IsValue ? "Remove" : "Hide";

    [ObservableProperty]
    private HudStep? _selectedSize;

    [ObservableProperty]
    private HudColorChoice? _selectedColor;

    [ObservableProperty]
    private HudStep? _selectedOpacity;

    [ObservableProperty]
    private bool _selectedBackground;

    partial void OnSelectedSizeChanged(HudStep? value)
    {
        if (value != null)
            Style(e => e with { Size = value.Value });
    }

    partial void OnSelectedColorChanged(HudColorChoice? value)
    {
        if (value != null)
            Style(e => e with { Color = value.Color });
    }

    partial void OnSelectedOpacityChanged(HudStep? value)
    {
        if (value != null)
            Style(e => e with { Opacity = value.Value });
    }

    partial void OnSelectedBackgroundChanged(bool value) => Style(e => e with { Background = value });

    private void Style(Func<HudElement, HudElement> change)
    {
        if (_loading || SelectedElement is not { } row)
            return;
        HudLayout.Update(row.Id, change);
    }

    internal void SetVisible(HudElementRow row, bool visible)
    {
        if (_loading)
            return;
        if (visible)
            HudLayout.Update(row.Id, e => e with { Visible = true });
        else if (row.Kind == HudElementKind.Value)
            HudLayout.Update(row.Id, e => e with { Visible = false });
        else
            HudLayout.Remove(row.Id);
    }

    [RelayCommand]
    private void ResetElement()
    {
        if (SelectedElement is { } row)
            HudLayout.Update(row.Id, x => new HudElement { Id = x.Id, Kind = x.Kind, Field = x.Field });
    }

    [RelayCommand]
    private void BringToFront()
    {
        if (SelectedElement is { } row)
            HudLayout.BringToFront(row.Id);
    }

    /// <summary>Deletes a value, hides a stock element.</summary>
    [RelayCommand]
    private void RemoveElement()
    {
        if (SelectedElement is { } row)
            HudLayout.Remove(row.Id);
    }

    [RelayCommand]
    private void ShowAll()
    {
        foreach (var e in HudLayout.Elements.Where(e => !e.Visible))
            HudLayout.Update(e.Id, x => x with { Visible = true });
    }

    // ---- adding telemetry values ----

    [ObservableProperty]
    private string _filter = "";

    public ObservableCollection<QuickField> Fields { get; } = new();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddValueCommand))]
    private QuickField? _selectedField;

    partial void OnFilterChanged(string value) => FilterFields();

    private void FilterFields()
    {
        Fields.Clear();
        foreach (var f in QuickValueCatalog.ListFields().Where(f => Filter.Length == 0 ||
                                                                    f.Name.Contains(Filter, StringComparison.OrdinalIgnoreCase) ||
                                                                    f.Label.Contains(Filter, StringComparison.OrdinalIgnoreCase)).Take(300))
            Fields.Add(f);
    }

    private bool CanAddValue => SelectedField != null;

    /// <summary>Adds the picked value under the others and selects it, ready to be dragged into place.</summary>
    [RelayCommand(CanExecute = nameof(CanAddValue))]
    private void AddValue()
    {
        if (SelectedField is not { } f)
            return;
        var added = HudLayout.AddValue(f.Name);
        HudLayout.Selected = added.Id;
    }

    // ---- closing ----

    /// <summary>Keeps the changes.</summary>
    [RelayCommand]
    private void Done() => CloseRequested?.Invoke(this, true);

    /// <summary>Puts every layout back as it was when the editor opened.</summary>
    [RelayCommand]
    private void Cancel()
    {
        HudLayout.Restore(_snapshot);
        CloseRequested?.Invoke(this, false);
    }

    /// <summary>The window closed (Done, Cancel or its own close button, which keeps the changes).</summary>
    public override void OnHidden()
    {
        base.OnHidden();
        if (_closed)
            return;
        _closed = true;
        HudLayout.Changed -= OnLayoutChanged;
        if (_open == this)
            _open = null;
        HudLayout.Selected = null;
        if (!_wasEditable)
            HudLayout.Editable = false;
    }

    // ---- following the layout ----

    private void OnLayoutChanged(object? sender, EventArgs e)
    {
        if (_services.Dispatcher.CheckAccess())
            Reload();
        else
            _services.Dispatcher.Post(Reload);
    }

    /// <summary>The lists and the style boxes as the layout has them now (after any change, here or on the HUD).</summary>
    private void Reload()
    {
        if (_closed)
            return;
        _loading = true;
        try
        {
            var names = HudLayout.LayoutNames;
            if (!names.SequenceEqual(LayoutNames))
            {
                LayoutNames.Clear();
                foreach (var n in names)
                    LayoutNames.Add(n);
                OnPropertyChanged(nameof(CanDeleteLayout));
            }

            SelectedLayoutName = HudLayout.CurrentName;

            var elements = HudLayout.Elements;
            if (!elements.Select(e => e.Id).SequenceEqual(Elements.Select(r => r.Id)))
            {
                Elements.Clear();
                foreach (var e in elements)
                    Elements.Add(new HudElementRow(this, e));
            }
            else
            {
                for (var i = 0; i < elements.Count; i++)
                    Elements[i].SetVisibleQuietly(elements[i].Visible);
            }

            SelectedElement = Elements.FirstOrDefault(r => r.Id == HudLayout.Selected);
            LoadStyle();
        }
        finally
        {
            _loading = false;
        }
    }

    private void LoadStyle()
    {
        var was = _loading;
        _loading = true;
        try
        {
            var e = SelectedElement == null ? null : HudLayout.Find(SelectedElement.Id);
            SelectedSize = e == null ? null : Nearest(Sizes, e.Size);
            SelectedOpacity = e == null ? null : Nearest(Opacities, e.Opacity);
            SelectedColor = e == null ? null : Colors.FirstOrDefault(c => string.Equals(c.Color, e.Color, StringComparison.OrdinalIgnoreCase)) ?? Colors[0];
            SelectedBackground = e?.Background ?? false;
        }
        finally
        {
            _loading = was;
        }
    }

    private static HudStep Nearest(IReadOnlyList<HudStep> steps, double value) => steps.MinBy(s => Math.Abs(s.Value - value))!;
}
