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

    readonly PinFile pinFile = new PinFile(Path.Combine(UserFolder.Home, ".agents-viewer", "claude-pinned.json"));
    readonly Dictionary<string, Transcript> transcripts = new Dictionary<string, Transcript>();  // by path
    readonly Dictionary<string, string> pathsById = new Dictionary<string, string>();

    public override string Key { get { return "claude"; } }
    public override string Name { get { return "Claude"; } }

    /// <summary>What the listing knows of one transcript.</summary>
    sealed class Transcript
    {
        public string Profile;
        public bool? IsDelegated;  // null until the first prompt is written
        public ClaudeTranscriptReader Summary;
    }

    public override void List(List<Worker> workers)
    {
        HashSet<string> pins = pinFile.Load();
        DateTime oldest = DateTime.UtcNow.AddDays(-RETENTION_DAYS);
        var found = new HashSet<string>();
        foreach (ClaudeProfile profile in ClaudeProfile.All())
        {
            HashSet<string> liveSessions = LiveSessions(profile.Folder);
            var projects = new DirectoryInfo(Path.Combine(profile.Folder, "projects"));
            if (!projects.Exists) continue;
            foreach (DirectoryInfo project in projects.EnumerateDirectories())
                foreach (FileInfo file in project.EnumerateFiles("*.jsonl"))
                {
                    string session = Path.GetFileNameWithoutExtension(file.Name), path = file.FullName;
                    bool isLive = liveSessions.Contains(session), isPinned = pins.Contains(session);
                    if (file.LastWriteTimeUtc < oldest && !isPinned && !isLive) continue;
                    Transcript transcript;
                    if (!transcripts.TryGetValue(path, out transcript))
                        transcripts[path] = transcript = new Transcript { Profile = profile.Name };
                    found.Add(path);
                    if (transcript.IsDelegated == null) transcript.IsDelegated = IsDelegated(path);
                    if (transcript.IsDelegated != true) continue;
                    pathsById[session] = path;
                    workers.Add(Summarize(path, session, transcript, isLive, isPinned));
                }
        }
        foreach (string path in new List<string>(transcripts.Keys))
            if (!found.Contains(path)) transcripts.Remove(path);
    }

    static Worker Summarize(string path, string session, Transcript transcript, bool isLive, bool isPinned)
    {
        if (transcript.Summary == null) transcript.Summary = new ClaudeTranscriptReader(path, null);
        ClaudeTranscriptReader summary = transcript.Summary;
        summary.WriteNewEvents();
        return new Worker
        {
            Id = session, Name = summary.Title ?? session.Substring(0, Math.Min(8, session.Length)),
            Workdir = summary.Workdir, Model = summary.Model, Tag = transcript.Profile,
            Status = isLive ? "running" : "idle", Turn = "turn " + Math.Max(summary.TurnCount, 1),
            TurnStatus = isLive ? "running" : summary.HasFailed ? "failed" : summary.IsTurnOpen ? "interrupted" : "completed",
            IsLive = isLive, IsFinished = !isLive, IsPinned = isPinned,
            LastActivity = UnixTime.From(new FileInfo(path).LastWriteTimeUtc), Tokens = summary.Tokens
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

    /// <summary>Whether the transcript's first prompt says another Claude session started it; null without a prompt.</summary>
    static bool? IsDelegated(string path)
    {
        bool? isDelegated = null;
        int lineCount = 0;
        new JsonlReader(path).ReadLines((row, _) =>
        {
            JsonValue entryPoint = row["type"].Is("user") ? row["entrypoint"] : default(JsonValue);
            if (entryPoint.Length > 0) isDelegated = entryPoint.Is("sdk-cli") || row["entrypointInherited"].IsTrue;
            return isDelegated == null && ++lineCount < FIRST_PROMPT_LINES;
        });
        return isDelegated;
    }

    /// <summary>The sessions whose Claude Code process is running, from the profile's sessions/pid.json files.</summary>
    static HashSet<string> LiveSessions(string profileFolder)
    {
        var live = new HashSet<string>();
        string folder = Path.Combine(profileFolder, "sessions");
        if (!Directory.Exists(folder)) return live;
        foreach (string path in Directory.EnumerateFiles(folder, "*.json"))
        {
            try
            {
                JsonValue record = JsonValue.Parse(File.ReadAllBytes(path));
                if (record["sessionId"].HasText && Native.IsProcessAlive(record["pid"].AsInteger())) live.Add(record["sessionId"].AsString());
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return live;
    }
}

/// <summary>A Claude Code profile: ~/.claude, or a ~/.name that holds a sign-in or a claude-profiles marker beside its
/// transcripts.</summary>
sealed class ClaudeProfile
{
    static readonly string[] MARKERS = { ".credentials.json", ".claude.json", ".claude-profiles" };

    public string Name, Folder;

    public static List<ClaudeProfile> All()
    {
        var profiles = new List<ClaudeProfile> { new ClaudeProfile { Name = "claude", Folder = Path.Combine(UserFolder.Home, ".claude") } };
        foreach (string folder in Directory.EnumerateDirectories(UserFolder.Home, ".*"))
        {
            string name = Path.GetFileName(folder);
            if (name == ".claude" || !Directory.Exists(Path.Combine(folder, "projects"))) continue;
            if (Array.Exists(MARKERS, marker => File.Exists(Path.Combine(folder, marker)) || Directory.Exists(Path.Combine(folder, marker))))
                profiles.Add(new ClaudeProfile { Name = name.Substring(1), Folder = folder });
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

    readonly string path;
    readonly EventWriter events;  // null for the listing
    JsonlReader reader;
    RepeatedText workdir, model, countedMessage;
    long turnTokens;
    Dictionary<string, string> editedPaths;  // by tool call id, until the call returns

    public string Title;
    public string Workdir { get { return workdir.Text; } }
    public string Model { get { return model.Text; } }
    public int TurnCount;
    public bool IsTurnOpen, HasFailed;
    public long Tokens;

    public ClaudeTranscriptReader(string path, EventWriter events)
    {
        this.path = path;
        this.events = events;
        Restart();
    }

    void Restart()
    {
        reader = new JsonlReader(path);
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
        if (reader.IsRewritten()) Restart();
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
