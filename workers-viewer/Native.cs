using System;
using System.Runtime.InteropServices;

/// <summary>The Windows calls shared by several classes.</summary>
static class Native
{
    const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    const uint STILL_ACTIVE = 259;
    const uint MB_ICONWARNING = 0x30;
    const int SW_SHOWNORMAL = 1;

    /// <summary>Milliseconds since Windows started. Environment.TickCount turns negative after 24.9 days, and Stopwatch loads
    /// System.dll, which takes 1.6 MB.</summary>
    public static long Milliseconds { get { return (long)GetTickCount64(); } }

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

    /// <summary>The length and last write of a file, or of a folder, by itself: its parent folder's own record of them lags while a
    /// writer holds the file open. False when there is none.</summary>
    public static bool TryGetFileState(string path, out long length, out DateTime writtenAt)
    {
        FileAttributeData data;
        bool exists = GetFileAttributesEx(path, 0, out data);
        length = exists ? (long)data.LengthHigh << 32 | data.LengthLow : 0;
        writtenAt = exists ? DateTime.FromFileTimeUtc((long)data.WrittenHigh << 32 | data.WrittenLow) : DateTime.MinValue;
        return exists;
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

    [StructLayout(LayoutKind.Sequential)]
    struct FileAttributeData
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh, LengthHigh, LengthLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetFileAttributesEx(string path, int level, out FileAttributeData data);
    [DllImport("kernel32.dll")] static extern ulong GetTickCount64();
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
