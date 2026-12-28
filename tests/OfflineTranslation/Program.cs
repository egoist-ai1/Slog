using System.Diagnostics;
using System.IO;
using Egoist.Voice.Services;

static void Require(bool ok, string check)
{
    if (!ok) throw new InvalidOperationException(check);
}

static async Task ExpectCancellation(Task<VoiceTranslationOutcome> task)
{
    try { await task; }
    catch (OperationCanceledException) { return; }
    throw new InvalidOperationException("Expected cancellation.");
}

const string rootVariable = "EGOIST_VOICE_MODELS_ROOT";
var root = Environment.GetEnvironmentVariable(rootVariable);
Require(!string.IsNullOrWhiteSpace(root), "Specify a test Models folder.");
using var commands = new TranslatorClient();
var translator = commands.Offline;
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
var token = timeout.Token;
var health = await commands.EnsureReadyAsync(token);
Require(health.State == TranslationEngineHealthState.Ready, "Command health");
var command = await commands.TranslateAsync("Доброе утро!", "English", _ => { }, token);
Require(command.Succeeded && command.Text!.Contains("morning", StringComparison.OrdinalIgnoreCase), "Command route");

var unsupported = await translator.TranslateAsync("Привет", "German", token);
Require(unsupported.Failure == TranslationFailureKind.UnsupportedLanguage && unsupported.Text is null, "Language");
Require(!(await translator.TranslateAsync("   ", "English", token)).Succeeded, "Empty");
await ExpectCancellation(translator.TranslateAsync("Привет", "English", new CancellationToken(true)));

(string Source, string[] Expected)[] samples =
[
    ("Доброе утро!", ["morning"]),
    ("Я люблю", ["love"]),
    ("Я люблю читать книги", ["love", "book"]),
    ("Я люблю читать книги вечером.", ["book", "read", "evening|tonight"]),
    ("Завтра мы поедем в Москву.", ["tomorrow", "Moscow"]),
    ("Где находится библиотека?", ["library"]),
    ("Сегодня солнечно. Завтра будет дождь.", ["sun", "tomorrow", "rain"]),
    ("Пожалуйста, откройте окно.", ["window"]),
];

async Task Check(int index)
{
    var (source, expected) = samples[index];
    var start = Stopwatch.GetTimestamp();
    var result = await translator.TranslateAsync(source, "English", token);
    var elapsed = Stopwatch.GetElapsedTime(start);
    var match = result.Succeeded && expected.All(x =>
        x.Split('|').Any(term => result.Text!.Contains(term, StringComparison.OrdinalIgnoreCase)));
    Console.WriteLine($"sample={index} ok={match} status={result.Failure} elapsedMs={elapsed.TotalMilliseconds:F1}");
    Require(match, $"Sample {index}");
}

for (var i = 0; i < samples.Length; i++) await Check(i);
await Task.WhenAll(Check(0), Check(5));
using var cancel = new CancellationTokenSource();
var longText = string.Concat(Enumerable.Repeat(samples[6].Source + " ", 30));
var longRequest = translator.TranslateAsync(longText, "English", cancel.Token);
using var queued = new CancellationTokenSource();
var queuedRequest = translator.TranslateAsync(samples[0].Source, "English", queued.Token);
queued.Cancel();
await ExpectCancellation(queuedRequest);
cancel.CancelAfter(10);
await ExpectCancellation(longRequest);
await Check(0);

await translator.UnloadAsync();
var scratch = Directory.CreateTempSubdirectory("offline-translation-");
var translation = Path.Combine(scratch.FullName, "Translation");
var badPack = Path.Combine(translation, "opus-mt-ru-en");
var badFile = Path.Combine(badPack, "tokenizer.json");
try
{
    Environment.SetEnvironmentVariable(rootVariable, scratch.FullName);
    await translator.WarmUpAsync(token);
    var missing = await translator.TranslateAsync(samples[0].Source, "English", token);
    Require(missing.Failure == TranslationFailureKind.EngineMissing && missing.Text is null, "Missing files");
    Directory.CreateDirectory(badPack);
    File.WriteAllText(badFile, "{}");
    var broken = await translator.TranslateAsync(samples[0].Source, "English", token);
    Require(broken.Failure == TranslationFailureKind.ModelInvalid && broken.Text is null, "Invalid digest");
}
finally
{
    Environment.SetEnvironmentVariable(rootVariable, root);
    File.Delete(badFile);
    if (Directory.Exists(badPack)) Directory.Delete(badPack);
    if (Directory.Exists(translation)) Directory.Delete(translation);
    scratch.Delete();
}

var warm = Stopwatch.GetTimestamp();
await translator.WarmUpAsync(token);
Console.WriteLine($"warmUpMs={Stopwatch.GetElapsedTime(warm).TotalMilliseconds:F1}");
await Check(5);
var active = translator.TranslateAsync(longText, "English", token);
await Task.Delay(15, token);
translator.Dispose();
await ExpectCancellation(active);
await translator.UnloadAsync();
Console.WriteLine("PASS");
