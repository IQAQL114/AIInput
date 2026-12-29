using System.Net.Http;
using AiInput.Windows.Configuration;

namespace AiInput.Windows.Polish;

public static class TextPolisherFactory
{
    public static ITextPolisher Create(RuntimeSettings runtimeSettings, ContextCacheOptions contextOptions, HttpClient httpClient)
    {
        return new OpenAiCompatibleTextPolisher(runtimeSettings, contextOptions, httpClient);
    }
}
