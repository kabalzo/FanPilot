using System.Runtime.InteropServices;

namespace FanPilot.Service;

/// <summary>
/// Hidden top-level window so that NSSM's "WM_CLOSE" / "WM_QUIT" stop methods (used when the
/// app has no console) still trigger a graceful shutdown — which returns every fan to BIOS control.
/// </summary>
internal static class ShutdownWindow
{
    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int x;
        public int y;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string cls, string name, uint style, int x, int y, int w, int h,
        IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG msg, IntPtr h, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG msg);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);

    private static WndProcDelegate? _proc; // keep the delegate alive
    private static Action? _onClose;

    public static void Start(Action onClose, ILogger log)
    {
        _onClose = onClose;
        var t = new Thread(() =>
        {
            try
            {
                _proc = WndProc;
                var wc = new WNDCLASSEX
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
                    hInstance = GetModuleHandle(null),
                    lpszClassName = "FanPilotServiceShutdownWindow",
                };
                RegisterClassEx(ref wc);
                var hwnd = CreateWindowEx(0, wc.lpszClassName, "FanPilot Service", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
                if (hwnd == IntPtr.Zero)
                {
                    log.LogDebug("Shutdown window could not be created ({Err})", Marshal.GetLastWin32Error());
                    return;
                }
                while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }
                Fire(); // WM_QUIT posted to our thread
            }
            catch (Exception ex)
            {
                log.LogDebug(ex, "Shutdown window thread failed");
            }
        })
        { IsBackground = true, Name = "FanPilot.ShutdownWindow" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
    }

    private static IntPtr WndProc(IntPtr h, uint msg, IntPtr w, IntPtr l)
    {
        const uint WM_CLOSE = 0x0010, WM_QUERYENDSESSION = 0x0011, WM_ENDSESSION = 0x0016;
        switch (msg)
        {
            case WM_CLOSE:
                Fire();
                return IntPtr.Zero;
            case WM_ENDSESSION:
                if (w != IntPtr.Zero) Fire(); // zero: the shutdown was cancelled
                return IntPtr.Zero;
            case WM_QUERYENDSESSION:
                return 1;
            default:
                return DefWindowProc(h, msg, w, l);
        }
    }

    private static void Fire() => Interlocked.Exchange(ref _onClose, null)?.Invoke();
}
