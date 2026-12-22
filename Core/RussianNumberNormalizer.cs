using System.Globalization;
using System.Text;

namespace Egoist.Voice.Core;

/// <summary>
/// Inverse text normalization for Russian numerals: "двадцать пять" becomes 25.
/// </summary>
/// <remarks>
/// Deliberately a hand-written finite walk rather than a WFST or a neural tagger. The measured
/// contribution of number normalization is about 0.7 percentage points of WER, which does not
/// justify a Python dependency in the installer — and a rule that fires wrongly is far more
/// annoying than one that fires rarely, so ambiguous cases are left as words on purpose.
/// </remarks>
public static class RussianNumberNormalizer
{
    private static readonly Dictionary<string, long> Units = new(StringComparer.Ordinal)
    {
        ["ноль"] = 0, ["нуль"] = 0,
        ["один"] = 1, ["одна"] = 1, ["одно"] = 1, ["одну"] = 1,
        ["два"] = 2, ["две"] = 2,
        ["три"] = 3, ["четыре"] = 4, ["пять"] = 5, ["шесть"] = 6,
        ["семь"] = 7, ["восемь"] = 8, ["девять"] = 9,
        ["десять"] = 10, ["одиннадцать"] = 11, ["двенадцать"] = 12, ["тринадцать"] = 13,
        ["четырнадцать"] = 14, ["пятнадцать"] = 15, ["шестнадцать"] = 16,
        ["семнадцать"] = 17, ["восемнадцать"] = 18, ["девятнадцать"] = 19,
        ["двадцать"] = 20, ["тридцать"] = 30, ["сорок"] = 40, ["пятьдесят"] = 50,
        ["шестьдесят"] = 60, ["семьдесят"] = 70, ["восемьдесят"] = 80, ["девяносто"] = 90,
        ["сто"] = 100, ["двести"] = 200, ["триста"] = 300, ["четыреста"] = 400,
        ["пятьсот"] = 500, ["шестьсот"] = 600, ["семьсот"] = 700,
        ["восемьсот"] = 800, ["девятьсот"] = 900
    };

    private static readonly Dictionary<string, long> Scales = new(StringComparer.Ordinal)
    {
        ["тысяча"] = 1_000, ["тысячи"] = 1_000, ["тысяч"] = 1_000, ["тысячу"] = 1_000,
        ["миллион"] = 1_000_000, ["миллиона"] = 1_000_000, ["миллионов"] = 1_000_000,
        ["миллиард"] = 1_000_000_000, ["миллиарда"] = 1_000_000_000, ["миллиардов"] = 1_000_000_000
    };

    private static readonly Dictionary<string, long> OrdinalDays = BuildOrdinalDays();

    private static readonly Dictionary<string, int> LastDayByMonth = new(StringComparer.Ordinal)
    {
        ["января"] = 31, ["февраля"] = 29, ["марта"] = 31, ["апреля"] = 30,
        ["мая"] = 31, ["июня"] = 30, ["июля"] = 31, ["августа"] = 31,
        ["сентября"] = 30, ["октября"] = 31, ["ноября"] = 30, ["декабря"] = 31
    };

    private static readonly HashSet<string> PercentWords = new(StringComparer.Ordinal)
    {
        "процент", "процента", "процентов"
    };

    private static readonly HashSet<string> AmbiguousAlone = new(StringComparer.Ordinal)
    {
        "один", "одна", "одно", "одну"
    };

    // Формы родительного падежа разбираются только после явной границы диапазона.
    // Иначе «один из двух» и «с одной стороны» потеряют естественное написание.
    private static readonly Dictionary<string, long> RangeUnits = new(StringComparer.Ordinal)
    {
        ["нуля"] = 0, ["ноля"] = 0, ["одного"] = 1, ["одной"] = 1, ["двух"] = 2,
        ["трех"] = 3, ["четырех"] = 4, ["пяти"] = 5, ["шести"] = 6, ["семи"] = 7,
        ["восьми"] = 8, ["девяти"] = 9, ["десяти"] = 10, ["одиннадцати"] = 11,
        ["двенадцати"] = 12, ["тринадцати"] = 13, ["четырнадцати"] = 14, ["пятнадцати"] = 15,
        ["шестнадцати"] = 16, ["семнадцати"] = 17, ["восемнадцати"] = 18, ["девятнадцати"] = 19,
        ["двадцати"] = 20, ["тридцати"] = 30, ["сорока"] = 40, ["пятидесяти"] = 50,
        ["шестидесяти"] = 60, ["семидесяти"] = 70, ["восьмидесяти"] = 80, ["девяноста"] = 90,
        ["ста"] = 100, ["двухсот"] = 200, ["трехсот"] = 300, ["четырехсот"] = 400,
        ["пятисот"] = 500, ["шестисот"] = 600, ["семисот"] = 700, ["восьмисот"] = 800,
        ["девятисот"] = 900
    };

    // Профиль v4 вызывает нормализацию для обеих версий фразы. Пока не встретилось
    // хотя бы одно числительное, не создаём список токенов и копии слов.
    private static readonly Dictionary<(int Length, char First), string[]> NumberWords =
        Units.Keys.Concat(RangeUnits.Keys).Concat(Scales.Keys).Concat(OrdinalDays.Keys)
            .GroupBy(word => (word.Length, word[0]))
            .ToDictionary(group => group.Key, group => group.ToArray());

    private static bool ContainsNumberWord(ReadOnlySpan<char> text, out bool hasDigits)
    {
        hasDigits = false;
        for (var i = 0; i < text.Length;)
        {
            if (!char.IsLetter(text[i]))
            {
                hasDigits |= char.IsAsciiDigit(text[i]);
                i++;
                continue;
            }
            var start = i++;
            while (i < text.Length && char.IsLetter(text[i])) i++;
            var word = text[start..i];
            if (!NumberWords.TryGetValue((word.Length, char.ToLowerInvariant(word[0])), out var candidates))
                continue;
            // Полный разбор сводит «ё» к «е», например в «четвёртое».
            if (word.IndexOfAny('ё', 'Ё') >= 0) return true;
            foreach (var candidate in candidates)
                if (word.Equals(candidate, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public static string Normalize(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }
        if (text.Contains("~~~", StringComparison.Ordinal)) return text;
        var opening = text.IndexOf('`');
        if (opening < 0) return NormalizeSpeech(text);

        // Отделяем фрагменты кода до разбора числительных, включая многострочные блоки.
        var result = new StringBuilder(text.Length);
        int start = 0;
        while (opening >= 0)
        {
            result.Append(NormalizeSpeech(text[start..opening]));
            var end = opening + 1;
            while (end < text.Length && text[end] == '`') end++;
            var width = end - opening;
            // Серия другой длины внутри литерала относится к самому коду.
            int close;
            do
            {
                close = text.IndexOf('`', end);
                if (close < 0) return result.Append(text.AsSpan(opening)).ToString();
                end = close + 1;
                while (end < text.Length && text[end] == '`') end++;
            } while (end - close != width);
            start = end;
            result.Append(text.AsSpan(opening, start - opening));
            opening = text.IndexOf('`', start);
        }
        return result.Append(NormalizeSpeech(text[start..])).ToString();
    }

    private static string NormalizeSpeech(string text)
    {
        if (!ContainsNumberWord(text, out var hasDigits))
        {
            return hasDigits ? SpokenRatioNormalizer.Normalize(text) : text;
        }

        var tokens = Tokenize(text);
        var builder = new StringBuilder(text.Length);
        var index = 0;

        while (index < tokens.Count)
        {
            var token = tokens[index];
            if (!token.IsWord)
            {
                builder.Append(token.Text);
                index++;
                continue;
            }

            if (TryAppendOrdinalDate(tokens, index, builder, out var dayLength))
            {
                index += dayLength;
                continue;
            }

            if (TryAppendExplicitDecimal(tokens, index, builder, out var expressionLength) ||
                TryAppendExplicitCode(tokens, index, builder, out expressionLength))
            {
                index += expressionLength;
                continue;
            }

            if (TryReadCardinal(tokens, index, out var value, out var length))
            {
                builder.Append(value.ToString(CultureInfo.InvariantCulture));
                index += length;

                if (TryReadPercent(tokens, index, out var percentLength))
                {
                    builder.Append(" %");
                    index += percentLength;
                }
                continue;
            }

            builder.Append(token.Text);
            index++;
        }

        return SpokenRatioNormalizer.Normalize(builder.ToString());
    }

    private static readonly HashSet<string> StandaloneScales = new(StringComparer.Ordinal)
    {
        "тысяча", "тысячу", "миллион", "миллиард"
    };

    private static bool IsQuantity(IReadOnlyList<Token> tokens, int start)
    {
        // Отдельная диктовка числа, в том числе с пунктуацией второй головы.
        if (start <= 1 && tokens.Count - start <= 2 &&
            (start == 0 || IsBorder(tokens[0])) &&
            (start + 1 == tokens.Count || IsBorder(tokens[start + 1]))) return true;

        var before = start >= 2 && IsListSeparator(tokens[start - 1]) ? tokens[start - 2].Normalized : "";
        var after = start + 2 < tokens.Count && IsListSeparator(tokens[start + 1]) ? tokens[start + 2].Normalized : "";
        if (SpokenRatioNormalizer.IsExplicitSeparator(before) && start >= 3 && HasOperand(tokens, start - 3, beforeSeparator: true) ||
            SpokenRatioNormalizer.IsExplicitSeparator(after) && start + 3 < tokens.Count && HasOperand(tokens, start + 3, beforeSeparator: false))
            return true;
        if (after == "из" || before == "ни") return false;
        if (Units.ContainsKey(before) || Units.ContainsKey(after)) return true;
        if (before is "номер" or "код" or "цифра" or "число" or "версия" or "шаг" or "пункт" or "этаж"
            or "страница" or "равно" or "плюс" or "минус") return true;
        if (before is "введи" or "запиши" && tokens[start].Normalized == "один" && after == "") return true;
        if (after is "плюс" or "минус" or "равно") return true;
        return after is "рубль" or "рублей" or "доллар" or "долларов" or "евро" or "юань" or "юаней"
            or "секунда" or "секунду" or "секунд" or "минута" or "минуту" or "минут" or "час" or "часов"
            or "день" or "дней" or "неделя" or "неделю" or "недель" or "месяц" or "месяцев" or "год" or "лет"
            or "миллисекунда" or "миллисекунду" or "миллисекунд" or "метр" or "метров" or "километр" or "километров"
            or "грамм" or "граммов" or "килограмм" or "килограммов" or "литр" or "литров" or "штука" or "штуку" or "штук"
            or "файл" or "файлов" or "страница" or "страницу" or "страниц" or "билет" or "билетов" or "человек"
            or "сообщение" or "сообщений" or "слово" or "слов" or "символ" or "символов" or "балл" or "баллов";

        static bool IsBorder(Token t) => !t.IsWord && t.Text.All(c => char.IsWhiteSpace(c) || char.IsPunctuation(c));
        static bool IsListSeparator(Token t) => IsHorizontalSpace(t) || (!t.IsWord && t.Text.AsSpan().Trim(' ').SequenceEqual(","));
        static bool HasOperand(IReadOnlyList<Token> tokens, int index, bool beforeSeparator)
        {
            if (IsHorizontalSpace(tokens[index])) index += beforeSeparator ? -1 : 1;
            if (index < 0 || index >= tokens.Count) return false;
            var token = tokens[index];
            if (token.IsWord)
                return Units.ContainsKey(token.Normalized) || StandaloneScales.Contains(token.Normalized);
            var digits = token.Text.AsSpan().Trim();
            return !digits.IsEmpty && char.IsAsciiDigit(beforeSeparator ? digits[^1] : digits[0]);
        }
    }

    private static readonly HashSet<string> OrdinalUnitPrefixes = new(StringComparer.Ordinal)
    {
        "перв", "втор", "трет", "четверт", "пят", "шест", "седьм", "восьм", "девят"
    };

    private static bool TryReadCardinal(
        IReadOnlyList<Token> tokens, int start, out long value, out int length, bool allowAmbiguousOne = false)
    {
        value = 0;
        length = 0;

        long total = 0;
        long group = 0;
        var consumed = 0;
        var consumedBeforeGroup = 0;
        var sawNumber = false;
        var wordCount = 0;
        var lastMagnitude = long.MaxValue;
        var lastScale = long.MaxValue;
        var range = start >= 2 && start < tokens.Count && IsHorizontalSpace(tokens[start - 1]) &&
            tokens[start - 2].Normalized is "от" or "до" && RangeUnits.ContainsKey(tokens[start].Normalized);
        var units = range ? RangeUnits : Units;

        for (var index = start; index < tokens.Count; index++)
        {
            var token = tokens[index];
            if (!token.IsWord)
            {
                // A single space is part of a numeral phrase; punctuation ends it.
                if (sawNumber && IsHorizontalSpace(token))
                {
                    continue;
                }
                break;
            }

            var word = token.Normalized;
            if (units.TryGetValue(word, out var unit))
            {
                // Magnitudes have to strictly decrease inside one number: "двадцать пять" is 25,
                // but "пять пять" is somebody reading digits aloud and must stay two numbers.
                var magnitude = Magnitude(unit);
                if (magnitude >= lastMagnitude || (unit == 0 && sawNumber))
                {
                    break;
                }

                // Числа от 10 до 19 уже содержат единицы и закрывают группу разрядов.
                lastMagnitude = unit is >= 10 and < 20 ? 1 : magnitude;
                group += unit;
                sawNumber = true;
                wordCount++;
                consumed = index - start + 1;
                continue;
            }

            if (Scales.TryGetValue(word, out var scale))
            {
                // В «от двух до трёх тысяч» масштаб относится ко всему диапазону.
                // Оставляем его на месте, чтобы не получить «от 2 до 3000».
                if (range) break;
                // Явный ноль не означает неявную единицу перед масштабом.
                if (sawNumber && group == 0 && lastMagnitude == 1) break;
                if (scale < lastScale && (sawNumber || StandaloneScales.Contains(word)))
                {
                    group = group == 0 ? 1 : group;
                    total += group * scale;
                    group = 0;
                    lastMagnitude = long.MaxValue;
                    lastScale = scale;
                    sawNumber = true;
                    wordCount++;
                    consumed = index - start + 1;
                    consumedBeforeGroup = consumed;
                    continue;
                }

                // Неубывающий масштаб («два миллиона три миллиона»): начатая группа относится к
                // следующему числу, откатываем её до границы предыдущего масштаба.
                if (total > 0 && group > 0)
                {
                    group = 0;
                    consumed = consumedBeforeGroup;
                }
                break;
            }

            // Не обрываем составные порядковые вне дат («двадцать первый век» → не «20 первый век»).
            if (sawNumber && lastMagnitude == 10 && group >= 20 && IsOrdinalUnitWord(word))
            {
                return false;
            }

            break;
        }

        if (!sawNumber)
        {
            return false;
        }

        if (range && total + group == 1)
        {
            var next = SkipWhitespace(tokens, start + consumed);
            var following = next < tokens.Count ? tokens[next].Normalized : "";
            var paired = following == "до" && next + 2 < tokens.Count && IsHorizontalSpace(tokens[next + 1]) &&
                RangeUnits.ContainsKey(tokens[next + 2].Normalized);
            if (tokens[start - 2].Normalized == "до")
            {
                var prior = start - 4;
                if (prior >= 2 && tokens[prior].Normalized is "дней" or "часов" or "минут" or "секунд" or "недель" or "месяцев" or "лет"
                    && IsHorizontalSpace(tokens[prior - 1])) prior -= 2;
                paired = prior >= 0 && IsHorizontalSpace(tokens[start - 3]) && RangeUnits.ContainsKey(tokens[prior].Normalized);
            }
            if (following == "из" || (!paired && following is not ("процента" or "рубля" or "доллара"
                or "дня" or "часа" or "минуты" or "секунды" or "недели" or "месяца" or "года"
                or "метра" or "километра" or "грамма" or "килограмма" or "литра" or "файла" or "балла"
                or "тысячи" or "миллиона" or "миллиарда")))
                return false;
        }

        if (!allowAmbiguousOne && wordCount == 1 &&
            (AmbiguousAlone.Contains(tokens[start].Normalized) || StandaloneScales.Contains(tokens[start].Normalized)) &&
            !TryReadPercent(tokens, start + consumed, out _) && !IsQuantity(tokens, start))
        {
            return false;
        }

        value = total + group;
        length = consumed;
        return true;
    }

    private static bool IsOrdinalUnitWord(string normalizedWord)
    {
        if (normalizedWord.Length < 5 || Units.ContainsKey(normalizedWord))
            return false;
        foreach (var prefix in OrdinalUnitPrefixes)
        {
            if (!normalizedWord.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var suffix = normalizedWord.AsSpan(prefix.Length);
            if (suffix is "ый" or "ой" or "ий" or "ая" or "ья" or "ое" or "ье" or "ого" or "его" or "ьего"
                or "ому" or "ему" or "ьему" or "ым" or "им" or "ьим" or "ом" or "ем" or "ьем"
                or "ую" or "ью" or "ьей" or "ьею" or "ые" or "ие" or "ьи" or "ых" or "их" or "ьих")
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Order of magnitude of a numeral: 900 → 100, 40 → 10, 7 → 1.</summary>
    private static long Magnitude(long unit) => unit switch
    {
        >= 100 => 100,
        >= 10 => 10,
        _ => 1
    };

    private static bool TryAppendExplicitDecimal(
        IReadOnlyList<Token> tokens, int start, StringBuilder output, out int length)
    {
        length = 0;
        var sign = tokens[start].Normalized switch
        {
            "минус" => "-",
            "плюс" => "+",
            _ => string.Empty
        };
        var wholeIndex = sign.Length == 0 ? start : SkipWhitespace(tokens, start + 1);
        if (!TryReadCardinal(tokens, wholeIndex, out var whole, out var wholeLength, allowAmbiguousOne: true))
        {
            return false;
        }

        var separator = SkipWhitespace(tokens, wholeIndex + wholeLength);
        if (separator >= tokens.Count || tokens[separator].Normalized is not ("целая" or "целых"))
        {
            return false;
        }

        var numeratorIndex = SkipWhitespace(tokens, separator + 1);
        if (!TryReadCardinal(tokens, numeratorIndex, out var numerator, out var numeratorLength, allowAmbiguousOne: true))
        {
            return false;
        }

        var denominatorIndex = SkipWhitespace(tokens, numeratorIndex + numeratorLength);
        if (denominatorIndex >= tokens.Count)
        {
            return false;
        }

        var (denominator, precision) = tokens[denominatorIndex].Normalized switch
        {
            "десятая" or "десятых" => (10, "D1"),
            "сотая" or "сотых" => (100, "D2"),
            "тысячная" or "тысячных" => (1000, "D3"),
            _ => (0, string.Empty)
        };
        if (denominator == 0)
        {
            return false;
        }

        length = denominatorIndex - start + 1;
        if (numerator >= 0 && numerator < denominator)
        {
            output.Append(sign).Append(whole.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(numerator.ToString(precision, CultureInfo.InvariantCulture));
            if (TryReadPercent(tokens, start + length, out var percentLength))
            {
                output.Append(" %");
                length += percentLength;
            }
        }
        else
        {
            AppendOriginal(tokens, start, denominatorIndex + 1, output);
        }
        return true;
    }

    private static bool TryAppendExplicitCode(
        IReadOnlyList<Token> tokens, int start, StringBuilder output, out int length)
    {
        length = 0;
        if (tokens[start].Normalized != "код")
        {
            return false;
        }

        var first = SkipWhitespace(tokens, start + 1);
        var digits = new StringBuilder();
        var end = first;
        for (var index = first;
             index < tokens.Count && Units.TryGetValue(tokens[index].Normalized, out var value) && value < 10;
             index = SkipWhitespace(tokens, end))
        {
            digits.Append((char)('0' + value));
            end = index + 1;
        }
        if (digits.Length < 3)
        {
            return false;
        }

        AppendOriginal(tokens, start, first, output);
        output.Append(digits);
        length = end - start;
        return true;
    }

    private static bool IsHorizontalSpace(Token token) =>
        !token.IsWord && token.Text.AsSpan().IsWhiteSpace() &&
        token.Text.AsSpan().IndexOfAny("\r\n\v\f\u0085\u2028\u2029".AsSpan()) < 0;

    private static int SkipWhitespace(IReadOnlyList<Token> tokens, int index)
    {
        while (index < tokens.Count && IsHorizontalSpace(tokens[index]))
        {
            index++;
        }
        return index;
    }

    private static void AppendOriginal(IReadOnlyList<Token> tokens, int start, int end, StringBuilder output)
    {
        for (var index = start; index < end; index++)
        {
            output.Append(tokens[index].Text);
        }
    }

    private static bool TryAppendOrdinalDate(
        IReadOnlyList<Token> tokens,
        int start,
        StringBuilder output,
        out int length)
    {
        length = 0;

        var day = ReadOrdinalDay(tokens, start, out var dayTokens);
        if (day == 0)
        {
            return false;
        }

        var next = SkipWhitespace(tokens, start + dayTokens);

        if (next >= tokens.Count || !tokens[next].IsWord ||
            !LastDayByMonth.TryGetValue(tokens[next].Normalized, out var lastDay))
        {
            return false;
        }

        length = next - start + 1;
        if (day <= lastDay)
        {
            output.Append(day.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(tokens[next].Text);
        }
        else
        {
            // Сохраняем ошибочную дату целиком, включая пробелы и исходный регистр.
            AppendOriginal(tokens, start, next + 1, output);
        }
        return true;
    }

    /// <summary>
    /// Reads a day-of-month ordinal, single- or two-word.
    /// </summary>
    /// <remarks>
    /// Two-word ordinals used to be dropped from the lookup entirely, so "двадцать первое июля"
    /// went through the cardinal branch for "двадцать" and the date branch for "первое июля" and
    /// came out as "20 1 июля" — corrupted text, not a missed opportunity.
    /// </remarks>
    private static long ReadOrdinalDay(IReadOnlyList<Token> tokens, int start, out int tokenCount)
    {
        tokenCount = 0;
        if (!tokens[start].IsWord)
        {
            return 0;
        }

        if (Tens.TryGetValue(tokens[start].Normalized, out var tens))
        {
            var next = SkipWhitespace(tokens, start + 1);

            if (next < tokens.Count &&
                tokens[next].IsWord &&
                OrdinalDays.TryGetValue(tokens[next].Normalized, out var ones) &&
                ones < 10)
            {
                tokenCount = next - start + 1;
                return tens + ones;
            }

            return 0;
        }

        if (OrdinalDays.TryGetValue(tokens[start].Normalized, out var day))
        {
            tokenCount = 1;
            return day;
        }

        return 0;
    }

    /// <summary>Cardinal tens that can lead a compound ordinal day.</summary>
    private static readonly Dictionary<string, long> Tens = new(StringComparer.Ordinal)
    {
        ["двадцать"] = 20,
        ["тридцать"] = 30
    };

    private static bool TryReadPercent(IReadOnlyList<Token> tokens, int start, out int length)
    {
        length = 0;
        var index = SkipWhitespace(tokens, start);

        if (index >= tokens.Count || !tokens[index].IsWord || !PercentWords.Contains(tokens[index].Normalized))
        {
            return false;
        }

        length = index - start + 1;
        return true;
    }

    private static Dictionary<string, long> BuildOrdinalDays()
    {
        var entries = new (string Word, long Value)[]
        {
            ("первое", 1), ("первого", 1),
            ("второе", 2), ("второго", 2),
            ("третье", 3), ("третьего", 3),
            ("четвёртое", 4), ("четвёртого", 4),
            ("пятое", 5), ("пятого", 5),
            ("шестое", 6), ("шестого", 6),
            ("седьмое", 7), ("седьмого", 7),
            ("восьмое", 8), ("восьмого", 8),
            ("девятое", 9), ("девятого", 9),
            ("десятое", 10), ("десятого", 10),
            ("одиннадцатое", 11), ("одиннадцатого", 11),
            ("двенадцатое", 12), ("двенадцатого", 12),
            ("тринадцатое", 13), ("тринадцатого", 13),
            ("четырнадцатое", 14), ("четырнадцатого", 14),
            ("пятнадцатое", 15), ("пятнадцатого", 15),
            ("шестнадцатое", 16), ("шестнадцатого", 16),
            ("семнадцатое", 17), ("семнадцатого", 17),
            ("восемнадцатое", 18), ("восемнадцатого", 18),
            ("девятнадцатое", 19), ("девятнадцатого", 19),
            ("двадцатое", 20), ("двадцатого", 20),
            ("тридцатое", 30), ("тридцатого", 30)
        };

        var map = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (word, value) in entries)
        {
            map[Fold(word)] = value;
        }
        return map;
    }

    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>(text.Length / 4);
        for (var start = 0; start < text.Length;)
        {
            var isWord = char.IsLetter(text[start]);
            var end = start + 1;
            while (end < text.Length && char.IsLetter(text[end]) == isWord) end++;
            tokens.Add(Token.Create(text[start..end], isWord));
            start = end;
        }

        return tokens;
    }

    private static string Fold(string value) => value.ToLowerInvariant().Replace('ё', 'е');

    private readonly record struct Token(string Text, string Normalized, bool IsWord)
    {
        internal static Token Create(string text, bool isWord) =>
            new(text, isWord ? Fold(text) : text, isWord);
    }
}
