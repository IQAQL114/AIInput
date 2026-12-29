using AiInput.Windows.Native;

namespace AiInput.Windows.TextInjection;

public static class TextClipboardReader
{
    public static string GetText()
    {
        return Win32Clipboard.TryGetText() ?? string.Empty;
    }
}
