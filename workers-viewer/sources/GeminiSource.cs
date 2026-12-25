using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

/// <summary>The Gemini workers, from the antigravity broker's SQLite store, opened read-only: it cannot change, slow down
/// or be seen by any worker or by the lead. Its one write is the pin list, which gemini-workers' prune.py reads.</summary>
sealed class GeminiSource : WorkerSource
{
    const int SEARCH_INTERVAL_MS = 60000;

    readonly PinFile pinFile = new PinFile(Path.Combine(UserFolder.Home, ".gemini-workers", "pinned.json"));
    readonly string chosenDatabase;
    string foundDatabase;
    long foundAt;
    SqliteDatabase database, listedDatabase;
    long listedVersion;
    List<Worker> listed = new List<Worker>();

    /// <summary>CHOSENDATABASE: the broker's state.sqlite3, when the automatic search picks the wrong one.</summary>
    public GeminiSource(string chosenDatabase)
    {
        this.chosenDatabase = chosenDatabase;
    }

    public override string Key { get { return "gemini"; } }
    public override string Name { get { return "Gemini"; } }

    /// <summary>The open database, or null when no Gemini worker has run on this machine yet.</summary>
    public SqliteDatabase Database
    {
        get
        {
            if (database != null) return database;
            string path = chosenDatabase ?? FindDatabase();
            if (File.Exists(path)) database = new SqliteDatabase(path);
            return database;
        }
    }

    /// <summary>The search goes through every packaged app: a page shown again shortly after uses the last result.</summary>
    string FindDatabase()
    {
        long now = Native.Milliseconds;
        if (foundDatabase != null && now - foundAt < SEARCH_INTERVAL_MS && File.Exists(foundDatabase)) return foundDatabase;
        foundAt = now;
        return foundDatabase = AntigravityBroker.FindDatabase();
    }

    public override void Release()
    {
        if (database != null) database.Dispose();
        database = null;
    }

    public override void List(List<Worker> workers)
    {
        if (Database == null) return;
        long version = Database.ReadVersion();
        if (Database != listedDatabase || version != listedVersion) listed = ReadWorkers();
        listedDatabase = Database;
        listedVersion = version;
        IdSet pins = pinFile.Load();
        foreach (Worker worker in listed) worker.IsPinned = pins.Contains(worker.Id);
        workers.AddRange(listed);
    }

    List<Worker> ReadWorkers()
    {
        var workers = new List<Worker>();
        // Newest first from the index: the last event of a worker, without reading the others.
        using (SqliteQuery query = Database.Query("select id, status, data, " +
            "(select ts from events where task = tasks.id order by seq desc limit 1) from tasks order by created desc"))
            while (query.Read()) workers.Add(ReadWorker(query));
        return workers;
    }

    static Worker ReadWorker(SqliteQuery query)
    {
        string id = query.Text(0), status = query.Text(1);
        JsonValue task = query.Json(2), turnStatus = task["turn_status"];
        bool isInBackground = task["activity"].Is("background");
        return new Worker
        {
            Id = id, Name = task["name"].HasText ? task["name"].AsString() : id.Substring(0, Math.Min(8, id.Length)),
            Workdir = task["workdir"].AsString() ?? task["cwd"].AsString(), Model = task["model"].AsString(), Effort = task["effort"].AsString(),
            Status = status, Turn = task["turn_id"].AsString(), TurnStatus = turnStatus.AsString(), Tag = isInBackground ? "background" : null,
            IsLive = status != "closed" && (turnStatus.Is("in_progress") || turnStatus.Is("running") || isInBackground
                                            || status == "working" || status == "running"),
            IsFinished = status == "closed" || status == "archived" || status == "interrupted",
            LastActivity = query.Number(3), Tokens = task["usage"]["last_turn"]["totalTokens"].AsInteger(),
            ContextUsed = task["context"]["used"].AsInteger(), ContextSize = task["context"]["size"].AsInteger()
        };
    }

    public override EventFeed OpenFeed(string workerId, EventWriter events)
    {
        return new GeminiFeed(this, workerId, events);
    }

    /// <summary>REFERENCE is the event's number in the broker's store.</summary>
    public override string ReadOutput(string workerId, string reference)
    {
        long sequence;
        if (Database == null || !long.TryParse(reference, out sequence)) return null;
        using (SqliteQuery query = Database.Query("select data from events where seq = ? and task = ?").Bind(1, sequence).Bind(2, workerId))
            return query.Read() ? Tail(query.Json(0)["output_preview"].AsString()) : null;
    }

    public override void SetPin(string workerId, bool isPinned)
    {
        pinFile.Set(workerId, isPinned);
    }
}

/// <summary>One Gemini worker's events. An event's position is its number in the broker's store.</summary>
sealed class GeminiFeed : EventFeed
{
    const string SHOWN_KINDS = "'turn_started','steer','thought','message','tool_call','tool_update','file_change'," +
        "'request_opened','request_resolved','turn_completed','background_started','background_settled','process_exited','system'";
    static readonly string[] LABEL_FIELDS = { "command", "title", "name" };

    readonly GeminiSource source;
    readonly string workerId;
    readonly EventWriter events;
    SqliteDatabase readDatabase;
    long readVersion = -1;

    public GeminiFeed(GeminiSource source, string workerId, EventWriter events)
    {
        this.source = source;
        this.workerId = workerId;
        this.events = events;
    }

    public override bool WriteNewEvents()
    {
        SqliteDatabase database = source.Database;
        if (database == null) return true;
        long version = database.ReadVersion();
        if (database == readDatabase && version == readVersion) return true;
        using (SqliteQuery query = database.Query("select seq, turn, ts, kind, data from events where task = ? and seq > ? and kind in (" +
            SHOWN_KINDS + ") order by seq").Bind(1, workerId).Bind(2, events.ResumePosition))
            while (query.Read())
            {
                WriteEvent(database, query.Integer(0), query.Text(1), query.Number(2), query.Text(3), query.Json(4));
                if (events.IsFull) return false;
            }
        readDatabase = database;
        readVersion = version;
        return true;
    }

    void WriteEvent(SqliteDatabase database, long sequence, string turn, double time, string kind, JsonValue data)
    {
        if (!events.Begin(kind, time, sequence)) return;
        if (kind == "turn_started" || kind == "steer") WritePrompt(database, turn, data);
        else if (kind == "tool_call" || kind == "tool_update") WriteCall(kind, sequence, data);
        else if (kind == "message" || kind == "thought") events.Field("text", data["text"]);
        else if (kind == "file_change") events.Field("path", data["path"]);
        else if (kind == "request_opened") events.Field("request", data["kind"]).Field("text", RequestText(database, data["request_id"].AsString()));
        else if (kind == "request_resolved") WriteAnswer(data);
        else if (kind == "turn_completed")
            events.Field("status", data["status"]).Field("reason", data["stop_reason"]).Field("tokens", data["usage"]["totalTokens"].AsNumber());
        else events.Field("text", data["reason"].HasText ? data["reason"] : data["action"]);
        events.End();
    }

    void WritePrompt(SqliteDatabase database, string turn, JsonValue data)
    {
        string preview = data["prompt_preview"].AsString() ?? "", whole = null;
        bool isCut = AntigravityPrompts.IsCut(preview);
        if (isCut) whole = AntigravityPrompts.FindWhole(SessionOf(database), preview);
        events.Field("turn", turn).Field("text", whole ?? preview);
        if (isCut && whole == null) events.Flag("isCut");
    }

    void WriteCall(string kind, long sequence, JsonValue data)
    {
        events.Field("callId", data["tool_call_id"]);
        if (kind == "tool_call")
        {
            JsonValue label = default(JsonValue);
            foreach (string field in LABEL_FIELDS)
                if (!label.HasText) label = data[field];
            events.Field("tool", data["kind"].Is("execute") ? "run" : data["kind"].AsString() ?? data["name"].AsString()).Field("label", label);
        }
        if (data["status"].HasText) events.Field("status", data["status"]);
        if (data["output_preview"].HasText) events.Field("output", sequence.ToString());
    }

    void WriteAnswer(JsonValue data)
    {
        JsonValue decision = data["decision"], option = decision["option_id"];
        if (!option.HasText) option = decision["outcome"]["optionId"];
        events.Field("answer", option.HasText ? option : data["status"]).Field("by", decision["by"].AsString() ?? "?");
    }

    string SessionOf(SqliteDatabase database)
    {
        using (SqliteQuery query = database.Query("select data from tasks where id = ?").Bind(1, workerId))
            return query.Read() ? query.Json(0)["session_id"].AsString() : null;
    }

    /// <summary>What is being asked, from the broker's record of the request.</summary>
    static string RequestText(SqliteDatabase database, string requestId)
    {
        using (SqliteQuery query = database.Query("select data from requests where id = ?").Bind(1, requestId ?? ""))
        {
            JsonValue request = query.Read() ? query.Json(0) : default(JsonValue);
            return request["command"].AsString() ?? request["title"].AsString() ?? request["tool_name"].AsString();
        }
    }
}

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
