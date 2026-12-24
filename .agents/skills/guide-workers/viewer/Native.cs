using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

/// <summary>The Windows calls shared by several classes.</summary>
static class Native
{
    const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    const uint STILL_ACTIVE = 259;
    const uint MB_ICONWARNING = 0x30;
    const int SW_SHOWNORMAL = 1;

    static readonly Stopwatch CLOCK = Stopwatch.StartNew();

    /// <summary>Milliseconds since the start. Environment.TickCount turns negative after 24.9 days.</summary>
    public static long Milliseconds { get { return CLOCK.ElapsedMilliseconds; } }

    public static bool IsProcessAlive(long processId)
    {
        if (processId <= 0) return false;
        IntPtr process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)processId);
        if (process == IntPtr.Zero) return false;
        uint exitCode;
        bool isAlive = GetExitCodeProcess(process, out exitCode) && exitCode == STILL_ACTIVE;
        CloseHandle(process);
        return isAlive;
    }

    /// <summary>Collects the garbage, then gives the pages this process no longer uses back to Windows.</summary>
    public static void ReleaseMemory()
    {
        GC.Collect();
        SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
    }

    public static void OpenInBrowser(string url)
    {
        ShellExecute(IntPtr.Zero, "open", url, null, null, SW_SHOWNORMAL);
    }

    public static void ShowWarning(string text)
    {
        MessageBox(IntPtr.Zero, text, "Workers viewer", MB_ICONWARNING);
    }

    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool isInherited, uint processId);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr minimum, IntPtr maximum);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr ShellExecute(IntPtr window, string verb, string file, string parameters, string folder, int show);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int MessageBox(IntPtr window, string text, string caption, uint type);
}
