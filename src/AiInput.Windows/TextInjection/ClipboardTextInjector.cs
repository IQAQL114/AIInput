using AiInput.Windows.Configuration;
using AiInput.Windows.Native;

namespace AiInput.Windows.TextInjection;

public sealed class ClipboardTextInjector : ITextInjector
{
    private readonly InjectionOptions _options;
    private readonly Func<nint> _foreground;
    private readonly Func<string, bool> _write;
    private readonly Action _paste;

    public ClipboardTextInjector(InjectionOptions options)
        : this(options, ForegroundWindow.CaptureExternal, text => Win32Clipboard.TrySetText(text), KeyboardInput.SendPasteShortcut) { }

    internal ClipboardTextInjector(InjectionOptions options, Func<nint> foreground, Func<string, bool> write, Action paste)
    {
        _options = options;
        _foreground = foreground;
        _write = write;
        _paste = paste;
    }

    public async Task<InjectionResult> InsertTextAsync(string text, nint targetWindow, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(text))
        {
            throw new ArgumentException("没有可粘贴的文本。", nameof(text));
        }

        // KeepTranscriptInClipboard 打开时故意不还原：粘贴完把本次识别结果留在剪贴板，
        // 自动粘贴万一没生效，用户自己按一次 Ctrl+V 还能拿到。想 CV 别的东西时
        // 反正会重新复制一份，所以默认就是这个行为。
        var restoreClipboard = _options.RestoreClipboardText && !_options.KeepTranscriptInClipboard;

        string? previousText = null;
        if (restoreClipboard)
        {
            previousText = Win32Clipboard.TryGetText();
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!_write(text))
        {
            throw new InvalidOperationException("写入剪贴板失败：Win32 剪贴板连续重试仍未成功。");
        }

        // Never restore a minimized window or redirect keystrokes after the user switches apps.
        if (!_options.AutoPaste || targetWindow == 0 || _foreground() != targetWindow)
        {
            return InjectionResult.CopiedOnly;
        }

        _paste();
        await Task.Delay(Math.Max(0, _options.PasteDelayMilliseconds), cancellationToken);

        if (restoreClipboard && previousText is not null && Win32Clipboard.TryGetText() == text)
        {
            Win32Clipboard.TrySetText(previousText);
        }
        return InjectionResult.PasteSent;
    }
}
