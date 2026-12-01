using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MissionPlanner.App.Core.Params;
using MissionPlanner.App.Core.Services;
using MissionPlanner.App.Core.ViewModels.ConfigScreens;

namespace MissionPlanner.App.Core.ViewModels.Mobile;

/// <summary>One allowed value of an enumerated parameter.</summary>
public sealed record ParamChoice(double Value, string Label)
{
    public string Text => Value.ToString("0.######", CultureInfo.InvariantCulture) + ": " + Label;
}

/// <summary>One parameter in the phone's list: name, value and, when known, its title and units.</summary>
public sealed record MobileParam(string Name, double Value, ParamMeta? Meta)
{
    public string ValueText => FormatValue(Value, Meta);

    public string Title => Meta?.DisplayName is { Length: > 0 } d && d != Name ? d : "";

    public string Units => Meta?.Units ?? "";

    public static string FormatValue(double value, ParamMeta? meta)
    {
        var text = value.ToString("0.######", CultureInfo.InvariantCulture);
        if (meta?.Values.FirstOrDefault(v => Math.Abs(v.Key - value) < 1e-6) is { Value: { Length: > 0 } label })
            return $"{text} ({label})";
        return text;
    }
}

/// <summary>
/// Parameters on a phone: a search box over the full list, tap one to edit it in a sheet
/// (choices for enumerations, the range and units otherwise), written straight to the vehicle.
/// The menu saves every parameter to a .param file, loads or compares one (as Mission Planner's
/// Full Parameter List does) and restarts the autopilot.
/// </summary>
public sealed partial class MobileParamsViewModel : ObservableObject
{
    private const int MaxShown = 400;

    private readonly AppServices _services;
    private IReadOnlyList<MobileParam> _all = [];

    public MobileParamsViewModel(AppServices services)
    {
        _services = services;
        services.Params.ParamsChanged += (_, _) => services.Dispatcher.Post(Reload);
        services.Params.MetadataChanged += (_, _) => services.Dispatcher.Post(Reload);
        Reload();
    }

    /// <summary>The user's own short list (User Params on the desktop, the same setting).</summary>
    private List<string> _user = UserParamList.Load();

    /// <summary>Only the user's list, in its order.</summary>
    [ObservableProperty]
    private bool _userOnly;

    partial void OnUserOnlyChanged(bool value) => ApplyFilter();

    public bool EditingIsInUserList => Editing != null && _user.Contains(Editing.Name, StringComparer.Ordinal);

    public string UserToggleText => EditingIsInUserList ? "Remove from my list" : "Add to my list";

    /// <summary>Adds the parameter being edited to the user's list, or takes it out.</summary>
    [RelayCommand]
    private void ToggleUser()
    {
        if (Editing is not { } p)
            return;
        if (!_user.Remove(p.Name))
            _user.Add(p.Name);
        UserParamList.Save(_user);
        OnPropertyChanged(nameof(EditingIsInUserList));
        OnPropertyChanged(nameof(UserToggleText));
        ApplyFilter();
    }

    /// <summary>Mission Planner's list: the RC switch options.</summary>
    [RelayCommand]
    private async Task RestoreUserDefaults()
    {
        IsMenuOpen = false;
        if (!await _services.Dialogs.ConfirmAsync("User params", "Replace your list with the default one (the RC switch options)?", "Restore"))
            return;
        _user = UserParamList.Defaults.ToList();
        UserParamList.Save(_user);
        ApplyFilter();
    }

    /// <summary>Back closes what is open on top of the list; false when there was nothing.</summary>
    public bool Back()
    {
        if (IsComparing)
        {
            Compare = null;
            return true;
        }

        if (IsMenuOpen || IsEditing)
        {
            IsMenuOpen = false;
            Editing = null;
            return true;
        }

        return false;
    }

    [ObservableProperty]
    private string _search = "";

    partial void OnSearchChanged(string value) => ApplyFilter();

    [ObservableProperty]
    private IReadOnlyList<MobileParam> _shown = [];

    [ObservableProperty]
    private string _summary = "Connect to see the parameters.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditing), nameof(EditChoices), nameof(HasChoices), nameof(EditRange), nameof(EditDescription),
        nameof(EditingIsInUserList), nameof(UserToggleText))]
    private MobileParam? _editing;

    [ObservableProperty]
    private string _editValue = "";

    [ObservableProperty]
    private string _editError = "";

    [ObservableProperty]
    private bool _isBusy;

    public bool IsEditing => Editing != null;

    public IReadOnlyList<ParamChoice> EditChoices =>
        Editing?.Meta?.Values.Select(v => new ParamChoice(v.Key, v.Value)).ToList() ?? (IReadOnlyList<ParamChoice>)[];

    public bool HasChoices => EditChoices.Count > 0;

    public string EditDescription => Editing?.Meta?.Description ?? "";

    public string EditRange
    {
        get
        {
            var m = Editing?.Meta;
            if (m == null)
                return "";
            var parts = new List<string>();
            if (m.Min != null || m.Max != null)
                parts.Add($"Range {Fmt(m.Min)} … {Fmt(m.Max)}");
            if (m.Units.Length > 0)
                parts.Add(m.Units);
            if (m.RebootRequired)
                parts.Add("reboot needed");
            return string.Join(" · ", parts);
        }
    }

    private static string Fmt(double? v) => v?.ToString("0.###", CultureInfo.InvariantCulture) ?? "?";

    public void Reload()
    {
        _all = _services.Params.Snapshot().Select(p => new MobileParam(p.Name, p.Value, p.Meta)).ToList();
        ApplyFilter();
    }

    /// <summary>Name or title contains every word typed.</summary>
    public static IEnumerable<MobileParam> Filter(IEnumerable<MobileParam> all, string search)
    {
        var words = search.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 0
            ? all
            : all.Where(p => words.All(w => p.Name.Contains(w, StringComparison.OrdinalIgnoreCase) ||
                                            p.Title.Contains(w, StringComparison.OrdinalIgnoreCase)));
    }

    private void ApplyFilter()
    {
        IEnumerable<MobileParam> source = _all;
        if (UserOnly)
        {
            var byName = _all.ToDictionary(p => p.Name, StringComparer.Ordinal);
            source = _user.Select(byName.GetValueOrDefault).OfType<MobileParam>().ToList();
        }

        var matches = Filter(source, Search).ToList();
        Shown = matches.Take(MaxShown).ToList();
        Summary = UserOnly && _all.Count > 0
            ? matches.Count == 0
                ? "Your list has nothing on this vehicle yet: open Parameters, tap one and choose \"Add to my list\"."
                : $"{matches.Count} of the {_user.Count} parameters on your list"
            : _all.Count == 0
            ? (_services.Session.IsConnected ? "No parameters yet: tap Refresh." : "Connect to see the parameters.")
            : matches.Count > MaxShown
                ? $"{matches.Count} match, the first {MaxShown} shown: type more to narrow"
                : $"{matches.Count} of {_all.Count} parameters";
    }

    [RelayCommand]
    private void Edit(MobileParam? p)
    {
        Editing = p;
        EditValue = p?.Value.ToString("0.######", CultureInfo.InvariantCulture) ?? "";
        EditError = "";
    }

    [RelayCommand]
    private void Choose(ParamChoice? choice)
    {
        if (choice != null)
            EditValue = choice.Value.ToString("0.######", CultureInfo.InvariantCulture);
    }

    [RelayCommand]
    private void CancelEdit() => Editing = null;

    [RelayCommand]
    private async Task Save()
    {
        if (Editing is not { } p)
            return;
        if (!double.TryParse(EditValue.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
        {
            EditError = $"\"{EditValue}\" is not a number.";
            return;
        }

        if (p.Meta is { } m && ((m.Min is { } min && v < min) || (m.Max is { } max && v > max)) &&
            !await _services.Dialogs.ConfirmAsync(p.Name, $"{v} is outside the range {Fmt(m.Min)} … {Fmt(m.Max)}. Write it anyway?", "Write"))
            return;

        IsBusy = true;
        try
        {
            var ok = await _services.Params.SetAsync(p.Name, v);
            if (!ok)
            {
                EditError = "The vehicle did not accept the value.";
                return;
            }

            _services.Notify($"{p.Name} = {MobileParam.FormatValue(v, p.Meta)}" + (p.Meta?.RebootRequired == true ? " (reboot to apply)" : ""));
            Editing = null;
            Reload();
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ---- the menu: file and reboot -----------------------------------------------------------

    private static readonly log4net.ILog Log = log4net.LogManager.GetLogger(typeof(MobileParamsViewModel));

    private static readonly FileFilter[] ParamFiles = [new("Parameter file", "param", "parm"), new("All files", "*")];

    [ObservableProperty]
    private bool _isMenuOpen;

    [RelayCommand]
    private void ToggleMenu() => IsMenuOpen = !IsMenuOpen;

    /// <summary>The differences with a file, to tick and write (Compare).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsComparing))]
    private ParamCompareViewModel? _compare;

    public bool IsComparing => Compare != null;

    private bool HaveParams()
    {
        if (_all.Count > 0)
            return true;
        _services.Notify(_services.Session.IsConnected ? "No parameters yet: tap Refresh." : "Connect to a vehicle first.", MessageKind.Warning);
        return false;
    }

    /// <summary>Every parameter as a .param file, as Mission Planner writes it, where the system's picker says.</summary>
    [RelayCommand]
    private async Task SaveToFile()
    {
        IsMenuOpen = false;
        if (!HaveParams())
            return;
        var path = await _services.Dialogs.SaveFileAsync("Save parameters to file",
            $"{_services.Session.Cs.firmware} {DateTime.Now:yyyy-MM-dd HH-mm}.param", ParamFiles[0]);
        if (path == null)
            return;
        var entries = _services.Params.Snapshot();
        try
        {
            await Task.Run(() => _services.Params.SaveFile(path, entries));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn("save " + path, ex);
            await _services.Dialogs.ShowMessageAsync("Save failed", $"Could not save {Path.GetFileName(path)}:\n{ex.Message}", MessageKind.Error);
            return;
        }

        Summary = $"Saved {entries.Count} parameters to {Path.GetFileName(path)}.";
        _services.Notify(Summary);
    }

    private async Task<(string Name, Dictionary<string, double> Values)?> PickFileAsync(string title)
    {
        var path = await _services.Dialogs.OpenFileAsync(title, ParamFiles);
        if (path == null)
            return null;
        var name = Path.GetFileName(path);
        try
        {
            return (name, await Task.Run(() => ParamService.LoadFile(path)));
        }
        catch (Exception ex)
        {
            Log.Warn("load " + path, ex);
            await _services.Dialogs.ShowMessageAsync("Load failed", $"Could not read {name}:\n{ex.Message}", MessageKind.Error);
            return null;
        }
    }

    /// <summary>Restores a .param file: the values that differ are written after one confirmation.</summary>
    [RelayCommand]
    private async Task LoadFromFile()
    {
        IsMenuOpen = false;
        if (!HaveParams() || await PickFileAsync("Load parameters from file") is not { } file)
            return;
        var result = ParamFileLoad.Compute(file.Values, n => _services.Params.Get(n), n => _services.Params.Meta(n));
        var notes = "";
        if (result.Missing.Count > 0)
            notes += $"\n\n{result.Missing.Count} in the file are not on this vehicle: {Names(result.Missing)}";
        if (result.ReadOnlySkipped.Count > 0)
            notes += $"\n\nRead-only, not changed: {Names(result.ReadOnlySkipped)}";
        if (result.Edits.Count == 0)
        {
            await _services.Dialogs.ShowMessageAsync("Load parameters", $"Every parameter in {file.Name} already matches the vehicle." + notes);
            return;
        }

        if (!await _services.Dialogs.ConfirmAsync("Load parameters",
                $"{result.Edits.Count} value{(result.Edits.Count == 1 ? "" : "s")} in {file.Name} differ from the vehicle: {Names(result.Edits.Keys.ToList())}" +
                notes + "\n\nWrite them to the vehicle?", "Write"))
            return;
        await WriteManyAsync(result.Edits, file.Name);
    }

    /// <summary>Shows the differences with a .param file; the ticked ones are written.</summary>
    [RelayCommand]
    private async Task CompareWithFile()
    {
        IsMenuOpen = false;
        if (!HaveParams() || await PickFileAsync("Compare with parameter file") is not { } file)
            return;
        var current = _all.ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
        var diffs = ParamCompare.Diff(current, file.Values, out var onlyInFile);
        if (diffs.Count == 0)
        {
            await _services.Dialogs.ShowMessageAsync("Compare Params",
                $"No differences with {file.Name}." + (onlyInFile > 0 ? $" ({onlyInFile} parameters in the file are not on this vehicle.)" : ""));
            return;
        }

        var page = new ParamCompareViewModel(file.Name, diffs, onlyInFile, n => _services.Params.Meta(n));
        page.CloseRequested += (_, apply) =>
        {
            var selected = page.Selected;
            Compare = null;
            if (apply && selected.Count > 0)
                _ = WriteManyAsync(selected, file.Name);
        };
        Compare = page;
    }

    private static string Names(IReadOnlyList<string> names, int max = 12) =>
        string.Join(", ", names.Take(max)) + (names.Count > max ? $" … (+{names.Count - max})" : "");

    private async Task WriteManyAsync(IReadOnlyDictionary<string, double> values, string source)
    {
        IsBusy = true;
        try
        {
            var result = await _services.Params.SetManyAsync(values, new Progress<Links.OperationProgress>(p => Summary = p.Status));
            var text = $"{result.Written} of {values.Count} values from {source} written." +
                       (result.RebootRequired ? " Reboot the autopilot to apply them all." : "");
            if (result.Failed.Count > 0)
                await _services.Dialogs.ShowMessageAsync("Parameters", text + $"\n\nNot accepted: {Names(result.Failed, 40)}", MessageKind.Warning);
            else
                _services.Notify(text);
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException)
        {
            Log.Warn("write parameters", ex);
            await _services.Dialogs.ShowMessageAsync("Parameters", "Writing stopped: " + ex.Message, MessageKind.Error);
        }
        finally
        {
            IsBusy = false;
            Reload();
        }
    }

    /// <summary>Restarts the autopilot (parameters marked "reboot needed" apply then).</summary>
    [RelayCommand]
    private async Task Reboot()
    {
        IsMenuOpen = false;
        if (!_services.Session.IsConnected)
        {
            _services.Notify("Connect to the vehicle to reboot it.", MessageKind.Warning);
            return;
        }

        var (title, message) = ParamPageViewModel.RebootConfirmText(_services.Session.Cs.armed, 0);
        if (!await _services.Dialogs.ConfirmAsync(title, message, "Reboot"))
            return;
        var mav = _services.Session.Mav;
        bool sent;
        try
        {
            sent = await Task.Run(() => Session.VehicleReboot.Send(mav));
        }
        catch (Exception ex)
        {
            Log.Warn("reboot", ex);
            sent = false;
        }

        _services.Notify(sent ? "Reboot command sent: the autopilot restarts." : "The autopilot did not accept the reboot command.",
            sent ? MessageKind.Info : MessageKind.Error);
    }

    [RelayCommand]
    private async Task Refresh()
    {
        if (!_services.Session.IsConnected)
        {
            Summary = "Connect to see the parameters.";
            return;
        }

        IsBusy = true;
        try
        {
            await _services.Params.RefreshAsync(new Progress<Links.OperationProgress>(p => Summary = p.Status));
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException)
        {
            Summary = "Could not get the parameters: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
            Reload();
        }
    }
}
