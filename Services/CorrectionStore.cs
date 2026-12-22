using System.IO;
using System.Text.Json;
using Egoist.Voice.Core;

namespace Egoist.Voice.Services;

internal sealed class CorrectionStore(string path)
{
    // An unreadable snapshot is different from an empty one. Never overwrite it on an edit.
    internal PersonalCorrections? Load()
    {
        try
        {
            using var input = File.OpenRead(path);
            if (input.Length > 512 * 1024) return null;
            var entries = JsonSerializer.Deserialize<SpellingIndex.Entry[]>(input);
            return entries is null ? null : PersonalCorrections.From(entries);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return PersonalCorrections.Empty;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal bool TrySave(PersonalCorrections expected, PersonalCorrections updated)
    {
        string? temp = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var current = Load();
            if (current == null || !current.Entries.SequenceEqual(expected.Entries)) return false;
            var candidate = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var output = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                temp = candidate;
                JsonSerializer.Serialize(output, updated.Entries);
                output.Flush(flushToDisk: true);
            }
            File.Move(candidate, path, overwrite: true);
            temp = null;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            if (temp != null)
            {
                try { File.Delete(temp); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
