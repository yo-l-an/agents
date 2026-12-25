using System;
using System.Collections.Generic;
using System.Text;

/// <summary>A field that repeats from row to row: decoded only when it changes.</summary>
sealed class RepeatedText
{
    byte[] bytes;

    public string Text { get; private set; }

    /// <summary>Takes the field's value when there is one. Returns whether it is a new one.</summary>
    public bool Update(JsonValue value)
    {
        if (!value.HasText || value.HasSameBytes(bytes)) return false;
        bytes = value.CopyBytes();
        Text = value.AsString();
        return true;
    }
}

/// <summary>Reads one transcript, only the lines written since the last read: into the figures the listing shows, and
/// into events when it has a writer.</summary>
sealed class ClaudeTranscriptReader : EventFeed
{
    const int TITLE_LENGTH = 70;
    static readonly string[] COMMAND_TOOLS = { "Bash", "PowerShell" };
    static readonly string[] EDIT_TOOLS = { "Edit", "Write", "MultiEdit", "NotebookEdit" };
    static readonly string[] TITLE_ARGUMENTS = { "file_path", "notebook_path", "pattern", "description", "url", "query" };
    static readonly string[] FINAL_STOP_REASONS = { "end_turn", "stop_sequence", "max_tokens", "refusal" };
    // Text the harness adds to a transcript as the user's: not a prompt.
    static readonly string[] HARNESS_PREFIXES = { "<system-reminder>", "<command-", "<local-command" };

    readonly EventWriter events;  // null for the listing
    readonly JsonlReader reader;
    RepeatedText workdir, model, countedMessage;
    long turnTokens;
    Dictionary<string, string> editedPaths;  // by tool call id, until the call returns

    public string Title;
    public string Workdir { get { return workdir.Text; } }
    public string Model { get { return model.Text; } }
    public int TurnCount;
    public bool IsTurnOpen, HasFailed;
    public long Tokens;
    public DateTime WrittenAt { get { return reader.WrittenAt; } }

    public ClaudeTranscriptReader(string path, EventWriter events)
    {
        this.events = events;
        reader = new JsonlReader(path, 0, Restart);
        Restart();
    }

    void Restart()
    {
        editedPaths = new Dictionary<string, string>();
        workdir = new RepeatedText();
        model = new RepeatedText();
        countedMessage = new RepeatedText();
        Title = null;
        TurnCount = 0;
        IsTurnOpen = HasFailed = false;
        Tokens = turnTokens = 0;
        if (events != null) events.Restart();
    }

    public override bool WriteNewEvents()
    {
        return reader.ReadLines((row, offset) =>
        {
            if (row.IsObject && !row["isSidechain"].IsTrue) ReadRow(row, offset);
            return events == null || !events.IsFull;
        });
    }

    void ReadRow(JsonValue row, long offset)
    {
        double time = events == null ? 0 : UnixTime.Parse(row["timestamp"].AsString());
        JsonValue type = row["type"], content = row["content"], level = row["level"];
        workdir.Update(row["cwd"]);
        if (type.Is("user") && !row["isMeta"].IsTrue) ReadUser(row["message"]["content"], time, offset);
        else if (type.Is("assistant")) ReadAssistant(row["message"], row["isApiErrorMessage"].IsTrue, time);
        else if (type.Is("system") && content.IsString && (level.Is("error") || level.Is("warning")) && Begin("system", time))
            events.Field("text", content).End();
    }

    bool Begin(string kind, double time)
    {
        return events != null && events.Begin(kind, time);
    }

    void ReadUser(JsonValue content, double time, long offset)
    {
        bool hasResults = false;
        foreach (JsonValue block in content.Items())
        {
            if (!block["type"].Is("tool_result")) continue;
            hasResults = true;
            if (events != null) WriteResult(block, time, offset);
        }
        if (hasResults) return;
        string prompt = TextOf(content).Trim();
        if (prompt.Length == 0 || Array.Exists(HARNESS_PREFIXES, prefix => prompt.StartsWith(prefix, StringComparison.Ordinal))) return;
        // A prompt: the first one, or a follow-up through --resume.
        CloseTurn("interrupted", "a new prompt before the turn ended", time);
        TurnCount++;
        IsTurnOpen = true;
        HasFailed = false;
        turnTokens = 0;
        if (Title == null) Title = TitleOf(prompt);
        if (Begin("turn_started", time)) events.Field("turn", "turn " + TurnCount).Field("text", prompt).End();
    }

    void WriteResult(JsonValue result, double time, long offset)
    {
        string callId = result["tool_use_id"].AsString() ?? "", editedPath;
        bool hasFailed = result["is_error"].IsTrue;
        if (Begin("tool_update", time))
        {
            events.Field("callId", callId).Field("status", hasFailed ? "failed" : "completed");
            if (TextOf(result["content"]).Length > 0) events.Field("output", offset + ":" + callId);
            events.End();
        }
        if (!editedPaths.TryGetValue(callId, out editedPath)) return;
        editedPaths.Remove(callId);
        if (!hasFailed && Begin("file_change", time)) events.Field("path", editedPath).End();
    }

    void ReadAssistant(JsonValue message, bool isError, double time)
    {
        HasFailed = isError;
        if (isError)  // a usage limit, or no login: Claude Code writes it as the worker's message, and the run ends there
        {
            CloseTurn("failed", TextOf(message["content"]), time);
            return;
        }
        if (!message["model"].Is("<synthetic>")) model.Update(message["model"]);  // Claude Code's own notices
        CountTokens(message);
        if (events != null)
            foreach (JsonValue block in message["content"].Items()) WriteBlock(block, time);
        JsonValue stopReason = message["stop_reason"];
        if (Array.Exists(FINAL_STOP_REASONS, stopReason.Is)) CloseTurn("completed", stopReason.AsString(), time);
    }

    /// <summary>Tokens spent: new input, cache writes and output. Cache reads re-read the context on every call. Claude
    /// Code writes one row per content block, each with the message's usage: each message counts once.</summary>
    void CountTokens(JsonValue message)
    {
        JsonValue usage = message["usage"];
        if (!usage.IsObject || !countedMessage.Update(message["id"])) return;
        long spent = usage["input_tokens"].AsInteger() + usage["cache_creation_input_tokens"].AsInteger() + usage["output_tokens"].AsInteger();
        Tokens += spent;
        turnTokens += spent;
    }

    void WriteBlock(JsonValue block, double time)
    {
        JsonValue type = block["type"];
        if (type.Is("thinking") && block["thinking"].HasText)
        {
            if (Begin("thought", time)) events.Field("text", block["thinking"]).Flag("isWhole").End();
        }
        else if (type.Is("text") && block["text"].HasText)
        {
            if (Begin("message", time)) events.Field("text", block["text"]).Flag("isWhole").End();
        }
        else if (type.Is("tool_use")) WriteCall(block, time);
    }

    void WriteCall(JsonValue block, double time)
    {
        JsonValue input = block["input"], label = default(JsonValue);
        string name = block["name"].AsString() ?? "tool", callId = block["id"].AsString() ?? "";
        bool isCommand = Array.IndexOf(COMMAND_TOOLS, name) >= 0;
        if (isCommand) label = input["command"];
        else
            foreach (string argument in TITLE_ARGUMENTS)
                if (!label.HasText) label = input[argument];
        if (Array.IndexOf(EDIT_TOOLS, name) >= 0)
        {
            string editedPath = input["file_path"].AsString() ?? input["notebook_path"].AsString();
            if (editedPath != null) editedPaths[callId] = editedPath;
        }
        if (!Begin("tool_call", time)) return;
        events.Field("callId", callId).Field("tool", isCommand ? "run" : name).Field("status", "in_progress");
        if (label.HasText) events.Field("label", label);
        else events.Field("label", name);
        events.End();
    }

    void CloseTurn(string status, string reason, double time)
    {
        if (!IsTurnOpen) return;
        IsTurnOpen = false;
        if (Begin("turn_completed", time)) events.Field("status", status).Field("reason", reason).Field("tokens", turnTokens).End();
    }

    /// <summary>The text of a message's content: a string, or its text blocks, one per line.</summary>
    public static string TextOf(JsonValue content)
    {
        if (content.IsString) return content.AsString();
        var text = new StringBuilder();
        foreach (JsonValue block in content.Items())
        {
            if (!block["type"].Is("text")) continue;
            if (text.Length > 0) text.Append('\n');
            text.Append(block["text"].AsString());
        }
        return text.ToString();
    }

    static string TitleOf(string prompt)
    {
        string line = prompt.Split(new[] { '\r', '\n' }, 2)[0];
        return line.Length <= TITLE_LENGTH ? line : line.Substring(0, TITLE_LENGTH - 3) + "…";
    }
}
