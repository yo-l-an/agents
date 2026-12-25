using System;
using System.Collections.Generic;
using System.IO;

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
