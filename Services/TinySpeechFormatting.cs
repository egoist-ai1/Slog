using System.Globalization;
using System.Text.RegularExpressions;

namespace Egoist.Voice.Services;

// Оформляем устойчивые обороты и однозначные величины. «Три века» — длительность.
internal static partial class TinySpeechFormatting
{
    private static readonly string[] Roman =
    [
        "", "I", "II", "III", "IV", "V", "VI", "VII", "VIII", "IX", "X", "XI",
        "XII", "XIII", "XIV", "XV", "XVI", "XVII", "XVIII", "XIX", "XX", "XXI"
    ];

    internal static string Apply(string text, bool contextualTerms = true)
    {
        if (text.Contains((char)96) || text.Contains("~~~", StringComparison.Ordinal)) return text;
        if (text.AsSpan().IndexOfAny("?@/\\{}[]<>=|\r\n") < 0 &&
            !text.Contains("www.", StringComparison.OrdinalIgnoreCase))
            text = FormatClauses(text);
        if (text.Contains(" это ", StringComparison.Ordinal))
            text = Definition().Replace(text, "$1 — это ");
        if (contextualTerms && (text.Contains("гига", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("giga", StringComparison.OrdinalIgnoreCase)))
            text = ModelVersion().Replace(text, "GigaAM v4");
        if (text.AsSpan().IndexOfAnyInRange('0', '9') < 0) return text;
        if (text.Contains("точка", StringComparison.OrdinalIgnoreCase))
            text = VersionNumber().Replace(text, "$1$2.$3.$4");
        if (text.Contains(" век", StringComparison.OrdinalIgnoreCase))
            text = Century().Replace(text, static match =>
                Roman[int.Parse(match.Value, CultureInfo.InvariantCulture)]);
        if (text.Contains('.'))
            text = Measurement().Replace(text, "$1,$2");
        return text;
    }

    private static string FormatClauses(string text)
    {
        if (text.Contains("пожалуйста", StringComparison.OrdinalIgnoreCase))
        {
            text = InitialRequest().Replace(text, "$1, ");
            text = PoliteRequest().Replace(text, static match =>
                match.Groups[1].Value + ", " + match.Groups[2].Value + (match.Groups[3].Success ? ", " : ""));
        }
        if (text.Contains(" что ", StringComparison.Ordinal))
            text = SubordinateClause().Replace(text, "$1, что ");
        if (text.EndsWith('.') && text.Contains(" ли ", StringComparison.Ordinal) && DirectQuestion().IsMatch(text))
            text = text[..^1] + "?";
        if (text.StartsWith("Слово, ", StringComparison.OrdinalIgnoreCase))
            text = QuotedSpelling().Replace(text, "$1 «$2» ");
        if (text.Contains(". Котор", StringComparison.Ordinal))
            text = RelativeClause().Replace(text, static m => ", к" + m.Groups[1].Value);
        if (text.StartsWith("По ", StringComparison.Ordinal))
            text = SourceAttribution().Replace(text, "$1, ");
        if (text.StartsWith("Сам", StringComparison.Ordinal) && text.Contains(" это ", StringComparison.Ordinal))
            text = NamedDefinition().Replace(text, "$1 — это ");
        if (!text.Contains(',')) return text;
        if (text.Contains("того, как ", StringComparison.Ordinal))
            text = TemporalConjunction().Replace(text, "$1 как ");
        if (text.Contains(", по крайней мере, ", StringComparison.Ordinal))
            text = MinimumQuantity().Replace(text, "$1 по крайней мере ");
        if (text.Contains(", что, ", StringComparison.Ordinal))
            text = PairedConjunction().Replace(text, ", что ");
        if (text.Contains(" из которых ", StringComparison.Ordinal))
            text = NamedMember().Replace(text, "$1 — ");
        if (text.StartsWith("Он", StringComparison.Ordinal) || text.StartsWith("он", StringComparison.Ordinal) ||
            text.Contains(", он", StringComparison.Ordinal))
            text = ReportedSpeech().Replace(text, "$1: ");
        return text;
    }

    // Обособляем просьбу только рядом с глаголом в повелительном наклонении.
    private const string Imperative =
        @"(?:покажи|скажи|подскажи|пришли|напиши|проверь|открой|закрой|сохрани|отправь|добавь|повтори|объясни)(?:те)?";

    [GeneratedRegex(@"^(Пожалуйста) (?=" + Imperative + @"\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InitialRequest();

    [GeneratedRegex(@"^(" + Imperative + @"),? (пожалуйста)(?:(,? )(?=[а-яёА-ЯЁA-Za-z0-9])|(?=[.!]|\z))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PoliteRequest();

    [GeneratedRegex(@"^(Я (?:думаю|знаю|считаю|понимаю|надеюсь)|Мы (?:думаем|знаем|считаем|понимаем|надеемся)) что (?=(?:я|ты|он|она|мы|вы|они|это) [а-яё])")]
    private static partial Regex SubordinateClause();

    // Только простое самостоятельное предложение. Косвенный вопрос и многоточие сохраняем.
    [GeneratedRegex(@"^(?:Можно|Нужно|Стоит|Следует|Есть|Можешь|Можете) ли [А-ЯЁа-яё][А-ЯЁа-яё -]{0,160}[а-яё]\.\z")]
    private static partial Regex DirectQuestion();

    // В объяснении правописания слово называют, а не обособляют как вводное.
    // Требуем обе запятые, одно слово и явное указание на букву или способ написания.
    [GeneratedRegex(@"^([Сс]лово), ([а-яё]{2,}(?:-[а-яё]+)?), (?=пишется (?:слитно|раздельно|через (?:дефис|букву)|с (?:буквы|буквой|большой буквы|маленькой буквы)|(?:с |без )(?:мягк|тв[её]рд)(?:им|ым|ого) знак(?:ом|а))\b)")]
    private static partial Regex QuotedSpelling();

    // Ставим запятую только перед явным началом подлежащего. Источник может иметь зависимые слова.
    [GeneratedRegex(@"^(По (?:некоторым|предварительным|последним|официальным) (?:данным|сообщениям|сведениям|оценкам)) (?!(?:он|она|они) (?:суд|определ|ориент|вычисл|узна|провер|установ|подсчит|состав))(?=(?:он|она|они|это|[а-яё]{3,}(?:ая|ое|ые|ый)) )")]
    private static partial Regex SourceAttribution();

    // Именное определение с названием после «это». Не трогаем «Самое время это сделать».
    [GeneratedRegex(@"^(Сам(?:ый|ая|ое|ые) (?:[а-яё]{2,}(?:ый|ой|ий|ая|яя|ое|ее|ые|ие) ){1,2}[а-яё]{3,}) это (?=[«""А-ЯЁA-Za-z])")]
    private static partial Regex NamedDefinition();

    // Союз уже отделён от главной части. «Только после того, как» оставляем как есть.
    [GeneratedRegex(@"((?:^|(?<=, ))(?:[Пп]о мере того|[Пп]осле того)), как (?=[а-яё])")]
    private static partial Regex TemporalConjunction();

    // Перед количеством оборот означает «не меньше». Сохраняем внешнюю запятую перед союзом.
    [GeneratedRegex(@"(?<!\S)([Ии]|[Аа]|[Нн]о|[Ии]ли), по крайней мере, (?=(?:\d+|один|одна|одно|два|две|три|четыре|пять|шесть|семь|восемь|девять|десять|двое|трое|четверо|пятеро|шестеро|семеро|несколько)\b)")]
    private static partial Regex MinimumQuantity();

    // Запятая на стыке союзов зависит от наличия второй части «если … то», «хотя … но».
    [GeneratedRegex(@", что, (?=(?:если [а-яёА-ЯЁ0-9 -]{1,120}, то|хотя [а-яёА-ЯЁ0-9 -]{1,120}, но) )")]
    private static partial Regex PairedConjunction();

    // Сказуемое — отдельное имя собственное, за которым оборот сразу заканчивается.
    [GeneratedRegex(@"(, (?:один|одна|одно|сам(?:ый|ая|ое) [а-яё]+) из которых) (?=[А-ЯЁ][а-яё]{2,}[,.!])")]
    private static partial Regex NamedMember();

    // Двоеточие только перед явной цитатой. Без кавычек возможны две самостоятельные мысли.
    [GeneratedRegex(@"((?:^|(?<=, ))[Оо]н(?:а|и)? (?:сказал[аи]?|ответил[аи]?|заявил[аи]?|добавил[аи]?|предупредил[аи]?|предупрежда(?:ет|ют))), (?=«[А-ЯЁ])")]
    private static partial Regex ReportedSpeech();

    // Разрыв внутри определительного придаточного. Не трогаем вопросы,
    // инициалы, адреса, списки, переходы строк и текст в кодовых блоках.
    [GeneratedRegex(@"(?<=[а-яё]{3})\. К(отор(?:ая|ое|ые|ый|ому|ым|ой|ых|ого|ую|ыми))(?= (?:я|мы|ты|вы|он|она|они|работает|работают|позволяет|позволяют|нужно|можно) [а-яё])")]
    private static partial Regex RelativeClause();

    [GeneratedRegex(@"^([А-ЯЁ][а-яё]{2,}(?:ние|ция|изм|ство|ость)|TinyASR|GigaAM|Voicebox|Слог|[Рр]аспознавание речи) это (?=(?:од(?:ин|на|но) из |(?:[а-яё]+ ){0,2}(?:систем[аы]|модель|программа|процесс|приложение|способ|устройство|технология|инструмент)\b))")]
    private static partial Regex Definition();

    [GeneratedRegex(@"(?<!\S)(?:гига ?ам|гига (?:эй|а) эм|giga ?am) (?:вэ |ви |v ?)(?:4|четыре)(?![\w-]|[.,]\d)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ModelVersion();

    [GeneratedRegex(@"(?<!\S)((?:верси(?:я|и|ю|ей)|сборк(?:а|и|у)|слог) )(\d{1,3}) точка (\d{1,3}) точка (\d{1,4})(?![\w-]|[.,]\d| точка \d)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionNumber();

    // Пропускаем диапазоны, даты, номера, пути и неоднозначное «2–4 века».
    [GeneratedRegex(@"(?<!\S)(?:[1-9]|1[0-9]|2[01])(?= век(?:е|у|ом)\b)|(?<!\S)(?:1|[5-9]|1[0-9]|2[01])(?= века\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Century();

    // Оставляем точки в версиях, IP, путях и числах с неоднозначной группировкой тысяч.
    [GeneratedRegex(@"(?<!\S)([+−-]?[0-9]{1,6})\.([0-9]{1,2})(?= (?:мс|секунд(?:а|ы|у)?|миллисекунд(?:а|ы|у)?|кг|км|см|мм|МГц|ГГц|ГБ|МБ)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Measurement();
}
