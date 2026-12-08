using MissionPlanner.App.Core.Synthetic;
using MissionPlanner.App.Core.ViewModels.Video;

namespace MissionPlanner.App.Tests.Video;

/// <summary>3D view settings › 3D data › Cesium: the token and buildings, applied with the one 3D data choice; Cancel restores.</summary>
[TestClass]
public sealed class ThreeDDataSettingsTests
{
    private static HudVideoViewModel Create(out MemoryVideoStore store)
    {
        store = new MemoryVideoStore();
        return new HudVideoViewModel(new VideoTestUi().CreateServices(), store, new FakeVideoStream());
    }

    [TestMethod]
    public void TheOneChoiceDrivesBothTheBuildingsPassAndCesium()
    {
        var vm = Create(out var store);
        var scene = SyntheticScene.For(vm.Services);
        Assert.AreEqual(ThreeDDataSource.TerrainOnly, scene.Data.Source);

        var dialog = new FpvCameraViewModel(vm);
        Assert.AreEqual(3, dialog.DataSources.Count);
        dialog.SelectedDataSource = dialog.DataSources.Single(c => c.Value == ThreeDDataSource.OsmBuildings);
        Assert.AreEqual(ThreeDDataSource.OsmBuildings, scene.Data.Source);
        Assert.IsTrue(scene.Buildings!.Enabled);
        Assert.IsFalse(dialog.IsCesium);
        Assert.IsTrue(dialog.ShowBuildings);

        dialog.SelectedDataSource = dialog.DataSources.Single(c => c.Value == ThreeDDataSource.Cesium);
        Assert.IsTrue(dialog.IsCesium);
        Assert.IsFalse(dialog.ShowBuildings);
        Assert.IsFalse(scene.Buildings.Enabled, "Cesium brings its own buildings");
        Assert.AreEqual(ThreeDDataSource.Cesium, scene.Data.Source);
        Assert.AreEqual("Cesium", store.Get(HudVideoViewModel.DataSourceKey));
        dialog.CesiumOsm = true;
        Assert.AreEqual(CesiumBuildings.OsmBuildings, scene.Data.Buildings);
    }

    [TestMethod]
    public void TokenIsSavedOnCloseAndCancelRestores()
    {
        var vm = Create(out var store);
        var dialog = new FpvCameraViewModel(vm);
        dialog.SelectedDataSource = dialog.DataSources.Single(c => c.Value == ThreeDDataSource.Cesium);
        dialog.CesiumToken = "  my-own-ion-token-123  ";
        Assert.IsNull(store.Get(ThreeDDataConfig.TokenKey), "typing alone does not switch the view over");
        dialog.CloseCommand.Execute(null);
        Assert.AreEqual("my-own-ion-token-123", store.Get(ThreeDDataConfig.TokenKey));
        Assert.IsTrue(SyntheticScene.For(vm.Services).Data.UsesCesium);

        var again = new FpvCameraViewModel(vm);
        Assert.AreEqual("my-own-ion-token-123", again.CesiumToken);
        again.SelectedDataSource = again.DataSources.Single(c => c.Value == ThreeDDataSource.TerrainOnly);
        again.CesiumToken = "";
        again.CancelCommand.Execute(null);
        Assert.AreEqual(ThreeDDataSource.Cesium, vm.DataSource);
        Assert.AreEqual("my-own-ion-token-123", vm.ThreeDData.CesiumToken);
        Assert.AreEqual(ThreeDDataSource.Cesium, SyntheticScene.For(vm.Services).Data.Source);
    }

    [TestMethod]
    public void TheEarlyCesiumKeyIsMovedToTheOneChoice()
    {
        var store = new MemoryVideoStore();
        store.Set(ThreeDDataConfig.LegacySourceKey, "TerrainOsmBuildings");
        var vm = new HudVideoViewModel(new VideoTestUi().CreateServices(), store, new FakeVideoStream());
        Assert.AreEqual(ThreeDDataSource.OsmBuildings, vm.DataSource);
        Assert.AreEqual("OsmBuildings", store.Get(HudVideoViewModel.DataSourceKey));
        Assert.IsNull(store.Get(ThreeDDataConfig.LegacySourceKey));
    }
}
