using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Sidelink.Tests;

/// <summary>
/// Stands in for the iOS app: SOCKS5, and Shadowsocks without encryption with UDP over TCP, on one
/// port. It sends every connection to one web server and every packet to one UDP server, which makes
/// it obvious which link a request used.
/// </summary>
internal sealed class FakePhone : IDisposable
{
    private const string UotMagic = "sp.v2.udp-over-tcp.arpa";
    private readonly int _target, _udpTarget;
    private TcpListener? _listener;

    public FakePhone(int target, int udpTarget)
    {
        (_target, _udpTarget) = (target, udpTarget);
        Open();
    }

    /// <summary>Reported on the status page. False acts like the app before version 0.2.</summary>
    public bool Udp { get; set; } = true;

    public int Port { get; private set; }
    public string Cellular { get; set; } = "5G";
    /// <summary>Accept connections but never answer, like an app paused by iOS.</summary>
    public bool Paused { get; set; }

    public void Open()
    {
        _listener = new TcpListener(IPAddress.Loopback, Port);
        _listener.Start(128);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptAsync(_listener);
    }

    public void Close() => _listener?.Stop();
    public void Dispose() => Close();

    private async Task AcceptAsync(TcpListener listener)
    {
        while (true)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(); }
            catch { return; }
            _ = Task.Run(async () => { using (client) try { await HandleAsync(client.GetStream()); } catch (Exception e) when (e is IOException or SocketException) { } });
        }
    }

    private async Task HandleAsync(NetworkStream s)
    {
        if (Paused) await Task.Delay(Timeout.Infinite);
        var first = (await ReadAsync(s, 1))[0];
        string host;
        if (first == 5)
        {
            await ReadAsync(s, (await ReadAsync(s, 1))[0]);
            await s.WriteAsync(new byte[] { 5, 0 });
            var head = await ReadAsync(s, 4);
            (host, _) = await ReadAddressAsync(s, head[3], socks: true);
            await s.WriteAsync(new byte[] { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0 });
        }
        else
        {
            // Shadowsocks: the address, then the data. No reply.
            if (!Udp) return;
            (host, _) = await ReadAddressAsync(s, first, socks: true);
            if (host == UotMagic)
            {
                await RelayUdpAsync(s);
                return;
            }
        }
        if (host == "greet.test")
        {
            // A server that speaks first, like mail servers do.
            await s.WriteAsync("hi from phone"u8.ToArray());
            await Task.Delay(Timeout.Infinite);
        }
        if (host == "status.sidelink.invalid")
        {
            _ = await s.ReadAsync(new byte[4096]);
            var json = $"{{\"version\":\"test\",\"cellular\":\"{Cellular}\",\"udp\":{(Udp ? "true" : "false")}}}";
            await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {json.Length}\r\nConnection: close\r\n\r\n{json}"));
            return;
        }
        using var target = new TcpClient();
        await target.ConnectAsync(IPAddress.Loopback, _target);
        await Task.WhenAny(s.CopyToAsync(target.GetStream()), target.GetStream().CopyToAsync(s));
    }

    /// <summary>UDP over TCP, version 2: a request, then packets that each carry their address.</summary>
    private async Task RelayUdpAsync(NetworkStream s)
    {
        var isConnect = (await ReadAsync(s, 1))[0] == 1;
        var (_, connectPort) = await ReadAddressAsync(s, (await ReadAsync(s, 1))[0], socks: true);
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var ports = new System.Collections.Concurrent.ConcurrentQueue<int>();
        var replies = Task.Run(async () =>
        {
            while (true)
            {
                var reply = await udp.ReceiveAsync();
                // Replies come from the address the client wrote to, as an IP address.
                var port = ports.TryPeek(out var p) ? p : connectPort;
                byte[] head = isConnect ? [] : [0x00, 127, 0, 0, 1, (byte)(port >> 8), (byte)port];
                await s.WriteAsync((byte[])[.. head, (byte)(reply.Buffer.Length >> 8), (byte)reply.Buffer.Length, .. reply.Buffer]);
            }
        });
        while (true)
        {
            var port = connectPort;
            if (!isConnect) (_, port) = await ReadAddressAsync(s, (await ReadAsync(s, 1))[0], socks: false);
            ports.Clear();
            ports.Enqueue(port);
            var length = await ReadAsync(s, 2);
            var data = await ReadAsync(s, length[0] << 8 | length[1]);
            await udp.SendAsync(data, new IPEndPoint(IPAddress.Loopback, _udpTarget));
        }
    }

    /// <summary>SOCKS address types are 1, 3 and 4; UDP over TCP packets use 0, 2 and 1 for the same.</summary>
    private static async Task<(string Host, int Port)> ReadAddressAsync(NetworkStream s, byte type, bool socks)
    {
        var host = (socks ? type : type switch { 0 => (byte)1, 1 => (byte)4, _ => (byte)3 }) switch
        {
            1 => new IPAddress(await ReadAsync(s, 4)).ToString(),
            4 => new IPAddress(await ReadAsync(s, 16)).ToString(),
            _ => Encoding.ASCII.GetString(await ReadAsync(s, (await ReadAsync(s, 1))[0])),
        };
        var port = await ReadAsync(s, 2);
        return (host, port[0] << 8 | port[1]);
    }

    private static async Task<byte[]> ReadAsync(NetworkStream s, int count)
    {
        var data = new byte[count];
        await s.ReadExactlyAsync(data);
        return data;
    }
}

/// <summary>Answers every UDP packet with its name.</summary>
internal sealed class NamedUdpServer : IDisposable
{
    private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));

    public NamedUdpServer(string name) => _ = Task.Run(async () =>
    {
        while (true)
        {
            try
            {
                var packet = await _udp.ReceiveAsync();
                await _udp.SendAsync(Encoding.ASCII.GetBytes(name), packet.RemoteEndPoint);
            }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { }
        }
    });

    public int Port => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
    public void Dispose() => _udp.Dispose();
}

/// <summary>Answers every request with its name, and health checks with 204.</summary>
internal sealed class NamedWebServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

    public NamedWebServer(string name)
    {
        _listener.Start(128);
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(); }
                catch { return; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        try
                        {
                            var s = client.GetStream();
                            var buffer = new byte[4096];
                            var n = await s.ReadAsync(buffer);
                            var health = Encoding.ASCII.GetString(buffer, 0, n).Contains("/health");
                            if (!health) Interlocked.Increment(ref _requests);
                            await s.WriteAsync(Encoding.ASCII.GetBytes(health
                                ? "HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"
                                : $"HTTP/1.1 200 OK\r\nContent-Length: {name.Length}\r\nConnection: close\r\n\r\n{name}"));
                        }
                        catch (Exception e) when (e is IOException or SocketException) { }
                    }
                });
            }
        });
    }

    private int _requests;

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    /// <summary>How many requests arrived, apart from health checks.</summary>
    public int Requests => Volatile.Read(ref _requests);
    public void Dispose() => _listener.Stop();
}
