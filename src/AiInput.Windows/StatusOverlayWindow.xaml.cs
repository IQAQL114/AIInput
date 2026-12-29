using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace AiInput.Windows;

public partial class StatusOverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const int NoActivateToolWindow = 0x08000000 | 0x00000080 | 0x00000020;
    private nint _anchor;
    private bool _positioning;
    private readonly DispatcherTimer _dismiss = new() { Interval = TimeSpan.FromSeconds(3) };

    public StatusOverlayWindow()
    {
        InitializeComponent();
        _dismiss.Tick += (_, _) => SetIdle();
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            SetWindowLong(hwnd, GwlExStyle, GetWindowLong(hwnd, GwlExStyle) | NoActivateToolWindow);
        };
        DpiChanged += (_, _) => Dispatcher.InvokeAsync(Position, DispatcherPriority.Loaded);
        Closed += (_, _) => _dismiss.Stop();
    }

    public void Begin(nint anchor)
    {
        _dismiss.Stop();
        _anchor = anchor;
        StatusTextBlock.Text = "准备录音";
        TranscriptTextBlock.Text = string.Empty;
        ElapsedText.Text = string.Empty;
        new WindowInteropHelper(this).EnsureHandle();
        Position();
        if (!IsVisible) Show();
        Position();
    }

    public void SetStatus(string message) => StatusTextBlock.Text = message;

    public void SetElapsed(TimeSpan elapsed)
    {
        ElapsedText.Text = $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}";
        Position();
    }

    public void SetTranscriptPreview(string text)
    {
        // Only the visual tail is bounded. The complete transcript stays in the controller.
        TranscriptTextBlock.Text = text.Length > 1600 ? "…" + text[^1600..] : text.Trim();
        TranscriptScrollViewer.ScrollToEnd();
    }

    public void Notify(string message)
    {
        _dismiss.Stop();
        if (!IsVisible) Begin(_anchor);
        StatusTextBlock.Text = "语音输入";
        ElapsedText.Text = string.Empty;
        SetTranscriptPreview(message);
        _dismiss.Start();
    }

    public void SetIdle()
    {
        _dismiss.Stop();
        if (IsVisible) Hide();
        TranscriptTextBlock.Text = string.Empty;
        ElapsedText.Text = string.Empty;
    }

    private void Position()
    {
        if (_positioning || !IsLoaded && PresentationSource.FromVisual(this) is null) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0) return;
        var monitor = MonitorFromWindow(_anchor, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info)) return;
        _positioning = true;
        try
        {
            var area = info.Work;
            var scale = GetDpiForWindow(hwnd) / 96d;
            var inset = (int)Math.Round(16 * scale);
            var width = Math.Min((int)Math.Round(Width * scale), area.Right - area.Left - 2 * inset);
            var height = Math.Min((int)Math.Round(Height * scale), area.Bottom - area.Top - 2 * inset);
            if (width <= 0 || height <= 0) return;
            // MONITORINFO and SetWindowPos both use physical pixels under PerMonitorV2.
            SetWindowPos(hwnd, new IntPtr(-1), area.Left + inset, area.Top + inset, width, height, 0x0010 | 0x0200);
        }
        finally { _positioning = false; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect32 { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Rect32 Monitor, Work; public uint Flags; }

    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(nint hwnd, int index, int value);
}
