namespace MissionPlanner.App.Tests.Logs;

/// <summary>Small DataFlash and telemetry logs of a whole flight (position, attitude, modes, mission) for the 3D view tests.</summary>
internal static class FlightLogFiles
{
    public const double HomeLat = -35.3632, HomeLng = 149.1652, HomeAlt = 584;

    /// <summary>A straight climb north-east: lat/lng grow 1e-5° a second, 1 m/s up from 584 m.</summary>
    public static (double Lat, double Lng, double Alt) Line(double t) => (HomeLat + t * 1e-5, HomeLng + t * 1e-5, HomeAlt + t);

    /// <summary>Take-off, one and a half 150 m circles at 60 m, and a descent: a picture-friendly flight of 120 s.</summary>
    public static (double Lat, double Lng, double Alt) Circle(double t)
    {
        var a = t / 120 * 3 * Math.PI;
        var r = 150 * Math.Min(1, t / 15);
        var up = Math.Min(t / 15, 1) * Math.Min((120 - t) / 15, 1);
        var (dn, de) = (r * Math.Sin(a), r * (1 - Math.Cos(a)));
        return (HomeLat + dn / 111_320, HomeLng + de / (111_320 * Math.Cos(HomeLat * Math.PI / 180)), HomeAlt + 2 + 60 * Math.Max(0, up));
    }

    /// <summary>
    /// A plane flight: MSG "ArduPlane", POS at 10 Hz for <paramref name="seconds"/> s (or GPS only),
    /// ATT with yaw = (350 + 10 t) mod 360, modes MANUAL 0.5 s, LOITER 5 s, AUTO 12 s, LOITER 15 s, and a
    /// mission written twice (the second time item 1 is at 45 m), CTot 4: home, a relative and a terrain
    /// waypoint, and an RTL (no place).
    /// </summary>
    public static byte[] DataFlash(Func<double, (double Lat, double Lng, double Alt)> path, double seconds = 20,
        bool pos = true, bool relativeOnly = false, byte gpsStatus = 3)
    {
        var w = new LogTestFiles.BinWriter();
        w.Fmt(128, "FMT", "BBnNZ", "Type,Length,Name,Format,Columns");
        w.Fmt(129, "ATT", "Qfff", "TimeUS,Roll,Pitch,Yaw");
        w.Fmt(130, "POS", "QLLff", "TimeUS,Lat,Lng,Alt,RelHomeAlt");
        w.Fmt(131, "GPS", "QBLLf", "TimeUS,Status,Lat,Lng,Alt");
        w.Fmt(132, "MODE", "QMBB", "TimeUS,Mode,ModeNum,Rsn");
        w.Fmt(133, "MSG", "QZ", "TimeUS,Message");
        w.Fmt(134, "CMD", "QHHHffffLLfB", "TimeUS,CTot,CNum,CId,Prm1,Prm2,Prm3,Prm4,Lat,Lng,Alt,Frame");

        w.Msg(133, "QZ", 100_000UL, "ArduPlane V4.5.0 (test)");
        void Cmd(double t, int num, int id, double lat, double lng, double alt, int frame) =>
            w.Msg(134, "QHHHffffLLfB", (ulong)(t * 1e6), (ushort)4, (ushort)num, (ushort)id, 0f, 0f, 0f, 0f, lat, lng, (float)alt, (byte)frame);

        var (l1, g1, _) = path(seconds * 0.3);
        var (l2, g2, _) = path(seconds * 0.6);
        foreach (var (t, alt1) in new[] { (0.2, 30.0), (0.3, 45.0) })
        {
            Cmd(t, 0, 16, HomeLat, HomeLng, HomeAlt, 0);
            Cmd(t, 1, 16, l1, g1, alt1, 3);
            Cmd(t, 2, 16, l2, g2, 40, 10);
            Cmd(t, 3, 20, 0, 0, 0, 3);
        }

        var modes = new (double T, byte Num)[] { (0.5, 0), (5, 12), (12, 10), (15, 12) };
        var m = 0;
        for (var i = 0; i <= seconds * 10; i++)
        {
            var t = i * 0.1;
            var us = (ulong)Math.Round(t * 1e6);
            while (m < modes.Length && modes[m].T <= t + 1e-9)
            {
                w.Msg(132, "QMBB", (ulong)Math.Round(modes[m].T * 1e6), modes[m].Num, modes[m].Num, (byte)1);
                m++;
            }

            var (lat, lng, alt) = path(t);
            w.Msg(129, "Qfff", us, (float)(5 * Math.Sin(t)), (float)(2 * Math.Cos(t)), (float)((350 + 10 * t) % 360));
            if (pos)
                w.Msg(130, "QLLff", us, lat, lng, relativeOnly ? 0f : (float)alt, (float)(alt - HomeAlt));
            if (i % 2 == 0)
                w.Msg(131, "QBLLf", us, gpsStatus, lat, lng, (float)alt);
        }

        return w.ToArray();
    }

    /// <summary>
    /// A copter tlog: heartbeats (STABILIZE, LOITER at 2 s, AUTO at 4 s), ATTITUDE (yaw 0.1 rad a second)
    /// and GLOBAL_POSITION_INT at 5 Hz for 6 s, HOME_POSITION, and a mission downloaded from the vehicle
    /// (MISSION_COUNT 3: home and two waypoints).
    /// </summary>
    public static byte[] Tlog(DateTime start, Func<double, (double Lat, double Lng, double Alt)> path)
    {
        var w = new LogTestFiles.TlogWriter(start);
        MAVLink.mavlink_heartbeat_t Hb(uint mode) => new()
        {
            custom_mode = mode, type = (byte)MAVLink.MAV_TYPE.QUADROTOR, autopilot = (byte)MAVLink.MAV_AUTOPILOT.ARDUPILOTMEGA,
            base_mode = (byte)MAVLink.MAV_MODE_FLAG.CUSTOM_MODE_ENABLED, system_status = (byte)MAVLink.MAV_STATE.ACTIVE, mavlink_version = 3,
        };

        w.Write(0, MAVLink.MAVLINK_MSG_ID.HEARTBEAT, Hb(0), 1, 1);
        w.Write(0, MAVLink.MAVLINK_MSG_ID.HEARTBEAT, new MAVLink.mavlink_heartbeat_t
        {
            type = (byte)MAVLink.MAV_TYPE.GCS, autopilot = (byte)MAVLink.MAV_AUTOPILOT.INVALID, mavlink_version = 3,
        }, 255, 190);
        w.Write(0.05, MAVLink.MAVLINK_MSG_ID.HOME_POSITION, new MAVLink.mavlink_home_position_t
        {
            latitude = (int)(HomeLat * 1e7), longitude = (int)(HomeLng * 1e7), altitude = (int)(HomeAlt * 1000),
        }, 1, 1);
        w.Write(0.1, MAVLink.MAVLINK_MSG_ID.MISSION_COUNT, new MAVLink.mavlink_mission_count_t { count = 3, target_system = 255, target_component = 190 }, 1, 1);
        for (ushort s = 0; s < 3; s++)
        {
            var (lat, lng, _) = path(s * 2);
            w.Write(0.1 + s * 0.01, MAVLink.MAVLINK_MSG_ID.MISSION_ITEM_INT, new MAVLink.mavlink_mission_item_int_t
            {
                seq = s, command = 16, frame = (byte)(s == 0 ? 0 : 3), x = (int)(lat * 1e7), y = (int)(lng * 1e7),
                z = s == 0 ? (float)HomeAlt : 20 * s, target_system = 255, target_component = 190,
            }, 1, 1);
        }

        for (var i = 0; i <= 30; i++)
        {
            var t = i * 0.2;
            if (i % 5 == 0)
                w.Write(t, MAVLink.MAVLINK_MSG_ID.HEARTBEAT, Hb(t >= 4 ? 3u : t >= 2 ? 5u : 0u), 1, 1);
            w.Write(t, MAVLink.MAVLINK_MSG_ID.ATTITUDE, new MAVLink.mavlink_attitude_t
            {
                time_boot_ms = (uint)(t * 1000), roll = 0.05f, pitch = -0.02f, yaw = (float)(0.1 * t),
            }, 1, 1);
            var (lat, lng, alt) = path(t);
            w.Write(t, MAVLink.MAVLINK_MSG_ID.GLOBAL_POSITION_INT, new MAVLink.mavlink_global_position_int_t
            {
                time_boot_ms = (uint)(t * 1000), lat = (int)Math.Round(lat * 1e7), lon = (int)Math.Round(lng * 1e7),
                alt = (int)Math.Round(alt * 1000), relative_alt = (int)Math.Round((alt - HomeAlt) * 1000),
            }, 1, 1);
        }

        return w.ToArray();
    }

    public static string Write(byte[] data, string extension)
    {
        var path = LogTestFiles.TempPath(extension);
        File.WriteAllBytes(path, data);
        return path;
    }
}
