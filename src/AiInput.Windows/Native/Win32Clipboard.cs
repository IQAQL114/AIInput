using System.Runtime.InteropServices;

namespace AiInput.Windows.Native;

/// <summary>
/// 纯 Win32 剪贴板读写。WPF 的 System.Windows.Clipboard 走 OLE，在这台机器上会稳定报
/// CLIPBRD_E_CANT_OPEN（0x800401D0），而 Win32 通道正常，所以注入器统一走这里。
/// </summary>
internal static class Win32Clipboard
{
    private const uint CfText = 1;
    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0002;

    public static bool TrySetText(string text, int attempts = 12, int delayMilliseconds = 40)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (SetTextOnce(text))
            {
                return true;
            }

            if (attempt + 1 < attempts)
            {
                Thread.Sleep(delayMilliseconds);
            }
        }

        return false;
    }

    public static string? TryGetText(int attempts = 12, int delayMilliseconds = 40)
    {
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            var value = GetTextOnce();
            if (value is not null)
            {
                return value;
            }

            if (attempt + 1 < attempts)
            {
                Thread.Sleep(delayMilliseconds);
            }
        }

        return null;
    }

    public static bool ContainsText() => TryGetText() is not null;

    private static bool SetTextOnce(string text)
    {
        if (!OpenClipboard(IntPtr.Zero))
        {
            return false;
        }

        try
        {
            if (!EmptyClipboard())
            {
                return false;
            }

            var bytes = (text.Length + 1) * 2;
            var handle = GlobalAlloc(GmemMoveable, (UIntPtr)bytes);
            if (handle == IntPtr.Zero)
            {
                return false;
            }

            var locked = GlobalLock(handle);
            if (locked == IntPtr.Zero)
            {
                GlobalFree(handle);
                return false;
            }

            try
            {
                Marshal.Copy(text.ToCharArray(), 0, locked, text.Length);
                Marshal.WriteInt16(locked, text.Length * 2, 0);
            }
            finally
            {
                GlobalUnlock(handle);
            }

            if (SetClipboardData(CfUnicodeText, handle) == IntPtr.Zero)
            {
                GlobalFree(handle);
                return false;
            }

            return true;
        }
        finally
        {
            CloseClipboard();
        }
    }

    private static string? GetTextOnce()
    {
        if (!OpenClipboard(IntPtr.Zero))
        {
            return null;
        }

        try
        {
            var handle = GetClipboardData(CfUnicodeText);
            if (handle != IntPtr.Zero)
            {
                return ReadString(handle, unicode: true);
            }

            handle = GetClipboardData(CfText);
            return handle == IntPtr.Zero ? null : ReadString(handle, unicode: false);
        }
        finally
        {
            CloseClipboard();
        }
    }

    private static string? ReadString(IntPtr handle, bool unicode)
    {
        var locked = GlobalLock(handle);
        if (locked == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return unicode ? Marshal.PtrToStringUni(locked) : Marshal.PtrToStringAnsi(locked);
        }
        finally
        {
            GlobalUnlock(handle);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);
}
