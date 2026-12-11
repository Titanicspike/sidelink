using System.Net;
using System.Net.Sockets;

namespace Sidelink.Tests;

/// <summary>Says every name is at 127.0.0.1. mihomo's own "hosts" option will not do: it hides the name from per-site balancing.</summary>
internal sealed class FakeDns : IDisposable
{
    private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));

    public FakeDns() => _ = RunAsync();

    public string Address => _udp.Client.LocalEndPoint!.ToString()!;

    private async Task RunAsync()
    {
        while (true)
        {
            try
            {
                var query = await _udp.ReceiveAsync();
                var q = query.Buffer;
                var end = 12;
                while (q[end] != 0) end += q[end] + 1;
                end += 5; // Root label, type and class.
                var isA = q[end - 3] == 1;
                byte[] reply =
                [
                    q[0], q[1], 0x81, 0x80, 0, 1, 0, (byte)(isA ? 1 : 0), 0, 0, 0, 0, .. q[12..end],
                    .. isA ? new byte[] { 0xC0, 12, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 127, 0, 0, 1 } : [],
                ];
                await _udp.SendAsync(reply, query.RemoteEndPoint);
            }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { }
        }
    }

    public void Dispose() => _udp.Dispose();
}
