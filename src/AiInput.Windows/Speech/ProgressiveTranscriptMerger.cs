using System.Text;

namespace AiInput.Windows.Speech;

public static class ProgressiveTranscriptMerger
{
    private const int MinimumOverlapCharacters = 4;
    private const int MaximumOverlapCharacters = 80;
    private const int MaximumIncomingPrefixDriftCharacters = 3;

    public static string Append(string existingText, string incomingText)
    {
        var existing = existingText.Trim();
        var incoming = incomingText.Trim();
        if (existing.Length == 0)
        {
            return incoming;
        }

        if (incoming.Length == 0)
        {
            return existing;
        }

        var existingNormalized = Normalize(existing);
        var incomingNormalized = Normalize(incoming);
        var maximumOverlap = Math.Min(
            MaximumOverlapCharacters,
            Math.Min(existingNormalized.Text.Length, incomingNormalized.Text.Length));

        for (var overlapLength = maximumOverlap; overlapLength >= MinimumOverlapCharacters; overlapLength--)
        {
            var existingStart = existingNormalized.Text.Length - overlapLength;
            var maximumIncomingStart = Math.Min(
                MaximumIncomingPrefixDriftCharacters,
                incomingNormalized.Text.Length - overlapLength);
            for (var incomingStart = 0; incomingStart <= maximumIncomingStart; incomingStart++)
            {
                if (!existingNormalized.Text.AsSpan(existingStart, overlapLength)
                        .SequenceEqual(incomingNormalized.Text.AsSpan(incomingStart, overlapLength)))
                {
                    continue;
                }

                var rawCutIndex = incomingNormalized.RawIndexes[incomingStart + overlapLength - 1] + 1;
                while (rawCutIndex < incoming.Length && IsSeparator(incoming[rawCutIndex]))
                {
                    rawCutIndex++;
                }

                var remainder = incoming[rawCutIndex..].Trim();
                return remainder.Length == 0 ? existing : Join(existing, remainder);
            }
        }

        return Join(existing, incoming);
    }

    private static NormalizedText Normalize(string value)
    {
        var text = new StringBuilder(value.Length);
        var rawIndexes = new List<int>(value.Length);
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (IsSeparator(character))
            {
                continue;
            }

            text.Append(char.ToUpperInvariant(character));
            rawIndexes.Add(index);
        }

        return new NormalizedText(text.ToString(), rawIndexes);
    }

    private static bool IsSeparator(char character)
    {
        return char.IsWhiteSpace(character) || char.IsPunctuation(character);
    }

    private static string Join(string existing, string incoming)
    {
        var separator = IsCjk(existing[^1]) && IsCjk(incoming[0]) ? string.Empty : " ";
        return existing + separator + incoming;
    }

    private static bool IsCjk(char character)
    {
        return character is >= '\u3400' and <= '\u4DBF' or
            >= '\u4E00' and <= '\u9FFF' or
            >= '\uF900' and <= '\uFAFF';
    }

    private sealed record NormalizedText(string Text, IReadOnlyList<int> RawIndexes);
}
