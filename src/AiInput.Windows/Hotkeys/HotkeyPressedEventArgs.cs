namespace AiInput.Windows.Hotkeys;

public sealed class HotkeyPressedEventArgs : EventArgs
{
    public HotkeyPressedEventArgs(HotkeyAction action, nint targetWindow)
    {
        Action = action;
        TargetWindow = targetWindow;
    }

    public HotkeyAction Action { get; }

    public nint TargetWindow { get; }
}
