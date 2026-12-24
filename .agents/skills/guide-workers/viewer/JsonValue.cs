using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

/// <summary>Bytes that hold JSON. The check that a value is complete goes over all of it, and notes where the long values
/// inside end: looking members up afterwards jumps over them, so each byte is read once whatever is looked up.</summary>
sealed class JsonText
{
    const int SHORT_STRING_BYTES = 24, LONG_VALUE_BYTES = 64, NOTES = 1024;  // a power of two

    public byte[] Bytes;
    // The value that starts at noteStarts[slot] - 1 ends at noteEnds[slot]. Null for a text too small to need notes.
    readonly int[] noteStarts, noteEnds;
    int[] openStarts = new int[16];
    bool hasNotes;

    public JsonText(byte[] bytes, bool takesNotes)
    {
        Bytes = bytes;
        if (!takesNotes) return;
        noteStarts = new int[NOTES];
        noteEnds = new int[NOTES];
    }

    /// <summary>Whether FROM to END holds one complete value, so a line cut short by a crash is refused. The values read
    /// from this text before are no longer valid.</summary>
    public bool TryParse(int from, int end, out JsonValue value)
    {
        if (hasNotes) Array.Clear(noteStarts, 0, NOTES);
        hasNotes = false;
        from = SkipSpace(from, end);
        int valueEnd = SkipValue(from, end);
        value = valueEnd < 0 ? default(JsonValue) : new JsonValue(this, from, valueEnd);
        return valueEnd >= 0 && SkipSpace(valueEnd, end) == end;
    }

    int SkipSpace(int i, int end)
    {
        while (i < end && Bytes[i] <= ' ') i++;
        return i;
    }

    /// <summary>The index after the value at I, or -1 when it does not end before END.</summary>
    public int SkipValue(int i, int end)
    {
        if (i >= end) return -1;
        byte[] bytes = Bytes;
        byte first = bytes[i];
        if (first == '"' || first == '{' || first == '[')
        {
            int slot = i & (NOTES - 1);
            if (hasNotes && noteStarts[slot] == i + 1) return noteEnds[slot];
            return first == '"' ? SkipString(i, end) : SkipNested(i, end);
        }
        int from = i;
        while (i < end && (bytes[i] >= '0' && bytes[i] <= '9' || bytes[i] >= 'a' && bytes[i] <= 'z' || bytes[i] >= 'A' && bytes[i] <= 'Z'
                           || bytes[i] == '-' || bytes[i] == '+' || bytes[i] == '.')) i++;
        return i > from ? i : -1;
    }

    int SkipNested(int i, int end)
    {
        byte[] bytes = Bytes;
        int depth = 0;
        while (i < end)
        {
            byte current = bytes[i];
            if (current == '"')
            {
                i = SkipString(i, end);
                if (i < 0) return -1;
                continue;
            }
            if (current == '{' || current == '[')
            {
                if (depth == openStarts.Length) Array.Resize(ref openStarts, depth * 2);
                openStarts[depth++] = i;
            }
            i++;
            if (current != '}' && current != ']') continue;
            Note(openStarts[--depth], i);
            if (depth == 0) return i;
        }
        return -1;
    }

    public int SkipString(int i, int end)
    {
        byte[] bytes = Bytes;
        int from = i;
        // Most are short. The others go from quote to quote, which Array.IndexOf finds several bytes at a time.
        for (int shortEnd = Math.Min(end, i + SHORT_STRING_BYTES); ++i < shortEnd;)
        {
            if (bytes[i] == '"') return i + 1;
            if (bytes[i] == '\\') i++;
        }
        while (i < end && (i = Array.IndexOf(bytes, (byte)'"', i, end - i)) >= 0)
        {
            int slash = i;
            while (bytes[slash - 1] == '\\') slash--;
            i++;
            if ((i - slash) % 2 == 0) continue;  // an odd number of backslashes: the quote is part of the text
            Note(from, i);
            return i;
        }
        return -1;
    }

    /// <summary>Two values can share a slot: the last one stays, and the other is scanned again.</summary>
    void Note(int from, int end)
    {
        if (noteStarts == null || end - from < LONG_VALUE_BYTES) return;
        hasNotes = true;
        noteStarts[from & (NOTES - 1)] = from + 1;
        noteEnds[from & (NOTES - 1)] = end;
    }
}

/// <summary>A JSON value read in place: a span of the bytes it was found in. Looking a member up scans the object, and
/// nothing is copied until AsString, so a large record costs no more memory than the fields taken from it.
/// A missing member, or a member of a missing value, is a missing value: chains need no null check.</summary>
struct JsonValue
{
    readonly JsonText text;
    readonly int start, end;

    public JsonValue(JsonText text, int start, int end)
    {
        this.text = text;
        this.start = start;
        this.end = end;
    }

    /// <summary>The parsed text, or a missing value when it is not JSON.</summary>
    public static JsonValue Parse(byte[] bytes)
    {
        int start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        JsonValue value;
        return new JsonText(bytes, false).TryParse(start, bytes.Length, out value) ? value : default(JsonValue);
    }

    public byte[] Bytes { get { return text == null ? null : text.Bytes; } }
    public int Start { get { return start; } }
    public int Length { get { return end - start; } }
    public bool IsObject { get { return StartsWith('{'); } }
    public bool IsArray { get { return StartsWith('['); } }
    public bool IsString { get { return StartsWith('"'); } }
    public bool IsTrue { get { return StartsWith('t'); } }
    public bool IsNumber { get { return StartsWith('-') || (Length > 0 && text.Bytes[start] >= '0' && text.Bytes[start] <= '9'); } }
    /// <summary>A string of at least one character.</summary>
    public bool HasText { get { return IsString && Length > 2; } }

    bool StartsWith(char first)
    {
        return end > start && text.Bytes[start] == first;
    }

    public JsonValue this[string name]
    {
        get
        {
            if (!IsObject) return default(JsonValue);
            byte[] bytes = text.Bytes;
            int i = start + 1;
            while (true)
            {
                i = SkipSeparators(i);
                if (i >= end || bytes[i] != '"') return default(JsonValue);
                int nameStart = i + 1, nameEnd = text.SkipString(i, end) - 1;
                if (nameEnd < nameStart) return default(JsonValue);
                i = SkipSeparators(nameEnd + 1);
                int valueEnd = text.SkipValue(i, end);
                if (valueEnd < 0) return default(JsonValue);
                if (Matches(nameStart, nameEnd, name)) return new JsonValue(text, i, valueEnd);
                i = valueEnd;
            }
        }
    }

    public IEnumerable<JsonValue> Items()
    {
        if (!IsArray) yield break;
        int i = start + 1;
        while (true)
        {
            i = SkipSeparators(i);
            int valueEnd = i < end && text.Bytes[i] != ']' ? text.SkipValue(i, end) : -1;
            if (valueEnd < 0) yield break;
            yield return new JsonValue(text, i, valueEnd);
            i = valueEnd;
        }
    }

    /// <summary>Whether this is the string EXPECTED, which holds no character JSON escapes.</summary>
    public bool Is(string expected)
    {
        return IsString && Matches(start + 1, end - 1, expected);
    }

    public byte[] CopyBytes()
    {
        var copy = new byte[Length];
        if (copy.Length > 0) Buffer.BlockCopy(text.Bytes, start, copy, 0, copy.Length);
        return copy;
    }

    public bool HasSameBytes(byte[] other)
    {
        if (other == null || other.Length != Length) return false;
        for (int i = 0; i < other.Length; i++)
            if (text.Bytes[start + i] != other[i]) return false;
        return true;
    }

    /// <summary>The string, or null when this is not one.</summary>
    public string AsString()
    {
        if (!IsString) return null;
        byte[] bytes = text.Bytes;
        int first = start + 1, last = end - 1;
        int escape = Array.IndexOf(bytes, (byte)'\\', first, last - first);
        if (escape < 0) return Encoding.UTF8.GetString(bytes, first, last - first);
        var decoded = new char[last - first];  // never more characters than bytes
        int length = 0;
        while (escape >= 0)
        {
            length += Encoding.UTF8.GetChars(bytes, first, escape - first, decoded, length);
            char code = (char)bytes[escape + 1];
            first = escape + 2;
            if (code == 'u' && first + 4 <= last)
            {
                ushort unit;
                ushort.TryParse(Encoding.ASCII.GetString(bytes, first, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out unit);
                decoded[length++] = (char)unit;
                first += 4;
            }
            else
            {
                int known = "nrtbf".IndexOf(code);
                decoded[length++] = known < 0 ? code : "\n\r\t\b\f"[known];
            }
            first = Math.Min(first, last);  // a malformed escape can run into the closing quote
            escape = Array.IndexOf(bytes, (byte)'\\', first, last - first);
        }
        length += Encoding.UTF8.GetChars(bytes, first, last - first, decoded, length);
        return new string(decoded, 0, length);
    }

    public double AsNumber()
    {
        double number = 0;
        if (IsNumber) double.TryParse(Encoding.ASCII.GetString(text.Bytes, start, Length), NumberStyles.Float, CultureInfo.InvariantCulture, out number);
        return number;
    }

    public long AsInteger()
    {
        return (long)AsNumber();
    }

    bool Matches(int from, int to, string expected)
    {
        if (to - from != expected.Length) return false;
        byte[] bytes = text.Bytes;
        for (int i = 0; i < expected.Length; i++)
            if (bytes[from + i] != expected[i]) return false;
        return true;
    }

    int SkipSeparators(int i)
    {
        byte[] bytes = text.Bytes;
        while (i < end && (bytes[i] == ',' || bytes[i] == ':' || bytes[i] <= ' ')) i++;
        return i;
    }
}
