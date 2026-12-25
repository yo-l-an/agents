using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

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

/// <summary>A field that repeats from row to row: decoded only when it changes.</summary>
sealed class RepeatedText
{
    byte[] bytes;

    public string Text { get; private set; }

    /// <summary>Takes the field's value when there is one. Returns whether it is a new one.</summary>
    public bool Update(JsonValue value)
    {
        if (!value.HasText || value.HasSameBytes(bytes)) return false;
        bytes = value.CopyBytes();
        Text = value.AsString();
        return true;
    }
}

/// <summary>Reads one transcript, only the lines written since the last read: into the figures the listing shows, and
/// into events when it has a writer.</summary>
sealed class ClaudeTranscriptReader : EventFeed
{
    const int TITLE_LENGTH = 70;
    static readonly string[] COMMAND_TOOLS = { "Bash", "PowerShell" };
    static readonly string[] EDIT_TOOLS = { "Edit", "Write", "MultiEdit", "NotebookEdit" };
    static readonly string[] TITLE_ARGUMENTS = { "file_path", "notebook_path", "pattern", "description", "url", "query" };
    static readonly string[] FINAL_STOP_REASONS = { "end_turn", "stop_sequence", "max_tokens", "refusal" };
    // Text the harness adds to a transcript as the user's: not a prompt.
    static readonly string[] HARNESS_PREFIXES = { "<system-reminder>", "<command-", "<local-command" };

    readonly EventWriter events;  // null for the listing
    readonly JsonlReader reader;
    RepeatedText workdir, model, countedMessage;
    long turnTokens;
    Dictionary<string, string> editedPaths;  // by tool call id, until the call returns

    public string Title;
    public string Workdir { get { return workdir.Text; } }
    public string Model { get { return model.Text; } }
    public int TurnCount;
    public bool IsTurnOpen, HasFailed;
    public long Tokens;
    public DateTime WrittenAt { get { return reader.WrittenAt; } }

    public ClaudeTranscriptReader(string path, EventWriter events)
    {
        this.events = events;
        reader = new JsonlReader(path, 0, Restart);
        Restart();
    }

    void Restart()
    {
        editedPaths = new Dictionary<string, string>();
        workdir = new RepeatedText();
        model = new RepeatedText();
        countedMessage = new RepeatedText();
        Title = null;
        TurnCount = 0;
        IsTurnOpen = HasFailed = false;
        Tokens = turnTokens = 0;
        if (events != null) events.Restart();
    }

    public override bool WriteNewEvents()
    {
        return reader.ReadLines((row, offset) =>
        {
            if (row.IsObject && !row["isSidechain"].IsTrue) ReadRow(row, offset);
            return events == null || !events.IsFull;
        });
    }

    void ReadRow(JsonValue row, long offset)
    {
        double time = events == null ? 0 : UnixTime.Parse(row["timestamp"].AsString());
        JsonValue type = row["type"], content = row["content"], level = row["level"];
        workdir.Update(row["cwd"]);
        if (type.Is("user") && !row["isMeta"].IsTrue) ReadUser(row["message"]["content"], time, offset);
        else if (type.Is("assistant")) ReadAssistant(row["message"], row["isApiErrorMessage"].IsTrue, time);
        else if (type.Is("system") && content.IsString && (level.Is("error") || level.Is("warning")) && Begin("system", time))
            events.Field("text", content).End();
    }

    bool Begin(string kind, double time)
    {
        return events != null && events.Begin(kind, time);
    }

    void ReadUser(JsonValue content, double time, long offset)
    {
        bool hasResults = false;
        foreach (JsonValue block in content.Items())
        {
            if (!block["type"].Is("tool_result")) continue;
            hasResults = true;
            if (events != null) WriteResult(block, time, offset);
        }
        if (hasResults) return;
        string prompt = TextOf(content).Trim();
        if (prompt.Length == 0 || Array.Exists(HARNESS_PREFIXES, prefix => prompt.StartsWith(prefix, StringComparison.Ordinal))) return;
        // A prompt: the first one, or a follow-up through --resume.
        CloseTurn("interrupted", "a new prompt before the turn ended", time);
        TurnCount++;
        IsTurnOpen = true;
        HasFailed = false;
        turnTokens = 0;
        if (Title == null) Title = TitleOf(prompt);
        if (Begin("turn_started", time)) events.Field("turn", "turn " + TurnCount).Field("text", prompt).End();
    }

    void WriteResult(JsonValue result, double time, long offset)
    {
        string callId = result["tool_use_id"].AsString() ?? "", editedPath;
        bool hasFailed = result["is_error"].IsTrue;
        if (Begin("tool_update", time))
        {
            events.Field("callId", callId).Field("status", hasFailed ? "failed" : "completed");
            if (TextOf(result["content"]).Length > 0) events.Field("output", offset + ":" + callId);
            events.End();
        }
        if (!editedPaths.TryGetValue(callId, out editedPath)) return;
        editedPaths.Remove(callId);
        if (!hasFailed && Begin("file_change", time)) events.Field("path", editedPath).End();
    }

    void ReadAssistant(JsonValue message, bool isError, double time)
    {
        HasFailed = isError;
        if (isError)  // a usage limit, or no login: Claude Code writes it as the worker's message, and the run ends there
        {
            CloseTurn("failed", TextOf(message["content"]), time);
            return;
        }
        if (!message["model"].Is("<synthetic>")) model.Update(message["model"]);  // Claude Code's own notices
        CountTokens(message);
        if (events != null)
            foreach (JsonValue block in message["content"].Items()) WriteBlock(block, time);
        JsonValue stopReason = message["stop_reason"];
        if (Array.Exists(FINAL_STOP_REASONS, stopReason.Is)) CloseTurn("completed", stopReason.AsString(), time);
    }

    /// <summary>Tokens spent: new input, cache writes and output. Cache reads re-read the context on every call. Claude
    /// Code writes one row per content block, each with the message's usage: each message counts once.</summary>
    void CountTokens(JsonValue message)
    {
        JsonValue usage = message["usage"];
        if (!usage.IsObject || !countedMessage.Update(message["id"])) return;
        long spent = usage["input_tokens"].AsInteger() + usage["cache_creation_input_tokens"].AsInteger() + usage["output_tokens"].AsInteger();
        Tokens += spent;
        turnTokens += spent;
    }

    void WriteBlock(JsonValue block, double time)
    {
        JsonValue type = block["type"];
        if (type.Is("thinking") && block["thinking"].HasText)
        {
            if (Begin("thought", time)) events.Field("text", block["thinking"]).Flag("isWhole").End();
        }
        else if (type.Is("text") && block["text"].HasText)
        {
            if (Begin("message", time)) events.Field("text", block["text"]).Flag("isWhole").End();
        }
        else if (type.Is("tool_use")) WriteCall(block, time);
    }

    void WriteCall(JsonValue block, double time)
    {
        JsonValue input = block["input"], label = default(JsonValue);
        string name = block["name"].AsString() ?? "tool", callId = block["id"].AsString() ?? "";
        bool isCommand = Array.IndexOf(COMMAND_TOOLS, name) >= 0;
        if (isCommand) label = input["command"];
        else
            foreach (string argument in TITLE_ARGUMENTS)
                if (!label.HasText) label = input[argument];
        if (Array.IndexOf(EDIT_TOOLS, name) >= 0)
        {
            string editedPath = input["file_path"].AsString() ?? input["notebook_path"].AsString();
            if (editedPath != null) editedPaths[callId] = editedPath;
        }
        if (!Begin("tool_call", time)) return;
        events.Field("callId", callId).Field("tool", isCommand ? "run" : name).Field("status", "in_progress");
        if (label.HasText) events.Field("label", label);
        else events.Field("label", name);
        events.End();
    }

    void CloseTurn(string status, string reason, double time)
    {
        if (!IsTurnOpen) return;
        IsTurnOpen = false;
        if (Begin("turn_completed", time)) events.Field("status", status).Field("reason", reason).Field("tokens", turnTokens).End();
    }

    /// <summary>The text of a message's content: a string, or its text blocks, one per line.</summary>
    public static string TextOf(JsonValue content)
    {
        if (content.IsString) return content.AsString();
        var text = new StringBuilder();
        foreach (JsonValue block in content.Items())
        {
            if (!block["type"].Is("text")) continue;
            if (text.Length > 0) text.Append('\n');
            text.Append(block["text"].AsString());
        }
        return text.ToString();
    }

    static string TitleOf(string prompt)
    {
        string line = prompt.Split(new[] { '\r', '\n' }, 2)[0];
        return line.Length <= TITLE_LENGTH ? line : line.Substring(0, TITLE_LENGTH - 3) + "…";
    }
}

static class UserFolder
{
    public static readonly string Home = Environment.GetEnvironmentVariable("USERPROFILE");  // as the workers' own scripts read it
}

static class UnixTime
{
    static readonly DateTime EPOCH = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static double From(DateTime utc)
    {
        return (utc - EPOCH).TotalSeconds;
    }

    /// <summary>An ISO 8601 time as unix time, or 0 when it is not one.</summary>
    public static double Parse(string text)
    {
        DateTime utc;
        return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out utc) ? From(utc) : 0;
    }
}
