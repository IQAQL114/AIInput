using System.Text;
using System.Text.RegularExpressions;

namespace AiInput.Windows.TextInjection;

public static class ChineseNumberNormalizer
{
    private static readonly Regex CandidatePattern = new(
        "[0-9零〇一二两三四五六七八九十百千万亿点]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private const string ChineseDigits = "零〇一二两三四五六七八九";
    private const string SmallUnits = "十百千";
    private const string LargeUnits = "万亿";
    private const string NumericSuffixes = "年月日号时分秒个只台张条次件份位名岁元块角毛度层页章节目路楼室组批款期代档级星倍成折";

    public static string Apply(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        return CandidatePattern.Replace(text, match =>
            ShouldConvert(text, match) ? ConvertCandidate(match.Value) : match.Value);
    }

    private static bool ShouldConvert(string text, Match match)
    {
        var value = match.Value;
        if (!value.Any(IsChineseNumberCharacter))
        {
            return false;
        }

        if (value.Contains('点'))
        {
            var parts = value.Split('点');
            return parts.Length > 1 && parts.All(part => part.Length > 0 && part.Any(IsDigitCharacter));
        }

        var digitCount = value.Count(IsDigitCharacter);
        if (digitCount >= 2)
        {
            return true;
        }

        if (value.Any(IsUnitCharacter))
        {
            if (value == "千万")
            {
                return false;
            }

            return digitCount > 0 || value.Length > 1 || HasNumericContext(text, match);
        }

        return digitCount == 1 && HasNumericContext(text, match);
    }

    private static bool HasNumericContext(string text, Match match)
    {
        if (match.Index == 0 && match.Length == text.Length)
        {
            return true;
        }

        var previousIndex = PreviousNonWhitespaceIndex(text, match.Index - 1);
        var nextIndex = NextNonWhitespaceIndex(text, match.Index + match.Length);
        if (previousIndex >= 0 && text[previousIndex] == '第')
        {
            return true;
        }

        if (nextIndex >= 0)
        {
            var next = text[nextIndex];
            if (NumericSuffixes.Contains(next) || char.IsAsciiLetter(next))
            {
                return true;
            }

            if (next == '%' || next == '％')
            {
                return true;
            }
        }

        if (nextIndex < 0 && (previousIndex < 0 || !IsCjk(text[previousIndex])))
        {
            return true;
        }

        return false;
    }

    private static string ConvertCandidate(string value)
    {
        if (!value.Contains('点'))
        {
            return ConvertInteger(value);
        }

        return string.Join('.', value.Split('点').Select(ConvertInteger));
    }

    private static string ConvertInteger(string value)
    {
        if (!value.Any(IsUnitCharacter))
        {
            var digits = new StringBuilder(value.Length);
            foreach (var character in value)
            {
                digits.Append(char.IsAsciiDigit(character) ? character : ToDigit(character));
            }

            return digits.ToString();
        }

        long total = 0;
        long section = 0;
        long number = 0;
        foreach (var character in value)
        {
            if (char.IsAsciiDigit(character) || ChineseDigits.Contains(character))
            {
                number = (number * 10) + (char.IsAsciiDigit(character) ? character - '0' : ToDigit(character) - '0');
                continue;
            }

            var unit = UnitValue(character);
            if (unit < 10_000)
            {
                section += (number == 0 ? 1 : number) * unit;
            }
            else
            {
                section += number;
                total += (section == 0 ? 1 : section) * unit;
                section = 0;
            }

            number = 0;
        }

        return (total + section + number).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static char ToDigit(char character)
    {
        return character switch
        {
            '零' or '〇' => '0',
            '一' => '1',
            '二' or '两' => '2',
            '三' => '3',
            '四' => '4',
            '五' => '5',
            '六' => '6',
            '七' => '7',
            '八' => '8',
            '九' => '9',
            _ => throw new InvalidOperationException($"Unsupported Chinese digit: {character}")
        };
    }

    private static long UnitValue(char character)
    {
        return character switch
        {
            '十' => 10,
            '百' => 100,
            '千' => 1_000,
            '万' => 10_000,
            '亿' => 100_000_000,
            _ => throw new InvalidOperationException($"Unsupported Chinese number unit: {character}")
        };
    }

    private static bool IsDigitCharacter(char character) => char.IsAsciiDigit(character) || ChineseDigits.Contains(character);

    private static bool IsUnitCharacter(char character) => SmallUnits.Contains(character) || LargeUnits.Contains(character);

    private static bool IsChineseNumberCharacter(char character) => ChineseDigits.Contains(character) || IsUnitCharacter(character) || character == '点';

    private static int PreviousNonWhitespaceIndex(string text, int index)
    {
        while (index >= 0 && char.IsWhiteSpace(text[index]))
        {
            index--;
        }

        return index;
    }

    private static int NextNonWhitespaceIndex(string text, int index)
    {
        while (index < text.Length && char.IsWhiteSpace(text[index]))
        {
            index++;
        }

        return index < text.Length ? index : -1;
    }

    private static bool IsCjk(char character)
    {
        return character is >= '\u3400' and <= '\u9fff';
    }
}
