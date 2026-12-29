using System.Runtime.InteropServices;

namespace AiInput.Windows.Native;

internal static class ForegroundWindow
{
    public static nint CaptureExternal()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == 0 || !IsWindow(hwnd))
        {
            return 0;
        }

        _ = GetWindowThreadProcessId(hwnd, out var processId);
        return processId == Environment.ProcessId ? 0 : hwnd;
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out int processId);
}
