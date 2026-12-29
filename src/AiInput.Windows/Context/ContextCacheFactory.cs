using AiInput.Windows.Configuration;

namespace AiInput.Windows.Context;

public static class ContextCacheFactory
{
    public static IContextCache Create(ContextCacheOptions options)
    {
        return options.Enabled ? new JsonlContextCache(options) : new NoOpContextCache();
    }
}
