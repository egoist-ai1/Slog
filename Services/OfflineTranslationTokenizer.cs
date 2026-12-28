using System.Text;
using System.Text.Json;

namespace Egoist.Voice.Services;

/// <summary>Словарь Marian общий для русского входа и английского выхода.</summary>
internal sealed class OfflineTranslationTokenizer
{
    internal const int End = 0;
    internal const int Unknown = 1;
    internal const int Start = 62517; // decoder_start_token_id = pad_token_id
    private const char Space = '\u2581';
    private const int ChunkSize = 160;
    private readonly string[] _pieces = new string[Start + 1];
    private readonly Dictionary<string, (int Id, float Score)> _vocabulary = new(Start, StringComparer.Ordinal);
    private readonly int _longest;

    internal OfflineTranslationTokenizer(byte[] json)
    {
        using var document = JsonDocument.Parse(json);
        var id = 0;
        foreach (var item in document.RootElement.GetProperty("model").GetProperty("vocab").EnumerateArray())
        {
            var piece = item[0].GetString()!;
            _pieces[id] = piece;
            if (id > Unknown && id < Start)
            {
                _vocabulary.Add(piece, (id, item[1].GetSingle()));
                _longest = Math.Max(_longest, piece.Length);
            }
            id++;
        }
    }

    internal bool StartsWord(long id) => id is > Unknown and < Start && _pieces[id].StartsWith(Space);

    internal string Decode(List<int> tokens)
    {
        var result = new StringBuilder();
        foreach (var id in tokens) result.Append(_pieces[id]);
        return result.Replace(Space, ' ').ToString().Trim();
    }

    internal IEnumerable<long[]> Encode(string text, CancellationToken token)
    {
        // Оставляем запас до 512 позиций для более длинного перевода.
        var chunk = new List<long>(ChunkSize + 1);
        foreach (var word in text.Normalize(NormalizationForm.FormKC)
                     .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            token.ThrowIfCancellationRequested();
            var ids = EncodeWord(Space + word);
            if (chunk.Count > 0 && chunk.Count + ids.Count > ChunkSize)
            {
                yield return [.. chunk, End];
                chunk.Clear();
            }
            foreach (var id in ids)
            {
                chunk.Add(id);
                if (chunk.Count == ChunkSize)
                {
                    yield return [.. chunk, End];
                    chunk.Clear();
                }
            }
            if (chunk.Count > 0 && word[^1] is '.' or '!' or '?' or '…')
            {
                yield return [.. chunk, End];
                chunk.Clear();
            }
        }
        if (chunk.Count > 0) yield return [.. chunk, End];
    }

    // Unigram: выбираем путь с максимальной суммой логарифмов вероятностей
    // по всему слову. Длинный префикс не всегда даёт лучшее разбиение.
    private List<long> EncodeWord(string word)
    {
        var best = new (float Score, int From, int Id)[word.Length + 1];
        for (var i = 0; i < word.Length; i++)
        {
            if (i > 0 && best[i].Id == 0) continue;
            var width = char.IsSurrogatePair(word, i) ? 2 : 1;
            var last = Math.Min(word.Length, i + _longest);
            for (var end = i + width; end <= last; end++)
            {
                if (!_vocabulary.TryGetValue(word[i..end], out var piece))
                {
                    if (end != i + width) continue;
                    piece = (Unknown, -110f);
                }
                var score = best[i].Score + piece.Score;
                if (best[end].Id == 0 || score > best[end].Score)
                    best[end] = (score, i, piece.Id);
            }
        }
        var ids = new List<long>();
        for (var end = word.Length; end > 0; end = best[end].From)
        {
            var id = best[end].Id;
            if (id != Unknown || ids.Count == 0 || ids[^1] != Unknown) ids.Add(id);
        }
        ids.Reverse();
        return ids;
    }
}
