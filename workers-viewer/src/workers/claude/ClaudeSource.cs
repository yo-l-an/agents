using System;
using System.Collections.Generic;
using System.IO;

/// <summary>Claude Code runs delegated by another Claude session.
///
/// Nothing registers them: every Claude Code profile (~/.claude, and each ~/.name made for CLAUDE_CONFIG_DIR) keeps a
/// transcript of each session in projects/folder/session.jsonl. A session started from inside another Claude session is
/// a delegated run, and its transcript says so on its first prompt:
/// - entrypoint "sdk-cli": a print-mode run (claude -p), the way the delegate-to-name skills run an instance;
/// - entrypointInherited: the process inherited its entry point from the session that started it.
/// Interactive sessions in the Claude app or a terminal carry neither, and stay out.
///
/// A run is live while Claude Code's own record of it, sessions/pid.json, names a running process. Runs show for 7 days
/// after their last activity, or for good when pinned (Claude Code deletes its transcripts on its own schedule).</summary>
sealed class ClaudeSource : WorkerSource
{
    const int RETENTION_DAYS = 7;
    const int FIRST_PROMPT_LINES = 200;  // where to look for the first prompt, which says how the session started
    const int SCAN_INTERVAL_MS = 60000;  // for what no watch tells: a session that grows old, a new profile

    readonly PinFile pinFile = new PinFile(Path.Combine(UserFolder.Home, ".agents-viewer", "claude-pinned.json"));
    readonly Dictionary<string, Transcript> transcripts = new Dictionary<string, Transcript>();  // by path
    readonly Dictionary<string, string> pathsById = new Dictionary<string, string>();
    List<ClaudeProfile> profiles = new List<ClaudeProfile>();
    List<Transcript> shown = new List<Transcript>();
    IdSet scannedPins, scannedLive = new IdSet();
    long scannedAt = -SCAN_INTERVAL_MS;

    public override string Key { get { return "claude"; } }
    public override string Name { get { return "Claude"; } }

    /// <summary>What the listing knows of one transcript.</summary>
    sealed class Transcript
    {
        public string Path, Session, Profile;
        public bool? IsDelegated;  // null until the first prompt is written
        public JsonlReader Start;  // looks for that prompt, only in what was written since the last look
        public int StartLines;
        public ClaudeTranscriptReader Summary;
    }

    /// <summary>Finding the sessions costs as much as there is history, so it waits for a sign that they changed. In between,
    /// only the runs shown are looked at.</summary>
    public override void List(List<Worker> workers)
    {
        long now = Native.Milliseconds;
        bool isDue = now - scannedAt >= SCAN_INTERVAL_MS;
        if (isDue) FindProfiles();
        IdSet pins = pinFile.Load(), live = LiveSessions();
        foreach (ClaudeProfile profile in profiles) isDue |= profile.Projects.HasChanged();
        if (isDue || pins != scannedPins || !live.HasSameIds(scannedLive))
        {
            Scan(pins, live);
            scannedAt = now;
            scannedPins = pins;
            scannedLive = live;
        }
        foreach (Transcript transcript in shown)
        {
            if (transcript.IsDelegated == null) ReadStart(transcript);
            if (transcript.IsDelegated != true) continue;
            pathsById[transcript.Session] = transcript.Path;
            workers.Add(Summarize(transcript, live.Contains(transcript.Session), pins.Contains(transcript.Session)));
        }
    }

    void FindProfiles()
    {
        List<ClaudeProfile> found = ClaudeProfile.All();
        if (found.Count == profiles.Count && found.TrueForAll(profile => profiles.Exists(known => known.Folder == profile.Folder))) return;
        Release();
        profiles = found;
    }

    /// <summary>Lists the sessions to show, and those that do not say yet whether they are a delegated run.</summary>
    void Scan(IdSet pins, IdSet live)
    {
        DateTime oldest = DateTime.UtcNow.AddDays(-RETENTION_DAYS);
        var found = new IdSet();
        shown = new List<Transcript>();
        foreach (ClaudeProfile profile in profiles)
        {
            var projects = new DirectoryInfo(Path.Combine(profile.Folder, "projects"));
            if (!projects.Exists) continue;
            foreach (DirectoryInfo project in projects.EnumerateDirectories())
                foreach (FileInfo file in project.EnumerateFiles("*.jsonl"))
                {
                    string session = Path.GetFileNameWithoutExtension(file.Name), path = file.FullName;
                    if (file.LastWriteTimeUtc < oldest && !pins.Contains(session) && !live.Contains(session)) continue;
                    Transcript transcript;
                    if (!transcripts.TryGetValue(path, out transcript))
                        transcripts[path] = transcript = new Transcript { Path = path, Session = session, Profile = profile.Name, Start = new JsonlReader(path) };
                    found.Add(path);
                    if (transcript.IsDelegated != false) shown.Add(transcript);
                }
        }
        foreach (string path in new List<string>(transcripts.Keys))
            if (!found.Contains(path)) transcripts.Remove(path);
    }

    public override void Release()
    {
        foreach (ClaudeProfile profile in profiles)
        {
            profile.Projects.Release();
            profile.Sessions.Release();
        }
        scannedAt = -SCAN_INTERVAL_MS;
    }

    static Worker Summarize(Transcript transcript, bool isLive, bool isPinned)
    {
        string session = transcript.Session;
        if (transcript.Summary == null) transcript.Summary = new ClaudeTranscriptReader(transcript.Path, null);
        ClaudeTranscriptReader summary = transcript.Summary;
        summary.WriteNewEvents();
        return new Worker
        {
            Id = session, Name = summary.Title ?? session.Substring(0, Math.Min(8, session.Length)),
            Workdir = summary.Workdir, Model = summary.Model, Tag = transcript.Profile,
            Status = isLive ? "running" : "idle", Turn = "turn " + Math.Max(summary.TurnCount, 1),
            TurnStatus = isLive ? "running" : summary.HasFailed ? "failed" : summary.IsTurnOpen ? "interrupted" : "completed",
            IsLive = isLive, IsFinished = !isLive, IsPinned = isPinned,
            LastActivity = UnixTime.From(summary.WrittenAt), Tokens = summary.Tokens
        };
    }

    public override EventFeed OpenFeed(string workerId, EventWriter events)
    {
        string path;
        return pathsById.TryGetValue(workerId, out path) ? new ClaudeTranscriptReader(path, events) : null;
    }

    /// <summary>REFERENCE is "line offset:tool call id".</summary>
    public override string ReadOutput(string workerId, string reference)
    {
        string path, output = null;
        int colon = reference.IndexOf(':');
        long offset;
        if (!pathsById.TryGetValue(workerId, out path) || colon < 0 || !long.TryParse(reference.Substring(0, colon), out offset)) return null;
        string callId = reference.Substring(colon + 1);
        new JsonlReader(path, offset).ReadLines((row, _) =>
        {
            foreach (JsonValue block in row["message"]["content"].Items())
                if (block["type"].Is("tool_result") && block["tool_use_id"].Is(callId))
                    output = Tail(ClaudeTranscriptReader.TextOf(block["content"]));
            return false;
        });
        return output;
    }

    public override void SetPin(string workerId, bool isPinned)
    {
        pinFile.Set(workerId, isPinned);
    }

    /// <summary>Whether the transcript's first prompt says another Claude session started it. Stays unknown without a
    /// prompt, and is no after too many lines without one.</summary>
    static void ReadStart(Transcript transcript)
    {
        transcript.Start.ReadLines((row, _) =>
        {
            JsonValue entryPoint = row["type"].Is("user") ? row["entrypoint"] : default(JsonValue);
            if (entryPoint.Length > 0) transcript.IsDelegated = entryPoint.Is("sdk-cli") || row["entrypointInherited"].IsTrue;
            else if (++transcript.StartLines == FIRST_PROMPT_LINES) transcript.IsDelegated = false;
            return transcript.IsDelegated == null;
        });
    }

    /// <summary>The sessions whose Claude Code process is running, from each profile's sessions/pid.json files.</summary>
    IdSet LiveSessions()
    {
        var live = new IdSet();
        foreach (ClaudeProfile profile in profiles)
        {
            if (profile.Sessions.HasChanged()) profile.ReadProcesses();
            foreach (KeyValuePair<string, long> process in profile.Processes)
                if (Native.IsProcessAlive(process.Value)) live.Add(process.Key);
        }
        return live;
    }
}
