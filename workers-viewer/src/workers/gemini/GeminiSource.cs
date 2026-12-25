using System;
using System.Collections.Generic;
using System.IO;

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
