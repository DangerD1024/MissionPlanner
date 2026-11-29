using MissionPlanner.App.Core.Speech;
using MissionPlanner.App.Core.ViewModels.FlightData;
using MissionPlanner.Utilities;

namespace MissionPlanner.App.Tests.Speech;

/// <summary>The first start asks how voice prompts speak.</summary>
[TestClass]
[DoNotParallelize]
public class VoiceSetupTests
{
    private static readonly string[] Keys = [VoiceSetupViewModel.AskedKey, SpeechOptions.EnableKey, .. SpeechVoiceSettings.Keys];
    private readonly Dictionary<string, string?> _saved = new();

    [TestInitialize]
    public void Init()
    {
        foreach (var k in Keys)
        {
            _saved[k] = Settings.Instance[k];
            Settings.Instance.Remove(k);
        }
    }

    [TestCleanup]
    public void Cleanup()
    {
        foreach (var (k, v) in _saved)
        {
            if (v == null)
                Settings.Instance.Remove(k);
            else
                Settings.Instance[k] = v;
        }

        AppSpeech.ApplySettings();
    }

    private static VoiceSetupViewModel Create(List<VoiceInfo> downloads) =>
        new(null, new VoiceStore(SpeechTestSupport.NewFolder("voices")), v =>
        {
            downloads.Add(v);
            return Task.CompletedTask;
        });

    [TestMethod]
    public void AskedOnlyOnAFirstStart()
    {
        Assert.IsTrue(VoiceSetupViewModel.ShouldAsk);
        Settings.Instance[SpeechOptions.EnableKey] = "False";
        Assert.IsFalse(VoiceSetupViewModel.ShouldAsk, "voice prompts were set up before (also by Mission Planner)");
        Settings.Instance.Remove(SpeechOptions.EnableKey);
        Settings.Instance[VoiceSetupViewModel.AskedKey] = "true";
        Assert.IsFalse(VoiceSetupViewModel.ShouldAsk);
    }

    [TestMethod]
    public void KokoroSwitchesVoicePromptsOnAndDownloadsTheVoice()
    {
        var downloads = new List<VoiceInfo>();
        var vm = Create(downloads);
        var closed = (bool?)null;
        vm.CloseRequested += (_, r) => closed = r;
        StringAssert.Contains(vm.NeuralText, "Kokoro");

        vm.UseNeuralCommand.Execute(null);

        Assert.IsTrue(SpeechOptions.Enabled);
        var s = SpeechVoiceSettings.Load();
        Assert.AreEqual(SpeechEngineKind.Neural, s.Engine);
        Assert.AreEqual(VoiceCatalog.Recommended.Id, s.VoiceId);
        CollectionAssert.AreEqual(new[] { VoiceCatalog.Recommended }, downloads);
        Assert.IsTrue(closed);
        Assert.IsFalse(VoiceSetupViewModel.ShouldAsk);
    }

    [TestMethod]
    public void SystemVoiceNeedsNoDownload()
    {
        var downloads = new List<VoiceInfo>();
        Create(downloads).UseSystemCommand.Execute(null);
        Assert.IsTrue(SpeechOptions.Enabled);
        Assert.AreEqual(SpeechEngineKind.System, SpeechVoiceSettings.Load().Engine);
        Assert.AreEqual(0, downloads.Count);
    }

    [TestMethod]
    public void OffOrClosingLeavesThemOffAndIsNotAskedAgain()
    {
        var downloads = new List<VoiceInfo>();
        Create(downloads).LeaveOffCommand.Execute(null);
        Assert.IsFalse(SpeechOptions.Enabled);
        Assert.IsFalse(VoiceSetupViewModel.ShouldAsk);

        Init();
        var closedWithoutAnswer = Create(downloads);
        closedWithoutAnswer.OnHidden();
        Assert.IsFalse(SpeechOptions.Enabled);
        Assert.IsFalse(VoiceSetupViewModel.ShouldAsk);
        Assert.AreEqual(0, downloads.Count);
    }
}
