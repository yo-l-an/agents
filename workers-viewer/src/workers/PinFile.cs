using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

/// <summary>The ids of the workers to keep, in a file its backend's own clean-up reads too.</summary>
sealed class PinFile
{
    readonly string path;
    IdSet pins = new IdSet();
    DateTime readAt;  // the write it holds

    public PinFile(string path)
    {
        this.path = path;
    }

    /// <summary>The same set as the last time, unless the file was written since.</summary>
    public IdSet Load()
    {
        long length;
        DateTime writtenAt;
        if (!Native.TryGetFileState(path, out length, out writtenAt) && pins.Count == 0 || writtenAt == readAt) return pins;
        var read = new IdSet();
        try
        {
            if (length > 0)
                foreach (JsonValue pin in JsonValue.Parse(File.ReadAllBytes(path)).Items()) read.Add(pin.AsString());
        }
        catch (IOException) { return pins; }  // busy: asked again the next time
        readAt = writtenAt;
        return pins = read;
    }

    public void Set(string id, bool isPinned)
    {
        List<string> sorted = Load().ToList();
        sorted.Remove(id);
        if (isPinned) sorted.Add(id);
        sorted.Sort(StringComparer.Ordinal);
        var json = new JsonBuffer().BeginArray();
        foreach (string pin in sorted) json.Text(pin);
        json.EndArray();
        // Written in one step, so a reader never sees half a file.
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, Encoding.UTF8.GetString(json.Bytes, 0, json.Length), new UTF8Encoding(false));
        if (File.Exists(path)) File.Replace(temporary, path, null);
        else File.Move(temporary, path);
    }
}
