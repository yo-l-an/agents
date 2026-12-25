using System;
using System.Runtime.InteropServices;

/// <summary>Tells whether something changed in a folder, by asking Windows for one flag instead of reading the folder.</summary>
sealed class FolderWatch
{
    /// <summary>A file or folder was added, removed or renamed in it, or in any folder under it.</summary>
    public const uint NAMES_BELOW = 0x3;
    /// <summary>One of its files was added, removed, renamed or written.</summary>
    public const uint FILES = 0x1 | 0x8 | 0x10;

    static readonly IntPtr NONE = new IntPtr(-1);

    readonly string folder;
    readonly uint changes;
    IntPtr handle = NONE;

    public FolderWatch(string folder, uint changes)
    {
        this.folder = folder;
        this.changes = changes;
    }

    /// <summary>Whether it changed since the last call. True on the first one, and while the folder cannot be watched.</summary>
    public bool HasChanged()
    {
        if (handle == NONE)
        {
            handle = FindFirstChangeNotification(folder, changes == NAMES_BELOW, changes);
            return true;
        }
        if (WaitForSingleObject(handle, 0) != 0) return false;
        if (!FindNextChangeNotification(handle)) Release();
        return true;
    }

    public void Release()
    {
        if (handle != NONE) FindCloseChangeNotification(handle);
        handle = NONE;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindFirstChangeNotification(string folder, bool isDeep, uint changes);
    [DllImport("kernel32.dll")] static extern bool FindNextChangeNotification(IntPtr handle);
    [DllImport("kernel32.dll")] static extern bool FindCloseChangeNotification(IntPtr handle);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
}
