using AiInput.Windows.Audio;

namespace AiInput.Windows.Speech;

public sealed record ProgressiveTranscriptionUpdate(
    string Text,
    int CompletedSegments,
    TimeSpan ProcessedAudioDuration);

public interface IProgressiveTranscriptionSession : IAsyncDisposable
{
    event EventHandler<ProgressiveTranscriptionUpdate>? TranscriptUpdated;
    void AddPcm(byte[] pcmBytes);
    Task<string> CompleteAsync(CancellationToken cancellationToken);
}

public interface IProgressiveTranscriptionEngine
{
    bool SupportsProgressiveTranscription { get; }

    /// <summary>
    /// 连接实时识别的最多尝试次数，仅暂时性网络错误会有间隔地重试。
    /// 鉴权、参数等错误立即结束尝试。
    /// </summary>
    int ProgressiveConnectAttempts { get; }

    /// <summary>
    /// 单次连接（建链 + 等 task-started）最多等多久。
    /// 包含 DNS、网络握手和服务端就绪；本地模型冷启动可用无限等待。
    /// </summary>
    TimeSpan ProgressiveConnectTimeout { get; }

    /// <summary>
    /// true 表示流式结果**只当实时字幕**，最终粘贴的文本仍然走整段识别。
    ///
    /// 预览模式在停止录音后再提交整段音频，用整段结果定稿。
    /// </summary>
    bool UseStreamingForPreviewOnly { get; }

    Task<IProgressiveTranscriptionSession> StartProgressiveTranscriptionAsync(
        PcmAudioFormat format,
        string language,
        CancellationToken cancellationToken);
}
