using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Sidelink.Core;

public sealed record UsbDevice(int DeviceId, string Udid);

public enum UsbMuxError
{
    ServiceUnavailable,
    DeviceGone,
    /// <summary>The phone is there, but nothing is listening on the port: the app is closed or suspended.</summary>
    PortRefused,
    Protocol,
}

public sealed class UsbMuxException(UsbMuxError error, string message, Exception? inner = null)
    : IOException(message, inner)
{
    public UsbMuxError Error { get; } = error;
}

/// <summary>
/// Client for the usbmux protocol spoken by Apple Mobile Device Service on 127.0.0.1:27015.
/// Each message is a 16-byte little-endian header (length, version, type, tag) plus an XML plist.
/// After a successful Connect, the same socket becomes a raw byte stream to the phone's port.
/// </summary>
public sealed class UsbMux(IPEndPoint? endpoint = null)
{
    private const int HeaderSize = 16;
    private const int MaxMessage = 4 * 1024 * 1024;

    private readonly IPEndPoint _endpoint = endpoint ?? new IPEndPoint(IPAddress.Loopback, 27015);

    /// <summary>Lists phones attached by cable. Wi-Fi-synced phones are left out on purpose.</summary>
    public async Task<IReadOnlyList<UsbDevice>> ListDevicesAsync(CancellationToken ct = default)
    {
        using var socket = await OpenAsync(ct);
        await SendAsync(socket, Message("ListDevices"), ct);
        var reply = await ReceiveAsync(socket, ct);
        if (reply.GetValueOrDefault("DeviceList") is not List<object> list)
            throw new UsbMuxException(UsbMuxError.Protocol, "usbmux sent no device list");
        return list.OfType<Dictionary<string, object>>().Select(ParseUsbDevice).OfType<UsbDevice>().ToList();
    }

    /// <summary>Opens a TCP stream to a port on the phone's loopback interface.</summary>
    public async Task<Socket> ConnectAsync(int deviceId, int port, CancellationToken ct = default)
    {
        var socket = await OpenAsync(ct);
        try
        {
            var message = Message("Connect");
            message["DeviceID"] = deviceId;
            // The protocol wants the port in network byte order inside a normal integer.
            message["PortNumber"] = (int)BinaryPrimitives.ReverseEndianness((ushort)port);
            await SendAsync(socket, message, ct);
            var reply = await ReceiveAsync(socket, ct);
            var code = reply.GetValueOrDefault("Number") as long? ?? -1;
            return code switch
            {
                0 => socket,
                2 => throw new UsbMuxException(UsbMuxError.DeviceGone, "The iPhone is no longer attached"),
                3 => throw new UsbMuxException(UsbMuxError.PortRefused,
                    $"Nothing is listening on iPhone port {port}. Is Sidelink open and switched on?"),
                _ => throw new UsbMuxException(UsbMuxError.Protocol, $"usbmux refused the connection (code {code})"),
            };
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Reports the attached phones now and again on every plug or unplug. Survives restarts of the
    /// Apple service. Runs until cancelled.
    /// </summary>
    public async Task WatchAsync(Action<IReadOnlyList<UsbDevice>> onChange, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var devices = new Dictionary<int, UsbDevice>();
            try
            {
                using var socket = await OpenAsync(ct);
                await SendAsync(socket, Message("Listen"), ct);
                await ReceiveAsync(socket, ct); // Result
                while (true)
                {
                    var message = await ReceiveAsync(socket, ct);
                    switch (message.GetValueOrDefault("MessageType") as string)
                    {
                        case "Attached" when ParseUsbDevice(message) is { } device:
                            devices[device.DeviceId] = device;
                            break;
                        case "Detached" when message.GetValueOrDefault("DeviceID") is long id && devices.Remove((int)id):
                            break;
                        default:
                            continue;
                    }
                    onChange(devices.Values.ToList());
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e) when (e is IOException or SocketException or InvalidDataException or System.Xml.XmlException)
            {
                onChange([]);
            }
            try { await Task.Delay(TimeSpan.FromSeconds(2), ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private static UsbDevice? ParseUsbDevice(Dictionary<string, object> entry) =>
        entry.GetValueOrDefault("DeviceID") is long id
        && entry.GetValueOrDefault("Properties") is Dictionary<string, object> p
        && p.GetValueOrDefault("ConnectionType") as string == "USB"
            ? new UsbDevice((int)id, p.GetValueOrDefault("SerialNumber") as string ?? "")
            : null;

    private async Task<Socket> OpenAsync(CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(_endpoint, ct);
            return socket;
        }
        catch (SocketException e)
        {
            socket.Dispose();
            throw new UsbMuxException(UsbMuxError.ServiceUnavailable,
                "Cannot reach Apple Mobile Device Service. Install iTunes or Apple Devices, and check the service is running.", e);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static Dictionary<string, object> Message(string type) => new()
    {
        ["MessageType"] = type,
        ["ClientVersionString"] = "sidelink",
        ["ProgName"] = "sidelink",
        ["kLibUSBMuxVersion"] = 3,
    };

    private static async Task SendAsync(Socket socket, Dictionary<string, object> message, CancellationToken ct)
    {
        var body = Plist.Serialize(message);
        var packet = new byte[HeaderSize + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(packet, packet.Length);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(4), 1); // plist protocol
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(8), 8); // plist message
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(12), 1);
        body.CopyTo(packet, HeaderSize);
        for (var sent = 0; sent < packet.Length;)
            sent += await socket.SendAsync(packet.AsMemory(sent), ct);
    }

    private static async Task<Dictionary<string, object>> ReceiveAsync(Socket socket, CancellationToken ct)
    {
        var header = await ReadExactAsync(socket, HeaderSize, ct);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < HeaderSize or > MaxMessage)
            throw new UsbMuxException(UsbMuxError.Protocol, $"usbmux sent a bad message length ({length})");
        return Plist.Deserialize(await ReadExactAsync(socket, length - HeaderSize, ct));
    }

    // Reads exactly what was asked for: bytes after a Connect reply already belong to the tunnel.
    private static async Task<byte[]> ReadExactAsync(Socket socket, int count, CancellationToken ct)
    {
        var buffer = new byte[count];
        for (var read = 0; read < count;)
        {
            var n = await socket.ReceiveAsync(buffer.AsMemory(read), ct);
            if (n == 0) throw new UsbMuxException(UsbMuxError.ServiceUnavailable, "usbmux closed the connection");
            read += n;
        }
        return buffer;
    }
}
