namespace AiInput.Windows.TextInjection;

public enum InjectionResult { PasteSent, CopiedOnly }

public interface ITextInjector
{
    Task<InjectionResult> InsertTextAsync(string text, nint targetWindow, CancellationToken cancellationToken);
}
