using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;

/// <summary>Each account's 5-hour and weekly limits, for the usage bar at the bottom of the viewer. Off by default: the
/// --usage option turns it on. Reads on a thread of its own, since each read waits on a network or a process, and only
/// while a viewer is open. No read costs quota.</summary>
sealed class AccountUsage
{
    const int INTERVAL_MS = 2 * 60 * 1000;
    const int THREAD_STACK_BYTES = 256 * 1024;

    readonly ManualResetEvent isWatched = new ManualResetEvent(false);
    readonly UsageReader[] readers = { new GeminiUsage(), new CodexUsage(), new ClaudeUsage() };

    /// <summary>The page's groups. Replaced whole, then Version goes up.</summary>
    public volatile JsonBuffer Groups;
    public volatile int Version;

    public void Start()
    {
        new Thread(Watch, THREAD_STACK_BYTES) { IsBackground = true }.Start();
    }

    public void SetWatched(bool isOpen)
    {
        if (isOpen) isWatched.Set();
        else isWatched.Reset();
    }

    void Watch()
    {
        while (true)
        {
            isWatched.WaitOne();
            var json = new JsonBuffer().BeginArray();
            foreach (UsageReader reader in readers) reader.Write(json);
            Groups = json.EndArray();
            Version++;
            Thread.Sleep(INTERVAL_MS);
        }
    }
}

/// <summary>One backend's limits. A failed read keeps the last good figures: the page shows how old they are.</summary>
abstract class UsageReader
{
    JsonBuffer groups;
    double readAt;

    protected abstract string Source { get; }

    /// <summary>Writes an array of {name, buckets: [{window, remaining_fraction, reset_time}]}. Returns when the figures
    /// were taken, as unix time. Throws when there are none.</summary>
    protected abstract double Read(JsonBuffer groups);

    public void Write(JsonBuffer json)
    {
        string error = null;
        try
        {
            var fresh = new JsonBuffer();
            readAt = Read(fresh);
            groups = fresh;
        }
        catch (Exception exception) { error = exception.Message; }
        json.BeginObject().Name("source").Text(Source).Name("at").Number(readAt).Name("error").Text(error).Name("groups");
        if (groups == null) json.BeginArray().EndArray();
        else json.Value(groups);
        json.EndObject();
    }

    protected static void WriteBucket(JsonBuffer json, string window, double usedPercent, string resetTime)
    {
        json.BeginObject().Name("window").Text(window).Name("remaining_fraction").Number(1 - usedPercent / 100).Name("reset_time").Text(resetTime).EndObject();
    }
}

/// <summary>"agy -p /usage" is a slash command: it reads the quota without calling a model or saving a conversation.</summary>
sealed class GeminiUsage : UsageReader
{
    const int TIMEOUT_MS = 90 * 1000;

    protected override string Source { get { return "Gemini"; } }

    protected override double Read(JsonBuffer groups)
    {
        var start = new ProcessStartInfo("agy", "--output-format json -p /usage")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8
        };
        // agy's background update check flashes a console window.
        start.EnvironmentVariables["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";
        using (Process agy = Process.Start(start))
        using (new Timer(_ => Stop(agy), null, TIMEOUT_MS, Timeout.Infinite))
        {
            JsonValue read = JsonValue.Parse(Encoding.UTF8.GetBytes(agy.StandardOutput.ReadToEnd()))["command"]["data"]["groups"];
            if (!read.IsArray) throw new InvalidDataException("agy gave no usage");
            groups.Value(read);
        }
        return UnixTime.From(DateTime.UtcNow);
    }

    static void Stop(Process process)
    {
        try { process.Kill(); }
        catch (InvalidOperationException) { }  // ended by itself
        catch (Win32Exception) { }  // ending
    }
}

/// <summary>Codex notes the account's limits in its session files with each model call: the newest note counts.</summary>
sealed class CodexUsage : UsageReader
{
    const int FILES_TO_READ = 20;
    static readonly string SESSIONS = Path.Combine(UserFolder.Home, ".codex", "sessions");

    protected override string Source { get { return "Codex"; } }

    protected override double Read(JsonBuffer groups)
    {
        var files = new List<FileInfo>();
        if (Directory.Exists(SESSIONS)) files.AddRange(new DirectoryInfo(SESSIONS).EnumerateFiles("*.jsonl", SearchOption.AllDirectories));
        files.Sort((left, right) => right.LastWriteTimeUtc.CompareTo(left.LastWriteTimeUtc));
        foreach (FileInfo file in files.GetRange(0, Math.Min(files.Count, FILES_TO_READ)))
        {
            JsonValue newest = default(JsonValue);
            // Its own reading of lines: JsonlReader belongs to the server thread.
            using (var reader = new StreamReader(new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)))
                for (string line = reader.ReadLine(); line != null; line = reader.ReadLine())
                {
                    if (!line.Contains("\"rate_limits\"")) continue;
                    JsonValue entry = JsonValue.Parse(Encoding.UTF8.GetBytes(line)), limits = entry["payload"]["rate_limits"];
                    if (limits["primary"].IsObject || limits["secondary"].IsObject) newest = entry;
                }
            if (!newest.IsObject) continue;
            groups.BeginArray().BeginObject().Name("name").Text("Codex").Name("buckets").BeginArray();
            WriteWindow(groups, newest["payload"]["rate_limits"]["primary"]);
            WriteWindow(groups, newest["payload"]["rate_limits"]["secondary"]);
            groups.EndArray().EndObject().EndArray();
            return UnixTime.Parse(newest["timestamp"].AsString());
        }
        throw new InvalidDataException("no Codex usage recorded yet");
    }

    static void WriteWindow(JsonBuffer groups, JsonValue limit)
    {
        if (!limit.IsObject) return;
        long minutes = limit["window_minutes"].AsInteger();
        string window = minutes == 300 ? "5h" : minutes == 10080 ? "weekly" : minutes + "m";
        string resetTime = limit["resets_at"].IsNumber ? new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(limit["resets_at"].AsNumber()).ToString("o") : null;
        WriteBucket(groups, window, limit["used_percent"].AsNumber(), resetTime);
    }
}

/// <summary>Each Claude Code profile's limits, from Anthropic's usage endpoint with the profile's own sign-in, used as it
/// is: an expired one is skipped, never refreshed. An account shared by several profiles shows once.</summary>
sealed class ClaudeUsage : UsageReader
{
    const string USAGE_URL = "https://api.anthropic.com/api/oauth/usage";
    const int INTERVAL_SECONDS = 300, TIMEOUT_MS = 10 * 1000;  // the endpoint refuses more frequent reads
    JsonBuffer lastRead;
    double lastReadAt, lastAttemptAt;

    protected override string Source { get { return "Claude"; } }

    protected override double Read(JsonBuffer groups)
    {
        double now = UnixTime.From(DateTime.UtcNow);
        if (now - lastAttemptAt >= INTERVAL_SECONDS)
        {
            lastAttemptAt = now;
            lastRead = ReadProfiles();
            lastReadAt = now;
        }
        if (lastRead == null) throw new InvalidDataException("no Claude usage read yet");
        groups.Value(lastRead);
        return lastReadAt;
    }

    static JsonBuffer ReadProfiles()
    {
        var groups = new JsonBuffer().BeginArray();
        var accounts = new HashSet<string>();
        string error = null;
        bool hasGroup = false;
        foreach (ClaudeProfile profile in ClaudeProfile.All())
        {
            string account = AccountOf(profile);
            if (account != null && !accounts.Add(account)) continue;
            try
            {
                JsonValue limits = ReadLimits(profile);
                groups.BeginObject().Name("name").Text("Claude " + profile.Name).Name("buckets").BeginArray();
                WriteLimit(groups, "5h", limits["five_hour"]);
                WriteLimit(groups, "weekly", limits["seven_day"]);
                groups.EndArray().EndObject();
                hasGroup = true;
            }
            catch (Exception exception) { error = profile.Name + ": " + exception.Message; }  // the other profiles still show
        }
        if (!hasGroup) throw new InvalidDataException(error ?? "no Claude profile signed in");
        return groups.EndArray();
    }

    static void WriteLimit(JsonBuffer groups, string window, JsonValue limit)
    {
        if (limit.IsObject) WriteBucket(groups, window, limit["utilization"].AsNumber(), limit["resets_at"].AsString());
    }

    static JsonValue ReadLimits(ClaudeProfile profile)
    {
        JsonValue signIn = JsonValue.Parse(File.ReadAllBytes(Path.Combine(profile.Folder, ".credentials.json")))["claudeAiOauth"];
        if (!signIn["accessToken"].HasText || signIn["expiresAt"].AsNumber() / 1000 < UnixTime.From(DateTime.UtcNow))
            throw new InvalidDataException("sign-in expired; it renews the next time this profile runs");
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        var request = (HttpWebRequest)WebRequest.Create(USAGE_URL);
        request.Timeout = TIMEOUT_MS;
        request.Headers["Authorization"] = "Bearer " + signIn["accessToken"].AsString();
        request.Headers["anthropic-beta"] = "oauth-2025-04-20";
        using (WebResponse response = request.GetResponse())
        using (var body = new MemoryStream())
        {
            response.GetResponseStream().CopyTo(body);
            return JsonValue.Parse(body.ToArray());
        }
    }

    /// <summary>The account id, from the .claude.json Claude Code keeps beside the profile (in the home folder for the
    /// regular one), or null.</summary>
    static string AccountOf(ClaudeProfile profile)
    {
        string path = Path.Combine(profile.Name == "claude" ? UserFolder.Home : profile.Folder, ".claude.json");
        try { return File.Exists(path) ? JsonValue.Parse(File.ReadAllBytes(path))["oauthAccount"]["accountUuid"].AsString() : null; }
        catch (IOException) { return null; }
    }
}
