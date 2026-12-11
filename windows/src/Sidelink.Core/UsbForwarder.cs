using System.Buffers;
using System.Net;
using System.Net.Sockets;

namespace Sidelink.Core;

/// <summary>
/// Forwards 127.0.0.1:localPort to a port on the attached iPhone. The local port is only open while
/// a phone is plugged in, so clients get an immediate "connection refused" when it is not.
/// </summary>
public sealed class UsbForwarder(UsbMux mux, int localPort, int devicePort, TimeSpan? closeGrace = null) : IAsyncDisposable
{
    private const int BufferSize = 128 * 1024;

    // usbmux cannot carry a half-closed connection, so once one side finishes we keep the other
    // direction open until it has been quiet for this long.
    private readonly TimeSpan _closeGrace = closeGrace ?? TimeSpan.FromSeconds(5);
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _lock = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _deviceCts;
    private UsbDevice? _device;
    private Task? _watch;
    private long _bytesUp, _bytesDown;
    private int _active;

    /// <summary>The port on the phone. A change applies to new connections.</summary>
    public int DevicePort { get; set; } = devicePort;
    public UsbDevice? Device { get { lock (_lock) return _device; } }
    public long BytesUp => Interlocked.Read(ref _bytesUp);
    public long BytesDown => Interlocked.Read(ref _bytesDown);
    public int ActiveConnections => Volatile.Read(ref _active);

    /// <summary>Raised when a phone is plugged in (device) or unplugged (null).</summary>
    public event Action<UsbDevice?>? DeviceChanged;
    public event Action<string>? Error;

    public void Start() => _watch ??= mux.WatchAsync(OnDevices, _stop.Token);

    private void OnDevices(IReadOnlyList<UsbDevice> devices)
    {
        UsbDevice? before, after;
        lock (_lock)
        {
            before = _device;
            // Stay on the current phone while it is attached, even if another one appears.
            var next = before is not null && devices.Contains(before) ? before : devices.FirstOrDefault();
            if (next == before) return;
            CloseDevice();
            if (next is not null) Open(next);
            after = _device;
        }
        if (after != before) DeviceChanged?.Invoke(after);
    }

    private void Open(UsbDevice device)
    {
        // Exclusive, so another program cannot quietly share the port and take some connections.
        var listener = new TcpListener(IPAddress.Loopback, localPort) { ExclusiveAddressUse = true };
        try { listener.Start(512); }
        catch (SocketException e)
        {
            Error?.Invoke($"Cannot open 127.0.0.1:{localPort}: {e.Message}");
            return;
        }
        _device = device;
        _listener = listener;
        _deviceCts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _ = AcceptAsync(listener, device, _deviceCts.Token);
    }

    private void CloseDevice()
    {
        _deviceCts?.Cancel();
        _listener?.Stop();
        (_deviceCts, _listener, _device) = (null, null, null);
    }

    private async Task AcceptAsync(TcpListener listener, UsbDevice device, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket client;
            try { client = await listener.AcceptSocketAsync(ct); }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or InvalidOperationException) { return; }
            catch (SocketException) { continue; } // the client gave up before we accepted it
            _ = HandleAsync(client, device, ct);
        }
    }

    private async Task HandleAsync(Socket client, UsbDevice device, CancellationToken ct)
    {
        Interlocked.Increment(ref _active);
        try
        {
            using var _ = client;
            client.NoDelay = true;
            using var phone = await mux.ConnectAsync(device.DeviceId, DevicePort, ct);
            await RelayAsync(client, phone, ct);
        }
        catch (UsbMuxException e) { Error?.Invoke(e.Message); }
        catch (Exception e) when (e is SocketException or OperationCanceledException or ObjectDisposedException) { }
        finally { Interlocked.Decrement(ref _active); }
    }

    private async Task RelayAsync(Socket client, Socket phone, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var lastActivity = Environment.TickCount64;

        async Task PumpAsync(Socket from, Socket to, bool up)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                int n;
                while ((n = await from.ReceiveAsync(buffer.AsMemory(), cts.Token)) > 0)
                {
                    for (var sent = 0; sent < n;)
                        sent += await to.SendAsync(buffer.AsMemory(sent, n - sent), cts.Token);
                    if (up) Interlocked.Add(ref _bytesUp, n);
                    else Interlocked.Add(ref _bytesDown, n);
                    Volatile.Write(ref lastActivity, Environment.TickCount64);
                }
                // End of data from the phone can be passed on at once; the client socket is real TCP.
                if (!up) to.Shutdown(SocketShutdown.Send);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }

        var up = PumpAsync(client, phone, up: true);
        var down = PumpAsync(phone, client, up: false);
        var first = await Task.WhenAny(up, down);
        var other = first == up ? down : up;
        if (first.IsCompletedSuccessfully)
        {
            Volatile.Write(ref lastActivity, Environment.TickCount64);
            while (!other.IsCompleted && !ct.IsCancellationRequested)
            {
                var left = _closeGrace.TotalMilliseconds - (Environment.TickCount64 - Volatile.Read(ref lastActivity));
                if (left <= 0) break;
                await Task.WhenAny(other, Task.Delay(TimeSpan.FromMilliseconds(left + 1), ct));
            }
        }
        await cts.CancelAsync();
        // Both pumps must be done before their sockets are disposed.
        try { await Task.WhenAll(up, down); }
        catch (Exception e) when (e is SocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        lock (_lock) CloseDevice();
        if (_watch is not null) await _watch;
    }
}
