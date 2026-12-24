using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>The whole prompts sent to Gemini workers. The broker's events keep only the first 500 bytes of each
/// (antigravity-mcp v0.1.1, "preview"); the worker receives all of it, and agy records all of it in its own conversation
/// database.</summary>
static class AntigravityPrompts
{
    const int PREVIEW_BYTES = 500;
    const int USER_INPUT_STEP = 14;  // agy's step_type for a message sent to the worker
    const int MAX_NESTING = 8;
    static readonly string CONVERSATIONS = Path.Combine(UserFolder.Home, ".gemini", "antigravity-cli", "conversations");

    /// <summary>The preview may end up to 3 bytes early, where the cut fell inside a character.</summary>
    public static bool IsCut(string preview)
    {
        return Encoding.UTF8.GetByteCount(preview) >= PREVIEW_BYTES - 3;
    }

    /// <summary>The whole prompt PREVIEW is the start of, redacted like the preview, or null when it is not found.</summary>
    public static string FindWhole(string session, string preview)
    {
        string whole = null;
        if (string.IsNullOrEmpty(session)) return null;
        string path = Path.Combine(CONVERSATIONS, session + ".db");
        if (!File.Exists(path)) return null;
        try
        {
            using (var database = new SqliteDatabase(path))
            using (SqliteQuery query = database.Query("select step_payload from steps where step_type = " + USER_INPUT_STEP + " order by idx"))
                while (query.Read())
                {
                    var texts = new List<string>();
                    byte[] payload = query.Bytes(0);
                    if (payload != null) CollectTexts(payload, 0, payload.Length, 0, preview.Length + 1, texts);
                    foreach (string text in texts)
                    {
                        if (text.Length <= preview.Length || !CanStartWith(text, preview)) continue;
                        string redacted = Redaction.Redact(text);
                        if (redacted.StartsWith(preview, StringComparison.Ordinal) && (whole == null || redacted.Length > whole.Length)) whole = redacted;
                    }
                }
        }
        catch (SqliteException) { }
        return whole;
    }

    /// <summary>Whether PREVIEW can be the start of TEXT once redacted. Comparing what comes before its first redaction
    /// rules out most texts, and spares them a redaction that costs far more.</summary>
    static bool CanStartWith(string text, string preview)
    {
        if (Redaction.RemovesSentences(text)) return true;
        int redaction = preview.IndexOf('[');  // or a plain bracket, which only makes the comparison shorter
        return string.CompareOrdinal(text, 0, preview, 0, redaction < 0 ? preview.Length : redaction) == 0;
    }

    /// <summary>Adds every UTF-8 string of at least MINIMUM bytes in a protobuf message, found without its schema. Stops where the bytes are not
    /// one.</summary>
    static void CollectTexts(byte[] bytes, int from, int end, int depth, int minimum, List<string> texts)
    {
        int i = from, found = texts.Count;
        while (i < end)
        {
            ulong key, size;
            bool isValid = ReadVarint(bytes, ref i, end, out key);
            int wireType = (int)(key & 7);
            if (isValid && wireType == 0) isValid = ReadVarint(bytes, ref i, end, out size);
            else if (isValid && wireType == 1) i += 8;
            else if (isValid && wireType == 5) i += 4;
            else if (isValid && wireType == 2 && ReadVarint(bytes, ref i, end, out size) && size <= (ulong)(end - i))
            {
                if ((int)size >= minimum)  // else nothing inside is long enough either
                {
                    AddText(bytes, i, (int)size, texts);
                    if (depth < MAX_NESTING) CollectTexts(bytes, i, i + (int)size, depth + 1, minimum, texts);
                }
                i += (int)size;
            }
            else isValid = false;
            if (isValid) continue;
            texts.RemoveRange(found, texts.Count - found);  // plain text that began like a message
            return;
        }
    }

    static void AddText(byte[] bytes, int from, int count, List<string> texts)
    {
        try { texts.Add(new UTF8Encoding(false, true).GetString(bytes, from, count)); }
        catch (DecoderFallbackException) { }
    }

    static bool ReadVarint(byte[] bytes, ref int i, int end, out ulong value)
    {
        value = 0;
        for (int shift = 0; i < end && shift < 64; shift += 7)
        {
            byte current = bytes[i++];
            value |= (ulong)(current & 0x7F) << shift;
            if (current < 0x80) return true;
        }
        return false;
    }
}

/// <summary>The broker's own secret redaction (antigravity_local_mcp/security.py, "redact"), so a whole prompt hides what
/// its preview hides.</summary>
static class Redaction
{
    const string BYPASS_FLAG = "--dangerously-skip-permissions";
    static readonly Regex[] SECRETS =
    {
        new Regex(@"-----BEGIN [^\r\n-]*PRIVATE KEY-----[\s\S]*?(?:-----END [^\r\n-]*PRIVATE KEY-----|\z)"),
        new Regex(@"AIza[0-9A-Za-z_-]{35}|ya29\.[0-9A-Za-z_-]+"),
        new Regex(@"\b(?:ghp_|github_pat_|sk-|xox[bp]-)[A-Za-z0-9_-]+"),
        new Regex(@"\bBearer\s+[A-Za-z0-9._~+/=-]+", RegexOptions.IgnoreCase),
        new Regex(@"(?<![a-z0-9])(?:(?:api|access|refresh|id|client)[_-])?(?:key|token|secret|password)\s*[:=]\s*(?:""[^""]*""|'[^']*'|[^\s,;]+)", RegexOptions.IgnoreCase),
        new Regex(@"(?<![A-Za-z0-9.!#$%&'*+/=?^_\x60{|}~-])[A-Za-z0-9.!#$%&'*+/=?^_\x60{|}~-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}")
    };

    /// <summary>Whether whole sentences go, and not only the secrets inside them.</summary>
    public static bool RemovesSentences(string text)
    {
        return text.Contains(BYPASS_FLAG);
    }

    public static string Redact(string text)
    {
        if (RemovesSentences(text))
            text = Regex.Replace(text, @"[^.\n]+[.\n]?|[.\n]", part => part.Value.Contains(BYPASS_FLAG) ? "" : part.Value);
        foreach (Regex secret in SECRETS) text = secret.Replace(text, "[REDACTED]");
        return text;
    }
}
