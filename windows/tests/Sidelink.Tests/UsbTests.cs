using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Sidelink.Core;

namespace Sidelink.Tests;

public sealed class UsbTests : IDisposable
{
    private readonly FakeUsbMux _fake = new();
    private readonly UsbMux _mux;

    public UsbTests() => _mux = new UsbMux(_fake.Endpoint);
    public void Dispose() => _fake.Dispose();

    [Fact]
    public async Task Lists_only_cabled_phones() =>
        Assert.Equal([new UsbDevice(7, "UDID-7")], await _mux.ListDevicesAsync());

    [Fact]
    public async Task Reports_missing_service()
    {
        var mux = new UsbMux(new IPEndPoint(IPAddress.Loopback, FreePort()));
        var e = await Assert.ThrowsAsync<UsbMuxException>(() => mux.ListDevicesAsync());
        Assert.Equal(UsbMuxError.ServiceUnavailable, e.Error);
    }

    [Fact]
    public async Task Reports_closed_app_and_swaps_port_bytes()
    {
        var port = FreePort();
        var e = await Assert.ThrowsAsync<UsbMuxException>(() => _mux.ConnectAsync(7, port));
        Assert.Equal(UsbMuxError.PortRefused, e.Error);
        Assert.Equal(((port & 0xff) << 8) | (port >> 8), _fake.LastRawPort);
    }

    [Fact]
    public async Task Forwards_many_large_transfers_intact()
    {
        using var server = Serve(async s =>
        {
            var request = new byte[4];
            await s.ReadExactlyAsync(request);
            await s.WriteAsync(Payload(request[0]));
        });
        await using var f = await StartAsync(Port(server));
        await Task.WhenAll(Enumerable.Range(0, 40).Select(async i =>
        {
            using var c = new TcpClient();
            await c.ConnectAsync(IPAddress.Loopback, f.Port);
            await c.GetStream().WriteAsync(new byte[] { (byte)i, 0, 0, 0 });
            using var ms = new MemoryStream();
            await c.GetStream().CopyToAsync(ms).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(SHA256.HashData(Payload((byte)i)), SHA256.HashData(ms.ToArray()));
        }));
        Assert.Equal(160, f.Forwarder.BytesUp);
        Assert.Equal(40L * 2_000_000, f.Forwarder.BytesDown);
        await WaitAsync(() => f.Forwarder.ActiveConnections == 0);
    }

    [Fact]
    public async Task Client_half_close_still_gets_its_reply()
    {
        using var server = Serve(async s =>
        {
            await s.ReadExactlyAsync(new byte[4]);
            await Task.Delay(300);
            await s.WriteAsync(new byte[] { 42 });
        });
        await using var f = await StartAsync(Port(server));
        using var c = new TcpClient();
        await c.ConnectAsync(IPAddress.Loopback, f.Port);
        var stream = c.GetStream();
        await stream.WriteAsync(new byte[4]);
        c.Client.Shutdown(SocketShutdown.Send);
        var reply = new byte[1];
        await stream.ReadExactlyAsync(reply).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(42, reply[0]);
    }

    [Fact]
    public async Task Abandoned_connections_are_cleaned_up()
    {
        using var server = Serve(_ => Task.Delay(Timeout.Infinite));
        await using var f = await StartAsync(Port(server), TimeSpan.FromMilliseconds(200));
        using (var c = new TcpClient())
        {
            await c.ConnectAsync(IPAddress.Loopback, f.Port);
            await WaitAsync(() => f.Forwarder.ActiveConnections == 1);
        }
        await WaitAsync(() => f.Forwarder.ActiveConnections == 0);
    }

    [Fact]
    public async Task Unplugging_closes_the_port_and_replugging_reopens_it()
    {
        using var server = Serve(_ => Task.Delay(Timeout.Infinite));
        await using var f = await StartAsync(Port(server));
        using var open = new TcpClient();
        await open.ConnectAsync(IPAddress.Loopback, f.Port);
        await WaitAsync(() => f.Forwarder.ActiveConnections == 1);

        await _fake.SetAttachedAsync(false);
        await WaitAsync(() => f.Forwarder.Device is null && f.Forwarder.ActiveConnections == 0);
        using (var c = new TcpClient())
            await Assert.ThrowsAnyAsync<SocketException>(() => c.ConnectAsync(IPAddress.Loopback, f.Port));

        await _fake.SetAttachedAsync(true);
        await WaitAsync(() => f.Forwarder.Device is not null);
        using var again = new TcpClient();
        await again.ConnectAsync(IPAddress.Loopback, f.Port);
    }

    private sealed record Running(UsbForwarder Forwarder, int Port) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Forwarder.DisposeAsync();
    }

    private async Task<Running> StartAsync(int devicePort, TimeSpan? grace = null)
    {
        var port = FreePort();
        var f = new UsbForwarder(_mux, port, devicePort, grace);
        f.Start();
        await WaitAsync(() => f.Device is not null);
        return new Running(f, port);
    }

    private static TcpListener Serve(Func<NetworkStream, Task> handler)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(128);
        _ = Task.Run(async () =>
        {
            while (true)
            {
                var c = await listener.AcceptTcpClientAsync();
                _ = Task.Run(async () => { using (c) await handler(c.GetStream()); });
            }
        });
        return listener;
    }

    private static byte[] Payload(byte seed)
    {
        var data = new byte[2_000_000];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static int Port(TcpListener l) => ((IPEndPoint)l.LocalEndpoint).Port;

    private static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return Port(l);
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500; i++)
        {
            if (condition()) return;
            await Task.Delay(10);
        }
        Assert.Fail("Timed out waiting for the expected state");
    }
}
