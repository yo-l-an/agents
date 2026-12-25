using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

/// <summary>Where the antigravity broker keeps its store: the rules of gemini-workers' broker.py.</summary>
static class AntigravityBroker
{
    static readonly string LOCAL = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    static readonly string ROAMING = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    /// <summary>The most recently written state.sqlite3 among the folders the broker may use.</summary>
    public static string FindDatabase()
    {
        string newest = null;
        DateTime newestTime = DateTime.MinValue;
        foreach (string folder in StateFolders())
        {
            string path = Path.Combine(folder, "state.sqlite3");
            DateTime time = LaterOf(WriteTime(path), WriteTime(path + "-wal"));
            if (newest != null && time <= newestTime) continue;
            newest = path;
            newestTime = time;
        }
        return newest;
    }

    public static DateTime LaterOf(DateTime left, DateTime right)
    {
        return left > right ? left : right;
    }

    public static DateTime WriteTime(string path)
    {
        return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
    }

    static List<string> StateFolders()
    {
        var folders = new List<string>();
        AddConfiguredFolder(folders, Path.Combine(ROAMING, "AntigravityMCP", "config.toml"));
        // A broker started by a packaged (MSIX) app, such as the Claude desktop app, reads and writes in that app's own
        // copy of AppData, which only the app's processes see at the plain path.
        var packages = new List<string>();
        string packagesFolder = Path.Combine(LOCAL, "Packages");
        if (Directory.Exists(packagesFolder)) packages.AddRange(Directory.EnumerateDirectories(packagesFolder));
        foreach (string package in packages)
            AddConfiguredFolder(folders, Path.Combine(package, "LocalCache", "Roaming", "AntigravityMCP", "config.toml"));
        folders.Add(Path.Combine(LOCAL, "AntigravityMCP"));
        foreach (string package in packages)
            folders.Add(Path.Combine(package, "LocalCache", "Local", "AntigravityMCP"));
        return folders;
    }

    /// <summary>The state_dir of the broker's config file, when it sets one.</summary>
    static void AddConfiguredFolder(List<string> folders, string configPath)
    {
        try
        {
            if (!File.Exists(configPath)) return;
            foreach (string line in File.ReadLines(configPath))
            {
                if (line.TrimStart().StartsWith("[")) return;  // state_dir is a top-level key: past them all
                string folder = line.TrimStart().StartsWith("state_dir") ? ReadStateFolder(line) : null;
                if (folder == null) continue;
                folders.Add(folder.StartsWith("~") ? UserFolder.Home + folder.Substring(1) : folder);
                return;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>The folder a state_dir line sets, or null. A method of its own, so only a config with such a line loads the
    /// regular expressions and their library.</summary>
    static string ReadStateFolder(string line)
    {
        Match setting = Regex.Match(line, @"^\s*state_dir\s*=\s*(?:'([^']+)'|""((?:[^""\\]|\\.)+)"")");
        if (!setting.Success) return null;
        return setting.Groups[1].Success ? setting.Groups[1].Value : setting.Groups[2].Value.Replace(@"\\", @"\");
    }
}
