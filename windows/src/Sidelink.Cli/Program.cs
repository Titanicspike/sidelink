using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Sidelink.Core;

const int DefaultLocalPort = 10800;
const int DefaultPhonePort = 47080;
// Answered by the iOS app itself, so it works even when the phone has no signal.
const string StatusUrl = "http://status.sidelink.invalid/";
const string TraceUrl = "https://www.cloudflare.com/cdn-cgi/trace";

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

int localPort, phonePort, megabytes;
try
{
    localPort = Option("--local-port", DefaultLocalPort, 65535);
    phonePort = Option("--phone-port", DefaultPhonePort, 65535);
    megabytes = Option("--mb", 25, 1000);
}
catch (ArgumentException e)
{
    Console.Error.WriteLine(e.Message);
    return 2;
}

var mux = new UsbMux();
try
{
    switch (args.FirstOrDefault())
    {
        case "devices": return await DevicesAsync();
        case "forward": return await ForwardAsync();
        case "doctor": return await DoctorAsync();
        case "speed": return await SpeedAsync();
        default:
            Console.WriteLine($"""
                sidelink-cli - test an iPhone's cellular connection over USB

                  sidelink-cli devices    List iPhones attached by cable
                  sidelink-cli doctor     Check every step from this PC to the internet via the phone
                  sidelink-cli forward    Open the phone's SOCKS5 proxy at 127.0.0.1:{DefaultLocalPort} until Ctrl+C
                  sidelink-cli speed      Download test through the phone (uses cellular data)

                Options:
                  --local-port N      Port on this PC       (default {DefaultLocalPort})
                  --phone-port N      Port set in the app   (default {DefaultPhonePort})
                  --mb N              Size for 'speed'      (default 25)
                """);
            return args.Length == 0 ? 0 : 2;
    }
}
catch (OperationCanceledException) when (cts.IsCancellationRequested) { return 130; }
catch (UsbMuxException e)
{
    Console.Error.WriteLine($"Error: {e.Message}");
    return 1;
}

int Option(string name, int fallback, int max)
{
    var i = Array.IndexOf(args, name);
    if (i < 0) return fallback;
    if (i + 1 < args.Length && int.TryParse(args[i + 1], CultureInfo.InvariantCulture, out var value) && value >= 1 && value <= max)
        return value;
    throw new ArgumentException($"{name} needs a number from 1 to {max}");
}

async Task<int> DevicesAsync()
{
    var devices = await mux.ListDevicesAsync(cts.Token);
    foreach (var d in devices) Console.WriteLine($"{d.Udid}  (usbmux id {d.DeviceId})");
    if (devices.Count == 0) Console.WriteLine("No iPhone found over USB. Plug it in, unlock it and tap Trust.");
    return devices.Count == 0 ? 1 : 0;
}

async Task<int> ForwardAsync()
{
    await using var forwarder = new UsbForwarder(mux, localPort, phonePort);
    string? lastError = null;
    forwarder.DeviceChanged += d => Console.WriteLine(d is null
        ? "iPhone unplugged. Waiting for it to come back..."
        : $"iPhone attached. SOCKS5 proxy ready at 127.0.0.1:{localPort}");
    forwarder.Error += e =>
    {
        if (Interlocked.Exchange(ref lastError, e) != e) Console.Error.WriteLine($"Error: {e}");
    };
    Console.WriteLine("Looking for an iPhone... (Ctrl+C to stop)");
    forwarder.Start();
    try { await Task.Delay(Timeout.Infinite, cts.Token); }
    catch (OperationCanceledException) { }
    Console.WriteLine($"Stopped. Sent {Mb(forwarder.BytesUp)}, received {Mb(forwarder.BytesDown)}.");
    return 0;
}

async Task<int> DoctorAsync()
{
    var devices = await mux.ListDevicesAsync(cts.Token);
    Pass("Apple Mobile Device Service is answering");
    if (devices.Count == 0) return Fail("No iPhone found over USB", "Plug it in, unlock it and tap Trust. Try another cable or port.");
    Pass("iPhone attached over USB");

    try { (await mux.ConnectAsync(devices[0].DeviceId, phonePort, cts.Token)).Dispose(); }
    catch (UsbMuxException e) { return Fail($"Cannot reach the app on phone port {phonePort}", e.Message); }
    Pass($"An app is listening on phone port {phonePort}");

    await using var tunnel = await TunnelAsync();
    using var phone = Client(tunnel.Port);
    try
    {
        using var json = JsonDocument.Parse(await phone.GetStringAsync(StatusUrl, cts.Token));
        var status = json.RootElement;
        Pass($"Sidelink replied: version {status.GetProperty("version")}, cellular {status.GetProperty("cellular")}");
    }
    catch (Exception e) when (IsNetwork(e))
    {
        return Fail("It did not answer like Sidelink",
            "Open Sidelink on the phone. If it is already open, another app may be using this port: " +
            $"pick a different one in Sidelink and pass it here with --phone-port. ({e.Message})");
    }

    string phoneIp;
    try { phoneIp = await PublicIpAsync(phone); }
    catch (Exception e) when (IsNetwork(e))
    {
        return Fail("The phone could not reach the internet over cellular", $"Check signal and Cellular Data in Settings. ({e.Message})");
    }
    Pass($"Internet works through the phone, public IP {phoneIp}");

    try
    {
        using var direct = Client(null);
        var directIp = await PublicIpAsync(direct);
        if (directIp == phoneIp) return Fail($"This PC's own connection has the same public IP ({directIp})", "Traffic may not be using cellular.");
        Pass($"This PC's own connection is different, public IP {directIp}");
    }
    catch (Exception e) when (IsNetwork(e)) { Console.WriteLine("  --  This PC has no internet of its own, so the two IPs were not compared"); }
    Console.WriteLine("\nAll good.");
    return 0;
}

async Task<int> SpeedAsync()
{
    await using var tunnel = await TunnelAsync();
    using var phone = Client(tunnel.Port);
    phone.Timeout = Timeout.InfiniteTimeSpan;
    Console.WriteLine($"Downloading {megabytes} MB over cellular with 4 connections...");
    var total = 0L;
    var clock = Stopwatch.StartNew();
    try
    {
        await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            await using var stream = await phone.GetStreamAsync(
                $"https://speed.cloudflare.com/__down?bytes={megabytes * 1_000_000L / 4}", cts.Token);
            var buffer = new byte[128 * 1024];
            int n;
            while ((n = await stream.ReadAsync(buffer, cts.Token)) > 0) Interlocked.Add(ref total, n);
        }));
    }
    catch (Exception e) when (IsNetwork(e))
    {
        Console.Error.WriteLine($"Error: {e.Message}");
        return 1;
    }
    var seconds = clock.Elapsed.TotalSeconds;
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{Mb(total)} in {seconds:F1} s = {total * 8 / seconds / 1e6:F1} Mbps"));
    return 0;
}

// A private forwarder on a free port, so checks work while 'forward' is running too.
async Task<Tunnel> TunnelAsync()
{
    int port;
    using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
    {
        probe.Start();
        port = ((IPEndPoint)probe.LocalEndpoint).Port;
    }
    var forwarder = new UsbForwarder(mux, port, phonePort);
    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    forwarder.DeviceChanged += d => { if (d is not null) ready.TrySetResult(); };
    forwarder.Start();
    try { await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), cts.Token); }
    catch (TimeoutException)
    {
        await forwarder.DisposeAsync();
        throw new UsbMuxException(UsbMuxError.DeviceGone, "No iPhone found over USB");
    }
    return new Tunnel(forwarder, port);
}

static HttpClient Client(int? socksPort) => new(new SocketsHttpHandler
{
    UseProxy = socksPort is not null,
    Proxy = socksPort is null ? null : new WebProxy($"socks5://127.0.0.1:{socksPort}"),
    ConnectTimeout = TimeSpan.FromSeconds(20),
})
{ Timeout = TimeSpan.FromSeconds(25) };

async Task<string> PublicIpAsync(HttpClient client) =>
    (await client.GetStringAsync(TraceUrl, cts.Token)).Split('\n').FirstOrDefault(l => l.StartsWith("ip="))?[3..].Trim() ?? "unknown";

bool IsNetwork(Exception e) => !cts.IsCancellationRequested
    && e is HttpRequestException or IOException or TaskCanceledException or JsonException or KeyNotFoundException;

static string Mb(long bytes) => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1e6:F1} MB");
static void Pass(string text) => Console.WriteLine($"  OK  {text}");
static int Fail(string text, string hint)
{
    Console.WriteLine($" FAIL {text}\n      {hint}");
    return 1;
}

internal sealed record Tunnel(UsbForwarder Forwarder, int Port) : IAsyncDisposable
{
    public ValueTask DisposeAsync() => Forwarder.DisposeAsync();
}
