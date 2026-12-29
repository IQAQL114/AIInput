using System.Threading.Channels;
using AiInput.Windows.Audio;
using AiInput.Windows.Configuration;
using NAudio.Wave;

namespace AiInput.Windows.Speech;

public sealed class ProgressiveLocalAsrSession : IProgressiveTranscriptionSession
{
    private readonly object _sync = new();
    private readonly PcmAudioFormat _format;
    private readonly ProgressivePcmSegmenter _segmenter;
    private readonly Func<byte[], string, CancellationToken, Task<string>> _transcribe;
    private readonly BoundedPcmQueue _pcmChunks;
    private readonly CancellationTokenSource _lifetimeCts;
    private readonly Task _worker;
    private readonly int _overlapByteCount;
    private bool _completed;
    private Exception? _workerFailure;
    private bool _workerFailureReported;
    private int _segmentNumber;
    private TimeSpan _processedAudioDuration;
    private byte[] _previousSegmentTail = Array.Empty<byte>();
    private string _combinedTranscript = string.Empty;

    public ProgressiveLocalAsrSession(
        PcmAudioFormat format,
        LocalAsrServerOptions options,
        Func<byte[], string, CancellationToken, Task<string>> transcribe,
        CancellationToken cancellationToken)
    {
        _format = format;
        _segmenter = new ProgressivePcmSegmenter(
            format.SampleRate,
            format.BitsPerSample,
            format.Channels,
            options);
        if (options.ProgressiveOverlapMilliseconds < 0 ||
            options.ProgressiveOverlapMilliseconds >= options.ProgressiveStartMilliseconds)
        {
            throw new InvalidOperationException(
                "渐进识别重叠时长必须满足 0 <= Overlap < Start。");
        }

        var bytesPerSecond = checked(format.SampleRate * (format.BitsPerSample / 8) * format.Channels);
        _overlapByteCount = checked(bytesPerSecond * options.ProgressiveOverlapMilliseconds / 1000);
        _transcribe = transcribe;
        _pcmChunks = new BoundedPcmQueue(bytesPerSecond);
        _lifetimeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _worker = ProcessPcmAsync(_lifetimeCts.Token);
    }

    public event EventHandler<ProgressiveTranscriptionUpdate>? TranscriptUpdated;

    public void AddPcm(byte[] pcmBytes)
    {
        lock (_sync)
        {
            if (_completed)
            {
                throw new InvalidOperationException("渐进识别会话已经结束。");
            }

            if (_workerFailure is not null)
            {
                _workerFailureReported = true;
                throw new InvalidOperationException("渐进识别后台任务已经失败。", _workerFailure);
            }

            _pcmChunks.Add(pcmBytes);
        }
    }

    public async Task<string> CompleteAsync(CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (!_completed)
            {
                _completed = true;
                _pcmChunks.Complete();
            }

            _pcmChunks.ThrowIfOverflowed();
        }

        try
        {
            await _worker.WaitAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                if (ReferenceEquals(ex, _workerFailure))
                {
                    _workerFailureReported = true;
                }
            }

            throw;
        }

        lock (_sync)
        {
            return _combinedTranscript;
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            if (!_completed)
            {
                _completed = true;
                _pcmChunks.Complete();
            }
        }

        _lifetimeCts.Cancel();
        try
        {
            await _worker;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (_workerFailureReported && ReferenceEquals(ex, _workerFailure))
        {
            // AddPcm 或 CompleteAsync 已经向调用方报告过这次失败。
        }
        finally
        {
            _lifetimeCts.Dispose();
        }
    }

    private async Task ProcessPcmAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var pcmBytes in _pcmChunks.ReadAllAsync(cancellationToken))
            {
                foreach (var segment in _segmenter.Append(pcmBytes))
                {
                    await TranscribeSegmentAsync(segment, cancellationToken);
                }
            }

            foreach (var segment in _segmenter.Complete())
            {
                await TranscribeSegmentAsync(segment, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                _workerFailure = ex;
                _pcmChunks.Complete();
            }

            throw;
        }
    }

    private async Task TranscribeSegmentAsync(ProgressivePcmSegment segment, CancellationToken cancellationToken)
    {
        var segmentNumber = ++_segmentNumber;
        var requestPcm = PrependPreviousOverlap(segment.PcmBytes);
        var waveBytes = CreateWaveBytes(requestPcm);
        var text = NormalizeBoundaryText((await _transcribe(
            waveBytes,
            $"progressive-part-{segmentNumber:D3}.wav",
            cancellationToken)).Trim(), segment.Boundary);
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidOperationException($"渐进识别第 {segmentNumber} 段结果为空。");
        }

        string combinedText;
        lock (_sync)
        {
            _combinedTranscript = ProgressiveTranscriptMerger.Append(_combinedTranscript, text);
            _previousSegmentTail = CaptureTail(segment.PcmBytes);
            _processedAudioDuration += segment.Duration;
            combinedText = _combinedTranscript;
        }

        TranscriptUpdated?.Invoke(this, new ProgressiveTranscriptionUpdate(
            combinedText,
            segmentNumber,
            _processedAudioDuration));
    }

    private static string NormalizeBoundaryText(string text, ProgressiveSegmentBoundary boundary)
    {
        if (boundary != ProgressiveSegmentBoundary.Forced)
        {
            return text;
        }

        return text.TrimEnd().TrimEnd('。', '！', '？', '!', '?').TrimEnd();
    }

    private byte[] PrependPreviousOverlap(byte[] segmentPcm)
    {
        if (_previousSegmentTail.Length == 0)
        {
            return segmentPcm;
        }

        var requestPcm = new byte[_previousSegmentTail.Length + segmentPcm.Length];
        Buffer.BlockCopy(_previousSegmentTail, 0, requestPcm, 0, _previousSegmentTail.Length);
        Buffer.BlockCopy(segmentPcm, 0, requestPcm, _previousSegmentTail.Length, segmentPcm.Length);
        return requestPcm;
    }

    private byte[] CaptureTail(byte[] segmentPcm)
    {
        if (_overlapByteCount <= 0)
        {
            return Array.Empty<byte>();
        }

        var byteCount = Math.Min(_overlapByteCount, segmentPcm.Length);
        return segmentPcm.AsSpan(segmentPcm.Length - byteCount, byteCount).ToArray();
    }

    private byte[] CreateWaveBytes(byte[] pcmBytes)
    {
        using var stream = new MemoryStream();
        using (var writer = new WaveFileWriter(
                   stream,
                   new WaveFormat(_format.SampleRate, _format.BitsPerSample, _format.Channels)))
        {
            writer.Write(pcmBytes, 0, pcmBytes.Length);
        }

        return stream.ToArray();
    }
}

// 麦克风通常每 100ms 产生一块。按时长和块数同时限制，避免大块或碎片耗尽内存。
internal sealed class BoundedPcmQueue(int bytesPerSecond)
{
    private const int MaxSeconds = 10;
    private const int MaxChunks = 100;
    private readonly Channel<byte[]> _channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(MaxChunks)
    {
        SingleReader = true,
        SingleWriter = true,
        FullMode = BoundedChannelFullMode.Wait
    });
    private long _queuedBytes;
    private InvalidOperationException? _overflow;

    // Add 和 Complete 由每个会话的 _sync 串行调用。音频回调不能等待队列腾出空间。
    public void Add(byte[] chunk)
    {
        ThrowIfOverflowed();
        if (Interlocked.Add(ref _queuedBytes, chunk.Length) > (long)bytesPerSecond * MaxSeconds ||
            !_channel.Writer.TryWrite(chunk))
        {
            Interlocked.Add(ref _queuedBytes, -chunk.Length);
            _overflow = new InvalidOperationException($"识别音频积压超过队列上限（{MaxSeconds} 秒或 {MaxChunks} 块）。");
            Complete();
            throw _overflow;
        }
    }

    public void ThrowIfOverflowed()
    {
        if (_overflow is not null)
        {
            throw _overflow;
        }
    }

    public void Complete() => _channel.Writer.TryComplete();

    public async IAsyncEnumerable<byte[]> ReadAllAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var chunk in _channel.Reader.ReadAllAsync(cancellationToken))
        {
            Interlocked.Add(ref _queuedBytes, -chunk.Length);
            yield return chunk;
        }
    }
}
