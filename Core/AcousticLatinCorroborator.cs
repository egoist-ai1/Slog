using System.Text;

namespace Egoist.Voice.Core;

/// <summary>
/// Общий фонетический коррелятор для двуглавых моделей (GigaAM v4 raw + formatted):
/// когда дословная голова записала английское слово кириллической транслитерацией, а оформляющая
/// голова на тех же акустических кадрах выдала фонетически совпадающую латиницу, восстанавливает
/// латинское написание без словаря и без риска галлюцинаций в русской речи.
/// </summary>
internal static class AcousticLatinCorroborator
{
    private const int MaximumInputCharacters = 32_768;
    private const int MaximumTokens = 256;

    // Стандартные русские падежные окончания, которые диктор добавляет к заимствованным терминам.
    private static readonly string[] RussianCaseSuffixes =
        ["ами", "ями", "ом", "ем", "ов", "ев", "ам", "ям", "ах", "ях", "ой", "ей", "ию", "ия", "а", "у", "е", "и", "ы", "ю", "я"];

    // Общеупотребительные русские слова-омофоны (свёрнутые по ё->е), которые нельзя переводить в латиницу без контекста.
    private static readonly HashSet<string> AmbiguousCyrillic = BuildAmbiguousCyrillic();
    private static readonly HashSet<string> AmbiguousCyrillicStems = BuildAmbiguousStems(AmbiguousCyrillic);

    private static HashSet<string> BuildAmbiguousCyrillic() => new(StringComparer.OrdinalIgnoreCase)
    {
        "питон", "кодекс", "курсор", "мета", "хром", "нода", "редис", "стим", "телега",
        "опера", "лама", "сора", "клауд", "неон", "электрон", "блендер", "зум", "канва",
        "джейсон", "прометеус", "раст", "рост", "код", "парк", "порт", "борт", "пост",
        "тест", "текст", "лист", "класс", "блок", "файл", "сайт", "чат", "бот", "лог",
        "баг", "гид", "диск", "клик", "линк", "патч", "пул", "пуш", "рут", "стек", "тег",
        "тип", "ток", "топ", "тур", "факт", "фон", "форм", "форк", "хост", "чек", "чип",
        "шаг", "шип", "шок", "шум", "арт", "бар", "бит", "бокс", "бум", "вау", "веб",
        "вид", "газ", "гол", "дар", "дом", "дог", "душ", "зал", "зона", "кадр", "кар",
        "кейс", "кит", "клуб", "ком", "кон", "коп", "кор", "кот", "курс", "лаб", "лак",
        "лед", "лом", "лук", "маг", "май", "мак", "мат", "мед", "мир",
        "миф", "мод", "мост", "нет", "ноль", "нос", "нота", "ось", "паз", "пак", "пар",
        "пас", "пик", "пин", "пир", "план", "плюс", "пол", "поп", "приз", "про", "путь",
        "раз", "рай", "рак", "ранг", "рейс", "ринг", "риск", "род", "рок", "ром", "рот",
        "ряд", "сад", "сам", "сан", "сет", "сид", "сок", "сон", "сорт", "спа", "спор",
        "срок", "старт", "стиль", "стол", "стоп", "суд", "суп", "сын", "так", "там",
        "танк", "тара", "темп", "тир", "том", "тон", "тор", "торг", "торт", "трек", "три",
        "трон", "туз", "узел", "фан", "фара", "фаза", "фонд", "форма", "фот", "фура",
        "хит", "ход", "хор", "царь", "цель", "цена", "цепь", "цикл", "час", "черт",
        "чин", "шар", "шах", "шеф", "шик", "шина", "школа", "шлем", "шоу", "шрифт",
        "штаб", "штат", "шут", "этап", "эфир", "эхо", "юмор", "ядро"
    };

    private static HashSet<string> BuildAmbiguousStems(HashSet<string> words)
    {
        // Для слов на -а/-я/-о/-е/-ь/-ы/-и сохраняем основу ("опера"->"опер", "нода"->"нод", "ядро"->"ядр"),
        // чтобы косвенные падежи ("в опере", "на ноде", "с ламой") не обходили защиту омофонов.
        var stems = new HashSet<string>(words, StringComparer.OrdinalIgnoreCase);
        foreach (var word in words)
        {
            if (word.Length >= 4 && word[^1] is 'а' or 'я' or 'о' or 'е' or 'ь' or 'ы' or 'и')
                stems.Add(word[..^1]);
        }
        return stems;
    }

    private static readonly HashSet<string> AmbiguousLatin = new(StringComparer.OrdinalIgnoreCase)
    {
        "Codex", "Cursor", "Meta", "Zoom", "Neon", "Electron", "Blender", "Canva", "Rust", "Prometheus",
        "Python", "Chrome", "Node", "Redis", "Steam", "Opera", "Llama", "Sora", "Cloud"
    };

    internal static string Apply(string composed, string? secondaryAudioTranscript)
    {
        if (string.IsNullOrWhiteSpace(composed) || string.IsNullOrWhiteSpace(secondaryAudioTranscript) ||
            composed.Length > MaximumInputCharacters || secondaryAudioTranscript.Length > MaximumInputCharacters ||
            string.Equals(composed, secondaryAudioTranscript, StringComparison.Ordinal) ||
            !ContainsLatinWord(secondaryAudioTranscript) ||
            !ContainsCyrillicWord(composed))
        {
            return composed;
        }

        var primaryTokens = Tokenize(composed);
        var secondaryTokens = Tokenize(secondaryAudioTranscript);
        if (primaryTokens.Count == 0 || secondaryTokens.Count == 0 ||
            primaryTokens.Count > MaximumTokens || secondaryTokens.Count > MaximumTokens)
        {
            return composed;
        }

        // Выравниваем последовательности слов двух голов по фонетическим ключам.
        var mapping = AlignByPhonetics(composed, primaryTokens, secondaryAudioTranscript, secondaryTokens);

        StringBuilder? result = null;
        var copiedUntil = 0;
        for (var i = 0; i < primaryTokens.Count; i++)
        {
            var j = mapping[i];
            if (j >= 0)
            {
                var pTok = primaryTokens[i];
                var sTok = secondaryTokens[j];
                var pWord = composed.AsSpan(pTok.Start, pTok.Length);
                var sWord = secondaryAudioTranscript.AsSpan(sTok.Start, sTok.Length);

                if (IsStandalone(composed, pTok) && IsStandalone(secondaryAudioTranscript, sTok) &&
                    IsPureCyrillic(pWord) && IsSafeLatinCandidate(sWord) &&
                    pWord.Length >= 3 && sWord.Length >= 3 &&
                    !IsAmbiguous(pWord, sWord) &&
                    MatchesWordOrRussianStem(pWord, sWord))
                {
                    result ??= new StringBuilder(composed.Length + 16);
                    result.Append(composed.AsSpan(copiedUntil, pTok.Start - copiedUntil));
                    AppendWithCasePreservation(result, pWord, sWord);
                    copiedUntil = pTok.Start + pTok.Length;
                }
                continue;
            }

            // Попытка склейки 2 кириллических слов в 1 латинское (например, "гит хаб" -> "GitHub"),
            // если оба первичных токена разделены лишь пробелом и между якорями есть единственный латинский кандидат.
            if (i + 1 < primaryTokens.Count && mapping[i + 1] < 0)
            {
                var p1 = primaryTokens[i];
                var p2 = primaryTokens[i + 1];
                var gap = composed.AsSpan(p1.Start + p1.Length, p2.Start - (p1.Start + p1.Length));
                if (IsStandalone(composed, p1) && IsStandalone(composed, p2) && IsSimpleSpaceOrHyphen(gap))
                {
                    var w1 = composed.AsSpan(p1.Start, p1.Length);
                    var w2 = composed.AsSpan(p2.Start, p2.Length);
                    if (IsPureCyrillic(w1) && IsPureCyrillic(w2) &&
                        TryFindUnmappedLatinBetween(mapping, i, i + 1, secondaryAudioTranscript, secondaryTokens, out var sIdx))
                    {
                        var sTok = secondaryTokens[sIdx];
                        var sWord = secondaryAudioTranscript.AsSpan(sTok.Start, sTok.Length);
                        var joined = string.Concat(w1, w2);
                        if (IsStandalone(secondaryAudioTranscript, sTok) && IsSafeLatinCandidate(sWord) && sWord.Length >= 4 &&
                            !IsAmbiguous(joined.AsSpan(), sWord) &&
                            MatchesWordOrRussianStem(joined.AsSpan(), sWord))
                        {
                            result ??= new StringBuilder(composed.Length + 16);
                            result.Append(composed.AsSpan(copiedUntil, p1.Start - copiedUntil));
                            AppendWithCasePreservation(result, w1, sWord);
                            copiedUntil = p2.Start + p2.Length;
                            i++;
                        }
                    }
                }
            }
        }

        if (result is null) return composed;
        result.Append(composed.AsSpan(copiedUntil));
        return result.ToString();
    }

    private static bool TryFindUnmappedLatinBetween(
        int[] mapping, int leftPrimary, int rightPrimary,
        string secondaryText, List<WordSpan> secondaryTokens, out int foundIndex)
    {
        var minSec = 0;
        for (var k = leftPrimary - 1; k >= 0; k--)
        {
            if (mapping[k] >= 0) { minSec = mapping[k] + 1; break; }
        }
        var maxSec = secondaryTokens.Count - 1;
        for (var k = rightPrimary + 1; k < mapping.Length; k++)
        {
            if (mapping[k] >= 0) { maxSec = mapping[k] - 1; break; }
        }
        foundIndex = -1;
        if (minSec > maxSec || maxSec - minSec > 2) return false;
        for (var j = minSec; j <= maxSec; j++)
        {
            var tok = secondaryTokens[j];
            if (IsSafeLatinCandidate(secondaryText.AsSpan(tok.Start, tok.Length)))
            {
                if (foundIndex >= 0) { foundIndex = -1; return false; }
                foundIndex = j;
            }
        }
        return foundIndex >= 0;
    }

    private static bool IsStandalone(string text, WordSpan word)
    {
        // Фонетическое сходство не даёт права менять путь, адрес или идентификатор.
        var end = word.Start + word.Length;
        var start = word.Start;
        while (start > 0 && text[start - 1] is '«' or '“' or '„' or '"' or '(' or '…') start--;
        if (start > 0 && !char.IsWhiteSpace(text[start - 1]))
        {
            var prefix = text.AsSpan(0, start);
            // Многоточие после пробела — пунктуация. Одиночная точка может быть частью имени файла.
            if (!prefix.EndsWith("...") || (prefix.Length > 3 && !char.IsWhiteSpace(prefix[^4]))) return false;
        }
        // Проверяем до ближайшего пробела, чтобы не заменить часть query, домена или ключа.
        while (end < text.Length && !char.IsWhiteSpace(text[end]))
        {
            if (text[end++] is not ('.' or ',' or ':' or ';' or '!' or '?' or '»' or '”' or '“' or '"' or ')' or '…'))
                return false;
        }
        return true;
    }

    private static bool IsSimpleSpaceOrHyphen(ReadOnlySpan<char> gap)
    {
        if (gap.Length == 0 || gap.Length > 3) return false;
        foreach (var ch in gap)
        {
            if (ch is not (' ' or '-')) return false;
        }
        return true;
    }

    private static void AppendWithCasePreservation(StringBuilder result, ReadOnlySpan<char> primary, ReadOnlySpan<char> secondary)
    {
        // Если исходное слово начиналось с заглавной (начало предложения), а латинское — со строчной, сохраняем заглавную.
        if (char.IsUpper(primary[0]) && char.IsLower(secondary[0]) && !ContainsUpper(secondary))
        {
            result.Append(char.ToUpperInvariant(secondary[0]));
            result.Append(secondary[1..]);
        }
        else
        {
            result.Append(secondary);
        }
    }

    private static string FoldYo(ReadOnlySpan<char> word)
    {
        var hasYo = false;
        foreach (var ch in word)
        {
            if (ch is 'ё' or 'Ё') { hasYo = true; break; }
        }
        if (!hasYo) return word.ToString();
        var sb = new StringBuilder(word.Length);
        foreach (var ch in word)
            sb.Append(ch == 'ё' ? 'е' : ch == 'Ё' ? 'Е' : ch);
        return sb.ToString();
    }

    private static bool IsAmbiguous(ReadOnlySpan<char> cyrillic, ReadOnlySpan<char> latin)
    {
        var cyrStr = FoldYo(cyrillic);
        if (AmbiguousCyrillic.Contains(cyrStr) || AmbiguousLatin.Contains(latin.ToString()))
            return true;

        // Проверяем также основу без падежного окончания по словарю основ (ловит "в опере", "на ноде", "с ламой").
        foreach (var suffix in RussianCaseSuffixes)
        {
            if (cyrStr.Length - suffix.Length >= 3 && cyrStr.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                if (AmbiguousCyrillicStems.Contains(cyrStr[..^suffix.Length]))
                    return true;
            }
        }
        return false;
    }

    private static bool MatchesWordOrRussianStem(ReadOnlySpan<char> cyrillic, ReadOnlySpan<char> latin)
    {
        var sKey = ToPhoneticKey(latin);
        var pKey = ToPhoneticKey(cyrillic);
        if (IsPhoneticMatch(pKey, sKey))
            return true;

        // Для слов длиной >= 5 пробуем снять стандартное русское падежное окончание ("докере" -> "докер" == "Docker").
        if (cyrillic.Length >= 5 && latin.Length >= 4)
        {
            foreach (var suffix in RussianCaseSuffixes)
            {
                if (cyrillic.Length - suffix.Length >= 4 &&
                    cyrillic.EndsWith(suffix.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    var stemKey = ToPhoneticKey(cyrillic[..^suffix.Length]);
                    if (IsPhoneticMatch(stemKey, sKey))
                        return true;
                }
            }
        }
        return false;
    }

    private static bool ContainsLatinWord(string text)
    {
        var run = 0;
        foreach (var ch in text)
        {
            if (ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z')
            {
                if (++run >= 3) return true;
            }
            else run = 0;
        }
        return false;
    }

    private static bool ContainsCyrillicWord(string text)
    {
        var run = 0;
        foreach (var ch in text)
        {
            if (ch is (>= 'А' and <= 'я') or 'Ё' or 'ё')
            {
                if (++run >= 3) return true;
            }
            else run = 0;
        }
        return false;
    }

    private static bool ContainsUpper(ReadOnlySpan<char> word)
    {
        foreach (var ch in word)
            if (ch is >= 'A' and <= 'Z') return true;
        return false;
    }

    private static bool IsPureCyrillic(ReadOnlySpan<char> word)
    {
        foreach (var ch in word)
            if (ch is not ((>= 'А' and <= 'я') or 'Ё' or 'ё'))
                return false;
        return true;
    }

    private static bool IsSafeLatinCandidate(ReadOnlySpan<char> word)
    {
        // Названия с цифрами и символами требуют точного словарного совпадения.
        // Фонетический ключ может отбросить часть адреса, знак или номер версии.
        if (word.Length < 3) return false;
        foreach (var ch in word)
            if (!char.IsAsciiLetter(ch)) return false;
        return true;
    }

    private static int[] AlignByPhonetics(
        string pText, List<WordSpan> pTokens,
        string sText, List<WordSpan> sTokens)
    {
        var n = pTokens.Count;
        var m = sTokens.Count;
        var pKeys = new string[n];
        var sKeys = new string[m];
        for (var i = 0; i < n; i++) pKeys[i] = ToPhoneticKey(pText.AsSpan(pTokens[i].Start, pTokens[i].Length));
        for (var j = 0; j < m; j++) sKeys[j] = ToPhoneticKey(sText.AsSpan(sTokens[j].Start, sTokens[j].Length));

        var dp = new int[(n + 1) * (m + 1)];
        var width = m + 1;
        for (var i = 1; i <= n; i++)
        {
            for (var j = 1; j <= m; j++)
            {
                var score = MatchScore(pKeys[i - 1], sKeys[j - 1]);
                var diag = dp[(i - 1) * width + (j - 1)] + score;
                var up = dp[(i - 1) * width + j];
                var left = dp[i * width + (j - 1)];
                dp[i * width + j] = Math.Max(diag, Math.Max(up, left));
            }
        }

        var mapping = new int[n];
        Array.Fill(mapping, -1);
        int r = n, c = m;
        while (r > 0 && c > 0)
        {
            var score = MatchScore(pKeys[r - 1], sKeys[c - 1]);
            if (score > 0 && dp[r * width + c] == dp[(r - 1) * width + (c - 1)] + score)
            {
                mapping[r - 1] = c - 1;
                r--;
                c--;
            }
            else if (dp[(r - 1) * width + c] >= dp[r * width + (c - 1)])
            {
                r--;
            }
            else
            {
                c--;
            }
        }
        return mapping;
    }

    private static int MatchScore(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        if (a == b) return 4;
        return IsPhoneticMatch(a, b) ? 2 : 0;
    }

    internal static bool IsPhoneticMatch(string a, string b)
    {
        if (a.Length < 3 || b.Length < 3) return false;
        if (a == b) return true;
        var maxLen = Math.Max(a.Length, b.Length);
        var minLen = Math.Min(a.Length, b.Length);
        if (minLen * 10 < maxLen * 6) return false;
        // Первая фонетическая буква должна совпадать (защищает от случайных пересечений коротких основ).
        if (a[0] != b[0]) return false;
        var dist = Levenshtein(a, b);
        var maxDist = maxLen <= 4 ? 1 : (int)Math.Floor(maxLen * 0.28);
        if (dist <= maxDist) return true;

        // В английских заимствованиях гласные часто расходятся с написанием, а согласный скелет совпадает
        // ("Firebase" / "файрбейз" -> "frbs"). Требуем >= 3 согласных и точное совпадение (или 1 сдвиг при >= 5).
        var consA = ExtractConsonants(a);
        var consB = ExtractConsonants(b);
        if (consA.Length >= 3 && consB.Length >= 3 && consA[0] == consB[0])
        {
            var cMax = Math.Max(consA.Length, consB.Length);
            var cDist = Levenshtein(consA, consB);
            if (cDist == 0 || (cMax >= 5 && cDist <= 1))
                return true;
        }
        return false;
    }

    private static string ExtractConsonants(string phoneticKey)
    {
        var sb = new StringBuilder(phoneticKey.Length);
        foreach (var ch in phoneticKey)
        {
            if (ch != 'a') sb.Append(ch);
        }
        return sb.ToString();
    }

    internal static string ToPhoneticKey(ReadOnlySpan<char> word)
    {
        // Снимаем немую английскую '-e' в конце слов длиной >= 4 ("claude"->"claud", "sqlite"->"sqlit").
        var effectiveLength = word.Length;
        if (effectiveLength >= 4 && char.ToLowerInvariant(word[effectiveLength - 1]) == 'e' &&
            char.ToLowerInvariant(word[effectiveLength - 2]) is not ('e' or 'i' or 'a' or 'o' or 'u'))
        {
            effectiveLength--;
        }

        var sb = new StringBuilder(effectiveLength);
        for (var i = 0; i < effectiveLength; i++)
        {
            var ch = char.ToLowerInvariant(word[i]);
            var prev = i > 0 ? char.ToLowerInvariant(word[i - 1]) : '\0';
            var next = i + 1 < effectiveLength ? char.ToLowerInvariant(word[i + 1]) : '\0';
            string mapped;
            switch (ch)
            {
                // Латинские диграфы и типовые сочетания
                case 'p' when next == 'h': mapped = "f"; i++; break;
                case 't' when next == 'h': mapped = "t"; i++; break;
                case 's' when next == 'h': mapped = "s"; i++; break;
                case 'c' when next == 'h': mapped = "c"; i++; break;
                case 'c' when next == 'k': mapped = "k"; i++; break;
                case 'w' when next == 'h': mapped = "v"; i++; break;
                case 'w' when next == 'r' && i == 0: mapped = "r"; i++; break;
                case 'k' when next == 'n' && i == 0: mapped = "n"; i++; break;
                case 'g' when next == 'h': i++; continue;
                case 'q' when next == 'u': mapped = "kv"; i++; break;
                case 'w' when prev is 'a' or 'e' or 'o': mapped = "a"; break;
                // Кириллические диграфы
                case 'д' when next == 'ж': mapped = "j"; i++; break;
                case 'т' when next == 'с': mapped = "ts"; i++; break;
                // Все гласные сводим в единый класс 'a' (устраняет расхождения вроде Firebase / файрбейз).
                case 'a' or 'e' or 'i' or 'o' or 'u' or 'y': mapped = "a"; break;
                case 'b': mapped = "b"; break;
                case 'c': mapped = next is 'e' or 'i' or 'y' ? "s" : "k"; break;
                case 'd': mapped = "d"; break;
                case 'f': mapped = "f"; break;
                case 'g': mapped = "g"; break;
                case 'h': mapped = "h"; break;
                case 'j': mapped = "j"; break;
                case 'k' or 'q': mapped = "k"; break;
                case 'l': mapped = "l"; break;
                case 'm': mapped = "m"; break;
                case 'n': mapped = "n"; break;
                case 'p': mapped = "p"; break;
                case 'r': mapped = "r"; break;
                case 's' or 'z': mapped = "s"; break;
                case 't': mapped = "t"; break;
                case 'v' or 'w': mapped = "v"; break;
                case 'x': mapped = "ks"; break;
                // Одиночные кириллические
                case 'а' or 'е' or 'ё' or 'и' or 'й' or 'о' or 'у' or 'ы' or 'э' or 'ю' or 'я': mapped = "a"; break;
                case 'б': mapped = "b"; break;
                case 'в': mapped = "v"; break;
                case 'г': mapped = "g"; break;
                case 'д': mapped = "d"; break;
                case 'ж': mapped = "j"; break;
                case 'з' or 'с': mapped = "s"; break;
                case 'к': mapped = "k"; break;
                case 'л': mapped = "l"; break;
                case 'м': mapped = "m"; break;
                case 'н': mapped = "n"; break;
                case 'п': mapped = "p"; break;
                case 'р': mapped = "r"; break;
                case 'т': mapped = "t"; break;
                case 'ф': mapped = "f"; break;
                case 'х': mapped = "h"; break;
                case 'ц': mapped = "ts"; break;
                case 'ч': mapped = "c"; break;
                case 'ш' or 'щ': mapped = "s"; break;
                case 'ъ' or 'ь': continue;
                case >= '0' and <= '9': mapped = ch.ToString(); break;
                default: continue;
            }
            foreach (var m in mapped)
            {
                if (sb.Length == 0 || sb[^1] != m)
                    sb.Append(m);
            }
        }
        return sb.ToString();
    }

    private static int Levenshtein(string a, string b)
    {
        var lenB = b.Length + 1;
        Span<int> prev = lenB <= 128 ? stackalloc int[lenB] : new int[lenB];
        Span<int> curr = lenB <= 128 ? stackalloc int[lenB] : new int[lenB];
        for (var j = 0; j < lenB; j++) prev[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            curr[0] = i;
            for (var j = 1; j < lenB; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(prev[j] + 1, curr[j - 1] + 1), prev[j - 1] + cost);
            }
            var tmp = prev;
            prev = curr;
            curr = tmp;
        }
        return prev[b.Length];
    }

    private static List<WordSpan> Tokenize(string text)
    {
        var tokens = new List<WordSpan>();
        var i = 0;
        while (i < text.Length)
        {
            if (!IsTokenChar(text[i]))
            {
                i++;
                continue;
            }
            var start = i;
            while (i < text.Length && IsTokenChar(text[i])) i++;
            // Обрезаем ведущие и концевые точки/дефисы, чтобы не прихватить многоточие или знак конца предложения.
            var end = i;
            while (start < end && text[start] is '.' or '-') start++;
            while (end > start && text[end - 1] is '.' or '-') end--;
            if (end > start)
                tokens.Add(new WordSpan(start, end - start));
        }
        return tokens;
    }

    private static bool IsTokenChar(char ch) =>
        char.IsLetterOrDigit(ch) || ch is '.' or '+' or '#' or '-';

    private readonly record struct WordSpan(int Start, int Length);
}
