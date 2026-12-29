using NAudio.Wave;

namespace AiInput.Windows.Audio;

public static class MicrophoneDeviceService
{
    public static IReadOnlyList<MicrophoneDeviceInfo> ListDevices()
    {
        var devices = new List<MicrophoneDeviceInfo>
        {
            new(-1, "系统默认麦克风")
        };

        for (var i = 0; i < WaveIn.DeviceCount; i++)
        {
            var capabilities = WaveIn.GetCapabilities(i);
            devices.Add(new MicrophoneDeviceInfo(i, capabilities.ProductName));
        }

        return devices;
    }
}
