using System;
using System.Globalization;

static class UnixTime
{
    static readonly DateTime EPOCH = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static double From(DateTime utc)
    {
        return (utc - EPOCH).TotalSeconds;
    }

    /// <summary>An ISO 8601 time as unix time, or 0 when it is not one.</summary>
    public static double Parse(string text)
    {
        DateTime utc;
        return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out utc) ? From(utc) : 0;
    }
}
