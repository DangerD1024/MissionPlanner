using Avalonia.Data.Converters;
using MissionPlanner.App.Core.Links;

namespace MissionPlanner.App.Controls.Links;

/// <summary>Port list text: the open list shows what the OS calls each device, the closed box only the port.</summary>
public static class PortConverters
{
    /// <summary>"COM49 — ArduPilot MAVLink"; the bare name when the OS gives no description.</summary>
    public static readonly IValueConverter Label =
        new FuncValueConverter<string?, string>(SerialPortDescriptions.Label);

    /// <summary>The device description alone (tooltip), or null.</summary>
    public static readonly IValueConverter Description =
        new FuncValueConverter<string?, string?>(SerialPortDescriptions.Describe);
}
