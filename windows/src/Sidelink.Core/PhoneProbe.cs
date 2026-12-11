using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Sidelink.Core;

/// <param name="Udp">Whether the app can carry UDP. Versions before 0.2 cannot.</param>
public sealed record PhoneStatus(string Version, string Cellular, bool Udp)
{
    public bool HasSignal => Cellular != "unavailable";
}

/// <summary>Asks the iOS app for its status page, straight over USB.</summary>
public static class PhoneProbe
{
    private const string Host = "status.sidelink.invalid";

    /// <summary>Null when the app is closed, paused by iOS, or is not Sidelink.</summary>
    public static async Task<PhoneStatus?> GetAsync(UsbMux mux, int deviceId, int port, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var socket = await mux.ConnectAsync(deviceId, port, timeout.Token);
            await using var stream = new NetworkStream(socket);
            // Greeting, CONNECT and HTTP request in one go; the app accepts them pipelined.
            byte[] request =
            [
                5, 1, 0, 5, 1, 0, 3, (byte)Host.Length, .. Encoding.ASCII.GetBytes(Host), 0, 80,
                .. Encoding.ASCII.GetBytes($"GET / HTTP/1.1\r\nHost: {Host}\r\n\r\n"),
            ];
            await stream.WriteAsync(request, timeout.Token);
            var reply = new byte[12];
            await stream.ReadExactlyAsync(reply, timeout.Token);
            if (reply is not [5, 0, 5, 0, ..]) return null;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var http = await reader.ReadToEndAsync(timeout.Token);
            using var json = JsonDocument.Parse(http[(http.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..]);
            return new PhoneStatus(
                json.RootElement.GetProperty("version").GetString() ?? "?",
                json.RootElement.GetProperty("cellular").GetString() ?? "unknown",
                json.RootElement.TryGetProperty("udp", out var udp) && udp.ValueKind == JsonValueKind.True);
        }
        catch (Exception e) when (!ct.IsCancellationRequested
            && e is IOException or SocketException or OperationCanceledException or JsonException or KeyNotFoundException)
        {
            return null;
        }
    }
}
