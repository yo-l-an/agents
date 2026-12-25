using System;
using System.Collections.Generic;

/// <summary>One worker, as the page lists it.</summary>
sealed class Worker
{
    public string Id, Name, Workdir, Model, Effort, Status, Turn, TurnStatus, Tag;
    public bool IsLive, IsFinished, IsPinned;
    public double LastActivity;
    public long Tokens, ContextUsed, ContextSize;

    public void Write(JsonBuffer json, WorkerSource source)
    {
        json.BeginObject().Name("id").Text(source.Key + ":" + Id).Name("source").Text(source.Name).Name("name").Text(Name)
            .Name("status").Text(Status).Name("turn").Text(Turn).Name("turnStatus").Text(TurnStatus)
            .Name("isLive").Boolean(IsLive).Name("isFinished").Boolean(IsFinished).Name("isPinned").Boolean(IsPinned);
        if (Workdir != null) json.Name("workdir").Text(Workdir);
        if (Model != null) json.Name("model").Text(Model);
        if (Effort != null) json.Name("effort").Text(Effort);
        if (Tag != null) json.Name("tag").Text(Tag);
        if (LastActivity > 0) json.Name("lastActivity").Number(LastActivity);
        if (Tokens > 0) json.Name("tokens").Number(Tokens);
        if (ContextSize > 0) json.Name("context").Number(Math.Round((double)ContextUsed / ContextSize, 4));
        json.EndObject();
    }
}

/// <summary>The workers of one kind (Gemini, Codex, Claude), read from the records their own tools keep. Read-only, but
/// for the pin list. Used from the server thread only, and read only while a page is open.</summary>
abstract class WorkerSource
{
    /// <summary>The start of its workers' ids in the page, before a colon.</summary>
    public abstract string Key { get; }
    public abstract string Name { get; }
    public abstract void List(List<Worker> workers);
    public abstract EventFeed OpenFeed(string workerId, EventWriter events);
    /// <summary>A command's output, from the reference its event carries. Null when it is gone.</summary>
    public abstract string ReadOutput(string workerId, string reference);
    public abstract void SetPin(string workerId, bool isPinned);
    /// <summary>No page is open any more: gives back what costs memory or holds a file open.</summary>
    public virtual void Release() { }

    protected const int OUTPUT_TAIL = 4000;

    protected static string Tail(string output)
    {
        return output != null && output.Length > OUTPUT_TAIL ? output.Substring(output.Length - OUTPUT_TAIL) : output;
    }
}

/// <summary>One worker's events, followed by one page.</summary>
abstract class EventFeed
{
    /// <summary>Writes the events recorded since the last call. Returns false when the batch filled up first: send it, and
    /// call again.</summary>
    public abstract bool WriteNewEvents();
}
