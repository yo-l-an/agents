using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

/// <summary>The Codex workers, from the run store codex_worker.py keeps in ~/.codex-workers/runs (see codex_runs.py).
/// A run is one turn: STEM.json is its record, STEM.jsonl its events. A worker is a session: its first run and every
/// resume.</summary>
sealed class CodexSource : WorkerSource
{
    static readonly string FOLDER = Path.Combine(UserFolder.Home, ".codex-workers");
    static readonly string RUNS_FOLDER = Path.Combine(FOLDER, "runs");

    readonly PinFile pinFile = new PinFile(Path.Combine(FOLDER, "pinned.json"));
    readonly FolderWatch watch = new FolderWatch(RUNS_FOLDER, FolderWatch.FILES);
    readonly Dictionary<string, CodexRun> runs = new Dictionary<string, CodexRun>();  // by stem
    // By worker id: the first run's stem, which stays the same when Codex names the session.
    Dictionary<string, List<CodexRun>> sessions = new Dictionary<string, List<CodexRun>>();

    public override string Key { get { return "codex"; } }
    public override string Name { get { return "Codex"; } }

    public override void List(List<Worker> workers)
    {
        if (watch.HasChanged())
        {
            LoadRuns();
            GroupSessions();
        }
        IdSet pins = pinFile.Load();
        foreach (KeyValuePair<string, List<CodexRun>> session in sessions)
            workers.Add(Summarize(session.Key, session.Value, pins));
    }

    static Worker Summarize(string id, List<CodexRun> sessionRuns, IdSet pins)
    {
        CodexRun last = sessionRuns[sessionRuns.Count - 1];
        string status = last.CurrentStatus(), key = last.SessionKey;
        long tokens = 0;
        double lastActivity = last.Ended > 0 ? last.Ended : last.Started;
        foreach (CodexRun run in sessionRuns)
        {
            run.UpdateSummary();
            tokens += run.Tokens;
            lastActivity = Math.Max(lastActivity, run.LastEventTime);
        }
        return new Worker
        {
            Id = id, Name = sessionRuns[0].Name ?? key.Substring(0, Math.Min(8, key.Length)), Workdir = last.Workdir, Model = last.Model, Effort = last.Effort,
            Status = status == "running" ? "running" : "idle", Turn = "turn " + sessionRuns.Count, TurnStatus = status,
            Tag = last.IsReadOnly ? "read-only" : null, IsLive = status == "running", IsFinished = status != "running",
            IsPinned = pins.Contains(key), LastActivity = lastActivity, Tokens = tokens
        };
    }

    public override void Release()
    {
        watch.Release();
    }

    void LoadRuns()
    {
        var found = new IdSet();
        var folder = new DirectoryInfo(RUNS_FOLDER);
        if (folder.Exists)
            foreach (FileInfo file in folder.EnumerateFiles("*.json"))
            {
                if (file.Extension != ".json") continue;  // Windows also matches .jsonl
                string stem = Path.GetFileNameWithoutExtension(file.Name);
                found.Add(stem);
                CodexRun run;
                if (!runs.TryGetValue(stem, out run)) runs[stem] = run = new CodexRun(RUNS_FOLDER, stem);
                if (!run.LoadRecord(file.LastWriteTimeUtc)) watch.Release();  // busy: asked again at the next listing
            }
        foreach (string stem in new List<string>(runs.Keys))
            if (!found.Contains(stem)) runs.Remove(stem);
    }

    void GroupSessions()
    {
        var ordered = new List<CodexRun>(runs.Values);
        ordered.RemoveAll(run => !run.HasRecord);
        ordered.Sort((left, right) => left.Started.CompareTo(right.Started));
        var bySessionKey = new Dictionary<string, List<CodexRun>>();
        sessions = new Dictionary<string, List<CodexRun>>();
        foreach (CodexRun run in ordered)
        {
            List<CodexRun> session;
            if (!bySessionKey.TryGetValue(run.SessionKey, out session))
                sessions[run.Stem] = bySessionKey[run.SessionKey] = session = new List<CodexRun>();
            session.Add(run);
        }
    }

    public List<CodexRun> RunsOf(string workerId)
    {
        List<CodexRun> session;
        return sessions.TryGetValue(workerId, out session) ? session : new List<CodexRun>();
    }

    public override EventFeed OpenFeed(string workerId, EventWriter events)
    {
        return new CodexFeed(this, workerId, events);
    }

    /// <summary>REFERENCE is "line offset:run stem".</summary>
    public override string ReadOutput(string workerId, string reference)
    {
        int colon = reference.IndexOf(':');
        long offset;
        CodexRun run;
        if (colon < 0 || !long.TryParse(reference.Substring(0, colon), out offset) || !runs.TryGetValue(reference.Substring(colon + 1), out run)) return null;
        string output = null;
        new JsonlReader(run.EventsPath, offset).ReadLines((line, _) =>
        {
            output = Tail(line["item"]["aggregated_output"].AsString());
            return false;
        });
        return output;
    }

    public override void SetPin(string workerId, bool isPinned)
    {
        List<CodexRun> session = RunsOf(workerId);
        if (session.Count == 0) throw new ArgumentException("unknown worker");
        pinFile.Set(session[session.Count - 1].SessionKey, isPinned);
    }
}

/// <summary>One turn of a Codex worker.</summary>
sealed class CodexRun
{
    readonly string recordPath;
    readonly JsonlReader summaryReader;
    DateTime recordTime;
    string status;
    long processId;
    bool isSummaryFinal;

    public readonly string Stem, EventsPath;
    public string SessionId, Name, Workdir, Model, Effort, Error;
    public bool HasRecord, IsReadOnly;
    public double Started, Ended, LastEventTime;
    public long Tokens;

    public CodexRun(string folder, string stem)
    {
        Stem = stem;
        recordPath = Path.Combine(folder, stem + ".json");
        EventsPath = Path.Combine(folder, stem + ".jsonl");
        summaryReader = new JsonlReader(EventsPath);
    }

    /// <summary>A run whose session Codex has not named yet is its own session.</summary>
    public string SessionKey { get { return SessionId ?? Stem; } }

    /// <summary>Reads the record again when it was written since. Returns false when it is busy.</summary>
    public bool LoadRecord(DateTime writtenAt)
    {
        if (writtenAt == recordTime) return true;
        JsonValue record = ReadRecord();
        if (!record.IsObject) return false;
        recordTime = writtenAt;
        HasRecord = true;
        SessionId = record["session_id"].HasText ? record["session_id"].AsString() : null;
        Name = record["name"].AsString();
        Workdir = record["workdir"].AsString();
        Model = record["model"].AsString();
        Effort = record["effort"].AsString();
        Error = record["error"].AsString();
        IsReadOnly = record["mode"].Is("read-only");
        Started = record["started"].AsNumber();
        Ended = record["ended"].AsNumber();
        status = record["status"].AsString();
        processId = record["pid"].AsInteger();
        isSummaryFinal = false;
        return true;
    }

    public string ReadPrompt()
    {
        return ReadRecord()["prompt"].AsString() ?? "";
    }

    JsonValue ReadRecord()
    {
        try { return JsonValue.Parse(File.ReadAllBytes(recordPath)); }
        catch (IOException) { return default(JsonValue); }
        catch (UnauthorizedAccessException) { return default(JsonValue); }
    }

    /// <summary>The run's status, "interrupted" when it says "running" but its process is gone.</summary>
    public string CurrentStatus()
    {
        return status == "running" && !Native.IsProcessAlive(processId) ? "interrupted" : status;
    }

    public void UpdateSummary()
    {
        if (isSummaryFinal) return;
        bool isOver = CurrentStatus() != "running";
        summaryReader.ReadLines((line, _) =>
        {
            LastEventTime = Math.Max(LastEventTime, line["_ts"].AsNumber());
            if (line["type"].Is("turn.completed")) Tokens += TokensOf(line);
            return true;
        });
        isSummaryFinal = isOver && !summaryReader.HasFailed;
    }

    public static long TokensOf(JsonValue turnCompleted)
    {
        return turnCompleted["usage"]["input_tokens"].AsInteger() + turnCompleted["usage"]["output_tokens"].AsInteger();
    }
}

/// <summary>Turns the "exec --json" events of a worker's runs, one run after the other, into the page's events.</summary>
sealed class CodexFeed : EventFeed
{
    static readonly string[] SHELLS = { "powershell", "pwsh", "cmd", "bash", "zsh", "sh" }, SCRIPT_OPTIONS = { "-Command", "-lc", "-c", "/d /c", "/c" };

    readonly CodexSource source;
    readonly string workerId;
    readonly EventWriter events;
    int runIndex;
    CodexRun run;
    JsonlReader reader;  // null before the run's first read
    bool hasTurnEnded;

    public CodexFeed(CodexSource source, string workerId, EventWriter events)
    {
        this.source = source;
        this.workerId = workerId;
        this.events = events;
    }

    public override bool WriteNewEvents()
    {
        while (true)
        {
            List<CodexRun> runs = source.RunsOf(workerId);
            if (runIndex >= runs.Count) return true;
            run = runs[runIndex];
            string status = run.CurrentStatus();  // before its events: once it is over, nothing is added to them
            if (reader == null) OpenRun();
            if (!reader.ReadLines(WriteLine)) return false;
            if (status == "running" || reader.HasFailed) return true;
            if (!hasTurnEnded) WriteTurnEnd(status, run.Error ?? "no turn end", run.Ended, 0);
            runIndex++;
            reader = null;
        }
    }

    void OpenRun()
    {
        reader = new JsonlReader(run.EventsPath);
        hasTurnEnded = false;
        if (events.Begin("turn_started", run.Started)) events.Field("turn", "turn " + (runIndex + 1)).Field("text", run.ReadPrompt()).End();
    }

    bool WriteLine(JsonValue line, long offset)
    {
        JsonValue type = line["type"];
        double time = line["_ts"].AsNumber();
        if (type.Is("item.completed")) WriteItem(line["item"], time, offset, true, false);
        else if (type.Is("item.started")) WriteItem(line["item"], time, offset, false, true);
        else if (type.Is("item.updated")) WriteItem(line["item"], time, offset, false, false);
        else if (type.Is("turn.completed")) WriteTurnEnd("completed", "end_turn", time, CodexRun.TokensOf(line));
        else if (type.Is("turn.failed")) WriteTurnEnd("failed", line["error"]["message"].AsString(), time, 0);
        else if (type.Is("error")) WriteSystem(line["message"].AsString(), time);
        else if (type.Is("log")) WriteSystem(line["text"].AsString(), time);
        return !events.IsFull;
    }

    void WriteTurnEnd(string status, string reason, double time, long tokens)
    {
        hasTurnEnded = true;
        if (events.Begin("turn_completed", time)) events.Field("status", status).Field("reason", reason).Field("tokens", tokens).End();
    }

    void WriteSystem(string text, double time)
    {
        if (events.Begin("system", time)) events.Field("text", text).End();
    }

    void WriteItem(JsonValue item, double time, long offset, bool isCompleted, bool isStarted)
    {
        JsonValue type = item["type"];
        string callId = runIndex + ":" + item["id"].AsString();
        if (type.Is("command_execution"))
        {
            if (isStarted) WriteCall(callId, "run", BareCommand(item["command"].AsString()), "in_progress", time);
            else if (isCompleted) WriteCommandResult(item, callId, time, offset);
        }
        else if (type.Is("mcp_tool_call"))
        {
            string label = item["server"].AsString() + "." + item["tool"].AsString();
            WriteCall(callId, label, label, isStarted ? "in_progress" : item["status"].AsString() ?? "completed", time);
        }
        else if (type.Is("error")) WriteSystem(item["message"].AsString(), time);
        else if (!isCompleted) return;
        else if (type.Is("agent_message")) WriteText("message", item["text"], time);
        else if (type.Is("reasoning")) WriteText("thought", item["text"], time);
        else if (type.Is("web_search")) WriteCall(callId, "search", item["query"].AsString(), "completed", time);
        else if (type.Is("todo_list")) WriteSystem(PlanOf(item), time);
        else if (type.Is("file_change"))
            foreach (JsonValue change in item["changes"].Items())
                if (events.Begin("file_change", time)) events.Field("path", change["path"]).End();
    }

    void WriteText(string kind, JsonValue text, double time)
    {
        if (events.Begin(kind, time)) events.Field("text", text).Flag("isWhole").End();
    }

    void WriteCall(string callId, string tool, string label, string status, double time)
    {
        if (events.Begin("tool_call", time)) events.Field("callId", callId).Field("tool", tool).Field("label", label).Field("status", status).End();
    }

    void WriteCommandResult(JsonValue item, string callId, double time, long offset)
    {
        if (!events.Begin("tool_update", time)) return;
        JsonValue exitCode = item["exit_code"];
        bool hasFailed = item["status"].Is("failed") || exitCode.IsNumber && exitCode.AsInteger() != 0;
        events.Field("callId", callId).Field("status", hasFailed ? "failed" : "completed");
        if (item["aggregated_output"].HasText) events.Field("output", offset + ":" + run.Stem);
        events.End();
    }

    static string PlanOf(JsonValue todoList)
    {
        var plan = new StringBuilder("plan");
        foreach (JsonValue step in todoList["items"].Items())
            plan.Append(step["completed"].IsTrue ? "\n☑ " : "\n☐ ").Append(step["text"].AsString());
        return plan.ToString();
    }

    /// <summary>The command without its shell wrapper, for reading.</summary>
    static string BareCommand(string command)
    {
        command = command ?? "";
        int scriptStart = ScriptStart(command);
        string bare = command.Substring(scriptStart).Trim();
        if (scriptStart > 0)
        {
            string script = Unquote(bare);
            if (script != null) return script;
            // Cut, or not quoted as a shell would: the two ends lose a quote each.
            if (bare.StartsWith("\"") || bare.StartsWith("'")) bare = bare.Substring(1);
            if (bare.EndsWith("\"") || bare.EndsWith("'")) bare = bare.Substring(0, bare.Length - 1);
        }
        return bare.Replace("\\\"", "\"");
    }

    /// <summary>Codex runs every command through a shell, as in "C:\...\powershell.exe" -NoProfile -Command SCRIPT. Returns where the
    /// script starts, or 0 when the command has no such start.</summary>
    static int ScriptStart(string command)
    {
        int first = command.StartsWith("\"") ? 1 : 0, nameEnd = command.IndexOf('"', first);
        if (nameEnd < 0) nameEnd = command.Length;
        for (int i = first; i < nameEnd; i++)
            foreach (string shell in SHELLS)
            {
                if (!Follows(command, i, shell)) continue;
                int at = i + shell.Length;
                if (Follows(command, at, ".exe")) at += 4;
                if (Follows(command, at, "\"")) at++;
                int optionStart = SkipSpace(command, at);
                if (optionStart == at) continue;
                int flagEnd = optionStart + "-NoProfile".Length;
                if (Follows(command, optionStart, "-NoProfile") && SkipSpace(command, flagEnd) > flagEnd) optionStart = SkipSpace(command, flagEnd);
                foreach (string option in SCRIPT_OPTIONS)
                {
                    int optionEnd = optionStart + option.Length, start = SkipSpace(command, optionEnd);
                    if (Follows(command, optionStart, option) && start > optionEnd) return start;
                }
            }
        return 0;
    }

    static bool Follows(string text, int at, string expected)
    {
        return string.Compare(text, at, expected, 0, expected.Length, StringComparison.OrdinalIgnoreCase) == 0;
    }

    static int SkipSpace(string text, int i)
    {
        while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
        return i;
    }

    /// <summary>The text of one shell word made of quoted pieces ("..."'...'), which is how Codex writes a script that
    /// has quotes of its own. Null when the text is something else.</summary>
    static string Unquote(string word)
    {
        StringBuilder text = new StringBuilder(word.Length);
        for (int i = 0; i < word.Length; i++)
        {
            char quote = word[i];
            if (quote != '"' && quote != '\'') return null;
            for (i++; i < word.Length && word[i] != quote; i++)
            {
                if (quote == '"' && word[i] == '\\' && i + 1 < word.Length && "\"\\$`".IndexOf(word[i + 1]) >= 0) i++;
                text.Append(word[i]);
            }
            if (i >= word.Length) return null;
        }
        return text.ToString();
    }
}
