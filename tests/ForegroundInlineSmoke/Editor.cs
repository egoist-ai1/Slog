using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Web.WebView2.Core;

internal static class Editor
{
    const string Page = """
        <!doctype html><meta charset="utf-8">
        <style>body{font:16px Segoe UI;color:#234}div,input,textarea{display:block;box-sizing:border-box;width:100%;padding:8px;
        font:18px Segoe UI;height:56px;border:1px solid #789;border-radius:8px;margin:12px 0}p{margin:0}</style>
        <div contenteditable="true" role="textbox" aria-label="Сообщение" aria-multiline="true"><p><br></p></div>
        <textarea aria-label="Текст"></textarea>
        <input aria-label="Строка">
        <script>
        const fields = [...document.querySelectorAll('div,textarea,input')];
        let active, blur=0, wrong=0, redraw=false, clicks=0;
        document.addEventListener('click', e=>{if(active.contains(e.target))++clicks;else ++wrong;});
        document.addEventListener('keydown',e=>{if (['Enter','Tab'].includes(e.key)){++wrong;e.preventDefault()}});
        document.addEventListener('focusout',e=>{if(e.target===active)++blur});
        document.addEventListener('input',e=>{
          if(e.target!==active || !e.isTrusted)++wrong;
          if(redraw && active===fields[0]){
            const pos=getSelection().anchorOffset, p=document.createElement('p');
            p.textContent=active.textContent;active.replaceChildren(p);
            if(p.firstChild)getSelection().collapse(p.firstChild,Math.min(p.firstChild.length,pos));
          }
        });
        function setup(index) {
          redraw=index===3;
          active=fields[redraw ? 0 : index];
          fields[0].innerHTML='<p><br></p>';
          fields[1].value=fields[2].value='';
          return clickAt(index);
        }
        function clickAt(index){
          active=fields[index];
          active.blur();
          clicks=blur=wrong=0;
          const r=active.getBoundingClientRect();
          return [(r.left+18)*devicePixelRatio,(r.top+16)*devicePixelRatio,r.left+18,r.top+16];
        }
        function check(expected){
          const v=active===fields[0]?active.textContent:active.value;
          return [+(v===expected),+document.hasFocus(),+(document.activeElement===active),
            blur,wrong,v.length,+(v.includes('\u00a0')),clicks].join(',');
        }
        </script>
        """;
    public static int Run()
    {
        var app = new Application();
        using var web = new WebView2 { Height = 260, Margin = new Thickness(8) };
        var edit = new TextBox { FontSize = 18, Height = 46, Padding = new Thickness(8), Margin = new Thickness(16, 0, 16, 10) };
        var outer = new StackPanel();
        outer.Children.Add(new TextBlock { Text = "Проверка ввода  ·  Любой клик остановит тест", FontSize = 18, Margin = new Thickness(16, 16, 16, 2) });
        outer.Children.Add(web);
        outer.Children.Add(edit);
        var window = new Window
        {
            Width = 600,
            Height = 434,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ResizeMode = ResizeMode.NoResize,
            Title = "Слог 3.10.1  ·  Локальная проверка",
            Content = outer
        };
        var stop = new DispatcherTimer { Interval = TimeSpan.FromSeconds(18) };
        stop.Tick += (_, _) => window.Close();
        bool closing = false;
        window.Closing += (_, _) => closing = true;
        window.Deactivated += (_, _) => { if (!closing) { Console.Error.WriteLine("deactivated"); window.Dispatcher.BeginInvoke(() => { if (!closing) window.Close(); }); } };
        window.PreviewMouseDown += (_, _) => { Console.Error.WriteLine("pointer"); window.Close(); };
        window.Loaded += async (_, _) =>
        {
            try
            {
                stop.Start();
                var env = await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(Path.GetTempPath(), "wv-" + Guid.NewGuid().ToString("N")),
                    options: new CoreWebView2EnvironmentOptions("--force-renderer-accessibility --disable-background-networking --disable-sync --disable-features=msEdgeAutofill"));
                await web.EnsureCoreWebView2Async(env);
                web.CoreWebView2.Settings.AreDevToolsEnabled = false;
                web.CoreWebView2.Settings.IsPasswordAutosaveEnabled = false;
                web.CoreWebView2.Settings.IsGeneralAutofillEnabled = false;
                var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                web.NavigationCompleted += (_, e) => loaded.TrySetResult(e.IsSuccess);
                web.NavigateToString(Page);
                if (!await loaded.Task || !window.IsActive) throw new InvalidOperationException("Inactive");

                Console.WriteLine(new WindowInteropHelper(window).Handle);
                var index = -1;
                using var highlight = new Egoist.Voice.Controls.FieldHighlight();
                int lost = 0;
                edit.LostKeyboardFocus += (_, _) => lost++;
                while (await Task.Run(Console.ReadLine) is { } command && window.IsActive)
                {
                    if (command == "quit") break;
                    if (command == "old-prefix")
                    {
                        Console.WriteLine(await web.ExecuteScriptAsync("fields[0].textContent==='Привет'"));
                        continue;
                    }
                    if (command.StartsWith("bounds "))
                    {
                        var rect = JsonSerializer.Deserialize<double[]>(command[7..])!;
                        var bounds = new Rect(rect[0], rect[1], rect[2], rect[3]);
                        var host = Egoist.Voice.Services.NativeMethods.PhysicalBounds(new WindowInteropHelper(window).Handle);
                        if (!host.Contains(bounds)) throw new InvalidOperationException("bounds");
                        highlight.Show(bounds, () => window.IsActive);
                        Console.WriteLine("highlight");
                        continue;
                    }
                    var keep = command.StartsWith("click ");
                    if (int.TryParse(keep ? command[6..] : command, out var next))
                    {
                        index = next;
                        Point point;
                        if (index == 4)
                        {
                            edit.Focus(); edit.Clear(); lost = 0;
                            point = edit.PointToScreen(new Point(15, 12));
                        }
                        else
                        {
                            web.Focus();
                            var actionName = keep ? "clickAt" : "setup";
                            var r = JsonSerializer.Deserialize<double[]>(await web.ExecuteScriptAsync($"{actionName}({index})"))!;
                            foreach (var action in new[] { "mousePressed", "mouseReleased" })
                                await web.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                                    JsonSerializer.Serialize(new { type = action, x = r[2], y = r[3], button = "left", clickCount = 1 }));
                            point = web.PointToScreen(default) + new Vector(r[0], r[1]);
                        }
                        Console.WriteLine($"{(int)point.X},{(int)point.Y}");
                    }
                    else if (index == 4)
                        Console.WriteLine($"{(edit.Text == command ? 1 : 0)},1,{(edit.IsKeyboardFocused ? 1 : 0)},{lost},0,{edit.Text.Length},0");
                    else Console.WriteLine(JsonSerializer.Deserialize<string>(await web.ExecuteScriptAsync($"check({JsonSerializer.Serialize(command)})")));
                }
            }
            catch (Exception e) { Console.Error.WriteLine(e.GetType().Name); }
            finally { if (!closing && window.IsVisible) window.Close(); }
        };
        return app.Run(window);
    }
}
