namespace AiInput.Windows.Audio;

public sealed record WavAudioDiagnostics(
    string FileName,
    double DurationSeconds,
    int SampleRate,
    int Channels,
    int BitsPerSample,
    double PeakPercent,
    double RmsPercent,
    long FileBytes)
{
    public string ToStatusText()
    {
        return $"录音诊断：{DurationSeconds:0.0}s，{SampleRate}Hz/{Channels}ch/{BitsPerSample}bit，峰值 {PeakPercent:0.0}% ，RMS {RmsPercent:0.00}%";
    }
}

public static class WavAudioDiagnosticsReader
{
    public static WavAudioDiagnostics Read(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        using var reader = new BinaryReader(stream);

        var riff = new string(reader.ReadChars(4));
        if (!riff.Equals("RIFF", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("录音文件不是 RIFF WAV 格式。");
        }

        _ = reader.ReadUInt32();
        var wave = new string(reader.ReadChars(4));
        if (!wave.Equals("WAVE", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("录音文件不是 WAVE 格式。");
        }

        int sampleRate = 0;
        int channels = 0;
        int bitsPerSample = 0;
        uint dataSize = 0;
        long dataOffset = 0;

        while (stream.Position + 8 <= stream.Length)
        {
            var id = new string(reader.ReadChars(4));
            var size = reader.ReadUInt32();
            var next = stream.Position + size;

            if (id.Equals("fmt ", StringComparison.Ordinal))
            {
                _ = reader.ReadUInt16();
                channels = reader.ReadUInt16();
                sampleRate = (int)reader.ReadUInt32();
                _ = reader.ReadUInt32();
                _ = reader.ReadUInt16();
                bitsPerSample = reader.ReadUInt16();
            }
            else if (id.Equals("data", StringComparison.Ordinal))
            {
                dataSize = size;
                dataOffset = stream.Position;
                break;
            }

            stream.Position = next;
        }

        var duration = sampleRate > 0 && channels > 0 && bitsPerSample > 0
            ? dataSize / (sampleRate * channels * (bitsPerSample / 8.0))
            : 0;
        var (peak, rms) = ReadPcm16Levels(stream, reader, dataOffset, dataSize, bitsPerSample);
        return new WavAudioDiagnostics(
            Path.GetFileName(filePath),
            duration,
            sampleRate,
            channels,
            bitsPerSample,
            peak * 100,
            rms * 100,
            stream.Length);
    }

    private static (double Peak, double Rms) ReadPcm16Levels(Stream stream, BinaryReader reader, long dataOffset, uint dataSize, int bitsPerSample)
    {
        if (dataOffset <= 0 || dataSize == 0 || bitsPerSample != 16)
        {
            return (0, 0);
        }

        stream.Position = dataOffset;
        var samples = Math.Min((int)(dataSize / 2), 160000);
        var peak = 0;
        var sumSquares = 0.0;
        for (var i = 0; i < samples && stream.Position + 2 <= stream.Length; i++)
        {
            var value = Math.Abs(reader.ReadInt16());
            if (value > peak)
            {
                peak = value;
            }

            sumSquares += value * value;
        }

        var rms = samples > 0 ? Math.Sqrt(sumSquares / samples) / short.MaxValue : 0;
        return (peak / (double)short.MaxValue, rms);
    }
}
