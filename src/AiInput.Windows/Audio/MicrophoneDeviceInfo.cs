namespace AiInput.Windows.Audio;

public sealed record MicrophoneDeviceInfo(int DeviceNumber, string Name)
{
    public override string ToString() => DeviceNumber < 0 ? Name : $"{DeviceNumber}: {Name}";
}
