using System.Buffers.Binary;
using System.Runtime.InteropServices;
using AiInput.Windows.Configuration;

namespace AiInput.Windows.Speech;

public enum ProgressiveSegmentBoundary
{
    Pause,
    Forced,
    End
}

public sealed record ProgressivePcmSegment(
    byte[] PcmBytes,
    TimeSpan Duration,
    ProgressiveSegmentBoundary Boundary);

public sealed class ProgressivePcmSegmenter
{
    private const int AnalysisWindowMilliseconds = 20;
    private const int ForcedCutWindowMilliseconds = 300;
    private const int ForcedSearchLeadMilliseconds = 1200;

    private readonly int _sampleRate;
    private readonly int _bytesPerSample;
    private readonly int _minimumSegmentSamples;
    private readonly int _targetSegmentSamples;
    private readonly int _maximumSegmentSamples;
    private readonly int _minimumSilenceSamples;
    private readonly double _silenceAmplitude;
    private readonly List<byte> _buffer = new();

    public ProgressivePcmSegmenter(int sampleRate, int bitsPerSample, int channels, LocalAsrServerOptions options)
    {
        if (sampleRate <= 0 || bitsPerSample != 16 || channels != 1)
        {
            throw new InvalidOperationException(
                $"渐进语音识别只接受单声道 16-bit PCM，当前格式为 {sampleRate}Hz/{bitsPerSample}-bit/{channels}ch。");
        }

        ValidateOptions(options);
        _sampleRate = sampleRate;
        _bytesPerSample = bitsPerSample / 8;
        _minimumSegmentSamples = MillisecondsToSamples(options.ProgressiveStartMilliseconds);
        _targetSegmentSamples = MillisecondsToSamples(options.ProgressiveTargetSegmentMilliseconds);
        _maximumSegmentSamples = MillisecondsToSamples(options.ProgressiveMaximumSegmentMilliseconds);
        _minimumSilenceSamples = MillisecondsToSamples(options.ProgressiveMinimumSilenceMilliseconds);
        _silenceAmplitude = Math.Pow(10.0, options.ProgressiveSilenceThresholdDb / 20.0);
    }

    public IReadOnlyList<ProgressivePcmSegment> Append(byte[] pcmBytes)
    {
        if (pcmBytes.Length % _bytesPerSample != 0)
        {
            throw new InvalidOperationException("PCM 数据长度未按 16-bit 样本对齐。");
        }

        _buffer.AddRange(pcmBytes);
        return ExtractReadySegments(completing: false);
    }

    public IReadOnlyList<ProgressivePcmSegment> Complete()
    {
        return ExtractReadySegments(completing: true);
    }

    private List<ProgressivePcmSegment> ExtractReadySegments(bool completing)
    {
        var segments = new List<ProgressivePcmSegment>();
        while (_buffer.Count > 0)
        {
            var availableSamples = _buffer.Count / _bytesPerSample;
            var cutSample = FindPreferredPauseCut(availableSamples);
            var boundary = ProgressiveSegmentBoundary.Pause;
            if (cutSample <= 0 && availableSamples >= _maximumSegmentSamples)
            {
                cutSample = FindLowestEnergyCut(availableSamples);
                boundary = ProgressiveSegmentBoundary.Forced;
            }

            if (cutSample <= 0)
            {
                if (completing)
                {
                    cutSample = availableSamples;
                    boundary = ProgressiveSegmentBoundary.End;
                }
                else
                {
                    break;
                }
            }

            var byteCount = cutSample * _bytesPerSample;
            var segmentBytes = _buffer.GetRange(0, byteCount).ToArray();
            _buffer.RemoveRange(0, byteCount);
            segments.Add(new ProgressivePcmSegment(
                segmentBytes,
                TimeSpan.FromSeconds(cutSample / (double)_sampleRate),
                boundary));
        }

        return segments;
    }

    private int FindPreferredPauseCut(int availableSamples)
    {
        if (availableSamples < _minimumSegmentSamples)
        {
            return 0;
        }

        var windowSamples = Math.Max(1, MillisecondsToSamples(AnalysisWindowMilliseconds));
        var silenceStart = -1;
        for (var windowStart = 0; windowStart < availableSamples; windowStart += windowSamples)
        {
            var windowEnd = Math.Min(availableSamples, windowStart + windowSamples);
            if (CalculateRms(windowStart, windowEnd) <= _silenceAmplitude)
            {
                silenceStart = silenceStart < 0 ? windowStart : silenceStart;
                continue;
            }

            if (silenceStart >= 0 && windowStart - silenceStart >= _minimumSilenceSamples)
            {
                var candidate = (silenceStart + windowStart) / 2;
                if (candidate >= _minimumSegmentSamples)
                {
                    return candidate;
                }
            }

            silenceStart = -1;
        }

        if (silenceStart >= 0 && availableSamples - silenceStart >= _minimumSilenceSamples)
        {
            var candidate = silenceStart + _minimumSilenceSamples / 2;
            if (candidate >= _minimumSegmentSamples)
            {
                return candidate;
            }
        }

        return 0;
    }

    private int FindLowestEnergyCut(int availableSamples)
    {
        var searchEnd = Math.Min(availableSamples, _maximumSegmentSamples);
        var searchStart = Math.Max(
            _minimumSegmentSamples,
            _targetSegmentSamples - MillisecondsToSamples(ForcedSearchLeadMilliseconds));
        var rmsWindowSamples = Math.Max(1, MillisecondsToSamples(ForcedCutWindowMilliseconds));
        var stepSamples = Math.Max(1, MillisecondsToSamples(AnalysisWindowMilliseconds));
        var bestCut = Math.Min(_targetSegmentSamples, searchEnd);
        var bestRms = double.MaxValue;

        for (var start = searchStart; start + rmsWindowSamples <= searchEnd; start += stepSamples)
        {
            var rms = CalculateRms(start, start + rmsWindowSamples);
            if (rms >= bestRms)
            {
                continue;
            }

            bestRms = rms;
            bestCut = start + rmsWindowSamples / 2;
        }

        return Math.Clamp(bestCut, _minimumSegmentSamples, searchEnd);
    }

    private double CalculateRms(int startSample, int endSample)
    {
        var sumSquares = 0.0;
        for (var sample = startSample; sample < endSample; sample++)
        {
            var byteOffset = sample * _bytesPerSample;
            var value = BinaryPrimitives.ReadInt16LittleEndian(
                CollectionsMarshal.AsSpan(_buffer).Slice(byteOffset, _bytesPerSample)) / 32768.0;
            sumSquares += value * value;
        }

        return Math.Sqrt(sumSquares / Math.Max(1, endSample - startSample));
    }

    private int MillisecondsToSamples(int milliseconds)
    {
        return checked(_sampleRate * milliseconds / 1000);
    }

    private static void ValidateOptions(LocalAsrServerOptions options)
    {
        if (options.ProgressiveStartMilliseconds <= 0 ||
            options.ProgressiveTargetSegmentMilliseconds < options.ProgressiveStartMilliseconds ||
            options.ProgressiveMaximumSegmentMilliseconds < options.ProgressiveTargetSegmentMilliseconds)
        {
            throw new InvalidOperationException(
                "渐进识别时长必须满足 0 < Start <= Target <= Maximum。");
        }

        if (options.ProgressiveMinimumSilenceMilliseconds <= 0)
        {
            throw new InvalidOperationException("ProgressiveMinimumSilenceMilliseconds 必须大于 0。");
        }

        if (options.ProgressiveSilenceThresholdDb >= 0 || options.ProgressiveSilenceThresholdDb < -100)
        {
            throw new InvalidOperationException("ProgressiveSilenceThresholdDb 必须位于 -100 到 0 dB 之间。");
        }
    }
}
