using CommunityToolkit.Mvvm.Input;
using MissionPlanner.App.Core.Services;
using MissionPlanner.App.Core.Speech;
using MissionPlanner.Utilities;

namespace MissionPlanner.App.Core.ViewModels.FlightData;

/// <summary>
/// Asked once, on the first start: how voice prompts speak — the downloaded neural voice (Kokoro, recommended),
/// the computer's own voice, or not at all. Not asked when voice prompts were already set up (also in
/// Mission Planner, whose settings file this app shares). Everything can be changed later in SETTINGS.
/// </summary>
public sealed partial class VoiceSetupViewModel : PageViewModel, IDialogPage
{
    /// <summary>Set once the question was answered (or closed).</summary>
    public const string AskedKey = "next_voice_setup_asked";

    private readonly AppServices? _services;
    private readonly VoiceStore _store;
    private readonly Func<VoiceInfo, Task> _download;

    public VoiceSetupViewModel(AppServices? services, VoiceStore? store = null, Func<VoiceInfo, Task>? download = null)
        : base("Voice prompts")
    {
        _services = services;
        _store = store ?? AppSpeech.Engine.Voices ?? new VoiceStore(VoiceStore.DefaultRoot);
        _download = download ?? DownloadAsync;
    }

    public event EventHandler<bool>? CloseRequested;

    /// <summary>The first start: never asked, and voice prompts never switched on or off.</summary>
    public static bool ShouldAsk =>
        string.IsNullOrEmpty(Settings.Instance[AskedKey]) && string.IsNullOrEmpty(Settings.Instance[SpeechOptions.EnableKey]);

    public static VoiceInfo Voice => VoiceCatalog.Recommended;

    public string NeuralText => L.Format("Download {0} ({1}): a natural voice that works offline. Until it is downloaded the computer's voice speaks.",
        Voice.Name, VoiceStore.FormatSize(Voice.TotalDownloadBytes(_store.SharedLexiconInstalled)));

    [RelayCommand]
    private void UseNeural()
    {
        Save(true, SpeechEngineKind.Neural, Voice.Id);
        if (!_store.IsInstalled(Voice))
            _ = _download(Voice);
        CloseRequested?.Invoke(this, true);
    }

    [RelayCommand]
    private void UseSystem()
    {
        Save(true, SpeechEngineKind.System, null);
        CloseRequested?.Invoke(this, true);
    }

    [RelayCommand]
    private void LeaveOff()
    {
        Save(false, null, null);
        CloseRequested?.Invoke(this, false);
    }

    /// <summary>The window was closed without an answer: voice prompts stay off, and it isn't asked again.</summary>
    public override void OnHidden()
    {
        if (string.IsNullOrEmpty(Settings.Instance[AskedKey]))
            Save(false, null, null);
    }

    private void Save(bool enabled, SpeechEngineKind? engine, string? voiceId)
    {
        var s = Settings.Instance;
        s[SpeechOptions.EnableKey] = enabled.ToString();
        if (engine is { } kind)
        {
            var voice = SpeechVoiceSettings.Load() with { Engine = kind };
            if (voiceId != null)
                voice = voice with { VoiceId = voiceId };
            voice.Save();
        }

        s[AskedKey] = "true";
        s.Save();
        if (_services != null)
            AppSpeech.ApplySettings(_services);
        else
            AppSpeech.ApplySettings();
        AppSpeech.ApplyVoiceSettings();
    }

    private async Task DownloadAsync(VoiceInfo voice)
    {
        if (await _store.InstallAsync(voice).ConfigureAwait(false))
            AppSpeech.Engine.Neural?.Reset();
    }
}
