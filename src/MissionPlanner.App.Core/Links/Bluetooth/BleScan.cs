namespace MissionPlanner.App.Core.Links.Bluetooth;

/// <summary>
/// Puts together what a Bluetooth LE scan hears from each device. A device's name and its service
/// UUIDs often arrive in different packets (the advertisement and the scan response: a 128-bit UUID
/// and a name like "MP-Bridge-1A2B" do not fit in one 31-byte advertisement), so they are kept per
/// address. A device is reported once it has a name or a serial service, and again when its name or
/// its serial service arrives (<see cref="BluetoothDeviceInfo.HasSerialService"/>); nameless devices
/// without one (beacons, phones' random addresses) never are.
/// </summary>
public sealed class BleAdvertisementTracker
{
    private readonly Dictionary<BluetoothAddress, Entry> _seen = new();
    private readonly object _gate = new();

    /// <summary>Adds what one packet said; returns the device when it is new or changed, null otherwise.</summary>
    public BluetoothDeviceInfo? Add(BluetoothAddress address, string? name, IEnumerable<Guid>? services)
    {
        ArgumentNullException.ThrowIfNull(address);
        lock (_gate)
        {
            if (!_seen.TryGetValue(address, out var entry))
                _seen[address] = entry = new Entry();
            if (!string.IsNullOrWhiteSpace(name))
                entry.Name = name.Trim();
            if (services != null)
                entry.Services.UnionWith(services);

            var serial = BleSerialProfile.Find(entry.Services) != null;
            if (entry.Name == null && !serial)
                return null;
            if (entry.Reported && entry.ReportedName == entry.Name && entry.ReportedSerial == serial)
                return null;
            entry.Reported = true;
            entry.ReportedName = entry.Name;
            entry.ReportedSerial = serial;
            return new BluetoothDeviceInfo(address, entry.Name, false) { HasSerialService = serial };
        }
    }

    /// <summary>The serial service a device advertised, if any.</summary>
    public BleSerialProfile? ProfileOf(BluetoothAddress address)
    {
        lock (_gate)
            return _seen.TryGetValue(address, out var e) ? BleSerialProfile.Find(e.Services) : null;
    }

    private sealed class Entry
    {
        public string? Name { get; set; }

        public HashSet<Guid> Services { get; } = new();

        public bool Reported { get; set; }

        public string? ReportedName { get; set; }

        public bool ReportedSerial { get; set; }
    }
}

/// <summary>How writes to a Bluetooth LE serial characteristic are cut to fit one ATT packet.</summary>
public static class BleWrites
{
    /// <summary>The ATT header of a write (opcode and handle).</summary>
    public const int AttHeader = 3;

    /// <summary>The default ATT MTU of every LE link, before a larger one is agreed.</summary>
    public const int DefaultMtu = 23;

    /// <summary>The longest value an attribute may have (Bluetooth Core, ATT): a longer write is refused.</summary>
    public const int MaxAttributeValue = 512;

    /// <summary>
    /// The largest characteristic value one write carries: MTU - 3 (20 bytes on the default MTU), and never over
    /// the 512 bytes an attribute holds (with MTU 517 the link takes 514, the characteristic only 512).
    /// </summary>
    public static int PayloadSize(int attMtu) => Math.Min(MaxAttributeValue, Math.Max(DefaultMtu, attMtu) - AttHeader);

    /// <summary>The pause after each write to a module that wants small writes (CC2541 / HM-10).</summary>
    public static readonly TimeSpan SmallWritePause = TimeSpan.FromMilliseconds(30);

    /// <summary>
    /// How to write to a serial characteristic: pieces of the agreed MTU - 3 (20 bytes before an MTU is agreed),
    /// and for modules that want small writes 20 bytes with a pause after each.
    /// </summary>
    public static (int Chunk, TimeSpan Pause) Plan(BleSerialProfile? profile, int attMtu) =>
        profile?.SmallWrites == true
            ? (DefaultMtu - AttHeader, SmallWritePause)
            : (PayloadSize(attMtu), TimeSpan.Zero);

    /// <summary>Cuts <paramref name="count"/> bytes from <paramref name="offset"/> into writes of at most <paramref name="chunk"/> bytes.</summary>
    public static IEnumerable<(int Offset, int Count)> Split(int offset, int count, int chunk)
    {
        if (chunk <= 0)
            throw new ArgumentOutOfRangeException(nameof(chunk), chunk, "the chunk size must be positive");
        while (count > 0)
        {
            var n = Math.Min(chunk, count);
            yield return (offset, n);
            offset += n;
            count -= n;
        }
    }
}

/// <summary>
/// Bluetooth LE devices connected to from the desktop's connect bar, most recent first, so they are
/// listed beside the serial ports ("MP-Bridge-1A2B · Bluetooth LE") without scanning again.
/// Saved as "id=name|id=name".
/// </summary>
public sealed class BleDeviceMemory
{
    public const int Max = 4;

    private readonly List<BluetoothDeviceInfo> _devices = new();

    public IReadOnlyList<BluetoothDeviceInfo> Devices => _devices;

    public static BleDeviceMemory Parse(string? saved)
    {
        var memory = new BleDeviceMemory();
        foreach (var part in (saved ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            var id = (eq < 0 ? part : part[..eq]).Trim();
            var name = eq < 0 ? null : part[(eq + 1)..].Trim();
            if (id.Length == 0 || memory._devices.Any(d => d.Address.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
                continue;
            if (memory._devices.Count < Max)
                memory._devices.Add(new BluetoothDeviceInfo(new BluetoothAddress(BluetoothKind.Ble, id), string.IsNullOrEmpty(name) ? null : name, false));
        }

        return memory;
    }

    /// <summary>Puts a device first (once), keeping a known name if the new one has none.</summary>
    public void Remember(BluetoothDeviceInfo device)
    {
        ArgumentNullException.ThrowIfNull(device);
        var old = _devices.FirstOrDefault(d => d.Address == device.Address);
        if (old != null)
            _devices.Remove(old);
        if (string.IsNullOrWhiteSpace(device.Name) && old?.Name != null)
            device = device with { Name = old.Name };
        _devices.Insert(0, device with { Paired = false });
        if (_devices.Count > Max)
            _devices.RemoveRange(Max, _devices.Count - Max);
    }

    /// <summary>The text listed in the port box for a device; unique among the remembered ones.</summary>
    public string Label(BluetoothDeviceInfo device)
    {
        var title = device.Title;
        var twins = _devices.Count(d => d.Title == title);
        return twins > 1 ? $"{title} ({device.Address.Id})" : title;
    }

    /// <summary>The remembered device a port-box entry stands for.</summary>
    public BluetoothDeviceInfo? FindByLabel(string? label) =>
        label == null ? null : _devices.FirstOrDefault(d => Label(d) == label);

    public override string ToString() =>
        string.Join("|", _devices.Select(d => d.Address.Id + "=" + (d.Name ?? "").Replace("|", " ").Replace("=", " ")));
}
