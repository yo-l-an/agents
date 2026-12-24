using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

/// <summary>The viewer's icon in the Windows notification area, on a hidden window of its own. Written on the Windows API
/// directly: WinForms would double the memory of the whole program. A click opens the viewer; a right-click, the menu.</summary>
sealed class TrayIcon
{
    const int WM_DESTROY = 0x02, WM_CLOSE = 0x10, WM_SETTINGCHANGE = 0x1A, WM_NULL = 0, WM_LBUTTONUP = 0x202, WM_RBUTTONUP = 0x205, WM_TRAY = 0x8001;
    const int NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4;
    const int SM_CXSMICON = 49, SM_CYSMICON = 50, IMAGE_ICON = 1, LR_LOADFROMFILE = 0x10;
    const string THEME_KEY = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    const uint MF_STRING = 0, MF_SEPARATOR = 0x800, TPM_RETURNCMD = 0x100, TPM_RIGHTBUTTON = 2;
    const int OPEN_VIEWER = 1, TURN_OFF = 2;

    readonly WindowProcedure procedure;  // kept here: Windows holds the only other reference
    readonly string url, iconsFolder;
    readonly uint taskbarCreated;
    readonly IntPtr window;
    NotifyIconData icon;
    bool isTaskbarLight;

    /// <summary>ICONSFOLDER holds icon-white.ico, for a dark taskbar, and icon-dark.ico, for a light one.</summary>
    public TrayIcon(string windowClass, string url, string iconsFolder)
    {
        this.url = url;
        this.iconsFolder = iconsFolder;
        isTaskbarLight = IsTaskbarLight();
        procedure = OnMessage;
        SetProcessDPIAware();
        IntPtr module = GetModuleHandle(null);
        var definition = new WindowClass { Procedure = procedure, Module = module, Name = windowClass };
        RegisterClass(ref definition);
        window = CreateWindowEx(0, windowClass, "Workers viewer", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, module, IntPtr.Zero);
        taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        icon = new NotifyIconData
        {
            Size = Marshal.SizeOf(typeof(NotifyIconData)), Window = window, Id = 1, Flags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            CallbackMessage = WM_TRAY, Tip = "Workers viewer: on", Icon = LoadIcon()
        };
        Shell_NotifyIcon(NIM_ADD, ref icon);
    }

    /// <summary>Handles the icon's messages until Close.</summary>
    public void Run()
    {
        Message message;
        while (GetMessage(out message, IntPtr.Zero, 0, 0) > 0) DispatchMessage(ref message);
    }

    /// <summary>Removes the icon and ends Run. Any thread may call it.</summary>
    public void Close()
    {
        PostMessage(window, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Whether a viewer runs whose icon has this window class.</summary>
    public static bool IsShown(string windowClass)
    {
        return FindWindow(windowClass, null) != IntPtr.Zero;
    }

    /// <summary>Asks the viewer whose icon has this window class, if any, to close.</summary>
    public static void CloseOther(string windowClass)
    {
        IntPtr other = FindWindow(windowClass, null);
        if (other != IntPtr.Zero) PostMessage(other, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>The taskbar's theme, which Windows sets apart from the apps' one.</summary>
    static bool IsTaskbarLight()
    {
        return Equals(Registry.GetValue(THEME_KEY, "SystemUsesLightTheme", 0), 1);
    }

    IntPtr LoadIcon()
    {
        string path = Path.Combine(iconsFolder, isTaskbarLight ? "icon-dark.ico" : "icon-white.ico");
        return LoadImage(IntPtr.Zero, path, IMAGE_ICON, GetSystemMetrics(SM_CXSMICON), GetSystemMetrics(SM_CYSMICON), LR_LOADFROMFILE);
    }

    void FollowTheme()
    {
        if (IsTaskbarLight() == isTaskbarLight) return;
        isTaskbarLight = !isTaskbarLight;
        IntPtr previous = icon.Icon;
        icon.Icon = LoadIcon();
        Shell_NotifyIcon(NIM_MODIFY, ref icon);
        DestroyIcon(previous);
    }

    IntPtr OnMessage(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (message == WM_TRAY && (int)lParam == WM_LBUTTONUP) Native.OpenInBrowser(url);
        else if (message == WM_TRAY && (int)lParam == WM_RBUTTONUP) ShowMenu();
        else if (message == WM_SETTINGCHANGE) FollowTheme();
        else if (message == WM_DESTROY)
        {
            Shell_NotifyIcon(NIM_DELETE, ref icon);
            PostQuitMessage(0);
        }
        else if (message == taskbarCreated && taskbarCreated != 0) Shell_NotifyIcon(NIM_ADD, ref icon);  // Explorer restarted
        else return DefWindowProc(handle, message, wParam, lParam);
        return IntPtr.Zero;
    }

    void ShowMenu()
    {
        IntPtr menu = CreatePopupMenu();
        AppendMenu(menu, MF_STRING, new IntPtr(OPEN_VIEWER), "Open viewer");
        AppendMenu(menu, MF_SEPARATOR, IntPtr.Zero, null);
        AppendMenu(menu, MF_STRING, new IntPtr(TURN_OFF), "Turn off");
        SetMenuDefaultItem(menu, OPEN_VIEWER, 0);
        Point cursor;
        GetCursorPos(out cursor);
        SetForegroundWindow(window);  // else the menu stays when the user clicks elsewhere
        int choice = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON, cursor.X, cursor.Y, 0, window, IntPtr.Zero);
        PostMessage(window, WM_NULL, IntPtr.Zero, IntPtr.Zero);
        DestroyMenu(menu);
        if (choice == OPEN_VIEWER) Native.OpenInBrowser(url);
        else if (choice == TURN_OFF) Close();
    }

    delegate IntPtr WindowProcedure(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WindowClass
    {
        public uint Style;
        public WindowProcedure Procedure;
        public int ClassExtra, WindowExtra;
        public IntPtr Module, Icon, Cursor, Background;
        public string MenuName, Name;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NotifyIconData
    {
        public int Size;
        public IntPtr Window;
        public int Id, Flags, CallbackMessage;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public int State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public int Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public int InfoFlags;
        public Guid Item;
        public IntPtr BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    struct Message
    {
        public IntPtr Window;
        public uint Id;
        public IntPtr WParam, LParam;
        public uint Time;
        public Point Cursor;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern bool Shell_NotifyIcon(int action, ref NotifyIconData data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern ushort RegisterClass(ref WindowClass definition);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateWindowEx(int extendedStyle, string windowClass, string title, int style, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr module, IntPtr parameter);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string windowClass, string title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr DefWindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetMessage(out Message message, IntPtr window, uint first, uint last);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr DispatchMessage(ref Message message);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern void PostQuitMessage(int exitCode);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr LoadImage(IntPtr module, string name, int type, int width, int height, int flags);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll")] static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool AppendMenu(IntPtr menu, uint flags, IntPtr id, string text);
    [DllImport("user32.dll")] static extern bool SetMenuDefaultItem(IntPtr menu, uint item, uint isByPosition);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] static extern int TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr window, IntPtr area);
    [DllImport("user32.dll")] static extern bool DestroyMenu(IntPtr menu);
}
