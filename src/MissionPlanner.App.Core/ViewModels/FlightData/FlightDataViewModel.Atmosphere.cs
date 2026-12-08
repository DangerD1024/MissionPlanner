using MissionPlanner.App.Core.Synthetic;
using MissionPlanner.App.Core.ViewModels.Video;

namespace MissionPlanner.App.Core.ViewModels.FlightData;

/// <summary>The 3D view's clock: the vehicle's GPS time or the time in the log being played.</summary>
public sealed partial class FlightDataViewModel
{
    /// <summary>Loads the time / sky / weather settings and switches the scene's atmosphere on.</summary>
    private void InitAtmosphere() => AtmosphereSettingsViewModel.LoadInto(Scene, new AppVideoSettingsStore());

    /// <summary>Hands the time readings to the scene's clock (20 Hz, while a 3D view is open).</summary>
    private void FeedAtmosphere(Session.VehicleSession s, CurrentState cs)
    {
        var clock = Scene.Atmosphere.Clock;
        var engine = Tlogs.Engine;
        if (engine.IsLoaded && engine.CurrentTime != DateTime.MinValue)
            clock.NoteLogTime(engine.CurrentTime.ToUniversalTime(), engine.State == TlogPlaybackState.Playing);
        else
            clock.NoteLogTime(null, false);

        if (s.IsConnected)
            clock.NoteVehicleTime(DateTime.SpecifyKind(cs.gpstime, DateTimeKind.Utc));
    }
}
