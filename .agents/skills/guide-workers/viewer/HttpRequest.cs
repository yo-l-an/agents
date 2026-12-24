using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

/// <summary>A browser connection whose one request is still arriving. Every response closes its connection.</summary>
sealed class HttpConnection
{
    const int MAX_REQUEST_BYTES = 16 * 1024;

    readonly byte[] received = new byte[MAX_REQUEST_BYTES];
    int length;

    public readonly TcpSocket Socket;

    public HttpConnection(TcpSocket socket)
    {
        Socket = socket;
    }

    /// <summary>Receives what has arrived. Returns false when the browser closed the connection or sent too much.</summary>
    public bool Receive()
    {
        if (length == received.Length) return false;
        int count = Socket.Receive(received, length);
        length += count;
        return count > 0;
    }

    /// <summary>The request once it is complete, else null.</summary>
    public HttpRequest TakeRequest()
    {
        string text = Encoding.ASCII.GetString(received, 0, length);
        int headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (headerEnd < 0) return null;
        var request = new HttpRequest(text.Substring(0, headerEnd));
        int bodyLength, bodyStart = headerEnd + 4;
        int.TryParse(request.Header("Content-Length") ?? "0", out bodyLength);
        if (bodyLength < 0 || length - bodyStart < bodyLength) return null;
        request.Body = new byte[bodyLength];
        Buffer.BlockCopy(received, bodyStart, request.Body, 0, bodyLength);
        return request;
    }
}

sealed class HttpRequest
{
    readonly Dictionary<string, string> headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, string> parameters = new Dictionary<string, string>();

    public readonly string Method = "", Path = "";
    public byte[] Body;

    public HttpRequest(string head)
    {
        string[] lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None), first = lines[0].Split(' ');
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon > 0) headers[lines[i].Substring(0, colon)] = lines[i].Substring(colon + 1).Trim();
        }
        if (first.Length < 2) return;
        Method = first[0];
        string[] target = first[1].Split(new[] { '?' }, 2);
        Path = target[0];
        if (target.Length == 1) return;
        foreach (string pair in target[1].Split('&'))
        {
            string[] parts = pair.Split(new[] { '=' }, 2);
            parameters[parts[0]] = parts.Length == 2 ? Unescape(parts[1]) : "";
        }
    }

    /// <summary>The text of an encodeURIComponent. Uri does the same, but loads System.dll, which takes 1.6 MB.</summary>
    static string Unescape(string escaped)
    {
        var bytes = new byte[escaped.Length];  // ASCII: the head of a request is read as such
        int length = 0;
        for (int i = 0; i < escaped.Length; i++)
        {
            byte code = 0;
            bool isEscape = escaped[i] == '%' && i + 2 < escaped.Length &&
                byte.TryParse(escaped.Substring(i + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out code);
            bytes[length++] = isEscape ? code : (byte)escaped[i];
            if (isEscape) i += 2;
        }
        return Encoding.UTF8.GetString(bytes, 0, length);
    }

    public string Header(string name)
    {
        string value;
        return headers.TryGetValue(name, out value) ? value : null;
    }

    public string Parameter(string name)
    {
        string value;
        return parameters.TryGetValue(name, out value) ? value : "";
    }
}
