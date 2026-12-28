using System.Text;
using System.Text.RegularExpressions;

namespace Egoist.Voice.Core;

public static partial class TranscriptNormalizer
{
    private static readonly HashSet<string> NonAdversativeBeforeA = new(StringComparer.OrdinalIgnoreCase)
    {
        "план", "плана", "плане", "плану", "пункт", "пункта", "пункте", "пункту",
        "буква", "буквы", "букве", "букву", "буквой",
        "витамин", "витамина", "витамину", "витамином",
        "класс", "класса", "классе", "классу",
        "сектор", "сектора", "секторе", "сектору",
        "группа", "группы", "группе", "группу",
        "блок", "блока", "блоке", "блоку",
        "модель", "модели", "моделью",
        "вариант", "варианта", "варианте", "варианту",
        "раздел", "раздела", "разделе", "разделу",
        "категория", "категории", "категорию", "типа"
    };

    private static readonly string[] QuestionStarters =
    [
        "are you sure",
        "ты уверен", "вы уверены", "ты готов", "вы готовы", "ты согласен", "вы согласны",
        "ты можешь", "вы можете", "ты сможешь", "вы сможете", "ты хочешь", "вы хотите", "ты будешь", "вы будете",
        "как дела", "как поживаешь", "как ты", "как вы", "как настроение", "как успехи",
        "как думаешь", "как считаешь", "как это работает", "как это сделать", "как пройти", "как найти", "как понять", "как получить",
        "что думаешь", "что скажешь", "что случилось", "что произошло", "что нового", "что это", "что за", "что делать", "что происходит",
        "почему", "зачем", "откуда", "куда", "где", "сколько",
        "можно ли", "правда ли", "неужели", "разве",
        "кто это", "кто там", "кто такой", "кто такая", "кто такие"
    ];

    public static string Normalize(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        var paragraphs = ParagraphBreakRegex()
            .Split(input.Trim())
            .Select(NormalizeParagraph)
            .Where(paragraph => paragraph.Length > 0);

        return string.Join(Environment.NewLine + Environment.NewLine, paragraphs);
    }

    /// <summary>
    /// Single line breaks survive normalization. They used to be collapsed into spaces along with
    /// every other whitespace run, which silently undid the "new line" voice command.
    /// </summary>
    private static string NormalizeParagraph(string input)
    {
        var lines = LineBreakRegex()
            .Split(input.Trim())
            .Select(NormalizeLine)
            .Where(line => line.Length > 0)
            .ToArray();

        if (lines.Length == 0)
        {
            return string.Empty;
        }

        lines[0] = Capitalize(lines[0]);
        return string.Join(Environment.NewLine, lines);
    }

    private static string NormalizeLine(string input)
    {
        var text = WhitespaceRegex().Replace(input.Trim(), " ");
        text = SpaceBeforePunctuationRegex().Replace(text, "$1");
        text = SpaceAfterOpeningBracketRegex().Replace(text, "$1");
        text = SpaceBeforeClosingBracketRegex().Replace(text, "$1");

        text = NormalizeCommonOrthography(text);
        text = NormalizeRussianHyphens(text);
        text = NormalizeRussianPunctuation(text);
        text = NormalizeSentenceQuestions(text);

        return CapitalizeSentenceStarts(text);
    }

    private static string NormalizeCommonOrthography(string text)
    {
        // в общем / вообщем
        text = OrthoVoobshemRegex().Replace(text, static match => PreserveCase(match.Value, "в общем"));
        // вкратце / в крации / вкрации
        text = OrthoVkratseRegex().Replace(text, static match => PreserveCase(match.Value, "вкратце"));
        // как будто (не через дефис)
        text = OrthoKakBudtoRegex().Replace(text, static match => PreserveCase(match.Value, "как будто"));
        // приставки з-/с-
        text = OrthoSdelatRegex().Replace(text, static match => PreserveCase(match.Value, "с" + match.Groups[1].Value));
        text = OrthoZdesRegex().Replace(text, static match => PreserveCase(match.Value, "з" + match.Groups[1].Value));
        text = OrthoSzadiRegex().Replace(text, static match => PreserveCase(match.Value, "с" + match.Groups[1].Value));
        // частые акустические искажения и опечатки
        text = OrthoParallelRegex().Replace(text, static match => PreserveCase(match.Value, "параллельн" + match.Groups[1].Value));
        text = OrthoRaspoznavRegex().Replace(text, static match => PreserveCase(match.Value, "распознаван" + match.Groups[1].Value));
        text = OrthoGramotnRegex().Replace(text, static match => PreserveCase(match.Value, "грамотн" + match.Groups[1].Value));
        text = OrthoAgentstvRegex().Replace(text, static match => PreserveCase(match.Value, "агентств" + match.Groups[1].Value));
        text = OrthoSimpatichnRegex().Replace(text, static match => PreserveCase(match.Value, "симпатичн" + match.Groups[1].Value));
        text = OrthoKardinalnRegex().Replace(text, static match => PreserveCase(match.Value, "кардинальн" + match.Groups[1].Value));
        text = OrthoBudushRegex().Replace(text, static match => PreserveCase(match.Value, "будущ" + match.Groups[1].Value));
        text = OrthoIncidentRegex().Replace(text, static match => PreserveCase(match.Value, "инцидент" + match.Groups[1].Value));
        text = OrthoPrecedentRegex().Replace(text, static match => PreserveCase(match.Value, "прецедент" + match.Groups[1].Value));
        text = OrthoScreenshotRegex().Replace(text, static match => PreserveCase(match.Value, "скриншот"));
        text = OrthoTranskribRegex().Replace(text, static match => PreserveCase(match.Value, "транскриб" + match.Groups[1].Value));

        return text;
    }

    private static string NormalizeRussianHyphens(string text)
    {
        // из-за, из-под
        text = HyphenIzRegex().Replace(text, static match =>
            PreserveCase(match.Value, $"{match.Groups[1].Value}-{match.Groups[2].Value}"));

        // всё-таки / все-таки
        text = HyphenVseTakiRegex().Replace(text, static match => PreserveCase(match.Value, "всё-таки"));

        // по-русски, по-английски, по-немецки, по-французски
        text = HyphenPoLangRegex().Replace(text, static match =>
            PreserveCase(match.Value, $"{match.Groups[1].Value}-{match.Groups[2].Value}"));

        // Формы на -ому/-ему бывают наречиями («сделай по-новому») и определениями
        // («по новому закону»). Склеиваем только перед границей фразы или в нескольких
        // синтаксически явных продолжениях; неизвестная именная группа остаётся нетронутой.
        text = HyphenPoOmuRegex().Replace(text, static match =>
            PreserveCase(match.Value, $"{match.Groups[1].Value}-{match.Groups[2].Value}"));
        text = HyphenPoChelovechRegex().Replace(text, static match =>
            PreserveCase(match.Value, $"{match.Groups[1].Value}-{match.Groups[2].Value}"));

        // Парные и устойчивые наречия через дефис
        text = HyphenChutChutRegex().Replace(text, static match => PreserveCase(match.Value, "чуть-чуть"));
        text = HyphenDavnymDavnoRegex().Replace(text, static match => PreserveCase(match.Value, "давным-давно"));
        text = HyphenMaloPomaluRegex().Replace(text, static match => PreserveCase(match.Value, "мало-помалу"));
        text = HyphenTochVTochRegex().Replace(text, static match => PreserveCase(match.Value, "точь-в-точь"));
        text = HyphenKakNikakRegex().Replace(text, static match => PreserveCase(match.Value, "как-никак"));
        text = HyphenDeFactoRegex().Replace(text, static match =>
            PreserveCase(match.Value, $"{match.Groups[1].Value}-{match.Groups[2].Value}"));

        // Постфикс -то (исключаем «если/раз так то», чтобы не ломать условное «если так, то...»)
        text = HyphenPostfixToRegex().Replace(text, static match => $"{match.Groups[1].Value}-то");
        text = HyphenTakToRegex().Replace(text, static match => $"{match.Groups[1].Value}-то");

        // Постфикс -нибудь
        text = HyphenPostfixNibudRegex().Replace(text, static match => $"{match.Groups[1].Value}-нибудь");

        // Постфикс -либо
        text = HyphenPostfixLiboRegex().Replace(text, static match => $"{match.Groups[1].Value}-либо");

        // Префикс кое-
        text = HyphenPrefixKoeRegex().Replace(text, static match => $"{match.Groups[1].Value}-{match.Groups[2].Value}");

        return text;
    }

    private static string NormalizeRussianPunctuation(string text)
    {
        // 1. Противительный союз «но» — в русском языке перед ним всегда ставится запятая
        text = PunctBeforeNoRegex().Replace(text, ", но");

        // 2. Противительный союз «а» между словами (исключая обозначения вроде «план А», «витамин А»)
        text = PunctBeforeARegex().Replace(text, match =>
        {
            var index = match.Index;
            var wordStart = index - 1;
            while (wordStart >= 0 && char.IsLetterOrDigit(text[wordStart]))
            {
                wordStart--;
            }
            var prevWord = text[(wordStart + 1)..index];
            if (NonAdversativeBeforeA.Contains(prevWord))
            {
                return match.Value;
            }
            return ", а ";
        });

        // 3. Подчинительные союзы: потому что, так как, то есть, хотя, чтобы, если.
        // Не ставим запятую сразу после «не/и/но/а/только/лишь» (напр. «не потому что», «и если»).
        text = PunctPotomuChtoRegex().Replace(text, ", потому что");
        text = PunctTakKakRegex().Replace(text, ", так как");
        text = PunctToEstRegex().Replace(text, ", то есть");
        text = PunctHotyaRegex().Replace(text, ", хотя");
        text = PunctChtobyRegex().Replace(text, ", чтобы");
        // «Даже если» образует цельный союз: запятая ставится перед ним, а не между словами.
        text = PunctEsliRegex().Replace(text, ", $1");

        // 4. Придаточные изъяснительные с союзом «что» после глаголов речи и мысли.
        // Отрицательный просмотр не даёт сработать на «что-то» / «что-нибудь» / «что-либо».
        text = PunctChtoRegex().Replace(text, ", что");

        return text;
    }

    private static string NormalizeSentenceQuestions(string text)
    {
        if (text.Length < 3)
        {
            return text;
        }

        var parts = SentenceBoundaryRegex().Split(text);
        if (parts.Length == 1)
        {
            return ProcessQuestionSegment(parts[0]);
        }

        var results = new string[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            results[i] = ProcessQuestionSegment(parts[i]);
        }

        return string.Join(" ", results);
    }

    private static string ProcessQuestionSegment(string segment)
    {
        var trimmed = segment.Trim();
        if (trimmed.Length == 0)
        {
            return segment;
        }

        if (IsQuestionSentence(trimmed))
        {
            var ending = trimmed.AsSpan().TrimEnd("»)]}”\"".AsSpan()).TrimEnd();
            if (ending.IsEmpty || ending[^1] is '.' or ',' or ';' or ':' or '!' or '?' or '…')
            {
                return segment;
            }

            return segment + "?";
        }

        return segment;
    }

    private static bool IsQuestionSentence(string sentence)
    {
        if (string.IsNullOrWhiteSpace(sentence))
        {
            return false;
        }

        foreach (var starter in QuestionStarters)
        {
            if (sentence.StartsWith(starter, StringComparison.OrdinalIgnoreCase))
            {
                if (sentence.Length == starter.Length)
                {
                    return true;
                }

                var nextChar = sentence[starter.Length];
                // Hyphenated forms like «где-то», «почему-то», «как-то», «что-то» are indefinite pronouns/adverbs, not questions.
                if (nextChar != '-' && (char.IsWhiteSpace(nextChar) || nextChar is ',' or ':' or ';'))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string PreserveCase(string original, string replacement) =>
        original.Length > 0 && char.IsUpper(original[0])
            ? char.ToUpperInvariant(replacement[0]) + replacement[1..]
            : replacement.ToLowerInvariant();

    private static string CapitalizeSentenceStarts(string text)
    {
        var builder = new StringBuilder(text.Length);
        var capitalizeNextLetter = false;
        var sawBoundaryWhitespace = false;
        foreach (var character in text)
        {
            if (capitalizeNextLetter && char.IsWhiteSpace(character))
            {
                builder.Append(character);
                sawBoundaryWhitespace = true;
                continue;
            }

            if (capitalizeNextLetter && sawBoundaryWhitespace && char.IsLetter(character))
            {
                builder.Append(char.ToUpperInvariant(character));
                capitalizeNextLetter = false;
                sawBoundaryWhitespace = false;
                continue;
            }

            builder.Append(character);
            if (character is '.' or '!' or '?')
            {
                capitalizeNextLetter = true;
                sawBoundaryWhitespace = false;
            }
            else if (capitalizeNextLetter && character is not '«' and not '(' and not '[')
            {
                capitalizeNextLetter = false;
                sawBoundaryWhitespace = false;
            }
        }
        return builder.ToString();
    }

    private static string Capitalize(string text) =>
        text.Length > 0 && char.IsLetter(text[0]) && char.IsLower(text[0])
            ? char.ToUpperInvariant(text[0]) + text[1..]
            : text;

    [GeneratedRegex(@"(?:[ \t]*\r?\n[ \t]*){2,}")]
    private static partial Regex ParagraphBreakRegex();

    [GeneratedRegex(@"[ \t]*\r?\n[ \t]*")]
    private static partial Regex LineBreakRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    // Не склеиваем точку перед буквой (dotfiles/расширения: «файл .env», «на .NET»).
    [GeneratedRegex(@"\s+([,;:!?]|\.(?!\p{L}))")]
    private static partial Regex SpaceBeforePunctuationRegex();

    [GeneratedRegex(@"([\(\[«])\s+")]
    private static partial Regex SpaceAfterOpeningBracketRegex();

    [GeneratedRegex(@"\s+([\)\]»])")]
    private static partial Regex SpaceBeforeClosingBracketRegex();

    [GeneratedRegex(@"(?<=[.!?])\s+")]
    private static partial Regex SentenceBoundaryRegex();

    [GeneratedRegex(@"\bвообщем\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OrthoVoobshemRegex();

    [GeneratedRegex(@"\b(?:в\s*крации|вкрации)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OrthoVkratseRegex();

    [GeneratedRegex(@"\bкак-будто\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OrthoKakBudtoRegex();

    [GeneratedRegex(@"\bз(делать|делаю|делает|делаем|делаете|делают|делал|делала|делали|делано)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OrthoSdelatRegex();

    [GeneratedRegex(@"\bс(десь|дешний|дешняя|дешнее|дешние)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OrthoZdesRegex();

    [GeneratedRegex(@"\bз(зади)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OrthoSzadiRegex();

    [GeneratedRegex(@"\bпаралельн(о|ый|ая|ое|ые|ых|ым|ыми)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OrthoParallelRegex();

    [GeneratedRegex(@"\bраспознован(ие|ия|ием|ии|ию)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OrthoRaspoznavRegex();

    [GeneratedRegex(@"\bграммотн(о|ый|ая|ое|ые|ых|ым|ыми)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OrthoGramotnRegex();

    [GeneratedRegex(@"\bагенств(о|а|у|ом|е)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OrthoAgentstvRegex();

    [GeneratedRegex(@"\bсимпотичн(о|ый|ая|ое|ые|ых|ым|ыми)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OrthoSimpatichnRegex();

    [GeneratedRegex(@"\bкоординальн(о|ый|ая|ое|ые|ых|ым|ыми)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OrthoKardinalnRegex();

    [GeneratedRegex(@"\bбудующ(ий|ая|ее|ие|их|им|ими|ем|ую)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OrthoBudushRegex();

    [GeneratedRegex(@"\bинциндент(а|у|ом|е|ы|ов|ам|ами|ах)?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OrthoIncidentRegex();

    [GeneratedRegex(@"\bпрецендент(а|у|ом|е|ы|ов|ам|ами|ах)?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OrthoPrecedentRegex();

    [GeneratedRegex(@"\b(?:скрин\s+шот|скриптшот)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OrthoScreenshotRegex();

    [GeneratedRegex(@"\bтрансгриб(атор(?:а|у|ом|е|ы|ов|ам|ами|ах)?|ац(?:ия|ии|ию|ией|ие|иям|иями|иях))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OrthoTranskribRegex();

    [GeneratedRegex(@"\b(из)\s+(за|под)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HyphenIzRegex();

    [GeneratedRegex(@"\b(вс[её])\s+(таки)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HyphenVseTakiRegex();

    [GeneratedRegex(@"\b(по)\s+(русски|английски|немецки|французски)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HyphenPoLangRegex();

    [GeneratedRegex(@"\b(по)\s+(прежнему|видимому|моему|нашему|твоему|быстрому|новому|старому|настоящему|хорошему|простому|другому)\b(?:(?=\s*(?:$|[,.;:!?]))|(?=\s+(?:я|ты|он|она|оно|мы|вы|они|это|так|жду|чуть)\b)|(?=\s+(?:сделать|поступить|работать|написать|сказать|объяснить|решить|оформить|настроить|проверить|попробовать)\b))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HyphenPoOmuRegex();

    [GeneratedRegex(@"\b(по)\s+(человечески)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HyphenPoChelovechRegex();

    [GeneratedRegex(@"\b(чуть)\s+(чуть)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HyphenChutChutRegex();

    [GeneratedRegex(@"\b(давным)\s+(давно)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HyphenDavnymDavnoRegex();

    [GeneratedRegex(@"\b(мало)\s+(помалу)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HyphenMaloPomaluRegex();

    [GeneratedRegex(@"\b(точь)\s+(в)\s+(точь)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HyphenTochVTochRegex();

    [GeneratedRegex(@"\b(как)\s+(никак)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HyphenKakNikakRegex();

    [GeneratedRegex(@"\b(де)\s+(факто|юре)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HyphenDeFactoRegex();

    [GeneratedRegex(@"\b(как|что|где|куда|когда|кто|какой|какая|какое|какие|каком|каких|каким|какими|какую|почему|зачем|откуда)\s+(то)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HyphenPostfixToRegex();

    [GeneratedRegex(@"(?<!\b(?:если|раз|коли)\s+)\b(так)\s+(то)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HyphenTakToRegex();

    [GeneratedRegex(@"\b(кто|что|как|где|куда|когда|какой|какая|какое|какие|каком|каких|каким|какими|какую|почему)\s+(нибудь)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HyphenPostfixNibudRegex();

    [GeneratedRegex(@"\b(кто|что|как|где|куда|когда|какой|какая|какое|какие|каком|каких|каким|какими|какую)\s+(либо)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HyphenPostfixLiboRegex();

    [GeneratedRegex(@"\b(кое)\s+(как|кто|что|где|куда)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HyphenPrefixKoeRegex();

    [GeneratedRegex(@"(?<=[\p{L}\p{N}])\s+но\b", RegexOptions.CultureInvariant)]
    private static partial Regex PunctBeforeNoRegex();

    [GeneratedRegex(@"(?<=[\p{L}\p{N}])\s+а\s+(?=[\p{L}\p{N}])", RegexOptions.CultureInvariant)]
    private static partial Regex PunctBeforeARegex();

    [GeneratedRegex(@"(?<=[\p{L}\p{N}])(?<!\b(?:не|и|но|а|только|лишь))\s+потому что\b", RegexOptions.CultureInvariant)]
    private static partial Regex PunctPotomuChtoRegex();

    [GeneratedRegex(@"(?<=[\p{L}\p{N}])(?<!\b(?:не|и|но|а))\s+так как\b", RegexOptions.CultureInvariant)]
    private static partial Regex PunctTakKakRegex();

    [GeneratedRegex(@"(?<=[\p{L}\p{N}])(?<!\b(?:и|но|а))\s+то есть\b", RegexOptions.CultureInvariant)]
    private static partial Regex PunctToEstRegex();

    [GeneratedRegex(@"(?<=[\p{L}\p{N}])(?<!\b(?:и|но|а))\s+хотя\b(?!\s+б(?:ы)?\b)", RegexOptions.CultureInvariant)]
    private static partial Regex PunctHotyaRegex();

    [GeneratedRegex(@"(?<=[\p{L}\p{N}])(?<!\b(?:не|и|но|а|только|лишь|для того))\s+чтобы\b", RegexOptions.CultureInvariant)]
    private static partial Regex PunctChtobyRegex();

    [GeneratedRegex(@"(?<=[\p{L}\p{N}])(?<!\b(?:даже|и|но|а|то|как))\s+((?:даже\s+)?если)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PunctEsliRegex();

    [GeneratedRegex(@"(?<=\b(?:знаю|знает|знаем|знаете|знают|думаю|думает|думаем|думаете|думают|сказал|сказала|сказали|говорю|говорит|вижу|видит|видим|слышу|понял|поняла|поняли|кажется|оказалось|помню|помнит|считаю|уверен|уверена|уверены|рад|рада|рады|надеюсь|боюсь|жаль|ясно|понятно|очевидно))\s+что(?![\p{L}\p{N}-])", RegexOptions.CultureInvariant)]
    private static partial Regex PunctChtoRegex();
}

