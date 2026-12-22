using System.Text;
using System.Text.RegularExpressions;

namespace Egoist.Voice.Core;

internal static partial class SpokenRatioNormalizer
{
    private const string HorizontalSpace = @"[\t\p{Zs}]";

    [GeneratedRegex(@"(?<![0-9])([0-9]+)(?:" + HorizontalSpace + @"+(на|слеш|слэш|дробь|тире)" + HorizontalSpace + @"+|" +
        HorizontalSpace + @"*[-–—]" + HorizontalSpace + @"*)([0-9]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Candidate();

    [GeneratedRegex(@"\b(?:график(?:а|е|и|ом|у)?|расписани[еяию]|режим(?:а|е|ом|у)?|" +
        @"смен[аыуе]|работа(?:ю|ем|ет|ют|ешь|ть|л|ла|ли)?|круглосуточно|доступ(?:ен|на|но|ны)|поддержка|" +
        @"на связи|онлайн|дежурим|дежурство|посменно|открыт[аыо]?)" +
        HorizontalSpace + @"*[:–—-]?" + HorizontalSpace + @"*\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ScheduleContext();

    [GeneratedRegex(@"\A" + HorizontalSpace + @"+(?:м|см|мм|км|дюйм\p{L}*|пиксел\p{L}*|сантиметр\p{L}*|" +
        @"миллиметр\p{L}*|метр\p{L}*|секунд\p{L}*|минут\p{L}*|час\p{L}*|дня|дней|недел\p{L}*|" +
        @"сек|мин|мс|кг|грамм\p{L}*|литр\p{L}*|равно|умножить|разделить)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MeasurementOrMath();

    internal static bool IsExplicitSeparator(ReadOnlySpan<char> value) =>
        value.Equals("слеш", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("слэш", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("дробь", StringComparison.OrdinalIgnoreCase);

    internal static string Normalize(string text)
    {
        if (text.Length < 3 || !text.AsSpan().ContainsAnyInRange('0', '9') ||
            text.AsSpan().IndexOfAny("нНсСдДтТ-–—") < 0) return text;

        StringBuilder? output = null;
        var copied = 0;
        for (var match = Candidate().Match(text); match.Success; match = match.NextMatch())
        {
            if (!DictationWordBoundary.IsStandalone(text, match.Index, match.Length))
                continue;

            var left = match.Groups[1].ValueSpan;
            var right = match.Groups[3].ValueSpan;
            var separator = match.Groups[2].ValueSpan;
            if (!IsExplicitSeparator(separator) && !IsSchedule(text, match, left, right, separator))
                continue;

            output ??= new StringBuilder(text.Length);
            output.Append(text.AsSpan(copied, match.Index - copied)).Append(left).Append('/').Append(right);
            copied = match.Index + match.Length;
        }

        return output is null ? text : output.Append(text.AsSpan(copied)).ToString();
    }

    private static bool IsSchedule(string text, Match match, ReadOnlySpan<char> left, ReadOnlySpan<char> right,
        ReadOnlySpan<char> separator)
    {
        if (!(left is "24" && right is "7" || left is "5" or "2" && right is "2"))
            return false;

        var before = text.AsSpan(0, match.Index);
        var after = text.AsSpan(match.Index + match.Length);
        if (MeasurementOrMath().IsMatch(after)) return false;

        // «На» неоднозначно вне короткой диктовки и рядом со словами о графике.
        // Дефис и «тире» требуют такого контекста даже для известных пар.
        return ScheduleContext().IsMatch(before) ||
            separator.Equals("на", StringComparison.OrdinalIgnoreCase) &&
            before.Trim().TrimEnd("«“\"'(".AsSpan()).IsEmpty &&
            after.Trim().TrimStart("»”\"').!?,;:…".AsSpan()).Trim().IsEmpty;
    }

}
