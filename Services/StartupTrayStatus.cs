using System.Drawing;
using Forms = System.Windows.Forms;

namespace Egoist.Voice.Services;

/// <summary>
/// Временная иконка трея на время ожидания микрофона при старте (окна и основного трея ещё нет).
/// Создаётся лениво — только если первая попытка не удалась.
/// </summary>
internal sealed class StartupTrayStatus : IDisposable
{
    private Forms.NotifyIcon? _icon;
    private Icon? _ownedIcon;
    private Forms.ContextMenuStrip? _ownedMenu;
    private bool _detached;

    internal void ShowWaiting(int retry) =>
        Show($"Слог — ожидаю микрофон (попытка {retry} из {MicrophoneStartupRetry.MaximumRetries})", null);

    internal void ShowFailed(Action exit) =>
        Show("Слог — микрофон недоступен. Выход: правый клик", exit);

    /// <summary>Передаёт владение иконкой вызывающему: Dispose этого объекта её уже не закроет.</summary>
    internal IDisposable Detach()
    {
        _detached = true;
        var owner = new Owner(_icon, _ownedIcon, _ownedMenu);
        _icon = null;
        _ownedIcon = null;
        _ownedMenu = null;
        return owner;
    }

    private void Show(string text, Action? exit)
    {
        try
        {
            if (_icon is null)
            {
                try { _ownedIcon = Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? ""); } catch { }
                _icon = new Forms.NotifyIcon { Icon = _ownedIcon ?? SystemIcons.Application, Visible = true };
            }
            _icon.Text = text.Length > 63 ? text[..63] : text;
            if (exit is not null)
            {
                _icon.ContextMenuStrip = null;
                _ownedMenu?.Dispose();
                var menu = new Forms.ContextMenuStrip();
                menu.Items.Add("Выход", null, (_, _) => exit());
                _ownedMenu = menu;
                _icon.ContextMenuStrip = menu;
            }
        }
        catch (Exception exception) { AppLog.Write("Startup tray status failed", exception); }
    }

    public void Dispose()
    {
        if (!_detached)
        {
            Owner.Close(_icon, _ownedIcon, _ownedMenu);
        }
        _icon = null;
        _ownedIcon = null;
        _ownedMenu = null;
    }

    private sealed class Owner(Forms.NotifyIcon? icon, Icon? ownedIcon, Forms.ContextMenuStrip? ownedMenu) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            Close(icon, ownedIcon, ownedMenu);
        }

        internal static void Close(Forms.NotifyIcon? target, Icon? gdiIcon, Forms.ContextMenuStrip? menu)
        {
            if (target is not null)
            {
                target.Visible = false;
                target.ContextMenuStrip = null;
                target.Dispose();
            }
            menu?.Dispose();
            gdiIcon?.Dispose();
        }
    }
}
