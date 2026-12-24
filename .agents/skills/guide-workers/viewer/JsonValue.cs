using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

/// <summary>A JSON value read in place: a span of the bytes it was found in. Looking a member up scans the object, and
/// nothing is copied until AsString, so a large record costs no more memory than the fields taken from it.
/// A missing member, or a member of a missing value, is a missing value: chains need no null check.</summary>
struct JsonValue
{
    readonly byte[] bytes;
    readonly int start, end;

    JsonValue(byte[] bytes, int start, int end)
    {
        this.bytes = bytes;
        this.start = start;
        this.end = end;
    }

    /// <summary>Whether the span holds one complete value, so a line cut short by a crash is refused.</summary>
    public static bool TryParse(byte[] bytes, int start, int end, out JsonValue value)
    {
        start = SkipSpace(bytes, start, end);
        int valueEnd = SkipValue(bytes, start, end);
        value = valueEnd < 0 ? default(JsonValue) : new JsonValue(bytes, start, valueEnd);
        return valueEnd >= 0 && SkipSpace(bytes, valueEnd, end) == end;
    }

    /// <summary>The parsed text, or a missing value when it is not JSON.</summary>
    public static JsonValue Parse(byte[] bytes)
    {
        int start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        JsonValue value;
        return TryParse(bytes, start, bytes.Length, out value) ? value : default(JsonValue);
    }

    public byte[] Bytes { get { return bytes; } }
    public int Start { get { return start; } }
    public int Length { get { return end - start; } }
    public bool IsObject { get { return StartsWith('{'); } }
    public bool IsArray { get { return StartsWith('['); } }
    public bool IsString { get { return StartsWith('"'); } }
    public bool IsTrue { get { return StartsWith('t'); } }
    public bool IsNumber { get { return StartsWith('-') || (Length > 0 && bytes[start] >= '0' && bytes[start] <= '9'); } }
    /// <summary>A string of at least one character.</summary>
    public bool HasText { get { return IsString && Length > 2; } }

    bool StartsWith(char first)
    {
        return Length > 0 && bytes[start] == first;
    }

    public JsonValue this[string name]
    {
        get
        {
            if (!IsObject) return default(JsonValue);
            int i = start + 1;
            while (true)
            {
                i = SkipSeparators(i);
                if (i >= end || bytes[i] != '"') return default(JsonValue);
                int nameStart = i + 1, nameEnd = SkipString(bytes, i, end) - 1;
                if (nameEnd < nameStart) return default(JsonValue);
                i = SkipSeparators(nameEnd + 1);
                int valueEnd = SkipValue(bytes, i, end);
                if (valueEnd < 0) return default(JsonValue);
                if (Matches(nameStart, nameEnd, name)) return new JsonValue(bytes, i, valueEnd);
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
            int valueEnd = i < end && bytes[i] != ']' ? SkipValue(bytes, i, end) : -1;
            if (valueEnd < 0) yield break;
            yield return new JsonValue(bytes, i, valueEnd);
            i = valueEnd;
        }
    }

    /// <summary>Whether this is the string TEXT, which holds no character JSON escapes.</summary>
    public bool Is(string text)
    {
        return IsString && Matches(start + 1, end - 1, text);
    }

    public byte[] CopyBytes()
    {
        var copy = new byte[Length];
        Buffer.BlockCopy(bytes ?? copy, start, copy, 0, Length);
        return copy;
    }

    public bool HasSameBytes(byte[] other)
    {
        if (other == null || other.Length != Length) return false;
        for (int i = 0; i < other.Length; i++)
            if (bytes[start + i] != other[i]) return false;
        return true;
    }

    /// <summary>The string, or null when this is not one.</summary>
    public string AsString()
    {
        if (!IsString) return null;
        int first = start + 1, last = end - 1;
        int escape = Array.IndexOf(bytes, (byte)'\\', first, last - first);
        if (escape < 0) return Encoding.UTF8.GetString(bytes, first, last - first);
        var text = new StringBuilder(last - first);
        while (escape >= 0)
        {
            text.Append(Encoding.UTF8.GetString(bytes, first, escape - first));
            char code = (char)bytes[escape + 1];
            first = escape + 2;
            if (code == 'u' && first + 4 <= last)
            {
                ushort unit;
                ushort.TryParse(Encoding.ASCII.GetString(bytes, first, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out unit);
                text.Append((char)unit);
                first += 4;
            }
            else
            {
                int known = "nrtbf".IndexOf(code);
                text.Append(known < 0 ? code : "\n\r\t\b\f"[known]);
            }
            first = Math.Min(first, last);  // a malformed escape can run into the closing quote
            escape = Array.IndexOf(bytes, (byte)'\\', first, last - first);
        }
        return text.Append(Encoding.UTF8.GetString(bytes, first, last - first)).ToString();
    }

    public double AsNumber()
    {
        double number = 0;
        if (IsNumber) double.TryParse(Encoding.ASCII.GetString(bytes, start, Length), NumberStyles.Float, CultureInfo.InvariantCulture, out number);
        return number;
    }

    public long AsInteger()
    {
        return (long)AsNumber();
    }

    bool Matches(int from, int to, string text)
    {
        if (to - from != text.Length) return false;
        for (int i = 0; i < text.Length; i++)
            if (bytes[from + i] != text[i]) return false;
        return true;
    }

    int SkipSeparators(int i)
    {
        while (i < end && (bytes[i] == ',' || bytes[i] == ':' || bytes[i] <= ' ')) i++;
        return i;
    }

    static int SkipSpace(byte[] bytes, int i, int end)
    {
        while (i < end && bytes[i] <= ' ') i++;
        return i;
    }

    /// <summary>The index after the value at I, or -1 when it does not end before END.</summary>
    static int SkipValue(byte[] bytes, int i, int end)
    {
        if (i >= end) return -1;
        byte first = bytes[i];
        if (first == '"') return SkipString(bytes, i, end);
        if (first == '{' || first == '[')
        {
            int depth = 0;
            while (i < end)
            {
                byte current = bytes[i];
                if (current == '"')
                {
                    i = SkipString(bytes, i, end);
                    if (i < 0) return -1;
                    continue;
                }
                i++;
                if (current == '{' || current == '[') depth++;
                else if ((current == '}' || current == ']') && --depth == 0) return i;
            }
            return -1;
        }
        int from = i;
        while (i < end && (bytes[i] >= '0' && bytes[i] <= '9' || bytes[i] >= 'a' && bytes[i] <= 'z' || bytes[i] >= 'A' && bytes[i] <= 'Z'
                           || bytes[i] == '-' || bytes[i] == '+' || bytes[i] == '.')) i++;
        return i > from ? i : -1;
    }

    static int SkipString(byte[] bytes, int i, int end)
    {
        for (i++; i < end; i++)
        {
            if (bytes[i] == '"') return i + 1;
            if (bytes[i] == '\\') i++;
        }
        return -1;
    }
}
