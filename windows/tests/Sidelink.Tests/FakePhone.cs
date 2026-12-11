using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Sidelink.Tests;

/// <summary>
/// Stands in for the iOS app: a SOCKS5 server that sends every connection to one web server, which
/// makes it obvious which link a request used.
/// </summary>
internal sealed class FakePhone : IDisposable
{
    private readonly int _target;
    private TcpListener? _listener;

    public FakePhone(int target)
    {
        _target = target;
        Open();
    }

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
        await ReadAsync(s, (await ReadAsync(s, 2))[1]);
        await s.WriteAsync(new byte[] { 5, 0 });
        var head = await ReadAsync(s, 4);
        var host = head[3] switch
        {
            1 => new IPAddress(await ReadAsync(s, 4)).ToString(),
            4 => new IPAddress(await ReadAsync(s, 16)).ToString(),
            _ => Encoding.ASCII.GetString(await ReadAsync(s, (await ReadAsync(s, 1))[0])),
        };
        await ReadAsync(s, 2);
        await s.WriteAsync(new byte[] { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0 });
        if (host == "status.sidelink.invalid")
        {
            _ = await s.ReadAsync(new byte[4096]);
            var json = $"{{\"version\":\"test\",\"cellular\":\"{Cellular}\"}}";
            await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {json.Length}\r\nConnection: close\r\n\r\n{json}"));
            return;
        }
        using var target = new TcpClient();
        await target.ConnectAsync(IPAddress.Loopback, _target);
        await Task.WhenAny(s.CopyToAsync(target.GetStream()), target.GetStream().CopyToAsync(s));
    }

    private static async Task<byte[]> ReadAsync(NetworkStream s, int count)
    {
        var data = new byte[count];
        await s.ReadExactlyAsync(data);
        return data;
    }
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

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public void Dispose() => _listener.Stop();
}
