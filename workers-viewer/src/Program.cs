using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Microsoft.Win32;

/// <summary>The workers viewer: a tray icon, and a page at http://localhost:7380/ while it is on. Turning it off ends the
/// process: nothing runs then. The start page, start.html, is a file: its links turn the viewer on and off.
///
///     workers-viewer.exe [options] [link]
///
///     workers-viewer:on    turns the viewer on
///     workers-viewer:off   turns it off
///     workers-viewer:open  turns it on and opens it in the browser, as without a link
///     --port N             another port than 7380
///     --gemini-db PATH     the Gemini broker's state.sqlite3, when the automatic search picks the wrong one
///     --usage              shows the usage bar
///     --install            registers the workers-viewer: links for this user, with the options given here
///     --uninstall          removes them
///     --quit               turns the running viewer off, and waits until it is</summary>
static class Program
{
    const string LINK_SCHEME = "workers-viewer";
    const string REGISTRY_KEY = @"Software\Classes\" + LINK_SCHEME;
    const string INSTANCE_NAME = "WorkersViewer";  // one viewer at a time, whatever its port
    const int DEFAULT_PORT = 7380;
    const int QUIT_TIMEOUT_MS = 5000, SERVER_STACK_BYTES = 512 * 1024;

    static int port = DEFAULT_PORT;
    static string geminiDatabase, command;
    static bool hasUsage, opensViewer = true;

    [STAThread]
    static int Main(string[] arguments)
    {
        if (!ReadArguments(arguments))
        {
            Native.ShowWarning("Unknown or incomplete option: " + string.Join(" ", arguments));
            return 2;
        }
        string url = "http://localhost:" + port + "/";
        if (command == "--install")
        {
            RegisterLinks();
            return 0;
        }
        if (command == "--uninstall")
        {
            Registry.CurrentUser.DeleteSubKeyTree(REGISTRY_KEY, false);
            return 0;
        }
        bool isFirst;
        using (var instance = new Mutex(true, INSTANCE_NAME, out isFirst))
        {
            if (command == "--quit")
            {
                TrayIcon.CloseOther(INSTANCE_NAME);
                return isFirst || WaitForEnd(instance) ? 0 : 1;
            }
            if (!isFirst && TrayIcon.IsShown(INSTANCE_NAME))
            {
                if (opensViewer) Native.OpenInBrowser(url);
                return 0;
            }
            // Turned off and on again at once: the other one is ending.
            return isFirst || WaitForEnd(instance) ? Run(url) : 1;
        }
    }

    static int Run(string url)
    {
        WorkerSource[] sources = { new GeminiSource(geminiDatabase), new CodexSource(), new ClaudeSource() };
        AccountUsage usage = hasUsage ? new AccountUsage() : null;
        string folder = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".."));  // the build is in its bin
        var server = new ViewerServer(port, Path.Combine(folder, "pages"), sources, usage);
        if (!server.Listen())
        {
            Native.ShowWarning("Port " + port + " is taken by another program, maybe the previous viewer: close its window, then turn this one on again.");
            return 1;
        }
        var tray = new TrayIcon(INSTANCE_NAME, url, Path.Combine(folder, "src", "tray"));
        server.TurnOffRequested += tray.Close;
        new Thread(server.Run, SERVER_STACK_BYTES) { IsBackground = true }.Start();
        if (usage != null) usage.Start();
        if (opensViewer) Native.OpenInBrowser(url);
        tray.Run();
        return 0;
    }

    static bool ReadArguments(string[] arguments)
    {
        for (int i = 0; i < arguments.Length; i++)
        {
            string argument = arguments[i];
            if (argument.StartsWith(LINK_SCHEME + ":", StringComparison.OrdinalIgnoreCase))
            {
                string action = argument.Substring(LINK_SCHEME.Length + 1).Trim('/').ToLowerInvariant();
                opensViewer = action == "open";
                if (action == "off") command = "--quit";
                return true;  // a link comes from a web page: nothing after it counts
            }
            bool hasValue = i + 1 < arguments.Length;
            if (argument == "--usage") hasUsage = true;
            else if (argument == "--install" || argument == "--uninstall" || argument == "--quit") command = argument;
            else if (argument == "--gemini-db" && hasValue) geminiDatabase = Path.GetFullPath(arguments[++i]);
            else if (argument == "--port" && hasValue && int.TryParse(arguments[++i], out port) && port > 0 && port < 65536) continue;
            else return false;
        }
        return true;
    }

    /// <summary>Waits until the other viewer has ended. Returns false when it takes too long.</summary>
    static bool WaitForEnd(Mutex instance)
    {
        try { return instance.WaitOne(QUIT_TIMEOUT_MS); }
        catch (AbandonedMutexException) { return true; }
    }

    static void RegisterLinks()
    {
        string executable = typeof(Program).Assembly.Location;
        var parts = new List<string> { Quote(executable) };
        if (port != DEFAULT_PORT) parts.Add("--port " + port);
        if (geminiDatabase != null) parts.Add("--gemini-db " + Quote(geminiDatabase));
        if (hasUsage) parts.Add("--usage");
        parts.Add("\"%1\"");
        using (RegistryKey scheme = Registry.CurrentUser.CreateSubKey(REGISTRY_KEY))
        using (RegistryKey icon = scheme.CreateSubKey("DefaultIcon"))
        using (RegistryKey open = scheme.CreateSubKey(@"shell\open\command"))
        {
            scheme.SetValue("", "URL:Workers viewer");
            scheme.SetValue("URL Protocol", "");
            icon.SetValue("", Quote(executable));
            open.SetValue("", string.Join(" ", parts));
        }
    }

    static string Quote(string path)
    {
        return "\"" + path + "\"";
    }
}
