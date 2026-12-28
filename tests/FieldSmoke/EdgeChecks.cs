using System.Diagnostics;
using System.IO;
using System.Net.WebSockets;
using System.Text.Json;
using Egoist.Voice.Services;

internal sealed partial class FieldChecks
{
    private async Task EdgeAsync(bool online)
    {
        if (AppContext.BaseDirectory != @"C:\DevLabIn\" || !Directory.Exists(@"C:\DevLabOut"))
            throw new InvalidOperationException("Sandbox only");

        var chrome = File.Exists(@"C:\DevLabIn\chrome\chrome.exe");
        var executable = chrome ? @"C:\DevLabIn\chrome\chrome.exe" : new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles }
            .Select(folder => Path.Combine(Environment.GetFolderPath(folder), @"Microsoft\Edge\Application\msedge.exe"))
            .FirstOrDefault(File.Exists);
        if (executable == null)
        {
            Console.WriteLine("edge unavailable=missing-browser");
            failed++;
            return;
        }

        var root = Directory.CreateDirectory(@"C:\slog-edge-" + Guid.NewGuid().ToString("N")).FullName;
        if (chrome)
        {
            var local = Path.Combine(root, "chrome");
            Microsoft.VisualBasic.FileIO.FileSystem.CopyDirectory(Path.GetDirectoryName(executable)!, local);
            executable = Path.Combine(local, "chrome.exe");
        }
        Console.WriteLine($"Browser={Path.GetFileName(executable)} version={FileVersionInfo.GetVersionInfo(executable).FileVersion}");
        var profile = Path.Combine(root, "profile");
        Directory.CreateDirectory(profile);
        var page = Path.Combine(root, "editor.html");
        File.WriteAllText(page, """
            <!doctype html>
            <meta charset="utf-8">
            <title>Slog Edge</title>
            <style>textarea, div { display: block; width: 440px; height: 90px; border: 1px solid; }</style>
            <div id="editor" contenteditable="true" role="textbox" aria-label="Editor"></div>
            <textarea id="area" aria-label="Text area"></textarea>
            """);
        var url = new Uri(page).AbsoluteUri;
        using var browser = Program.Launch(executable, "--force-renderer-accessibility",
            "--no-first-run", "--no-default-browser-check", "--remote-debugging-port=0", "--disable-sync",
            "--disable-background-networking", "--disable-gpu",
            "--user-data-dir=" + profile, "--new-window", url);
        using var socket = new ClientWebSocket();
        var publicPage = false;
        var checking = false;
        try
        {
            var portFile = Path.Combine(profile, "DevToolsActivePort");
            var deadline = Stopwatch.StartNew();
            // The browser can create the file before finishing its second line.
            string[] endpoint = [];
            while (deadline.Elapsed < TimeSpan.FromSeconds(40))
            {
                if (browser.HasExited) throw new InvalidOperationException($"Browser exit=0x{browser.ExitCode:X8}");
                try
                {
                    if (File.Exists(portFile)) endpoint = File.ReadAllLines(portFile);
                    if (endpoint.Length >= 2 && endpoint[1].Length > 0) break;
                }
                catch (IOException) { /* Chrome is still writing the endpoint. */ }
                await Task.Delay(100);
            }
            Console.WriteLine($"Browser endpoint waitMs={deadline.ElapsedMilliseconds} lines={endpoint.Length}");
            if (endpoint.Length < 2) throw new TimeoutException("Browser endpoint unavailable");
            if (endpoint.Length != 2 || !int.TryParse(endpoint[0], out var port) ||
                !endpoint[1].StartsWith("/devtools/browser/", StringComparison.Ordinal))
                throw new InvalidDataException();
            using var connect = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}{endpoint[1]}"), connect.Token);

            var request = 0;
            string? session = null;
            async Task<JsonElement> Command(string method, object parameters)
            {
                var id = ++request;
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = parameters, sessionId = session },
                    new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, timeout.Token)
                    .ConfigureAwait(false);
                var buffer = new byte[8192];
                while (true)
                {
                    using var message = new MemoryStream();
                    WebSocketReceiveResult part;
                    do
                    {
                        part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token).ConfigureAwait(false);
                        if (part.MessageType != WebSocketMessageType.Text) throw new InvalidDataException();
                        message.Write(buffer, 0, part.Count);
                    } while (!part.EndOfMessage);
                    using var response = JsonDocument.Parse(message.ToArray());
                    var reply = response.RootElement;
                    if (!reply.TryGetProperty("id", out var replyId) || replyId.GetInt32() != id) continue;
                    return reply.GetProperty("result").Clone();
                }
            }

            async Task<string> Evaluate(string expression)
            {
                var result = await Command("Runtime.evaluate", new { expression, returnByValue = true }).ConfigureAwait(false);
                return result.GetProperty("result").GetProperty("value").GetString()!;
            }

            string EvaluateSync(string expression) => Evaluate(expression).GetAwaiter().GetResult();

            string? target = null;
            deadline.Restart();
            while (target == null && deadline.Elapsed < TimeSpan.FromSeconds(12))
            {
                var targets = await Command("Target.getTargets", new { });
                foreach (var item in targets.GetProperty("targetInfos").EnumerateArray())
                {
                    if (item.GetProperty("type").GetString() == "page" && item.GetProperty("url").GetString() == url)
                        target = item.GetProperty("targetId").GetString();
                }
                if (target == null) await Task.Delay(100);
            }
            if (target == null) throw new InvalidOperationException();
            var attached = await Command("Target.attachToTarget", new { targetId = target, flatten = true });
            session = attached.GetProperty("sessionId").GetString();
            await Command("Page.bringToFront", new { });

            async Task RunCheck(string name, string setup)
            {
                if (await Evaluate(setup) != "ready") throw new InvalidOperationException();
                await Task.Delay(250);
                var handle = NativeMethods.GetForegroundWindow();
                if (handle == 0 || GameForegroundPolicy.GetWindowThreadProcessId(handle, out var pid) == 0 ||
                    pid != browser.Id || await Evaluate("String(document.hasFocus() && window.slogCheck?.focused())") != "true")
                    throw new InvalidOperationException();
                var focus = NativeLiveEditTarget.FocusForWindow(handle);
                if (focus == 0) throw new InvalidOperationException();

                string First()
                {
                    var parts = EvaluateSync("window.slogCheck.status()").Split(',');
                    changes = int.Parse(parts[0]);
                    otherChanges = int.Parse(parts[1]);
                    return parts[2] switch { "yes" => Phrase, "empty" => "", _ => "Mismatch" };
                }

                checking = true;
                if (peerMode)
                {
                    Console.WriteLine($"{name} inspection=DOM.backendNodeId");
                    provider = () =>
                    {
                        var active = Command("Runtime.evaluate", new { expression = "window.slogCheck.editable()" })
                            .GetAwaiter().GetResult().GetProperty("result");
                        if (!active.TryGetProperty("objectId", out var obj)) return default;
                        var objectId = obj.GetString();
                        try
                        {
                            var data = Command("DOM.describeNode", new { objectId }).GetAwaiter().GetResult();
                            var id = data.GetProperty("node").GetProperty("backendNodeId").GetInt32();
                            return id <= 0 ? default : new DictationField(FieldAccess.Writable, focus, [id])
                            {
                                ProviderProcess = pid, ControlTypeId = System.Windows.Automation.ControlType.Edit.Id
                            };
                        }
                        finally { Command("Runtime.releaseObject", new { objectId }).GetAwaiter().GetResult(); }
                    };
                }
                try
                {
                    await CheckAsync(name, handle, focus, true, First, () => otherChanges == 0 ? "" : "unexpected",
                        () => RequireFocus("second"), () => RequireFocus("first"), null);
                }
                finally { provider = null; }
                checking = false;
                void RequireFocus(string field)
                {
                    if (EvaluateSync($"window.slogCheck.{field}()") != "ok")
                        throw new InvalidOperationException("Browser focus did not move");
                }
            }

            var phrase = JsonSerializer.Serialize(Phrase);
            string Setup(string fields) => """
                (() => {
                    const expected = PHRASE;
                    FIELDS
                    const value = el => el instanceof HTMLTextAreaElement ? el.value : el.textContent;
                    if (!first || !first.isConnected || value(first) !== '' || (second && value(second) !== ''))
                        return 'unavailable';
                    let changes = 0, other = 0;
                    first.addEventListener('input', () => changes++);
                    second?.addEventListener('input', () => other++);
                    window.slogCheck = {
                        editable: () => {
                            const active = document.activeElement;
                            if (!document.hasFocus() || !active?.isConnected || (active !== first && active !== second))
                                return null;
                            return active.isContentEditable || (active instanceof HTMLTextAreaElement &&
                                !active.disabled && !active.readOnly) ? active : null;
                        },
                        focused: () => first.isConnected && document.activeElement === first,
                        first: () => { first.focus(); return document.hasFocus() && document.activeElement === first ? 'ok' : 'failed'; },
                        second: () => { second.focus(); return document.hasFocus() && document.activeElement === second ? 'ok' : 'failed'; },
                        status: () => {
                            const text = value(first);
                            const result = !first.isConnected || (second && value(second) !== '') ? 'bad'
                                : text === expected ? 'yes' : text === '' ? 'empty' : 'bad';
                            return [changes, other, result].join(',');
                        }
                    };
                    first.focus();
                    return window.slogCheck.focused() ? 'ready' : 'unavailable';
                })()
                """.Replace("PHRASE", phrase).Replace("FIELDS", fields);

            foreach (var name in new[] { "edge-editor", "edge-textarea", "edge-move", "edge-switch", "edge-paragraph-move" })
            {
                var first = name == "edge-textarea" ? "area" : "editor";
                var second = first == "area" ? "editor" : "area";
                var paragraph = name == "edge-paragraph-move" ? "first.innerHTML = '<p><br></p>';" : "";
                await RunCheck(chrome ? name.Replace("edge-", "chrome-") : name, Setup($"""
                    const first = document.getElementById('{first}');
                    const second = document.getElementById('{second}');
                    first.textContent = second.textContent = '';
                    document.getElementById('area').value = '';
                    {paragraph}
                    """));
            }
            if (!online) return;

            publicPage = true;
            var navigation = await Command("Page.navigate", new { url = "https://chatgpt.com/" });
            if (navigation.TryGetProperty("errorText", out var networkError))
            {
                Console.WriteLine($"chatgpt-move unavailable=navigation network={networkError.GetString()}");
                return;
            }
            var ready = """
                (() => {
                    if (location.href !== 'https://chatgpt.com/' || document.readyState !== 'complete' ||
                        document.querySelector('dialog[open], [role=dialog], #challenge-form, [data-testid=profile-button]') ||
                        !document.querySelector('[data-testid=login-button], [data-testid=login-button-header], a[href^="/auth/login"]')) return 'unavailable';
                    const fields = document.querySelectorAll('#prompt-textarea[contenteditable=true], textarea#prompt-textarea');
                    const editor = fields[0];
                    if (fields.length !== 1 || !editor.getClientRects().length || !editor.checkVisibility() ||
                        editor.closest('[inert], [aria-hidden=true], [role=dialog]')) return 'unavailable';
                    if (editor instanceof HTMLTextAreaElement)
                        return !editor.disabled && !editor.readOnly && editor.value === '' ? 'ready' : 'unavailable';
                    return editor.isContentEditable && editor.textContent === '' && !editor.querySelector('img, video, a, [contenteditable=false]')
                        ? 'ready' : 'unavailable';
                })()
                """;
            deadline.Restart();
            var dismissed = 0;
            while (deadline.Elapsed < TimeSpan.FromSeconds(20))
            {
                if (dismissed < 2 && await Evaluate("""
                    (() => {
                        if (location.origin !== 'https://chatgpt.com' ||
                            document.querySelector('#challenge-form, [data-testid=profile-button]')) return 'skip';
                        const choices = [...document.querySelectorAll('dialog[open] button, [role=dialog] button')]
                            .filter(b => !b.disabled && b.getClientRects().length && b.checkVisibility() &&
                                (/^(Reject (all|non-essential)( cookies)?|Отклонить все|Stay logged out|Continue without logging in|Остаться без входа|Продолжить без входа)$/i.test(b.innerText.trim()) ||
                                 (/^(Close|Close dialog|Закрыть)$/i.test(b.ariaLabel || '') &&
                                  b.closest('[role=dialog]')?.querySelector('[data-testid*=login], a[href*="login"]'))));
                        if (choices.length !== 1) return 'skip';
                        choices[0].click();
                        return 'dismissed';
                    })()
                    """) == "dismissed") dismissed++;
                if (await Evaluate(ready) == "ready")
                {
                    await RunCheck("chatgpt-move", Setup($"""
                        if ({ready} !== 'ready') return 'unavailable';
                        const first = document.getElementById('prompt-textarea');
                        const second = null;
                        """));
                    return;
                }
                await Task.Delay(300);
            }
            Console.WriteLine("chatgpt-move unavailable=public-empty-composer");
            var pageState = await Evaluate("""
                JSON.stringify({
                    site: location.origin === 'https://chatgpt.com',
                    ready: document.readyState === 'complete',
                    editor: !!document.querySelector('#prompt-textarea[contenteditable=true]'),
                    dialog: !!document.querySelector('dialog[open], [role=dialog]'),
                    regionRestricted: /unsupported country|not available in your country|недоступен в вашей стране|unsupported_country/i.test(document.body.innerText),
                    loginDialog: !!document.querySelector('[role=dialog] a[href*="login"], [role=dialog] [data-testid*=login]'),
                    cookieDialog: !!document.querySelector('[role=dialog] [data-testid*=cookie]'),
                    errorDialog: /something went wrong|что-то пошло не так|unable to load|access denied/i.test(document.body.innerText),
                    editableCount: document.querySelectorAll('[contenteditable=true]').length,
                    textareaCount: document.querySelectorAll('textarea').length,
                    availableTextarea: !!document.querySelector('textarea#prompt-textarea:enabled:not([readonly])')?.checkVisibility(),
                    challenge: !!document.querySelector('#challenge-form, #challenge-running, iframe[src*="challenges.cloudflare.com"]'),
                    loggedOut: !!document.querySelector('[data-testid=login-button], a[href^="/auth/login"]')
                })
                """);
            Console.WriteLine($"chatgpt-state={pageState} dismissed={dismissed}");
        }
        catch (Exception error)
        {
            if (publicPage && !checking)
                Console.WriteLine($"chatgpt-move unavailable={error.GetType().Name}");
            else
            {
                failed++;
                Console.WriteLine($"{(publicPage ? "chatgpt-move" : "browser")} failed={error.GetType().Name} {error.StackTrace}");
            }
        }
        finally
        {
            if (!browser.HasExited)
            {
                browser.Kill(entireProcessTree: true);
                await browser.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }
}
