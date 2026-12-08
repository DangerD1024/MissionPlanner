using MissionPlanner.App.Core.Session;
using MissionPlanner.App.Core.Synthetic;
using MissionPlanner.ArduPilot;

namespace MissionPlanner.App.Core.ViewModels.Logs;

/// <summary>
/// Reads the flight of an opened log for the 3D view. DataFlash: position from POS (the EKF's, above
/// sea level) or else GPS with a 3D fix, attitude from ATT, mission from CMD, home from ORGN. Telemetry
/// logs: GLOBAL_POSITION_INT (or GPS_RAW_INT with a fix), ATTITUDE, MISSION_ITEM(_INT), HOME_POSITION.
/// Modes come from the log's mode events (MODE / HEARTBEAT). Positions near 0,0 without a GPS fix are
/// not places (<see cref="VehicleLocation"/>). Blocks: call off the UI thread.
/// </summary>
public static class FlightTrackExtractor
{
    public static FlightTrack Extract(LogSource source, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var modes = source.Events.Where(e => e.Kind == LogEventKind.Mode).Select(e => (e.Time, e.Text)).ToList();
        return source is TlogReader ? FromTlog(source, modes, cancel) : FromDataFlash(source, modes, cancel);
    }

    // ---- DataFlash -------------------------------------------------------------------------------

    private static FlightTrack FromDataFlash(LogSource source, List<(double, string)> modes, CancellationToken cancel)
    {
        var home = DataFlashHome(source);
        var gpsFix = DataFlashHasFix(source);
        var reference = FlightAltitudeReference.Amsl;

        var positions = new List<FlightPosition>();
        if (source.GetTable("POS", null) is { Count: > 0 } pos && pos.Columns.TryGetValue("Lat", out var lat) &&
            pos.Columns.TryGetValue("Lng", out var lng))
        {
            pos.Columns.TryGetValue("Alt", out var alt);
            pos.Columns.TryGetValue("RelHomeAlt", out var rel);
            var useRelative = !HasValues(alt) && HasValues(rel);
            for (var i = 0; i < pos.Count; i++)
            {
                if (!VehicleLocation.IsKnown(lat[i], lng[i], gpsFix) || Math.Abs(lat[i]) > 90 || Math.Abs(lng[i]) > 180)
                    continue;
                var a = useRelative ? rel![i] : alt?[i] ?? double.NaN;
                if (!double.IsFinite(a))
                    continue;
                positions.Add(new FlightPosition(pos.Times[i], lat[i], lng[i], a));
            }

            if (useRelative)
                reference = FlightAltitudeReference.RelativeToHome;
        }

        cancel.ThrowIfCancellationRequested();
        if (positions.Count < 2 && source.FindType("GPS") is { } gpsType)
        {
            positions.Clear();
            reference = FlightAltitudeReference.Amsl;
            var instance = gpsType.Instances.Count > 0 ? gpsType.Instances[0] : null;
            if (source.GetTable("GPS", instance) is { Count: > 0 } gps && gps.Columns.TryGetValue("Lat", out var glat) &&
                gps.Columns.TryGetValue("Lng", out var glng))
            {
                gps.Columns.TryGetValue("Alt", out var galt);
                gps.Columns.TryGetValue("Status", out var status);
                for (var i = 0; i < gps.Count; i++)
                {
                    var fix = status == null || status[i] >= 3;
                    if (!fix || !VehicleLocation.IsKnown(glat[i], glng[i], true) || Math.Abs(glat[i]) > 90 || Math.Abs(glng[i]) > 180)
                        continue;
                    var a = galt?[i] ?? double.NaN;
                    if (!double.IsFinite(a))
                        continue;
                    positions.Add(new FlightPosition(gps.Times[i], glat[i], glng[i], a));
                }
            }
        }

        cancel.ThrowIfCancellationRequested();
        var attitudes = new List<FlightAttitude>();
        if (source.GetTable("ATT", null) is { Count: > 0 } att && att.Columns.TryGetValue("Roll", out var roll) &&
            att.Columns.TryGetValue("Pitch", out var pitch))
        {
            att.Columns.TryGetValue("Yaw", out var yaw);
            for (var i = 0; i < att.Count; i++)
            {
                if (!double.IsFinite(roll[i]) || !double.IsFinite(pitch[i]))
                    continue;
                attitudes.Add(new FlightAttitude(att.Times[i], roll[i], pitch[i], yaw != null && double.IsFinite(yaw[i]) ? PoseTracker.Norm360(yaw[i]) : double.NaN));
            }
        }

        cancel.ThrowIfCancellationRequested();
        var mission = DataFlashMission(source, out var missionHome);
        home ??= missionHome;
        positions = ToAmsl(positions, ref reference, home);

        var shape = source is LogSeriesExtractor df ? ShapeOf(df.Firmware) : VehicleShape.Multirotor;
        return new FlightTrack(positions, attitudes, modes, mission, shape, reference, home);
    }

    private static bool HasValues(double[]? column) => column != null && column.Any(v => double.IsFinite(v) && v != 0);

    /// <summary>A GPS fix anywhere in the log (POS near 0,0 counts as a place only with one).</summary>
    private static bool DataFlashHasFix(LogSource source)
    {
        if (source.FindType("GPS") is not { } type)
            return false;
        var instance = type.Instances.Count > 0 ? type.Instances[0] : null;
        return source.GetTable("GPS", instance) is { } gps && gps.Columns.TryGetValue("Status", out var status) && status.Any(s => s >= 3);
    }

    /// <summary>Home from the last ORGN of type 1 (AHRS home).</summary>
    private static (double Lat, double Lng, double Alt)? DataFlashHome(LogSource source)
    {
        if (source.GetTable("ORGN", null) is not { Count: > 0 } orgn || !orgn.Columns.TryGetValue("Lat", out var lat) ||
            !orgn.Columns.TryGetValue("Lng", out var lng) || !orgn.Columns.TryGetValue("Alt", out var alt))
            return null;
        orgn.Columns.TryGetValue("Type", out var type);
        for (var i = orgn.Count - 1; i >= 0; i--)
        {
            if (type != null && type[i] != 1)
                continue;
            if (VehicleLocation.IsKnown(lat[i], lng[i], true) && double.IsFinite(alt[i]))
                return (lat[i], lng[i], alt[i]);
        }

        return null;
    }

    /// <summary>
    /// The mission from CMD records: each item is logged when the mission is written and when it runs;
    /// the newest record of each number wins, and the newest count (CTot) bounds the list.
    /// </summary>
    private static List<FlightMissionItem> DataFlashMission(LogSource source, out (double Lat, double Lng, double Alt)? home)
    {
        home = null;
        if (source.GetTable("CMD", null) is not { Count: > 0 } cmd || !cmd.Columns.TryGetValue("CNum", out var num) ||
            !cmd.Columns.TryGetValue("CId", out var id) || !cmd.Columns.TryGetValue("Lat", out var lat) ||
            !cmd.Columns.TryGetValue("Lng", out var lng))
            return [];
        cmd.Columns.TryGetValue("Alt", out var alt);
        cmd.Columns.TryGetValue("Frame", out var frame);
        cmd.Columns.TryGetValue("CTot", out var total);

        var latest = new Dictionary<int, int>();
        var count = int.MaxValue;
        for (var i = 0; i < cmd.Count; i++)
        {
            if (!double.IsFinite(num[i]))
                continue;
            latest[(int)num[i]] = i;
            if (total != null && double.IsFinite(total[i]) && total[i] > 0)
                count = (int)total[i];
        }

        var items = new List<FlightMissionItem>();
        foreach (var (seq, i) in latest.OrderBy(kv => kv.Key))
        {
            if (seq >= count)
                continue;
            var a = alt?[i] ?? 0;
            // home (item 0) is above sea level; the rest relative unless the log says (old logs have no Frame)
            var f = seq == 0 ? MissionAltitudeFrame.Absolute : frame != null && double.IsFinite(frame[i]) ? FrameOf((int)frame[i]) : MissionAltitudeFrame.Relative;
            var item = new FlightMissionItem(seq, (int)id[i], lat[i], lng[i], double.IsFinite(a) ? a : 0, f);
            if (seq == 0)
            {
                if (VehicleLocation.IsKnown(item.Lat, item.Lng, true))
                    home = (item.Lat, item.Lng, item.Alt);
                continue;
            }

            if (VehicleLocation.IsKnown(item.Lat, item.Lng, true))
                items.Add(item);
        }

        return items;
    }

    // ---- telemetry log ---------------------------------------------------------------------------

    private static FlightTrack FromTlog(LogSource source, List<(double, string)> modes, CancellationToken cancel)
    {
        var (vehicle, shape) = TlogVehicle(source);
        var home = TlogHome(source, vehicle);
        var reference = FlightAltitudeReference.Amsl;

        // a GPS fix anywhere in the log, for positions near 0,0
        var gpsRaw = source.GetTable("GPS_RAW_INT", InstanceOf(source, "GPS_RAW_INT", vehicle));
        var gpsFix = gpsRaw != null && gpsRaw.Columns.TryGetValue("fix_type", out var fixes) && fixes.Any(f => f >= 2);

        var positions = new List<FlightPosition>();
        if (source.GetTable("GLOBAL_POSITION_INT", InstanceOf(source, "GLOBAL_POSITION_INT", vehicle)) is { Count: > 0 } gp &&
            gp.Columns.TryGetValue("lat", out var lat) && gp.Columns.TryGetValue("lon", out var lon))
        {
            gp.Columns.TryGetValue("alt", out var alt);
            gp.Columns.TryGetValue("relative_alt", out var rel);
            var useRelative = !HasValues(alt) && HasValues(rel);
            for (var i = 0; i < gp.Count; i++)
            {
                double la = lat[i] / 1e7, lo = lon[i] / 1e7;
                if (!VehicleLocation.IsKnown(la, lo, gpsFix) || Math.Abs(la) > 90 || Math.Abs(lo) > 180)
                    continue;
                var a = (useRelative ? rel![i] : alt?[i] ?? double.NaN) / 1000;
                if (!double.IsFinite(a))
                    continue;
                positions.Add(new FlightPosition(gp.Times[i], la, lo, a));
            }

            if (useRelative)
                reference = FlightAltitudeReference.RelativeToHome;
        }

        cancel.ThrowIfCancellationRequested();
        if (positions.Count < 2 && gpsRaw is { Count: > 0 } &&
            gpsRaw.Columns.TryGetValue("lat", out var rlat) && gpsRaw.Columns.TryGetValue("lon", out var rlon))
        {
            positions.Clear();
            reference = FlightAltitudeReference.Amsl;
            gpsRaw.Columns.TryGetValue("alt", out var ralt);
            gpsRaw.Columns.TryGetValue("fix_type", out var fix);
            for (var i = 0; i < gpsRaw.Count; i++)
            {
                double la = rlat[i] / 1e7, lo = rlon[i] / 1e7;
                if ((fix != null && fix[i] < 3) || !VehicleLocation.IsKnown(la, lo, true))
                    continue;
                var a = (ralt?[i] ?? double.NaN) / 1000;
                if (double.IsFinite(a))
                    positions.Add(new FlightPosition(gpsRaw.Times[i], la, lo, a));
            }
        }

        cancel.ThrowIfCancellationRequested();
        var attitudes = new List<FlightAttitude>();
        if (source.GetTable("ATTITUDE", InstanceOf(source, "ATTITUDE", vehicle)) is { Count: > 0 } att &&
            att.Columns.TryGetValue("roll", out var roll) && att.Columns.TryGetValue("pitch", out var pitch))
        {
            att.Columns.TryGetValue("yaw", out var yaw);
            const double deg = 180 / Math.PI;
            for (var i = 0; i < att.Count; i++)
            {
                if (!double.IsFinite(roll[i]) || !double.IsFinite(pitch[i]))
                    continue;
                attitudes.Add(new FlightAttitude(att.Times[i], roll[i] * deg, pitch[i] * deg,
                    yaw != null && double.IsFinite(yaw[i]) ? PoseTracker.Norm360(yaw[i] * deg) : double.NaN));
            }
        }

        cancel.ThrowIfCancellationRequested();
        var mission = TlogMission(source, out var missionHome);
        home ??= missionHome;
        positions = ToAmsl(positions, ref reference, home);
        return new FlightTrack(positions, attitudes, modes, mission, shape, reference, home);
    }

    /// <summary>The vehicle's "sysid:compid" (the first autopilot heartbeat) and its shape.</summary>
    private static (string? Instance, VehicleShape Shape) TlogVehicle(LogSource source)
    {
        if (source.FindType("HEARTBEAT") is not { } type)
            return (null, VehicleShape.Multirotor);
        var instances = type.Instances.Count > 0 ? type.Instances.Cast<string?>().ToList() : [null];
        foreach (var instance in instances)
        {
            if (source.GetTable("HEARTBEAT", instance) is not { Count: > 0 } hb || !hb.Columns.TryGetValue("type", out var t) ||
                !hb.Columns.TryGetValue("autopilot", out var ap))
                continue;
            if (ap[0] == (double)MAVLink.MAV_AUTOPILOT.INVALID || t[0] == (double)MAVLink.MAV_TYPE.GCS)
                continue;
            var shape = (MAVLink.MAV_TYPE)(int)t[0] switch
            {
                MAVLink.MAV_TYPE.FIXED_WING or MAVLink.MAV_TYPE.FLAPPING_WING or MAVLink.MAV_TYPE.VTOL_TAILSITTER_DUOROTOR
                    or MAVLink.MAV_TYPE.VTOL_TAILSITTER_QUADROTOR or MAVLink.MAV_TYPE.VTOL_TILTROTOR => VehicleShape.Plane,
                MAVLink.MAV_TYPE.GROUND_ROVER or MAVLink.MAV_TYPE.SURFACE_BOAT => VehicleShape.Rover,
                _ => VehicleShape.Multirotor,
            };
            return (instance, shape);
        }

        return (null, VehicleShape.Multirotor);
    }

    /// <summary>The vehicle's instance of a type when the type has several senders, else null (the only one).</summary>
    private static string? InstanceOf(LogSource source, string type, string? vehicle)
    {
        if (source.FindType(type) is not { Instances.Count: > 0 } t)
            return null;
        return vehicle != null && t.Instances.Contains(vehicle) ? vehicle : t.Instances[0];
    }

    private static (double Lat, double Lng, double Alt)? TlogHome(LogSource source, string? vehicle)
    {
        if (source.GetTable("HOME_POSITION", InstanceOf(source, "HOME_POSITION", vehicle)) is not { Count: > 0 } h ||
            !h.Columns.TryGetValue("latitude", out var lat) || !h.Columns.TryGetValue("longitude", out var lng) ||
            !h.Columns.TryGetValue("altitude", out var alt))
            return null;
        for (var i = h.Count - 1; i >= 0; i--)
        {
            if (VehicleLocation.IsKnown(lat[i] / 1e7, lng[i] / 1e7, true) && double.IsFinite(alt[i]))
                return (lat[i] / 1e7, lng[i] / 1e7, alt[i] / 1000);
        }

        return null;
    }

    /// <summary>
    /// The mission as last sent either way (download or upload, any sender): the newest MISSION_ITEM_INT
    /// or MISSION_ITEM of each number, bounded by the newest MISSION_COUNT.
    /// </summary>
    private static List<FlightMissionItem> TlogMission(LogSource source, out (double Lat, double Lng, double Alt)? home)
    {
        home = null;
        var latest = new Dictionary<int, (double Time, FlightMissionItem Item)>();
        foreach (var (name, scale) in new[] { ("MISSION_ITEM_INT", 1e7), ("MISSION_ITEM", 1.0) })
        {
            if (source.FindType(name) is not { } type)
                continue;
            var instances = type.Instances.Count > 0 ? type.Instances.Cast<string?>().ToList() : [null];
            foreach (var instance in instances)
            {
                if (source.GetTable(name, instance) is not { Count: > 0 } t || !t.Columns.TryGetValue("seq", out var seq) ||
                    !t.Columns.TryGetValue("command", out var command) || !t.Columns.TryGetValue("x", out var x) ||
                    !t.Columns.TryGetValue("y", out var y) || !t.Columns.TryGetValue("z", out var z))
                    continue;
                t.Columns.TryGetValue("frame", out var frame);
                t.Columns.TryGetValue("mission_type", out var missionType);
                for (var i = 0; i < t.Count; i++)
                {
                    if (!double.IsFinite(seq[i]) || (missionType != null && missionType[i] != 0))
                        continue;
                    var s = (int)seq[i];
                    if (latest.TryGetValue(s, out var have) && have.Time > t.Times[i])
                        continue;
                    var f = s == 0 ? MissionAltitudeFrame.Absolute : frame != null ? FrameOf((int)frame[i]) : MissionAltitudeFrame.Relative;
                    latest[s] = (t.Times[i], new FlightMissionItem(s, (int)command[i], x[i] / scale, y[i] / scale, z[i], f));
                }
            }
        }

        var count = int.MaxValue;
        if (source.FindType("MISSION_COUNT") is { } countType)
        {
            var newest = double.MinValue;
            var instances = countType.Instances.Count > 0 ? countType.Instances.Cast<string?>().ToList() : [null];
            foreach (var instance in instances)
            {
                if (source.GetTable("MISSION_COUNT", instance) is not { Count: > 0 } c || !c.Columns.TryGetValue("count", out var n))
                    continue;
                c.Columns.TryGetValue("mission_type", out var missionType);
                for (var i = 0; i < c.Count; i++)
                {
                    if ((missionType == null || missionType[i] == 0) && c.Times[i] >= newest && n[i] > 0)
                    {
                        newest = c.Times[i];
                        count = (int)n[i];
                    }
                }
            }
        }

        var items = new List<FlightMissionItem>();
        foreach (var (seq, (_, item)) in latest.OrderBy(kv => kv.Key))
        {
            if (seq >= count || !VehicleLocation.IsKnown(item.Lat, item.Lng, true))
                continue;
            if (seq == 0)
                home = (item.Lat, item.Lng, item.Alt);
            else
                items.Add(item);
        }

        return items;
    }

    // ---- shared ----------------------------------------------------------------------------------

    /// <summary>MAV_FRAME to what the altitude is measured from.</summary>
    internal static MissionAltitudeFrame FrameOf(int frame) => frame switch
    {
        0 or 5 => MissionAltitudeFrame.Absolute, // GLOBAL, GLOBAL_INT
        10 or 11 => MissionAltitudeFrame.Terrain, // GLOBAL_TERRAIN_ALT(_INT)
        _ => MissionAltitudeFrame.Relative, // GLOBAL_RELATIVE_ALT(_INT) and the rest
    };

    /// <summary>Heights above home become heights above sea level when home's altitude is known.</summary>
    private static List<FlightPosition> ToAmsl(List<FlightPosition> positions, ref FlightAltitudeReference reference,
        (double Lat, double Lng, double Alt)? home)
    {
        if (reference != FlightAltitudeReference.RelativeToHome || home is not { } h)
            return positions;
        reference = FlightAltitudeReference.Amsl;
        return positions.Select(p => p with { Alt = p.Alt + h.Alt }).ToList();
    }

    private static VehicleShape ShapeOf(Firmwares? firmware) => firmware switch
    {
        Firmwares.ArduPlane => VehicleShape.Plane,
        Firmwares.ArduRover => VehicleShape.Rover,
        _ => VehicleShape.Multirotor,
    };
}
