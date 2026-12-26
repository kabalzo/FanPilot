using System.Runtime.InteropServices;
using static FanPilot.Tray.Native;

namespace FanPilot.Tray;

/// <summary>
/// Notification-area icon (NOTIFYICON_VERSION_4). Hover shows the standard tooltip, so the icon can still be
/// clicked and dragged like any other; a click opens FanPilot's panel, a double-click the dashboard.
/// </summary>
internal sealed class TrayIcon : NativeWindow, IDisposable
{
    private const int CallbackMessage = WM_USER + 0x55;
    private const int IconId = 1;
    private static readonly int WM_TASKBARCREATED = RegisterWindowMessage("TaskbarCreated");

    private IntPtr _hIcon;
    private string _tip = "FanPilot";
    private bool _added;

    public event Action? Click;
    public event Action? DoubleClick;
    public event Action<Point>? MenuRequested;
    public event Action? BalloonClicked;

    private bool _skipNextUp;
    private long _lastKeySelect;

    public TrayIcon()
    {
        // A hidden top-level window (not message-only) so it also receives the TaskbarCreated broadcast.
        CreateHandle(new CreateParams { Caption = "FanPilot.TrayWindow", Style = 0, ExStyle = 0x80 /* WS_EX_TOOLWINDOW */ });
    }

    private NOTIFYICONDATA Data(int flags) => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = Handle,
        uID = IconId,
        uFlags = flags,
        uCallbackMessage = CallbackMessage,
        hIcon = _hIcon,
        szTip = _tip,
        szInfo = "",
        szInfoTitle = "",
    };

    /// <summary>Sets the icon (ownership of <paramref name="hIcon"/> passes to this object) and the accessible tooltip text.</summary>
    public void Set(IntPtr hIcon, string tip, bool ownsIcon)
    {
        var old = _hIcon;
        bool freeOld = _ownsIcon;
        _hIcon = hIcon;
        _ownsIcon = ownsIcon;
        _tip = tip.Length > 127 ? tip[..127] : tip;
        var d = Data(NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP);
        if (!_added || !Shell_NotifyIcon(NIM_MODIFY, ref d)) Add(ref d);
        if (old != IntPtr.Zero && old != hIcon && freeOld) DestroyIcon(old);
    }
    private bool _ownsIcon;

    private void Add(ref NOTIFYICONDATA d)
    {
        _added = Shell_NotifyIcon(NIM_ADD, ref d);
        if (!_added)
        {
            // While Explorer is busy a call can fail although it worked, and then the icon is already there. Start over.
            var gone = Data(0);
            Shell_NotifyIcon(NIM_DELETE, ref gone);
            _added = Shell_NotifyIcon(NIM_ADD, ref d);
        }
        if (!_added) return; // no taskbar yet; the next change tries again
        d.uVersion = NOTIFYICON_VERSION_4;
        Shell_NotifyIcon(NIM_SETVERSION, ref d);
    }

    /// <summary>False when the last attempt to show the icon failed.</summary>
    public bool Shown => _added;

    public void SetTip(string tip)
    {
        _tip = tip.Length > 127 ? tip[..127] : tip;
        if (!_added) return;
        var d = Data(NIF_TIP | NIF_SHOWTIP);
        Shell_NotifyIcon(NIM_MODIFY, ref d);
    }

    public const int MaxBalloonText = 255;

    public void ShowBalloon(string title, string text, int level)
    {
        if (!_added) return;
        var d = Data(NIF_INFO);
        d.szInfoTitle = title.Length > 63 ? title[..63] : title;
        d.szInfo = text.Length > MaxBalloonText ? text[..MaxBalloonText] : text;
        d.dwInfoFlags = (level >= 2 ? NIIF_ERROR : level == 1 ? NIIF_WARNING : NIIF_INFO) | NIIF_RESPECT_QUIET_TIME;
        Shell_NotifyIcon(NIM_MODIFY, ref d);
    }

    /// <summary>Screen rectangle of the icon, or null when the shell cannot tell (e.g. hidden in overflow).</summary>
    public Rectangle? Bounds()
    {
        var id = new NOTIFYICONIDENTIFIER { cbSize = Marshal.SizeOf<NOTIFYICONIDENTIFIER>(), hWnd = Handle, uID = IconId };
        return Shell_NotifyIconGetRect(ref id, out var r) == 0 ? r.ToRectangle() : null;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == CallbackMessage)
        {
            int evt = (int)((long)m.LParam & 0xFFFF);
            long w = (long)m.WParam;
            var anchor = new Point((short)(w & 0xFFFF), (short)((w >> 16) & 0xFFFF));
            switch (evt)
            {
                case WM_LBUTTONUP:
                    // The button-up that ends a double-click must not toggle the panel again.
                    if (_skipNextUp) _skipNextUp = false;
                    else Click?.Invoke();
                    break;
                case WM_LBUTTONDBLCLK:
                    _skipNextUp = true;
                    DoubleClick?.Invoke();
                    break;
                case NIN_KEYSELECT:
                    // Enter can arrive twice for one key press.
                    if (Environment.TickCount64 - _lastKeySelect > 300) Click?.Invoke();
                    _lastKeySelect = Environment.TickCount64;
                    break;
                case WM_CONTEXTMENU: MenuRequested?.Invoke(anchor); break;
                case NIN_BALLOONUSERCLICK: BalloonClicked?.Invoke(); break;
            }
            return;
        }
        if (m.Msg == WM_TASKBARCREATED)
        {
            _added = false; // explorer restarted: add the icon again
            Set(_hIcon, _tip, _ownsIcon);
            return;
        }
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (_added)
        {
            var d = Data(0);
            Shell_NotifyIcon(NIM_DELETE, ref d);
            _added = false;
        }
        if (_hIcon != IntPtr.Zero && _ownsIcon) DestroyIcon(_hIcon);
        _hIcon = IntPtr.Zero;
        DestroyHandle();
    }
}
