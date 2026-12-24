using System;

/// <summary>Writes a worker's events for one page, as JSON objects in one batch at a time. Each event has a position, and
/// the ones the page already has are left out: a page that reconnects goes on where it stopped.</summary>
sealed class EventWriter
{
    const int FULL_BATCH_BYTES = 256 * 1024;

    long resumeAfter, previousPosition;
    int openEventStart = -1;  // in Batch, or -1 between events

    public readonly JsonBuffer Batch = new JsonBuffer();
    public long Position { get; private set; }
    public bool IsFull { get { return Batch.Length > FULL_BATCH_BYTES; } }

    /// <summary>The position after which the page has nothing yet.</summary>
    public long ResumePosition { get { return Math.Max(resumeAfter, Position); } }

    public EventWriter(long resumeAfter)
    {
        this.resumeAfter = resumeAfter;
    }

    /// <summary>Forgets the position: the source reads its events from the first one again.</summary>
    public void Restart()
    {
        resumeAfter = Math.Max(resumeAfter, Position);
        Position = 0;
    }

    /// <summary>Opens the next event. When it returns false, the page has this event: write nothing, not even End.</summary>
    public bool Begin(string kind, double time)
    {
        return Begin(kind, time, Position + 1);
    }

    public bool Begin(string kind, double time, long position)
    {
        previousPosition = Position;
        Position = position;
        if (position <= resumeAfter) return false;
        openEventStart = Batch.Length;
        Batch.BeginObject().Name("kind").Text(kind);
        if (time > 0) Batch.Name("time").Number(time);
        return true;
    }

    public EventWriter Field(string name, string value)
    {
        Batch.Name(name).Text(value);
        return this;
    }

    public EventWriter Field(string name, JsonValue value)
    {
        Batch.Name(name).Value(value);
        return this;
    }

    public EventWriter Field(string name, double value)
    {
        Batch.Name(name).Number(value);
        return this;
    }

    public EventWriter Flag(string name)
    {
        Batch.Name(name).Boolean(true);
        return this;
    }

    public void End()
    {
        Batch.EndObject();
        openEventStart = -1;
    }

    /// <summary>Takes back the event an error cut short: the next read writes it again.</summary>
    public void DiscardOpenEvent()
    {
        if (openEventStart < 0) return;
        Batch.Length = openEventStart;
        Position = previousPosition;
        openEventStart = -1;
    }
}
