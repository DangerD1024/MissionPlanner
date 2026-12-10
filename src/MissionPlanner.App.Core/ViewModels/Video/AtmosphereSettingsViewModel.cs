using MissionPlanner.App.Core.Localization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MissionPlanner.App.Core.Synthetic;

namespace MissionPlanner.App.Core.ViewModels.Video;

/// <summary>A choice in a settings combo box.</summary>
public sealed record AtmosphereChoice<T>(T Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// The time, sky and weather part of the 3D view settings, applied live (and saved) as they change;
/// <see cref="Revert"/> puts back what was there when the dialog opened.
/// </summary>
public sealed partial class AtmosphereSettingsViewModel : ObservableObject
{
    private readonly SceneAtmosphere _atmosphere;
    private readonly IVideoSettingsStore _store;
    private readonly AtmosphereSettings _original;
    private readonly TimeSpan _offset;
    private bool _loading;

    public AtmosphereSettingsViewModel(SceneAtmosphere atmosphere, IVideoSettingsStore store)
    {
        _atmosphere = atmosphere;
        _store = store;
        _original = atmosphere.Settings;
        _offset = atmosphere.Latest.Source == SceneTimeSource.Fixed ? TimeSpan.Zero : atmosphere.DisplayOffset();
        Show(_original);
    }

    /// <summary>Reads the settings from the store into the scene and switches its atmosphere on.</summary>
    public static void LoadInto(SyntheticScene scene, IVideoSettingsStore store)
    {
        scene.Atmosphere.Settings = AtmosphereSettings.Load(store.Get);
        scene.Atmosphere.Enabled = true;
    }

    /// <summary>Whether the clouds and weather settings are offered (see <see cref="AtmosphereSettings.WeatherEnabled"/>).</summary>
    public bool WeatherAvailable => AtmosphereSettings.WeatherEnabled;

    public IReadOnlyList<AtmosphereChoice<CloudQuality>> CloudQualities { get; } =
    [
        new(CloudQuality.Off, L.Tr("Off")),
        new(CloudQuality.Low, L.Tr("Low (integrated graphics)")),
        new(CloudQuality.High, L.Tr("High")),
    ];

    public IReadOnlyList<AtmosphereChoice<WeatherMode>> WeatherModes { get; } =
    [
        new(WeatherMode.Off, L.Tr("Off (clear sky)")),
        new(WeatherMode.Manual, L.Tr("Manual")),
        new(WeatherMode.Live, L.Tr("Live (Open-Meteo)")),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ManualTime))]
    private bool _realTime;

    public bool ManualTime => !RealTime;

    /// <summary>Manual date (at the vehicle's time zone).</summary>
    [ObservableProperty]
    private DateTimeOffset? _manualDate;

    /// <summary>Manual time of day, minutes after midnight at the vehicle's time zone.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TimeOfDayText))]
    private double _timeOfDay;

    public string TimeOfDayText => $"{(int)(TimeOfDay / 60):00}:{(int)(TimeOfDay % 60):00} {SceneClock.OffsetText(_offset)}";

    [ObservableProperty]
    private bool _nightLighting;

    [ObservableProperty]
    private bool _stars;

    [ObservableProperty]
    private AtmosphereChoice<CloudQuality> _clouds = null!;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsManualWeather), nameof(IsLiveWeather))]
    private AtmosphereChoice<WeatherMode> _weather = null!;

    public bool IsManualWeather => Weather.Value == WeatherMode.Manual;

    public bool IsLiveWeather => Weather.Value == WeatherMode.Live;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CloudCoverText))]
    private double _cloudCover;

    public string CloudCoverText => $"{CloudCover:0}%";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CloudBaseText))]
    private double _cloudBase;

    public string CloudBaseText => $"{CloudBase:0} m";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibilityText))]
    private double _visibilityKm;

    public string VisibilityText => VisibilityKm >= 99.5 ? "unlimited" : VisibilityKm < 10 ? $"{VisibilityKm:0.0} km" : $"{VisibilityKm:0} km";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PrecipitationText))]
    private double _precipitation;

    public string PrecipitationText => Precipitation <= 0 ? "none" : $"{Precipitation:0}%";

    [ObservableProperty]
    private bool _snow;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindText))]
    private double _windSpeed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindText))]
    private double _windFrom;

    public string WindText => $"{WindFrom:000}° {WindSpeed:0} m/s";

    [ObservableProperty]
    private bool _readout;

    /// <summary>What the 3D view shows now (time, source, sun, weather), refreshed by <see cref="Tick"/>.</summary>
    [ObservableProperty]
    private string _nowText = "";

    public void Tick()
    {
        var text = _atmosphere.Readout();
        NowText = text.Length == 0 ? L.Tr("Open a 3D view to see its time and weather here.") : L.Tr("Now") + ": " + text;
    }

    /// <summary>The settings the controls describe.</summary>
    public AtmosphereSettings Current()
    {
        var date = (ManualDate ?? DateTimeOffset.UtcNow + _offset).Date;
        var local = date.AddMinutes(Math.Clamp(TimeOfDay, 0, 1439));
        return new AtmosphereSettings
        {
            RealTime = RealTime,
            ManualTimeUtc = DateTime.SpecifyKind(local - _offset, DateTimeKind.Utc),
            ManualTimeSet = _timeSet,
            NightLighting = NightLighting,
            Stars = Stars,
            CloudQuality = Clouds.Value,
            Weather = Weather.Value,
            CloudCover = CloudCover,
            CloudBase = CloudBase,
            VisibilityKm = VisibilityKm,
            Precipitation = Precipitation,
            Snow = Snow,
            WindSpeed = WindSpeed,
            WindFrom = WindFrom,
            Readout = Readout,
        };
    }

    private void Show(AtmosphereSettings s)
    {
        _loading = true;
        try
        {
            RealTime = s.RealTime;
            _timeSet = s.ManualTimeSet;
            // no time chosen yet: the view is in daylight, shown here as midday today
            var local = s.ManualTimeSet ? s.ManualTimeUtc + _offset : (DateTime.UtcNow + _offset).Date.AddHours(12);
            ManualDate = new DateTimeOffset(local.Date, TimeSpan.Zero);
            TimeOfDay = Math.Round(local.TimeOfDay.TotalMinutes);
            NightLighting = s.NightLighting;
            Stars = s.Stars;
            Clouds = CloudQualities.First(c => c.Value == s.CloudQuality);
            Weather = WeatherModes.First(c => c.Value == s.Weather);
            CloudCover = s.CloudCover;
            CloudBase = s.CloudBase;
            VisibilityKm = s.VisibilityKm;
            Precipitation = s.Precipitation;
            Snow = s.Snow;
            WindSpeed = s.WindSpeed;
            WindFrom = s.WindFrom;
            Readout = s.Readout;
        }
        finally
        {
            _loading = false;
        }

        Apply();
    }

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (!_loading && e.PropertyName is nameof(TimeOfDay) or nameof(ManualDate))
            _timeSet = true;
        if (!_loading && e.PropertyName is not (nameof(NowText) or nameof(ManualTime) or nameof(IsManualWeather) or nameof(IsLiveWeather))
            && !e.PropertyName!.EndsWith("Text", StringComparison.Ordinal))
            Apply();
    }

    private bool _timeSet;

    private void Apply() => Save(Current());

    private void Save(AtmosphereSettings s)
    {
        _atmosphere.Settings = s;
        s.Save(_store.Set);
        _store.Save();
    }

    /// <summary>Takes the time the view shows now as the manual time.</summary>
    [RelayCommand]
    private void UseNow()
    {
        var utc = _atmosphere.Latest.Source == SceneTimeSource.Fixed ? DateTime.UtcNow : _atmosphere.Latest.Utc;
        var local = utc + _offset;
        ManualDate = new DateTimeOffset(local.Date, TimeSpan.Zero);
        TimeOfDay = Math.Round(local.TimeOfDay.TotalMinutes);
    }

    public void Reset() => Show(new AtmosphereSettings());

    public void Revert() => Show(_original);
}
