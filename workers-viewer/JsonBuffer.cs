using System;
using System.Globalization;
using System.Text;

/// <summary>Writes JSON as UTF-8 into one reused buffer, commas included. A JsonValue is copied as it is, without
/// decoding it.</summary>
sealed class JsonBuffer
{
    const string HEX_DIGITS = "0123456789abcdef";

    const int INITIAL_BYTES = 4 * 1024;

    public byte[] Bytes = new byte[INITIAL_BYTES];
    public int Length;

    /// <summary>Empties it, and gives back what it grew to.</summary>
    public void Release()
    {
        Length = 0;
        Bytes = new byte[INITIAL_BYTES];
    }

    public JsonBuffer BeginObject() { return Open('{'); }
    public JsonBuffer EndObject() { return Raw((byte)'}'); }
    public JsonBuffer BeginArray() { return Open('['); }
    public JsonBuffer EndArray() { return Raw((byte)']'); }

    public JsonBuffer Name(string name)
    {
        Text(name);
        return Raw((byte)':');
    }

    public JsonBuffer Text(string text)
    {
        if (text == null) return Literal("null");
        Separate();
        Raw((byte)'"');
        int plainStart = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c >= ' ' && c != '"' && c != '\\') continue;
            Append(text, plainStart, i - plainStart);
            plainStart = i + 1;
            Raw((byte)'\\');
            if (c >= ' ') Raw((byte)c);
            else Ascii("u00").Raw((byte)HEX_DIGITS[c >> 4]).Raw((byte)HEX_DIGITS[c & 15]);
        }
        Append(text, plainStart, text.Length - plainStart);
        return Raw((byte)'"');
    }

    public JsonBuffer Number(double number)
    {
        return Literal(number.ToString("R", CultureInfo.InvariantCulture));
    }

    public JsonBuffer Boolean(bool value)
    {
        return Literal(value ? "true" : "false");
    }

    public JsonBuffer Value(JsonValue value)
    {
        if (value.Length == 0) return Literal("null");
        Separate();
        Reserve(value.Length);
        Buffer.BlockCopy(value.Bytes, value.Start, Bytes, Length, value.Length);
        Length += value.Length;
        return this;
    }

    /// <summary>The one JSON value another buffer holds.</summary>
    public JsonBuffer Value(JsonBuffer other)
    {
        Separate();
        Reserve(other.Length);
        Buffer.BlockCopy(other.Bytes, 0, Bytes, Length, other.Length);
        Length += other.Length;
        return this;
    }

    /// <summary>Plain ASCII as it is, outside the JSON: the framing around it.</summary>
    public JsonBuffer Ascii(string text)
    {
        Append(text, 0, text.Length);
        return this;
    }

    public bool HasSameBytes(JsonBuffer other)
    {
        if (Length != other.Length) return false;
        for (int i = 0; i < Length; i++)
            if (Bytes[i] != other.Bytes[i]) return false;
        return true;
    }

    JsonBuffer Open(char bracket)
    {
        Separate();
        return Raw((byte)bracket);
    }

    JsonBuffer Literal(string text)
    {
        Separate();
        return Ascii(text);
    }

    /// <summary>A comma, unless the value is the first of its object, its array or the buffer, or follows its name.</summary>
    void Separate()
    {
        if (Length > 0 && "{[:, \n".IndexOf((char)Bytes[Length - 1]) < 0) Raw((byte)',');
    }

    void Append(string text, int from, int count)
    {
        Reserve(count * 3);
        Length += Encoding.UTF8.GetBytes(text, from, count, Bytes, Length);
    }

    JsonBuffer Raw(byte value)
    {
        Reserve(1);
        Bytes[Length++] = value;
        return this;
    }

    void Reserve(int count)
    {
        if (Length + count > Bytes.Length) Array.Resize(ref Bytes, Math.Max(Bytes.Length * 2, Length + count));
    }
}
