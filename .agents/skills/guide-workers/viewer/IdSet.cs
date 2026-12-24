using System.Collections.Generic;

/// <summary>A set of ids. HashSet does the same, but it is the one thing here that needs System.Core: loading that library
/// takes 1.9 MB, a quarter of what the program uses.</summary>
sealed class IdSet
{
    readonly Dictionary<string, bool> ids = new Dictionary<string, bool>();

    public int Count { get { return ids.Count; } }

    /// <summary>Returns false when it is there already.</summary>
    public bool Add(string id)
    {
        if (ids.ContainsKey(id)) return false;
        ids.Add(id, true);
        return true;
    }

    public void Remove(string id) { ids.Remove(id); }
    public bool Contains(string id) { return ids.ContainsKey(id); }
    public List<string> ToList() { return new List<string>(ids.Keys); }

    public bool HasSameIds(IdSet other)
    {
        if (Count != other.Count) return false;
        foreach (string id in ids.Keys)
            if (!other.Contains(id)) return false;
        return true;
    }
}
