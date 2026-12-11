using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Sidelink.Tests;

/// <summary>Stands in for Apple Mobile Device Service. Connections to the "phone" go to a local TCP port.</summary>
internal sealed class FakeUsbMux : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly List<NetworkStream> _watchers = [];
    private bool _attached = true;

    public FakeUsbMux()
    {
        _listener.Start(128);
        _ = AcceptAsync();
    }

    public IPEndPoint Endpoint => (IPEndPoint)_listener.LocalEndpoint;
    public int LastRawPort { get; private set; }

    public async Task SetAttachedAsync(bool attached)
    {
        _attached = attached;
        foreach (var w in _watchers.ToList())
        {
            await SendAsync(w, Dict(attached
                ? Attached(7, "USB")
                : "<key>MessageType</key><string>Detached</string><key>DeviceID</key><integer>7</integer>"));
        }
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(); }
            catch { return; }
            _ = Task.Run(async () => { try { await HandleAsync(client); } catch { client.Dispose(); } });
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        var stream = client.GetStream();
        var header = new byte[16];
        await stream.ReadExactlyAsync(header);
        var body = new byte[BinaryPrimitives.ReadInt32LittleEndian(header) - 16];
        await stream.ReadExactlyAsync(body);
        var xml = Encoding.UTF8.GetString(body);
        if (xml.Contains("<string>ListDevices</string>"))
        {
            // A Wi-Fi-synced phone is always listed first, and must be ignored.
            var usb = _attached ? $"<dict>{Attached(7, "USB")}</dict>" : "";
            await SendAsync(stream, Dict($"<key>DeviceList</key><array><dict>{Attached(3, "Network")}</dict>{usb}</array>"));
        }
        else if (xml.Contains("<string>Listen</string>"))
        {
            await SendAsync(stream, Result(0));
            await SendAsync(stream, Dict(Attached(3, "Network")));
            if (_attached) await SendAsync(stream, Dict(Attached(7, "USB")));
            _watchers.Add(stream);
        }
        else
        {
            LastRawPort = int.Parse(Regex.Match(xml, @"PortNumber</key>\s*<integer>(\d+)").Groups[1].Value);
            var port = BinaryPrimitives.ReverseEndianness((ushort)LastRawPort);
            using var target = new TcpClient();
            try { await target.ConnectAsync(IPAddress.Loopback, port); }
            catch (SocketException)
            {
                await SendAsync(stream, Result(3));
                client.Dispose();
                return;
            }
            await SendAsync(stream, Result(0));
            // Like real usbmux: either side closing ends the whole connection.
            await Task.WhenAny(stream.CopyToAsync(target.GetStream()), target.GetStream().CopyToAsync(stream));
            client.Client.Shutdown(SocketShutdown.Send);
            client.Dispose();
        }
    }

    private static string Attached(int id, string type) =>
        $"<key>MessageType</key><string>Attached</string><key>DeviceID</key><integer>{id}</integer><key>Properties</key><dict>" +
        $"<key>ConnectionType</key><string>{type}</string><key>DeviceID</key><integer>{id}</integer>" +
        $"<key>SerialNumber</key><string>UDID-{id}</string></dict>";

    private static string Result(int n) =>
        Dict($"<key>MessageType</key><string>Result</string><key>Number</key><integer>{n}</integer>");

    private static string Dict(string body) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
        "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n" +
        $"<plist version=\"1.0\"><dict>{body}</dict></plist>";

    private static async Task SendAsync(Stream stream, string xml)
    {
        var body = Encoding.UTF8.GetBytes(xml);
        var packet = new byte[16 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(packet, packet.Length);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(8), 8);
        body.CopyTo(packet, 16);
        await stream.WriteAsync(packet);
    }

    public void Dispose() => _listener.Stop();
}
