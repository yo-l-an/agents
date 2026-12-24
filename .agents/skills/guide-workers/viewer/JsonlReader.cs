using System;
using System.IO;

/// <summary>Handles one line, found at OFFSET in the file. Returns false to stop after it.</summary>
delegate bool LineHandler(JsonValue line, long offset);

/// <summary>Reads a file of one JSON value per line that another program appends to: each call reads only what was
/// written since the last one. Used from the server thread only: every reader shares one buffer.</summary>
sealed class JsonlReader
{
    const int READ_BYTES = 64 * 1024;  // at a time, whatever the buffer has grown to: many readers want the first lines only
    const int MAX_KEPT_BYTES = 512 * 1024;  // one line with an image in it can take megabytes
    static JsonText text;

    readonly string path;
    readonly Action onRewritten;
    long lengthRead = -1;

    public long Offset { get; private set; }
    /// <summary>Whether the last read met a busy or vanished file: there may be more in it.</summary>
    public bool HasFailed { get; private set; }

    /// <summary>When the file was last written, as of the last read.</summary>
    public DateTime WrittenAt { get; private set; }

    /// <summary>ONREWRITTEN: called when the file is shorter than what was read of it, before it is read from its start
    /// again. Another file took its place.</summary>
    public JsonlReader(string path, long offset = 0, Action onRewritten = null)
    {
        this.path = path;
        Offset = offset;
        this.onRewritten = onRewritten;
    }

    /// <summary>The shared buffer grows to the longest line met: dropped when nothing reads any more.</summary>
    public static void ReleaseBuffer()
    {
        text = null;
    }

    /// <summary>Drops the buffer only when it has grown large. For when the records are read up to their end: dropped between
    /// two files, it would grow again for each.</summary>
    public static void TrimBuffer()
    {
        if (text != null && text.Bytes.Length > MAX_KEPT_BYTES) text = null;
    }

    /// <summary>Passes each new complete line to HANDLE. Returns false when HANDLE stopped before the end; the next call
    /// goes on from there. A line still being written waits for the next call, and one that is not JSON is skipped.</summary>
    public bool ReadLines(LineHandler handle)
    {
        HasFailed = false;
        long length;
        DateTime writtenAt;
        Native.TryGetFileState(path, out length, out writtenAt);
        WrittenAt = writtenAt;
        if (length < Offset && onRewritten != null)
        {
            Offset = 0;
            onRewritten();
        }
        if (length <= Offset || length == lengthRead) return true;
        try
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan))
            {
                file.Position = Offset;
                if (!ReadLines(file, handle)) return false;
            }
            lengthRead = length;
        }
        catch (IOException) { HasFailed = true; }
        catch (UnauthorizedAccessException) { HasFailed = true; }
        return true;
    }

    bool ReadLines(FileStream file, LineHandler handle)
    {
        if (text == null) text = new JsonText(new byte[2 * READ_BYTES], true);
        int filled = 0;
        while (true)
        {
            if (text.Bytes.Length - filled < READ_BYTES) Array.Resize(ref text.Bytes, text.Bytes.Length * 2);
            byte[] buffer = text.Bytes;
            int count = file.Read(buffer, filled, READ_BYTES);
            if (count == 0) return true;
            int searchFrom = filled, lineStart = 0, lineEnd;
            filled += count;
            while ((lineEnd = Array.IndexOf(buffer, (byte)'\n', searchFrom, filled - searchFrom)) >= 0)
            {
                JsonValue line;
                bool canContinue = !text.TryParse(lineStart, lineEnd, out line) || handle(line, Offset);
                Offset += lineEnd + 1 - lineStart;
                searchFrom = lineStart = lineEnd + 1;
                if (!canContinue) return false;
            }
            filled -= lineStart;
            if (lineStart > 0) Buffer.BlockCopy(buffer, lineStart, buffer, 0, filled);
        }
    }
}
