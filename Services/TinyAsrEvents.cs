using System.IO;
using System.Text;
using System.Text.Json;

namespace Egoist.Voice.Services;

internal sealed class TinyAsrEvents
{
    private readonly StringBuilder _text = new();
    private int _committed;
    private string? _snapshot;
    private string? _draft;

    public string Text => _snapshot ??= _text.ToString();
    internal string Draft => _draft ??= VisiblePrefix();

    // В partial даже последнее слово из open ещё может быть фрагментом.
    // Показываем первое слово сразу. Остальные ждут следующего слова или commit.
    private string VisiblePrefix()
    {
        var text = Text;
        var end = text.Length;
        while (end > _committed && !char.IsLetterOrDigit(text[end - 1])) end--;
        if (end == _committed) return text;

        // Границу берём после склейки join, чтобы не разрывать дефисы, числа и названия.
        while (end > _committed && !char.IsWhiteSpace(text[end - 1])) end--;
        if (end == 0 || !char.IsWhiteSpace(text[end - 1])) return text;
        while (end > _committed && char.IsWhiteSpace(text[end - 1])) end--;
        for (var i = end - 1; i >= 0; i--)
            if (char.IsLetterOrDigit(text[i])) return text[..end];
        return text;
    }

    public string Apply(string json, bool final = false)
    {
        if (json != "[]")
        {
            using var events = Parse(json);
            foreach (var item in events.RootElement.EnumerateArray())
            {
                switch (Property(item, "type", JsonValueKind.String).GetString())
                {
                    case "replace":
                        _committed = 0;
                        goto case "commit";
                    case "commit":
                        DiscardPartial();
                        AppendWords(Property(item, "words", JsonValueKind.Array));
                        _committed = _text.Length;
                        break;
                    case "partial":
                        DiscardPartial();
                        AppendWords(Property(item, "open", JsonValueKind.Array));
                        AppendWords(Property(item, "tail", JsonValueKind.Array));
                        break;
                    case "eou":
                        // Конец высказывания сам по себе не подтверждает гипотезу.
                        break;
                    default:
                        throw InvalidResult();
                }
            }
        }
        if (final) DiscardPartial();
        return Text;
    }

    public void AppendPiece(string json)
    {
        using var piece = Parse(json);
        AppendWords(piece.RootElement);
        _committed = _text.Length;
    }

    private void DiscardPartial()
    {
        if (_text.Length == _committed) return;
        _text.Length = _committed;
        _snapshot = _draft = null;
    }

    private void AppendWords(JsonElement words)
    {
        foreach (var word in words.EnumerateArray())
        {
            var text = Property(word, "text", JsonValueKind.String).GetString()!;
            if (text.Length == 0) continue;
            var join = word.TryGetProperty("join", out var flag) && flag.ValueKind == JsonValueKind.True;
            if (!join && _text.Length > 0 && !char.IsWhiteSpace(_text[^1]) && !char.IsWhiteSpace(text[0]))
                _text.Append(' ');
            _text.Append(text);
            _snapshot = _draft = null;
        }
    }

    private static JsonElement Property(JsonElement item, string name, JsonValueKind kind) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == kind
            ? value : throw InvalidResult();

    private static JsonDocument Parse(string json)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(json); }
        catch (JsonException) { throw InvalidResult(); }
        if (document.RootElement.ValueKind == JsonValueKind.Array) return document;
        document.Dispose();
        throw InvalidResult();
    }

    private static InvalidDataException InvalidResult() => new("Invalid TinyASR result.");
}
