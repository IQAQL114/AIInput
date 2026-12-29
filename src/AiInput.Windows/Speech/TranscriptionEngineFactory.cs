using System.Net.Http;
using AiInput.Windows.Configuration;
using AiInput.Windows.Hotword;

namespace AiInput.Windows.Speech;

public static class TranscriptionEngineFactory
{
    public static ITranscriptionEngine Create(SpeechOptions options, Hotword.HotwordStore hotwords, HttpClient httpClient, WhisperServerManager whisperServerManager, LocalAsrServerManager localAsrServerManager)
    {
        return options.Provider.Trim().ToLowerInvariant() switch
        {
            "online" => new OnlineTranscriptionEngine(options.Online, httpClient),
            // 热词只有阿里云 Qwen-Audio-3.x-ASR-Flash 系列读；其他 provider 拿到也不看，切过去不会抽风。
            "bailian-asr" => new BailianAsrTranscriptionEngine(options.BailianAsr, hotwords, httpClient),
            "deepseek-asr" => new DeepSeekAsrTranscriptionEngine(options.DeepSeekAsr, httpClient),
            "whisper-server" => new WhisperServerTranscriptionEngine(options, httpClient, whisperServerManager),
            "local-asr-server" => new LocalAsrServerTranscriptionEngine(options, httpClient, localAsrServerManager),
            "offline-command" => new ExternalCommandTranscriptionEngine(options.OfflineCommand),
            _ => throw new InvalidOperationException("未知的语音识别服务类型。")
        };
    }
}
