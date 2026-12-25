using System;
using System.Collections.Generic;
using System.IO;

/// <summary>A Claude Code profile: ~/.claude, or a ~/.name that holds a sign-in or a claude-profiles marker beside its
/// transcripts.</summary>
sealed class ClaudeProfile
{
    static readonly string[] MARKERS = { ".credentials.json", ".claude.json", ".claude-profiles" };

    public readonly string Name, Folder;
    public readonly FolderWatch Projects, Sessions;
    /// <summary>Each session it recorded, with its process. A session can be there twice: a crash leaves its file behind.</summary>
    public readonly List<KeyValuePair<string, long>> Processes = new List<KeyValuePair<string, long>>();

    ClaudeProfile(string name, string folder)
    {
        Name = name;
        Folder = folder;
        Projects = new FolderWatch(Path.Combine(folder, "projects"), FolderWatch.NAMES_BELOW);
        Sessions = new FolderWatch(Path.Combine(folder, "sessions"), FolderWatch.FILES);
    }

    public void ReadProcesses()
    {
        string folder = Path.Combine(Folder, "sessions");
        Processes.Clear();
        if (!Directory.Exists(folder)) return;
        foreach (string path in Directory.EnumerateFiles(folder, "*.json"))
        {
            try
            {
                JsonValue record = JsonValue.Parse(File.ReadAllBytes(path));
                if (record["sessionId"].HasText) Processes.Add(new KeyValuePair<string, long>(record["sessionId"].AsString(), record["pid"].AsInteger()));
            }
            catch (IOException) { Sessions.Release(); }  // busy: read again at the next look
            catch (UnauthorizedAccessException) { }
        }
    }

    public static List<ClaudeProfile> All()
    {
        var profiles = new List<ClaudeProfile> { new ClaudeProfile("claude", Path.Combine(UserFolder.Home, ".claude")) };
        foreach (string folder in Directory.EnumerateDirectories(UserFolder.Home, ".*"))
        {
            string name = Path.GetFileName(folder);
            if (name == ".claude" || !Directory.Exists(Path.Combine(folder, "projects"))) continue;
            if (Array.Exists(MARKERS, marker => File.Exists(Path.Combine(folder, marker)) || Directory.Exists(Path.Combine(folder, marker))))
                profiles.Add(new ClaudeProfile(name.Substring(1), folder));
        }
        return profiles;
    }
}
