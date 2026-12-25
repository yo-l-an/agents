using System;
using System.Collections.Generic;
using System.Text;

/// <summary>Turns the "exec --json" events of a worker's runs, one run after the other, into the page's events.</summary>
sealed class CodexFeed : EventFeed
{
    static readonly string[] SHELLS = { "powershell", "pwsh", "cmd", "bash", "zsh", "sh" }, SCRIPT_OPTIONS = { "-Command", "-lc", "-c", "/d /c", "/c" };

    readonly CodexSource source;
    readonly string workerId;
    readonly EventWriter events;
    int runIndex;
    CodexRun run;
    JsonlReader reader;  // null before the run's first read
    bool hasTurnEnded;

    public CodexFeed(CodexSource source, string workerId, EventWriter events)
    {
        this.source = source;
        this.workerId = workerId;
        this.events = events;
    }

    public override bool WriteNewEvents()
    {
        while (true)
        {
            List<CodexRun> runs = source.RunsOf(workerId);
            if (runIndex >= runs.Count) return true;
            run = runs[runIndex];
            string status = run.CurrentStatus();  // before its events: once it is over, nothing is added to them
            if (reader == null) OpenRun();
            if (!reader.ReadLines(WriteLine)) return false;
            if (status == "running" || reader.HasFailed) return true;
            if (!hasTurnEnded) WriteTurnEnd(status, run.Error ?? "no turn end", run.Ended, 0);
            runIndex++;
            reader = null;
        }
    }

    void OpenRun()
    {
        reader = new JsonlReader(run.EventsPath);
        hasTurnEnded = false;
        if (events.Begin("turn_started", run.Started)) events.Field("turn", "turn " + (runIndex + 1)).Field("text", run.ReadPrompt()).End();
    }

    bool WriteLine(JsonValue line, long offset)
    {
        JsonValue type = line["type"];
        double time = line["_ts"].AsNumber();
        if (type.Is("item.completed")) WriteItem(line["item"], time, offset, true, false);
        else if (type.Is("item.started")) WriteItem(line["item"], time, offset, false, true);
        else if (type.Is("item.updated")) WriteItem(line["item"], time, offset, false, false);
        else if (type.Is("turn.completed")) WriteTurnEnd("completed", "end_turn", time, CodexRun.TokensOf(line));
        else if (type.Is("turn.failed")) WriteTurnEnd("failed", line["error"]["message"].AsString(), time, 0);
        else if (type.Is("error")) WriteSystem(line["message"].AsString(), time);
        else if (type.Is("log")) WriteSystem(line["text"].AsString(), time);
        return !events.IsFull;
    }

    void WriteTurnEnd(string status, string reason, double time, long tokens)
    {
        hasTurnEnded = true;
        if (events.Begin("turn_completed", time)) events.Field("status", status).Field("reason", reason).Field("tokens", tokens).End();
    }

    void WriteSystem(string text, double time)
    {
        if (events.Begin("system", time)) events.Field("text", text).End();
    }

    void WriteItem(JsonValue item, double time, long offset, bool isCompleted, bool isStarted)
    {
        JsonValue type = item["type"];
        string callId = runIndex + ":" + item["id"].AsString();
        if (type.Is("command_execution"))
        {
            if (isStarted) WriteCall(callId, "run", BareCommand(item["command"].AsString()), "in_progress", time);
            else if (isCompleted) WriteCommandResult(item, callId, time, offset);
        }
        else if (type.Is("mcp_tool_call"))
        {
            string label = item["server"].AsString() + "." + item["tool"].AsString();
            WriteCall(callId, label, label, isStarted ? "in_progress" : item["status"].AsString() ?? "completed", time);
        }
        else if (type.Is("error")) WriteSystem(item["message"].AsString(), time);
        else if (!isCompleted) return;
        else if (type.Is("agent_message")) WriteText("message", item["text"], time);
        else if (type.Is("reasoning")) WriteText("thought", item["text"], time);
        else if (type.Is("web_search")) WriteCall(callId, "search", item["query"].AsString(), "completed", time);
        else if (type.Is("todo_list")) WriteSystem(PlanOf(item), time);
        else if (type.Is("file_change"))
            foreach (JsonValue change in item["changes"].Items())
                if (events.Begin("file_change", time)) events.Field("path", change["path"]).End();
    }

    void WriteText(string kind, JsonValue text, double time)
    {
        if (events.Begin(kind, time)) events.Field("text", text).Flag("isWhole").End();
    }

    void WriteCall(string callId, string tool, string label, string status, double time)
    {
        if (events.Begin("tool_call", time)) events.Field("callId", callId).Field("tool", tool).Field("label", label).Field("status", status).End();
    }

    void WriteCommandResult(JsonValue item, string callId, double time, long offset)
    {
        if (!events.Begin("tool_update", time)) return;
        JsonValue exitCode = item["exit_code"];
        bool hasFailed = item["status"].Is("failed") || exitCode.IsNumber && exitCode.AsInteger() != 0;
        events.Field("callId", callId).Field("status", hasFailed ? "failed" : "completed");
        if (item["aggregated_output"].HasText) events.Field("output", offset + ":" + run.Stem);
        events.End();
    }

    static string PlanOf(JsonValue todoList)
    {
        var plan = new StringBuilder("plan");
        foreach (JsonValue step in todoList["items"].Items())
            plan.Append(step["completed"].IsTrue ? "\n☑ " : "\n☐ ").Append(step["text"].AsString());
        return plan.ToString();
    }

    /// <summary>The command without its shell wrapper, for reading.</summary>
    static string BareCommand(string command)
    {
        command = command ?? "";
        int scriptStart = ScriptStart(command);
        string bare = command.Substring(scriptStart).Trim();
        if (scriptStart > 0)
        {
            string script = Unquote(bare);
            if (script != null) return script;
            // Cut, or not quoted as a shell would: the two ends lose a quote each.
            if (bare.StartsWith("\"") || bare.StartsWith("'")) bare = bare.Substring(1);
            if (bare.EndsWith("\"") || bare.EndsWith("'")) bare = bare.Substring(0, bare.Length - 1);
        }
        return bare.Replace("\\\"", "\"");
    }

    /// <summary>Codex runs every command through a shell, as in "C:\...\powershell.exe" -NoProfile -Command SCRIPT. Returns where the
    /// script starts, or 0 when the command has no such start.</summary>
    static int ScriptStart(string command)
    {
        int first = command.StartsWith("\"") ? 1 : 0, nameEnd = command.IndexOf('"', first);
        if (nameEnd < 0) nameEnd = command.Length;
        for (int i = first; i < nameEnd; i++)
            foreach (string shell in SHELLS)
            {
                if (!Follows(command, i, shell)) continue;
                int at = i + shell.Length;
                if (Follows(command, at, ".exe")) at += 4;
                if (Follows(command, at, "\"")) at++;
                int optionStart = SkipSpace(command, at);
                if (optionStart == at) continue;
                int flagEnd = optionStart + "-NoProfile".Length;
                if (Follows(command, optionStart, "-NoProfile") && SkipSpace(command, flagEnd) > flagEnd) optionStart = SkipSpace(command, flagEnd);
                foreach (string option in SCRIPT_OPTIONS)
                {
                    int optionEnd = optionStart + option.Length, start = SkipSpace(command, optionEnd);
                    if (Follows(command, optionStart, option) && start > optionEnd) return start;
                }
            }
        return 0;
    }

    static bool Follows(string text, int at, string expected)
    {
        return string.Compare(text, at, expected, 0, expected.Length, StringComparison.OrdinalIgnoreCase) == 0;
    }

    static int SkipSpace(string text, int i)
    {
        while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
        return i;
    }

    /// <summary>The text of one shell word made of quoted pieces ("..."'...'), which is how Codex writes a script that
    /// has quotes of its own. Null when the text is something else.</summary>
    static string Unquote(string word)
    {
        StringBuilder text = new StringBuilder(word.Length);
        for (int i = 0; i < word.Length; i++)
        {
            char quote = word[i];
            if (quote != '"' && quote != '\'') return null;
            for (i++; i < word.Length && word[i] != quote; i++)
            {
                if (quote == '"' && word[i] == '\\' && i + 1 < word.Length && "\"\\$`".IndexOf(word[i + 1]) >= 0) i++;
                text.Append(word[i]);
            }
            if (i >= word.Length) return null;
        }
        return text.ToString();
    }
}
