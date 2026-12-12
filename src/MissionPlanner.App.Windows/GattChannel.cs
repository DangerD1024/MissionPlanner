using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using MissionPlanner.App.Core.Links.Bluetooth;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;

namespace MissionPlanner.App.Windows;

/// <summary>
/// A connected Bluetooth LE serial service: notifications in (bytes that arrive before
/// <see cref="Start"/> are kept), writes out in pieces of the session's MTU - 3, without response
/// when the characteristic allows it. The device going away (out of range, switched off) is reported
/// once through <c>lost</c>.
/// </summary>
internal sealed class GattChannel : IBluetoothChannel
{
    private static readonly log4net.ILog Log = log4net.LogManager.GetLogger(typeof(GattChannel));
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(3);

    private readonly object _gate = new();
    private readonly object _writeGate = new();
    private readonly BluetoothLEDevice _device;
    private readonly GattSession _session;
    private readonly GattDeviceService _service;
    private readonly GattCharacteristic _write;
    private readonly GattCharacteristic _notify;
    private readonly GattWriteOption _writeOption;
    private readonly BleSerialProfile _profile;
    private List<byte[]>? _early = new();
    private Action<byte[], int>? _received;
    private Action? _lost;
    private bool _gone;
    private bool _disposed;

    private GattChannel(BluetoothLEDevice device, GattSession session, GattDeviceService service, BleSerialProfile profile,
        GattCharacteristic write, GattCharacteristic notify)
    {
        _profile = profile;
        _device = device;
        _session = session;
        _service = service;
        _write = write;
        _notify = notify;
        _writeOption = write.CharacteristicProperties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse)
            ? GattWriteOption.WriteWithoutResponse
            : GattWriteOption.WriteWithResponse;
    }

    /// <summary>
    /// The largest write and the pause after it: the agreed ATT MTU - 3 (Windows agrees the MTU by itself; the bridge
    /// asks for 517), or 20 bytes a little apart for CC2541 / HM-10 modules.
    /// </summary>
    private (int Chunk, TimeSpan Pause) WritePlan => BleWrites.Plan(_profile, _session.MaxPduSize);

    public static async Task<GattChannel> ConnectAsync(ulong address, BluetoothAddressType? type, TimeSpan timeout)
    {
        using var cancel = new CancellationTokenSource(timeout);
        var watch = Stopwatch.StartNew();
        BluetoothLEDevice? device = null;
        GattSession? session = null;
        GattDeviceService? service = null;
        try
        {
            device = type is { } t
                ? await BluetoothLEDevice.FromBluetoothAddressAsync(address, t).AsTask(cancel.Token)
                : await BluetoothLEDevice.FromBluetoothAddressAsync(address).AsTask(cancel.Token);
            if (device == null)
                throw new IOException("Bluetooth LE: the device was not found; switch it on and scan for it again.");

            // keep the link up while the channel is open, as a serial port is
            session = await GattSession.FromDeviceIdAsync(device.BluetoothDeviceId).AsTask(cancel.Token);
            session.MaintainConnection = true;

            // the device may need a moment to answer: try again until the time is up
            BleSerialProfile? profile = null;
            IReadOnlyList<GattDeviceService> services = [];
            var lastStatus = GattCommunicationStatus.Success;
            while (true)
            {
                var result = await device.GetGattServicesAsync(BluetoothCacheMode.Uncached).AsTask(cancel.Token);
                lastStatus = result.Status;
                if (result.Status == GattCommunicationStatus.Success)
                {
                    services = result.Services;
                    profile = BleSerialProfile.Find(services.Select(s => s.Uuid));
                    break;
                }

                if (watch.Elapsed > timeout - TimeSpan.FromSeconds(1))
                    break;
                await Task.Delay(500, cancel.Token);
            }

            if (lastStatus != GattCommunicationStatus.Success)
                throw new IOException($"Bluetooth LE: the device did not answer ({lastStatus}).");
            if (profile == null)
            {
                foreach (var s in services)
                    s.Dispose();
                throw new IOException($"Bluetooth LE: the device has no serial service this app knows ({BleSerialProfile.KnownNames}).");
            }

            service = services.First(s => s.Uuid == profile.Service);
            foreach (var s in services.Where(s => s != service))
                s.Dispose();

            var chars = await service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached).AsTask(cancel.Token);
            if (chars.Status != GattCommunicationStatus.Success)
                throw new IOException($"Bluetooth LE: the serial service could not be read ({chars.Status}).");
            var write = chars.Characteristics.FirstOrDefault(c => c.Uuid == profile.Write);
            var notify = chars.Characteristics.FirstOrDefault(c => c.Uuid == profile.Notify);
            if (write == null || notify == null)
                throw new IOException("Bluetooth LE: the serial service is incomplete.");

            var channel = new GattChannel(device, session, service, profile, write, notify);
            notify.ValueChanged += channel.OnValueChanged;
            device.ConnectionStatusChanged += channel.OnConnectionStatusChanged;
            session.SessionStatusChanged += channel.OnSessionStatusChanged;

            // notifications on (indications where the characteristic has only those)
            var cccd = notify.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Notify)
                ? GattClientCharacteristicConfigurationDescriptorValue.Notify
                : GattClientCharacteristicConfigurationDescriptorValue.Indicate;
            var status = await notify.WriteClientCharacteristicConfigurationDescriptorAsync(cccd).AsTask(cancel.Token);
            if (status != GattCommunicationStatus.Success)
            {
                channel.Dispose();
                device = null;
                session = null;
                service = null;
                throw new IOException($"Bluetooth LE: notifications could not be switched on ({status}).");
            }

            Log.Info($"Bluetooth LE {WindowsBluetoothHost.FormatAddress(address)} ({device.Name}): {profile.Name}, ATT MTU {session.MaxPduSize}, " +
                     $"{(channel._writeOption == GattWriteOption.WriteWithoutResponse ? "write without response" : "write with response")}");
            device = null;
            session = null;
            service = null;
            return channel;
        }
        catch (OperationCanceledException)
        {
            throw new IOException("Bluetooth LE: no answer from the device.");
        }
        catch (Exception ex) when (ex is not IOException)
        {
            throw new IOException("Bluetooth LE: " + ex.Message, ex);
        }
        finally
        {
            // what was opened before a failure
            service?.Dispose();
            if (session != null)
            {
                session.MaintainConnection = false;
                session.Dispose();
            }

            device?.Dispose();
        }
    }

    public void Start(Action<byte[], int> received, Action lost)
    {
        List<byte[]>? early;
        bool gone;
        lock (_gate)
        {
            _received = received;
            _lost = lost;
            early = _early;
            _early = null;
            gone = _gone;
        }

        foreach (var data in early ?? [])
            received(data, data.Length);
        if (gone)
            lost();
    }

    private void OnValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        var data = args.CharacteristicValue.ToArray();
        if (data.Length == 0)
            return;
        Action<byte[], int>? received;
        lock (_gate)
        {
            if (_disposed)
                return;
            received = _received;
            if (received == null)
            {
                _early?.Add(data);
                return;
            }
        }

        received(data, data.Length);
    }

    private void OnConnectionStatusChanged(BluetoothLEDevice sender, object args)
    {
        if (sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected)
            Gone("disconnected");
    }

    private void OnSessionStatusChanged(GattSession sender, GattSessionStatusChangedEventArgs args)
    {
        if (args.Status == GattSessionStatus.Closed)
            Gone("session closed (" + args.Error + ")");
    }

    /// <summary>The device went away: the link is told once, and closes.</summary>
    private void Gone(string why)
    {
        Action? lost;
        lock (_gate)
        {
            if (_gone || _disposed)
                return;
            _gone = true;
            lost = _lost;
        }

        Log.Info("Bluetooth LE link lost: " + why);
        lost?.Invoke();
    }

    public void Write(byte[] buffer, int offset, int count)
    {
        lock (_writeGate)
        {
            var (chunk, pause) = WritePlan;
            var first = true;
            foreach (var (o, n) in BleWrites.Split(offset, count, chunk))
            {
                if (!first && pause > TimeSpan.Zero)
                    Thread.Sleep(pause);
                first = false;
                if (_gone || _disposed)
                    throw new IOException("The Bluetooth LE link is closed.");
                var write = _write.WriteValueWithResultAsync(buffer.AsBuffer(o, n), _writeOption).AsTask();
                if (!write.Wait(WriteTimeout))
                    throw new IOException("Bluetooth LE: the device does not take data.");
                if (write.Result.Status != GattCommunicationStatus.Success)
                    throw new IOException($"Bluetooth LE: write failed ({write.Result.Status}).");
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _early = null;
        }

        _notify.ValueChanged -= OnValueChanged;
        _device.ConnectionStatusChanged -= OnConnectionStatusChanged;
        _session.SessionStatusChanged -= OnSessionStatusChanged;
        try
        {
            // let Windows drop the link once nothing holds it
            _session.MaintainConnection = false;
        }
        catch (Exception)
        {
        }

        _service.Dispose();
        _session.Dispose();
        _device.Dispose();
    }
}
