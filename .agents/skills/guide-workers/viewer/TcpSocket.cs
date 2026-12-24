using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

/// <summary>The other side closed the connection, or stopped reading it.</summary>
sealed class ConnectionLostException : Exception { }

/// <summary>A TCP socket of this machine's own address, on the Windows API directly: System.Net loads the configuration
/// and XML libraries with it, which take more memory than the rest of the program.</summary>
sealed class TcpSocket
{
    const string LIBRARY = "ws2_32.dll";
    const int AF_INET = 2, AF_INET6 = 23, SOCK_STREAM = 1, IPPROTO_TCP = 6;
    const int SOL_SOCKET = 0xFFFF, SO_EXCLUSIVEADDRUSE = -5, SO_SNDTIMEO = 0x1005, TCP_NODELAY = 1;
    const int SOCKET_ERROR = -1, SD_SEND = 1, BACKLOG = 16;
    const uint HANDLE_FLAG_INHERIT = 1;
    const int FAILED_WAIT_MS = 100;
    const short POLLRDNORM = 0x100;
    static readonly IntPtr INVALID_SOCKET = new IntPtr(-1);

    readonly IntPtr handle;

    /// <summary>Whether the last Wait found something to accept or receive, a closed connection included.</summary>
    public bool IsReady { get; private set; }

    static TcpSocket()
    {
        WSAStartup(0x0202, new byte[512]);
    }

    TcpSocket(IntPtr handle)
    {
        this.handle = handle;
        SetHandleInformation(handle, HANDLE_FLAG_INHERIT, 0);  // programs started from here must not hold the port
    }

    /// <summary>Listens on 127.0.0.1, or ::1. Returns null when another program has the port.</summary>
    public static TcpSocket Listen(int port, bool isIPv6)
    {
        IntPtr handle = socket(isIPv6 ? AF_INET6 : AF_INET, SOCK_STREAM, IPPROTO_TCP);
        if (handle == INVALID_SOCKET) return null;
        var listener = new TcpSocket(handle);
        listener.SetOption(SOL_SOCKET, SO_EXCLUSIVEADDRUSE, 1);
        byte[] address = new byte[isIPv6 ? 28 : 16];
        address[0] = (byte)(isIPv6 ? AF_INET6 : AF_INET);
        address[2] = (byte)(port >> 8);
        address[3] = (byte)port;
        if (isIPv6) address[23] = 1;
        else address[4] = 127;
        if (!isIPv6) address[7] = 1;
        if (bind(handle, address, address.Length) == 0 && listen(handle, BACKLOG) == 0) return listener;
        listener.Close();
        return null;
    }

    /// <summary>The waiting connection, or null when the browser gave up first.</summary>
    public TcpSocket Accept(int sendTimeoutMs)
    {
        IntPtr accepted = accept(handle, IntPtr.Zero, IntPtr.Zero);
        if (accepted == INVALID_SOCKET) return null;
        var connection = new TcpSocket(accepted);
        connection.SetOption(IPPROTO_TCP, TCP_NODELAY, 1);
        connection.SetOption(SOL_SOCKET, SO_SNDTIMEO, sendTimeoutMs);
        return connection;
    }

    /// <summary>Sleeps until a socket is ready or TIMEOUTMS is over (-1: never), then marks the ready ones.</summary>
    public static void Wait(List<TcpSocket> sockets, int timeoutMs)
    {
        var entries = new PollEntry[sockets.Count];
        for (int i = 0; i < entries.Length; i++) entries[i] = new PollEntry { Handle = sockets[i].handle, Events = POLLRDNORM };
        if (WSAPoll(entries, (uint)entries.Length, timeoutMs) == SOCKET_ERROR) Thread.Sleep(FAILED_WAIT_MS);  // never a busy loop
        for (int i = 0; i < entries.Length; i++) sockets[i].IsReady = entries[i].ReturnedEvents != 0;
    }

    /// <summary>Receives into BUFFER from OFFSET. Returns the count, or 0 when the connection is closed.</summary>
    public int Receive(byte[] buffer, int offset)
    {
        GCHandle pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try { return Math.Max(0, recv(handle, pin.AddrOfPinnedObject() + offset, buffer.Length - offset, 0)); }
        finally { pin.Free(); }
    }

    public void Send(byte[] buffer, int length)
    {
        GCHandle pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            for (int sent = 0; sent < length;)
            {
                int count = send(handle, pin.AddrOfPinnedObject() + sent, length - sent, 0);
                if (count == SOCKET_ERROR) throw new ConnectionLostException();
                sent += count;
            }
        }
        finally { pin.Free(); }
    }

    public void Close()
    {
        shutdown(handle, SD_SEND);
        closesocket(handle);
    }

    void SetOption(int level, int name, int value)
    {
        setsockopt(handle, level, name, ref value, sizeof(int));
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PollEntry
    {
        public IntPtr Handle;
        public short Events, ReturnedEvents;
    }

    [DllImport(LIBRARY)] static extern int WSAStartup(ushort version, byte[] data);
    [DllImport(LIBRARY)] static extern IntPtr socket(int family, int type, int protocol);
    [DllImport(LIBRARY)] static extern int bind(IntPtr socket, byte[] address, int length);
    [DllImport(LIBRARY)] static extern int listen(IntPtr socket, int backlog);
    [DllImport(LIBRARY)] static extern IntPtr accept(IntPtr socket, IntPtr address, IntPtr length);
    [DllImport(LIBRARY)] static extern int recv(IntPtr socket, IntPtr buffer, int length, int flags);
    [DllImport(LIBRARY)] static extern int send(IntPtr socket, IntPtr buffer, int length, int flags);
    [DllImport(LIBRARY)] static extern int setsockopt(IntPtr socket, int level, int name, ref int value, int length);
    [DllImport(LIBRARY)] static extern int shutdown(IntPtr socket, int how);
    [DllImport(LIBRARY)] static extern int closesocket(IntPtr socket);
    [DllImport(LIBRARY)] static extern int WSAPoll([In, Out] PollEntry[] entries, uint count, int timeoutMs);
    [DllImport("kernel32.dll")] static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);
}
