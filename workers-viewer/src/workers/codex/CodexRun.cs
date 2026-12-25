using System;
using System.IO;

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
