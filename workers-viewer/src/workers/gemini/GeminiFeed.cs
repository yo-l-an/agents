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
