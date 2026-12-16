using MediaDevices;

namespace ImageCommander.Logic.Devices;

/// <summary>Android phone attached over USB in "File transfer" (MTP) mode, via Windows Portable Devices.</summary>
public sealed class MtpPhoneConnection : IPhoneConnection
{
    private readonly MediaDevice _device;
    private readonly string _deviceId;

    private MtpPhoneConnection(MediaDevice device)
    {
        _device = device;
        _deviceId = device.DeviceId;
    }

    /// <summary>Connects to the device with the given WPD device id. Throws if it is not attached.</summary>
    public static MtpPhoneConnection Open(string deviceId)
    {
        var device = Find(deviceId)
            ?? throw new IOException("The phone is no longer connected.");
        try
        {
            device.Connect(MediaDeviceAccess.GenericRead, MediaDeviceShare.Read | MediaDeviceShare.Write, enableCache: false);
            return new MtpPhoneConnection(device);
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    public IReadOnlyList<string> GetStorageRoots() => _device.GetDirectories(@"\").ToList();

    public bool DirectoryExists(string path) => _device.DirectoryExists(path);

    public IEnumerable<string> GetDirectories(string path) => _device.GetDirectories(path);

    public IEnumerable<PhoneFile> GetFiles(string path)
    {
        foreach (var f in _device.GetDirectoryInfo(path).EnumerateFiles())
        {
            yield return new PhoneFile(
                f.FullName,
                f.Name,
                (long)f.Length,
                f.LastWriteTime ?? f.DateAuthored ?? f.CreationTime);
        }
    }

    public Stream OpenRead(PhoneFile file) => _device.GetFileInfo(file.FullPath).OpenRead();

    public bool IsAlive()
    {
        using (var probe = Find(_deviceId))
            if (probe == null) return false;
        _ = _device.GetDirectories(@"\").Count();
        return true;
    }

    /// <summary>All attached portable devices.</summary>
    public static List<MediaDevice> ListDevices() => MediaDeviceManager.Instance.GetDevices()?.ToList() ?? [];

    private static MediaDevice? Find(string deviceId)
    {
        MediaDevice? found = null;
        foreach (var d in ListDevices())
        {
            if (found == null && d.DeviceId == deviceId) found = d;
            else d.Dispose();
        }
        return found;
    }

    public void Dispose()
    {
        try { if (_device.IsConnected) _device.Disconnect(); } catch { /* device already gone */ }
        try { _device.Dispose(); } catch { /* device already gone */ }
    }
}
