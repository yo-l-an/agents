using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

/// <summary>Serves the viewer's page on this machine only, and pushes the workers' news to each open viewer
/// over one stream (server-sent events).
///
/// One thread does everything, so nothing needs a lock. It sleeps in TcpSocket.Wait: without an open viewer it wakes only
/// for a request, and reads no record at all; with one, it looks for news every second.</summary>
sealed class ViewerServer
{
    const int EVENTS_INTERVAL_MS = 1000, LISTING_INTERVAL_MS = 3000;
    const int SEND_TIMEOUT_MS = 3000;  // a page that stopped reading must not hold the others
    const int MAX_PARKED_FEEDS = 4;
    const long COLLECT_ABOVE_BYTES = 4 * 1024 * 1024;
    const string JSON_TYPE = "application/json", TEXT_TYPE = "text/plain; charset=utf-8";
    // Read at each request: an edit shows on reload.
    static readonly Dictionary<string, string[]> PAGES = new Dictionary<string, string[]>
    {
        { "/", new[] { "viewer.html", "text/html; charset=utf-8" } },
        { "/viewer", new[] { "viewer.html", "text/html; charset=utf-8" } },
        { "/icon.svg", new[] { "icon.svg", "image/svg+xml" } },
    };

    readonly int port;
    readonly string pagesFolder;
    readonly WorkerSource[] sources;
    readonly AccountUsage usage;  // null when the usage bar is off
    readonly List<TcpSocket> listeners = new List<TcpSocket>();
    readonly List<HttpConnection> connections = new List<HttpConnection>();
    readonly List<ViewerStream> streams = new List<ViewerStream>();
    /// <summary>What the last closed streams had read, newest last. A tab that is shown again goes on from there, instead of
    /// having its worker's whole record read again.</summary>
    readonly List<ViewerFeed> parkedFeeds = new List<ViewerFeed>();
    JsonBuffer listing = new JsonBuffer(), nextListing = new JsonBuffer();
    long listedAt, eventsReadAt = -EVENTS_INTERVAL_MS;
    bool hasListing;

    /// <summary>The page asked to turn the viewer off.</summary>
    public event Action TurnOffRequested;

    public ViewerServer(int port, string pagesFolder, WorkerSource[] sources, AccountUsage usage)
    {
        this.port = port;
        this.pagesFolder = pagesFolder;
        this.sources = sources;
        this.usage = usage;
    }

    /// <summary>Takes the port. Returns false when another program has it.</summary>
    public bool Listen()
    {
        TcpSocket listener = TcpSocket.Listen(port, false);
        if (listener == null) return false;
        listeners.Add(listener);
        // Browsers try ::1 first for "localhost": answering there saves them a failed attempt.
        listener = TcpSocket.Listen(port, true);
        if (listener != null) listeners.Add(listener);
        return true;
    }

    public void Run()
    {
        while (true)
        {
            var sockets = new List<TcpSocket>(listeners);
            foreach (HttpConnection connection in connections) sockets.Add(connection.Socket);
            foreach (ViewerStream stream in streams) sockets.Add(stream.Socket);
            TcpSocket.Wait(sockets, WaitMilliseconds());
            // A stream's page sends nothing after its request: ready means it is gone.
            CloseStreams(stream => stream.Socket.IsReady);
            foreach (HttpConnection connection in connections.ToArray())
                if (connection.Socket.IsReady) Receive(connection);
            foreach (TcpSocket listener in listeners)
                if (listener.IsReady) Accept(listener);
            if (streams.Count > 0) PushNews();
        }
    }

    /// <summary>How long to sleep: until the next look for news, or for good without an open viewer.</summary>
    int WaitMilliseconds()
    {
        if (streams.Count == 0) return -1;
        if (streams.Exists(stream => stream.HasMore)) return 0;
        return (int)Math.Max(0, eventsReadAt + EVENTS_INTERVAL_MS - Native.Milliseconds);
    }

    void Accept(TcpSocket listener)
    {
        TcpSocket socket = listener.Accept(SEND_TIMEOUT_MS);
        if (socket != null) connections.Add(new HttpConnection(socket));
    }

    void Receive(HttpConnection connection)
    {
        bool isStream = false;
        try
        {
            if (connection.Receive())
            {
                HttpRequest request = connection.TakeRequest();
                if (request == null) return;
                isStream = Answer(connection.Socket, request);
            }
        }
        catch (ConnectionLostException) { }
        connections.Remove(connection);
        if (!isStream) connection.Socket.Close();
    }

    /// <summary>Answers a request. Returns true when its connection stays open, as a viewer's stream.</summary>
    bool Answer(TcpSocket socket, HttpRequest request)
    {
        // Another site can point its own name at this machine and read what is served here: only these names are answered.
        string host = request.Header("Host"), suffix = port == 80 ? "" : ":" + port;
        if (host != "localhost" + suffix && host != "127.0.0.1" + suffix && host != "[::1]" + suffix) return Send(socket, "403 Forbidden", TEXT_TYPE, "forbidden");
        try
        {
            if (request.Method == "POST") return AnswerPost(socket, request, host);
            if (request.Method != "GET") return Send(socket, "405 Method Not Allowed", TEXT_TYPE, "read-only");
            string[] page;
            if (PAGES.TryGetValue(request.Path, out page)) return Send(socket, "200 OK", page[1], File.ReadAllBytes(Path.Combine(pagesFolder, page[0])));
            if (request.Path == "/api/stream") return OpenStream(socket, request);
            if (request.Path == "/api/output") return AnswerOutput(socket, request);
            return Send(socket, "404 Not Found", TEXT_TYPE, "not found");
        }
        catch (ConnectionLostException) { throw; }
        catch (Exception exception) { return Send(socket, "500 Internal Server Error", TEXT_TYPE, exception.Message); }
    }

    /// <summary>The pages' own requests only: another site can send a POST here, but not under this origin.</summary>
    bool AnswerPost(TcpSocket socket, HttpRequest request, string host)
    {
        if (request.Header("Origin") != "http://" + host || request.Header("Content-Type") != JSON_TYPE)
            return Send(socket, "403 Forbidden", TEXT_TYPE, "forbidden");
        if (request.Path == "/api/off")
        {
            Send(socket, "200 OK", JSON_TYPE, "{\"isOn\":false}");
            if (TurnOffRequested != null) TurnOffRequested();
            return false;
        }
        if (request.Path != "/api/pin") return Send(socket, "404 Not Found", TEXT_TYPE, "not found");
        JsonValue body = JsonValue.Parse(request.Body);
        string workerId;
        WorkerSource source = SourceOf(body["worker"].AsString(), out workerId);
        if (source == null) return Send(socket, "404 Not Found", TEXT_TYPE, "unknown worker");
        source.SetPin(workerId, body["isPinned"].IsTrue);
        listedAt = Native.Milliseconds - LISTING_INTERVAL_MS;  // shown by the look for news that follows
        return Send(socket, "200 OK", JSON_TYPE, "{}");
    }

    bool AnswerOutput(TcpSocket socket, HttpRequest request)
    {
        string workerId;
        WorkerSource source = SourceOf(request.Parameter("worker"), out workerId);
        string output = source == null ? null : source.ReadOutput(workerId, request.Parameter("reference"));
        return output == null ? Send(socket, "404 Not Found", TEXT_TYPE, "This output is no longer recorded.") : Send(socket, "200 OK", TEXT_TYPE, output);
    }

    /// <summary>The source of a page's worker id, "source key:id", or null.</summary>
    WorkerSource SourceOf(string pageId, out string workerId)
    {
        string[] parts = (pageId ?? "").Split(new[] { ':' }, 2);
        workerId = parts.Length == 2 ? parts[1] : "";
        return Array.Find(sources, source => source.Key == parts[0]);
    }

    bool OpenStream(TcpSocket socket, HttpRequest request)
    {
        long resumeAfter;
        long.TryParse(request.Parameter("after"), out resumeAfter);
        SendHead(socket, "200 OK", "text/event-stream", -1);
        RefreshListing();  // the feeds find their worker in it
        string pageId = request.Parameter("worker");
        streams.Add(new ViewerStream(socket, TakeParkedFeed(pageId, resumeAfter) ?? OpenFeed(pageId, resumeAfter)));
        if (usage != null) usage.SetWatched(true);
        return true;
    }

    /// <summary>Null when the page shows no worker yet, or one that is not known.</summary>
    ViewerFeed OpenFeed(string pageId, long resumeAfter)
    {
        string workerId;
        WorkerSource source = SourceOf(pageId, out workerId);
        var events = new EventWriter(resumeAfter);
        EventFeed feed = source == null ? null : source.OpenFeed(workerId, events);
        return feed == null ? null : new ViewerFeed { PageId = pageId, Events = events, Source = feed };
    }

    /// <summary>The parked feed of this worker that stopped exactly where the page did, or null.</summary>
    ViewerFeed TakeParkedFeed(string pageId, long position)
    {
        ViewerFeed parked = position == 0 ? null : parkedFeeds.Find(feed => feed.PageId == pageId && feed.Events.Position == position);
        parkedFeeds.Remove(parked);
        return parked;
    }

    void Park(ViewerFeed feed)
    {
        if (feed == null || feed.Events.Position == 0) return;
        feed.Events.Batch.Release();
        parkedFeeds.Add(feed);
        if (parkedFeeds.Count > MAX_PARKED_FEEDS) parkedFeeds.RemoveAt(0);
    }

    void PushNews()
    {
        long now = Native.Milliseconds;
        bool isTimeForEvents = now - eventsReadAt >= EVENTS_INTERVAL_MS;
        if (isTimeForEvents) eventsReadAt = now;
        RefreshListing();
        CloseStreams(stream => !stream.Push(listing, isTimeForEvents, usage));
        if (!streams.Exists(stream => stream.HasMore)) JsonlReader.TrimBuffer();
        CollectWhenAbove(COLLECT_ABOVE_BYTES);
    }

    /// <summary>The collector would wait for a budget the size of the processor's cache: this keeps the memory flat.</summary>
    static void CollectWhenAbove(long bytes)
    {
        if (GC.GetTotalMemory(false) > bytes) GC.Collect();
    }

    void RefreshListing()
    {
        long now = Native.Milliseconds;
        if (hasListing && now - listedAt < LISTING_INTERVAL_MS) return;
        bool isFirst = !hasListing;
        hasListing = true;
        listedAt = now;
        nextListing.Length = 0;
        var errors = new List<string>();
        nextListing.BeginObject().Name("workers").BeginArray();
        foreach (WorkerSource source in sources)
        {
            var workers = new List<Worker>();
            try { source.List(workers); }
            catch (Exception exception)  // the others still show, and this one starts afresh at the next listing
            {
                errors.Add(source.Name + ": " + exception.Message);
                source.Release();
            }
            CollectWhenAbove(COLLECT_ABOVE_BYTES);
            foreach (Worker worker in workers) worker.Write(nextListing, source);
        }
        nextListing.EndArray().Name("errors").BeginArray();
        foreach (string error in errors) nextListing.Text(error);
        nextListing.EndArray().EndObject();
        if (isFirst) ReleaseBuffers();  // the first listing reads every record whole
        if (nextListing.HasSameBytes(listing)) return;
        JsonBuffer previous = listing;
        listing = nextListing;
        nextListing = previous;
        foreach (ViewerStream stream in streams) stream.HasListing = false;
    }

    void CloseStreams(Predicate<ViewerStream> isOver)
    {
        if (streams.Count == 0) return;
        foreach (ViewerStream stream in streams.FindAll(isOver))
        {
            stream.Socket.Close();
            streams.Remove(stream);
            Park(stream.Feed);
        }
        if (streams.Count > 0) return;
        if (usage != null) usage.SetWatched(false);
        foreach (WorkerSource source in sources) source.Release();
        ReleaseBuffers();
    }

    static void ReleaseBuffers()
    {
        JsonlReader.ReleaseBuffer();
        Native.ReleaseMemory();
    }

    static bool Send(TcpSocket socket, string status, string type, string body)
    {
        return Send(socket, status, type, Encoding.UTF8.GetBytes(body));
    }

    static bool Send(TcpSocket socket, string status, string type, byte[] body)
    {
        SendHead(socket, status, type, body.Length);
        socket.Send(body, body.Length);
        return false;
    }

    static void SendHead(TcpSocket socket, string status, string type, int length)
    {
        byte[] head = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\nContent-Type: " + type + "\r\nCache-Control: no-store\r\nConnection: close\r\n" +
            "X-Content-Type-Options: nosniff\r\nX-Frame-Options: DENY\r\n" + (length < 0 ? "" : "Content-Length: " + length + "\r\n") + "\r\n");
        socket.Send(head, head.Length);
    }
}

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
