using AiInput.Windows.Configuration;
using NAudio.Wave;

namespace AiInput.Windows.Audio;

public sealed record AsrAudioPreprocessingResult(
    byte[] WaveBytes,
    double InputActiveRmsDbfs,
    double OutputActiveRmsDbfs,
    double AppliedGainDb,
    double LimitedSamplePercent);

public static class AsrAudioPreprocessor
{
    private const int AnalysisWindowMilliseconds = 20;
    private const double MinimumActivityDbfs = -65.0;
    private const double ActivityMarginDb = 6.0;

    public static AsrAudioPreprocessingResult ProcessWave(
        byte[] waveBytes,
        LocalAsrServerOptions options)
    {
        using var inputStream = new MemoryStream(waveBytes, writable: false);
        using var reader = new WaveFileReader(inputStream);
        var waveFormat = reader.WaveFormat;
        if (waveFormat.Encoding != WaveFormatEncoding.Pcm ||
            waveFormat.BitsPerSample != 16 ||
            waveFormat.Channels is < 1 or > 2)
        {
            throw new InvalidOperationException(
                $"音频预处理只接受 16-bit PCM WAV，当前格式为 {waveFormat.Encoding}/{waveFormat.BitsPerSample}-bit/{waveFormat.Channels}ch。");
        }

        if (reader.Length > int.MaxValue)
        {
            throw new InvalidOperationException("音频文件过大，无法执行客户端预处理。");
        }

        var pcmBytes = new byte[(int)reader.Length];
        var bytesRead = 0;
        while (bytesRead < pcmBytes.Length)
        {
            var read = reader.Read(pcmBytes, bytesRead, pcmBytes.Length - bytesRead);
            if (read == 0)
            {
                break;
            }

            bytesRead += read;
        }

        if (bytesRead != pcmBytes.Length)
        {
            throw new InvalidOperationException("读取 WAV PCM 数据时提前结束。");
        }

        var processed = ProcessPcm16(
            pcmBytes,
            waveFormat.SampleRate,
            waveFormat.Channels,
            options);
        using var outputStream = new MemoryStream();
        using (var writer = new WaveFileWriter(outputStream, waveFormat))
        {
            writer.Write(processed.PcmBytes, 0, processed.PcmBytes.Length);
        }

        return new AsrAudioPreprocessingResult(
            outputStream.ToArray(),
            processed.InputActiveRmsDbfs,
            processed.OutputActiveRmsDbfs,
            processed.AppliedGainDb,
            processed.LimitedSamplePercent);
    }

    private static PcmPreprocessingResult ProcessPcm16(
        byte[] pcmBytes,
        int sampleRate,
        int channels,
        LocalAsrServerOptions options)
    {
        ValidateOptions(sampleRate, channels, options);
        var blockAlign = checked(channels * sizeof(short));
        if (pcmBytes.Length % blockAlign != 0)
        {
            throw new InvalidOperationException("PCM 数据长度未按采样帧对齐。");
        }

        var sampleCount = pcmBytes.Length / sizeof(short);
        var filtered = new double[sampleCount];
        var previousInput = new double[channels];
        var previousOutput = new double[channels];
        var highPassAlpha = CalculateHighPassAlpha(sampleRate, options.AudioHighPassHz);
        for (var sampleIndex = 0; sampleIndex < sampleCount; sampleIndex++)
        {
            var channel = sampleIndex % channels;
            var input = BitConverter.ToInt16(pcmBytes, sampleIndex * sizeof(short)) / 32768.0;
            var output = highPassAlpha *
                         (previousOutput[channel] + input - previousInput[channel]);
            previousInput[channel] = input;
            previousOutput[channel] = output;
            filtered[sampleIndex] = output;
        }

        var frameSamplesPerChannel = Math.Max(1, sampleRate * AnalysisWindowMilliseconds / 1000);
        var frameSampleCount = checked(frameSamplesPerChannel * channels);
        var frameCount = (sampleCount + frameSampleCount - 1) / frameSampleCount;
        var frameRms = new double[frameCount];
        for (var frame = 0; frame < frameCount; frame++)
        {
            var start = frame * frameSampleCount;
            var end = Math.Min(sampleCount, start + frameSampleCount);
            frameRms[frame] = CalculateRms(filtered, start, end);
        }

        var sortedFrameRms = frameRms.Order().ToArray();
        var noiseFloor = sortedFrameRms.Length == 0
            ? 0
            : sortedFrameRms[(sortedFrameRms.Length - 1) / 5];
        var activityThreshold = Math.Max(
            DbfsToAmplitude(MinimumActivityDbfs),
            noiseFloor * DbfsToAmplitude(ActivityMarginDb));
        var activeFrames = frameRms
            .Select(value => value >= activityThreshold)
            .ToArray();
        var inputActiveRms = CalculateActiveRms(filtered, activeFrames, frameSampleCount);

        var maximumGain = DbfsToAmplitude(options.AudioMaximumGainDb);
        var targetRms = DbfsToAmplitude(options.AudioTargetRmsDbfs);
        var gain = inputActiveRms > 0
            ? Math.Clamp(targetRms / inputActiveRms, 1.0, maximumGain)
            : 1.0;
        var limiterAmplitude = DbfsToAmplitude(options.AudioLimiterPeakDbfs);
        var outputBytes = new byte[pcmBytes.Length];
        var outputActiveSumSquares = 0.0;
        var outputActiveSamples = 0L;
        var limitedSamples = 0L;

        for (var sampleIndex = 0; sampleIndex < sampleCount; sampleIndex++)
        {
            var value = filtered[sampleIndex] * gain;
            if (Math.Abs(value) > limiterAmplitude)
            {
                value = Math.CopySign(limiterAmplitude, value);
                limitedSamples++;
            }

            var frame = sampleIndex / frameSampleCount;
            if (activeFrames.Length > frame && activeFrames[frame])
            {
                outputActiveSumSquares += value * value;
                outputActiveSamples++;
            }

            var pcmValue = (short)Math.Round(value * short.MaxValue);
            BitConverter.TryWriteBytes(outputBytes.AsSpan(sampleIndex * sizeof(short), sizeof(short)), pcmValue);
        }

        var outputActiveRms = outputActiveSamples > 0
            ? Math.Sqrt(outputActiveSumSquares / outputActiveSamples)
            : 0;
        return new PcmPreprocessingResult(
            outputBytes,
            AmplitudeToDbfs(inputActiveRms),
            AmplitudeToDbfs(outputActiveRms),
            20.0 * Math.Log10(gain),
            sampleCount > 0 ? limitedSamples * 100.0 / sampleCount : 0);
    }

    private static double CalculateHighPassAlpha(int sampleRate, double cutoffHz)
    {
        if (cutoffHz <= 0)
        {
            return 1.0;
        }

        var rc = 1.0 / (2.0 * Math.PI * cutoffHz);
        var samplePeriod = 1.0 / sampleRate;
        return rc / (rc + samplePeriod);
    }

    private static double CalculateActiveRms(
        double[] samples,
        bool[] activeFrames,
        int frameSampleCount)
    {
        var sumSquares = 0.0;
        var activeSamples = 0L;
        for (var frame = 0; frame < activeFrames.Length; frame++)
        {
            if (!activeFrames[frame])
            {
                continue;
            }

            var start = frame * frameSampleCount;
            var end = Math.Min(samples.Length, start + frameSampleCount);
            for (var sample = start; sample < end; sample++)
            {
                sumSquares += samples[sample] * samples[sample];
                activeSamples++;
            }
        }

        return activeSamples > 0 ? Math.Sqrt(sumSquares / activeSamples) : 0;
    }

    private static double CalculateRms(double[] samples, int start, int end)
    {
        if (end <= start)
        {
            return 0;
        }

        var sumSquares = 0.0;
        for (var sample = start; sample < end; sample++)
        {
            sumSquares += samples[sample] * samples[sample];
        }

        return Math.Sqrt(sumSquares / (end - start));
    }

    private static double DbfsToAmplitude(double dbfs)
    {
        return Math.Pow(10.0, dbfs / 20.0);
    }

    private static double AmplitudeToDbfs(double amplitude)
    {
        return amplitude > 0 ? 20.0 * Math.Log10(amplitude) : -120.0;
    }

    private static void ValidateOptions(
        int sampleRate,
        int channels,
        LocalAsrServerOptions options)
    {
        if (sampleRate <= 0 || channels is < 1 or > 2)
        {
            throw new InvalidOperationException($"无效的 PCM 格式：{sampleRate}Hz/{channels}ch。");
        }

        if (options.AudioHighPassHz < 0 || options.AudioHighPassHz >= sampleRate / 2.0)
        {
            throw new InvalidOperationException("AudioHighPassHz 必须位于 0 和奈奎斯特频率之间。");
        }

        if (options.AudioTargetRmsDbfs is < -60 or > -3)
        {
            throw new InvalidOperationException("AudioTargetRmsDbfs 必须位于 -60 到 -3 dBFS 之间。");
        }

        if (options.AudioMaximumGainDb is < 0 or > 24)
        {
            throw new InvalidOperationException("AudioMaximumGainDb 必须位于 0 到 24 dB 之间。");
        }

        if (options.AudioLimiterPeakDbfs is < -12 or >= 0)
        {
            throw new InvalidOperationException("AudioLimiterPeakDbfs 必须位于 -12 到 0 dBFS 之间。");
        }
    }

    private sealed record PcmPreprocessingResult(
        byte[] PcmBytes,
        double InputActiveRmsDbfs,
        double OutputActiveRmsDbfs,
        double AppliedGainDb,
        double LimitedSamplePercent);
}
