using MissionPlanner.App.Core.Synthetic;
using MissionPlanner.App.Core.ViewModels.Video;

namespace MissionPlanner.App.Tests.Video;

/// <summary>3D view settings › 3D data: the three choices, the Cesium token, applied and saved, Cancel restores.</summary>
[TestClass]
public sealed class ThreeDDataSettingsTests
{
    private static HudVideoViewModel Create(out MemoryVideoStore store)
    {
        store = new MemoryVideoStore();
        return new HudVideoViewModel(new VideoTestUi().CreateServices(), store, new FakeVideoStream());
    }

    [TestMethod]
    public void DefaultIsTerrainOnlyAndTheChoiceAppliesAtOnce()
    {
        var vm = Create(out var store);
        var scene = SyntheticScene.For(vm.Services);
        Assert.AreEqual(ThreeDDataSource.TerrainOnly, vm.ThreeDData.Source);
        Assert.AreEqual(ThreeDDataSource.TerrainOnly, scene.Data.Source);

        var dialog = new FpvCameraViewModel(vm);
        Assert.AreEqual(3, dialog.DataChoices.Count);
        dialog.SelectedData = dialog.DataChoices.Single(c => c.Source == ThreeDDataSource.TerrainOsmBuildings);
        Assert.AreEqual("TerrainOsmBuildings", store.Get(ThreeDDataConfig.SourceKey));
        Assert.IsTrue(scene.WantsOsmBuildings, "the OSM buildings pass is told");

        dialog.SelectedData = dialog.DataChoices.Single(c => c.Source == ThreeDDataSource.Cesium);
        Assert.IsTrue(dialog.IsCesium);
        dialog.CesiumOsm = true;
        Assert.AreEqual(CesiumBuildings.OsmBuildings, scene.Data.Buildings);
    }

    [TestMethod]
    public void TokenIsSavedOnCloseAndCancelRestores()
    {
        var vm = Create(out var store);
        var dialog = new FpvCameraViewModel(vm);
        dialog.SelectedData = dialog.DataChoices.Single(c => c.Source == ThreeDDataSource.Cesium);
        dialog.CesiumToken = "  my-own-ion-token-123  ";
        Assert.IsNull(store.Get(ThreeDDataConfig.TokenKey), "typing alone does not switch the view over");
        dialog.CloseCommand.Execute(null);
        Assert.AreEqual("my-own-ion-token-123", store.Get(ThreeDDataConfig.TokenKey));
        Assert.AreEqual("my-own-ion-token-123", SyntheticScene.For(vm.Services).Data.CesiumToken);
        Assert.IsTrue(SyntheticScene.For(vm.Services).Data.UsesCesium);

        var again = new FpvCameraViewModel(vm);
        Assert.AreEqual("my-own-ion-token-123", again.CesiumToken);
        again.SelectedData = again.DataChoices.Single(c => c.Source == ThreeDDataSource.TerrainOnly);
        again.CesiumToken = "";
        again.CancelCommand.Execute(null);
        Assert.AreEqual(ThreeDDataSource.Cesium, vm.ThreeDData.Source);
        Assert.AreEqual("my-own-ion-token-123", vm.ThreeDData.CesiumToken);
    }
}
