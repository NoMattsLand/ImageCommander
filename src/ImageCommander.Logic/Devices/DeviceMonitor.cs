using MediaDevices;

namespace ImageCommander.Logic.Devices;

/// <summary>A phone seen by <see cref="DeviceMonitor"/>.</summary>
/// <param name="DeviceId">Windows Portable Devices id; changes between USB ports, only valid while attached.</param>
/// <param name="Key">Stable identity: the phone's serial number, or the device id if it reports none.</param>
public sealed record PhoneInfo(string DeviceId, string Key, string Name, string Manufacturer, string Model);

/// <summary>
/// Polls Windows Portable Devices for MTP phones and raises events when one is attached or removed.
/// Events are raised on the monitor's background thread.
/// </summary>
public sealed class DeviceMonitor : IDisposable
{
    private readonly TimeSpan _interval;
    private readonly Dictionary<string, PhoneInfo?> _seen = new(); // device id -> phone (null = not a phone)
    private readonly Dictionary<string, int> _probeFailures = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;
    private volatile bool _stopping;

    public event Action<PhoneInfo>? PhoneArrived;
    public event Action<PhoneInfo>? PhoneRemoved;
    public event Action<string>? Log;

    public DeviceMonitor(TimeSpan? interval = null)
    {
        _interval = interval ?? TimeSpan.FromSeconds(3);
        _thread = new Thread(Loop) { IsBackground = true, Name = "DeviceMonitor" };
    }

    public void Start() => _thread.Start();

    /// <summary>Poll right away, e.g. after Windows reported a device change.</summary>
    public void PollNow() => _wake.Set();

    private void Loop()
    {
        while (!_stopping)
        {
            try { Poll(); }
            catch (Exception ex) { Log?.Invoke($"Device scan failed: {ex.Message}"); }
            _wake.WaitOne(_interval);
        }
    }

    private void Poll()
    {
        var present = new Dictionary<string, MediaDevice>();
        foreach (var d in MtpPhoneConnection.ListDevices())
            present[d.DeviceId] = d;

        foreach (var id in _seen.Keys.Where(id => !present.ContainsKey(id)).ToList())
        {
            var phone = _seen[id];
            _seen.Remove(id);
            _probeFailures.Remove(id);
            if (phone != null) PhoneRemoved?.Invoke(phone);
        }

        foreach (var (id, device) in present)
        {
            if (_seen.ContainsKey(id)) { device.Dispose(); continue; }

            var phone = Probe(device);
            if (phone is { } p && p.Key.Length == 0)
            {
                // Connected but not answering yet; try again next poll, give up after a while.
                var failures = _probeFailures.GetValueOrDefault(id) + 1;
                _probeFailures[id] = failures;
                if (failures < 10) continue;
                phone = p with { Key = id };
            }
            _seen[id] = phone;
            if (phone != null) PhoneArrived?.Invoke(phone);
        }
    }

    /// <summary>Reads the phone's identity. Returns null for devices that are not MTP phones,
    /// and a phone with an empty key when it could not be read this time.</summary>
    private PhoneInfo? Probe(MediaDevice device)
    {
        string name = device.FriendlyName is { Length: > 0 } fn ? fn : device.Description ?? "Phone";
        try
        {
            device.Connect(MediaDeviceAccess.GenericRead, MediaDeviceShare.Read | MediaDeviceShare.Write, false);
            var protocol = device.Protocol ?? "";
            if (!protocol.Contains("MTP", StringComparison.OrdinalIgnoreCase))
                return null;
            var serial = device.SerialNumber?.Trim() ?? "";
            return new PhoneInfo(device.DeviceId, serial.Length > 0 ? serial : device.DeviceId,
                name, device.Manufacturer ?? "", device.Model ?? "");
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Could not read device \"{name}\" yet: {ex.Message}");
            return new PhoneInfo(device.DeviceId, "", name, device.Manufacturer ?? "", device.Model ?? "");
        }
        finally
        {
            try { if (device.IsConnected) device.Disconnect(); } catch { }
            try { device.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        _stopping = true;
        _wake.Set();
        if (_thread.IsAlive) _thread.Join(TimeSpan.FromSeconds(5));
    }
}
