using System;

/// <summary>How far one page has read one worker's events.</summary>
sealed class ViewerFeed
{
    public string PageId;
    public EventFeed Source;
    public EventWriter Events;
}

/// <summary>One open viewer: the listing when it changes, and the events of the worker it shows.</summary>
sealed class ViewerStream
{
    readonly JsonBuffer message = new JsonBuffer();
    bool isCaughtUp;
    string problem;
    int usageVersion;

    public readonly TcpSocket Socket;
    public readonly ViewerFeed Feed;  // null when the page shows no worker yet
    public bool HasListing;
    /// <summary>The last batch filled up: more events are ready.</summary>
    public bool HasMore { get; private set; }

    public ViewerStream(TcpSocket socket, ViewerFeed feed)
    {
        Socket = socket;
        Feed = feed;
        HasMore = true;
    }

    /// <summary>Sends what is new. Returns false when the page is gone.</summary>
    public bool Push(JsonBuffer listing, bool isTimeForEvents, AccountUsage usage)
    {
        try
        {
            if (!HasListing) Send("workers", listing);
            HasListing = true;
            if (HasMore || isTimeForEvents) PushEvents();
            if (usage != null && usage.Version != usageVersion)
            {
                usageVersion = usage.Version;
                Send("usage", usage.Groups);
            }
            return true;
        }
        catch (ConnectionLostException) { return false; }
    }

    void PushEvents()
    {
        HasMore = false;
        if (Feed == null) return;
        EventWriter events = Feed.Events;
        JsonBuffer batch = events.Batch;  // the whole message, framing included: sent without another copy
        batch.Length = 0;
        batch.Ascii("event: events\ndata: ").BeginObject().Name("events").BeginArray();
        int emptyLength = batch.Length;
        string error = null;
        try { HasMore = !Feed.Source.WriteNewEvents(); }
        catch (Exception exception)  // busy, most often: asked again at the next look
        {
            events.DiscardOpenEvent();
            error = exception.Message;
        }
        if (batch.Length > emptyLength)
        {
            batch.EndArray().Name("position").Number(events.Position).EndObject().Ascii("\n\n");
            Socket.Send(batch.Bytes, batch.Length);
        }
        if (error != problem) Send("problem", new JsonBuffer().Text(error));  // null once it is over
        problem = error;
        if (error != null || HasMore || isCaughtUp) return;
        isCaughtUp = true;
        batch.Release();  // what comes next is small
        Send("caught-up", new JsonBuffer().BeginObject().EndObject());
    }

    void Send(string name, JsonBuffer data)
    {
        message.Length = 0;
        message.Ascii("event: ").Ascii(name).Ascii("\ndata: ").Value(data).Ascii("\n\n");
        Socket.Send(message.Bytes, message.Length);
    }
}
