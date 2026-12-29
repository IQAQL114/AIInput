using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using AiInput.Windows.Native;

namespace AiInput.Windows.Hotkeys;

public sealed class GlobalHotkeyService : IDisposable
{
    private const int WmHotkey = 0x0312;
    private readonly Dictionary<int, HotkeyAction> _registered = new();
    private HwndSource? _source;
    private nint _hwnd;
    private int _nextId = 5000;

    public event EventHandler<HotkeyPressedEventArgs>? Pressed;

    public void Attach(nint hwnd)
    {
        if (_source is not null)
        {
            return;
        }

        _hwnd = hwnd;
        _source = HwndSource.FromHwnd(hwnd) ?? throw new InvalidOperationException("Unable to attach hotkey message hook.");
        _source.AddHook(WndProc);
    }

    public void Register(HotkeyAction action, HotkeyGesture gesture)
    {
        if (_hwnd == 0)
        {
            throw new InvalidOperationException("Hotkey service must be attached to a window handle first.");
        }

        var id = _nextId++;
        if (!RegisterHotKey(_hwnd, id, gesture.ModifierFlags, gesture.VirtualKey))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        _registered[id] = action;
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WmHotkey && _registered.TryGetValue(wParam.ToInt32(), out var action))
        {
            var targetWindow = ForegroundWindow.CaptureExternal();
            handled = true;
            Pressed?.Invoke(this, new HotkeyPressedEventArgs(action, targetWindow));
        }

        return 0;
    }

    public void Dispose()
    {
        foreach (var id in _registered.Keys.ToArray())
        {
            UnregisterHotKey(_hwnd, id);
        }

        _registered.Clear();

        if (_source is not null)
        {
            _source.RemoveHook(WndProc);
            _source = null;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(nint hWnd, int id);
}
