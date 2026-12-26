using System.Runtime.InteropServices;
using System.Text;

namespace FanPilot.Service.Processes;

internal static class Native
{
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, int flags, StringBuilder exeName, ref int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetDefaultDllDirectories(uint flags);

    [DllImport("kernel32.dll")]
    private static extern bool QueryUnbiasedInterruptTime(out ulong time);

    /// <summary>Milliseconds since Windows started, without the time asleep.</summary>
    public static long AwakeMs => QueryUnbiasedInterruptTime(out var t) ? (long)(t / 10_000) : Environment.TickCount64;

    /// <summary>
    /// The hardware library asks for DLLs of all makes of graphics cards and controllers by name. Windows would look for the missing ones in
    /// every folder of PATH, and any user may be able to write to one of those. Only the program folder and System32 count from now on.
    /// </summary>
    public static bool IgnorePathForLibraries() => SetDefaultDllDirectories(0x1000); // LOAD_LIBRARY_SEARCH_DEFAULT_DIRS

    public static string? ProcessPath(int pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString(0, size) : null;
        }
        finally { CloseHandle(h); }
    }
}
