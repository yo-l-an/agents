using System;
using System.IO;

/// <summary>Handles one line, found at OFFSET in the file. Returns false to stop after it.</summary>
delegate bool LineHandler(JsonValue line, long offset);

/// <summary>Reads a file of one JSON value per line that another program appends to: each call reads only what was
/// written since the last one. Used from the server thread only: every reader shares one buffer.</summary>
sealed class JsonlReader
{
    const int INITIAL_BUFFER_BYTES = 64 * 1024;
    static byte[] buffer;

    readonly string path;
    long lengthRead = -1;

    public long Offset { get; private set; }
    /// <summary>Whether the last read met a busy or vanished file: there may be more in it.</summary>
    public bool HasFailed { get; private set; }

    public JsonlReader(string path, long offset = 0)
    {
        this.path = path;
        Offset = offset;
    }

    /// <summary>The shared buffer grows to the longest line met: dropped when nothing reads any more.</summary>
    public static void ReleaseBuffer()
    {
        buffer = null;
    }

    /// <summary>Whether the file is now shorter than what was read of it: another file took its place.</summary>
    public bool IsRewritten()
    {
        return FileLength() < Offset;
    }

    /// <summary>Passes each new complete line to HANDLE. Returns false when HANDLE stopped before the end; the next call
    /// goes on from there. A line still being written waits for the next call, and one that is not JSON is skipped.</summary>
    public bool ReadLines(LineHandler handle)
    {
        HasFailed = false;
        long length = FileLength();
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
        if (buffer == null) buffer = new byte[INITIAL_BUFFER_BYTES];
        int filled = 0;
        while (true)
        {
            if (filled == buffer.Length) Array.Resize(ref buffer, buffer.Length * 2);
            int count = file.Read(buffer, filled, buffer.Length - filled);
            if (count == 0) return true;
            int searchFrom = filled, lineStart = 0, lineEnd;
            filled += count;
            while ((lineEnd = Array.IndexOf(buffer, (byte)'\n', searchFrom, filled - searchFrom)) >= 0)
            {
                JsonValue line;
                bool canContinue = !JsonValue.TryParse(buffer, lineStart, lineEnd, out line) || handle(line, Offset);
                Offset += lineEnd + 1 - lineStart;
                searchFrom = lineStart = lineEnd + 1;
                if (!canContinue) return false;
            }
            filled -= lineStart;
            Buffer.BlockCopy(buffer, lineStart, buffer, 0, filled);
        }
    }

    /// <summary>The length by the file itself: the folder's own record of it lags while a writer holds the file open.</summary>
    long FileLength()
    {
        var file = new FileInfo(path);
        return file.Exists ? file.Length : 0;
    }
}
