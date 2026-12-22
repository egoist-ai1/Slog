namespace Egoist.Voice.Core;

/// <summary>Границы слова в обычной речи с учётом кавычек и вложенных адресов.</summary>
internal static class DictationWordBoundary
{
    internal static bool IsStandalone(string text, int start, int length, bool checkKey = true)
    {
        var end = start + length;
        if (checkKey && IsKeyOrSection(text, start)) return false;
        if (checkKey && IsInLiteralPath(text, start)) return false;
        while (start > 0 && text[start - 1] is '«' or '“' or '„' or '"' or '‘' or '\'' or '(' or '…') start--;
        if (start > 0 && !char.IsWhiteSpace(text[start - 1]))
        {
            var prefix = text.AsSpan(0, start);
            // Многоточие после пробела — пунктуация. Одиночная точка может входить в имя файла.
            if (!prefix.EndsWith("...") || (prefix.Length > 3 && !char.IsWhiteSpace(prefix[^4]))) return false;
        }
        // Смотрим за закрывающие скобки и знаки, чтобы не менять часть запроса или ключа.
        while (end < text.Length && !char.IsWhiteSpace(text[end]))
        {
            var ch = text[end++];
            if (ch is not ('.' or ',' or ':' or ';' or '!' or '?' or '»' or '”' or '“' or '"' or '’' or '\'' or ')' or '…'))
                return false;
        }
        return true;
    }

    // У ключей и имён секций бывают пробелы. Проверяем весь окружающий фрагмент,
    // оставляя доступными для исправления слова рядом с ним.
    internal static bool IsKeyOrSection(string text, int start)
    {
        var prefix = text.AsSpan(0, start);
        var bracket = prefix.LastIndexOfAny('[', ']', '\n');
        if (bracket >= 0 && prefix[bracket] == '[') return true;
        if (!text.AsSpan(start).Contains(':')) return false;

        var opening = prefix.LastIndexOfAny('"', '\'', '\n');
        if (opening < 0 || prefix[opening] == '\n') return false;
        var quote = prefix[opening];
        for (var i = start; i < text.Length && text[i] is not ('\r' or '\n'); i++)
        {
            if (text[i] == '\\') { i++; continue; }
            if (text[i] == quote) return text.AsSpan(i + 1).TrimStart() is [':', ..];
        }
        return false;
    }

    internal static bool IsInLiteralPath(string text, int start)
    {
        var prefix = text.AsSpan(0, start);
        var slash = prefix.LastIndexOfAny('\\', '/');
        // «24/7 и Discord» остаётся речью. Смотрим и раньше дроби, чтобы
        // сохранить путь с пробелами вроде «C:\dir\раздел 24/7 название».
        while (slash > 0 && slash + 1 < prefix.Length && prefix[slash] == '/' &&
               char.IsAsciiDigit(prefix[slash - 1]) && char.IsAsciiDigit(prefix[slash + 1]))
        {
            int first = slash - 1, last = slash + 2;
            while (first > 0 && char.IsAsciiDigit(prefix[first - 1])) first--;
            while (last < prefix.Length && char.IsAsciiDigit(prefix[last])) last++;
            if (first > 0 && !char.IsWhiteSpace(prefix[first - 1]) ||
                last < prefix.Length && !char.IsWhiteSpace(prefix[last]) && prefix[last] is not ('.' or ',' or ';' or '!'))
                break;
            slash = prefix[..first].LastIndexOfAny('\\', '/');
        }
        if (slash < 0) return false;
        // CI/CD is a common spoken term. A relative path such as docs/my file.txt
        // can also have just one slash, so do not exempt every single-slash token.
        if (slash >= 2 && (slash == 2 || char.IsWhiteSpace(prefix[slash - 3])) &&
            prefix[(slash - 2)..].StartsWith("CI/CD ", StringComparison.OrdinalIgnoreCase)) return false;
        // A path or URL may contain spaces. A closing quote or sentence boundary returns to prose.
        var tail = prefix[(slash + 1)..];
        return tail.IndexOfAny("\r\n\"»”’'!?;,") < 0 && !tail.Contains(". ", StringComparison.Ordinal);
    }
}
