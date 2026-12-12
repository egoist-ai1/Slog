namespace Egoist.Voice.Core;

/// <summary>Границы слова в обычной речи с учётом кавычек и вложенных адресов.</summary>
internal static class DictationWordBoundary
{
    internal static bool IsStandalone(string text, int start, int length)
    {
        var end = start + length;
        while (start > 0 && text[start - 1] is '«' or '“' or '„' or '"' or '(' or '[' or '…') start--;
        if (start > 0 && !char.IsWhiteSpace(text[start - 1]))
        {
            var prefix = text.AsSpan(0, start);
            // Многоточие после пробела — пунктуация. Одиночная точка может входить в имя файла.
            if (!prefix.EndsWith("...") || (prefix.Length > 3 && !char.IsWhiteSpace(prefix[^4]))) return false;
        }
        // Смотрим за закрывающие скобки и знаки, чтобы не менять часть запроса или ключа.
        while (end < text.Length && !char.IsWhiteSpace(text[end]))
        {
            if (text[end++] is not ('.' or ',' or ':' or ';' or '!' or '?' or '»' or '”' or '“' or '"' or ')' or ']' or '…'))
                return false;
        }
        return true;
    }
}
