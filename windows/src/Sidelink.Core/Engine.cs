using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Sidelink.Core;

public enum EngineState { Off, Starting, On, Stopping }

public sealed record LinkStatus(bool Ready, string Detail, int Connections = 0, double UpBps = 0, double DownBps = 0, int? LatencyMs = null);

public sealed record EngineStatus(EngineState State, LinkStatus Main, LinkStatus Phone, string? Error = null);

public sealed record EngineOptions
{
    public required string MihomoPath { get; init; }
    public required string WorkDir { get; init; }
    public UsbMux UsbMux { get; init; } = new();
    /// <summary>Adjusts the config context before use. Tests use it to run without the tunnel.</summary>
    public Func<EngineContext, EngineContext> Customize { get; init; } = c => c;
}

/// <summary>
/// Runs the load balancer and keeps it in step with the settings, the network adapters and the phone.
/// Also watches the phone while off, so the window can show whether it is ready.
/// </summary>
public sealed partial class Engine : IAsyncDisposable
{
    private readonly EngineOptions _options;
    private readonly UsbForwarder _forwarder;
    private readonly int _forwardPort = FreePort();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    private Settings _settings;
    private EngineState _state;
    private string? _error;
    private MihomoProcess? _process;
    private MihomoApi? _api;
    private EngineContext? _context;
    private PhoneStatus? _phone;
    /// <summary>Whether the last phone seen could carry UDP. Kept while it is unplugged, to avoid needless reloads.</summary>
    private bool _phoneUdp;
    private bool _adaptersChanged = true;
    private Adapter? _main, _hotspot;
    private (long Up, long Down, long PhoneUp, long PhoneDown, long Time)? _last;

    /// <summary>Raised about once a second, and on every state change. Not on the UI thread.</summary>
    public event Action<EngineStatus>? StatusChanged;

    public Engine(EngineOptions options, Settings settings)
    {
        _options = options;
        _settings = settings;
        _forwarder = new UsbForwarder(options.UsbMux, _forwardPort, settings.PhonePort);
        _forwarder.Start();
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
        _loop = LoopAsync();
    }

    public EngineStatus Status { get; private set; } = new(EngineState.Off, new(false, "Checking"), new(false, "Checking"));

    private void OnAddressChanged(object? sender, EventArgs e) => _adaptersChanged = true;

    public async Task StartAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_state == EngineState.On) return;
            _error = null;
            SetState(EngineState.Starting);
            try { await LaunchAsync(_stop.Token); }
            catch (Exception e)
            {
                await ShutDownAsync();
                _error = e.Message;
                SetState(EngineState.Off);
                throw;
            }
            SetState(EngineState.On);
        }
        finally { _gate.Release(); }
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_state == EngineState.Off) return;
            SetState(EngineState.Stopping);
            await ShutDownAsync();
            SetState(EngineState.Off);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Applies new settings, live if running.</summary>
    public async Task ApplyAsync(Settings settings)
    {
        await _gate.WaitAsync();
        try
        {
            var old = _settings;
            _settings = settings;
            _forwarder.DevicePort = settings.PhonePort;
            _adaptersChanged = true;
            if (_api is null) return;
            // Modes are switches inside mihomo. Anything else needs a new config.
            var sameConfig = old with { Mode = settings.Mode, PhonePort = settings.PhonePort } == settings;
            if (sameConfig)
            {
                foreach (var (group, option) in MihomoConfig.Selections(settings, _context!.PhoneUdp))
                    await _api.SelectAsync(group, option, _stop.Token);
            }
            else
            {
                await ReloadAsync(_stop.Token);
            }
            if (settings.Mode != old.Mode) await CloseMisplacedAsync(_stop.Token);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Measures one link's download speed in bits per second, over about <paramref name="duration"/>.
    /// Uses the link's pinned port, so it works in every mode.
    /// </summary>
    public async Task<double> TestSpeedAsync(bool phone, TimeSpan duration, CancellationToken ct = default)
    {
        if (_state != EngineState.On || _context is not { } context) throw new InvalidOperationException("Turn Sidelink on first.");
        var port = phone ? context.PhoneOnlyPort : context.MainOnlyPort;
        if (port is null) throw new InvalidOperationException("This link has no port of its own to test through.");
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        return await SpeedTest.RunAsync(port.Value, context.SpeedTestUrls, duration, connections: 6, both.Token);
    }

    private async Task LaunchAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(_options.WorkDir);
        FindAdapters();
        _context = _options.Customize(new EngineContext
        {
            ControllerPort = FreePort(),
            Secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)),
            PhoneProxyPort = _forwardPort,
            Main = _main,
            Hotspot = _hotspot,
            PhoneUdp = _phoneUdp,
        });
        var path = Path.Combine(_options.WorkDir, "config.yaml");
        await File.WriteAllTextAsync(path, MihomoConfig.Build(_settings, _context), ct);
        _process = new MihomoProcess(_options.MihomoPath, _options.WorkDir, path);
        _api = new MihomoApi(_context.ControllerPort, _context.Secret);

        // The API answers before the tunnel exists, so wait for the tunnel itself.
        for (var i = 0; !await _api.IsReadyAsync(_context, ct); i++)
        {
            if (_process.Exited.IsCompleted || _process.RecentLog.Contains("Start TUN listening error") || i > 200)
                throw new InvalidOperationException($"The load balancer did not start.\n{_process.RecentLog}");
            await Task.Delay(100, ct);
        }
        _last = null;
        TestLinks();
        // Windows takes a few seconds to settle after a new adapter, which can fail or slow the first test.
        TestLinks(TimeSpan.FromSeconds(5));
    }

    private async Task ReloadAsync(CancellationToken ct)
    {
        if (_api is null || _context is null) return;
        _context = _options.Customize(_context with { Main = _main, Hotspot = _hotspot, PhoneUdp = _phoneUdp });
        await _api.ReloadAsync(MihomoConfig.Build(_settings, _context), ct);
        _last = null;
        TestLinks();
    }

    private async Task ShutDownAsync()
    {
        if (_api is not null && _context is { UseTun: true } && _process is { Exited.IsCompleted: false })
        {
            // Lets mihomo remove its adapter and routes itself. Ending the process does it too.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await _api.TurnTunOffAsync(timeout.Token); }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException) { }
        }
        _api?.Dispose();
        _api = null;
        if (_process is { } process)
        {
            _process = null;
            process.Dispose();
        }
        if (_context is { UseTun: true }) DnsFlushResolverCache(); // Placeholder addresses no longer work.
        _context = null;
    }

    /// <summary>After a mode change, ends connections still running over a link that is no longer allowed.</summary>
    private async Task CloseMisplacedAsync(CancellationToken ct)
    {
        if (_settings.Mode is not (BalanceMode.MainOnly or BalanceMode.PhoneOnly)) return;
        var phoneAllowed = _settings.Mode == BalanceMode.PhoneOnly;
        foreach (var c in (await _api!.GetTrafficAsync(ct)).Connections)
        {
            // A program that chose its link on one of the pinned ports keeps it.
            if (MihomoConfig.IsPhone(c.Outbound) == phoneAllowed || MihomoConfig.IsPinned(c.Inbound)) continue;
            try { await _api.CloseConnectionAsync(c.Id, ct); }
            catch (HttpRequestException) { } // It ended by itself.
        }
    }

    private void TestLinks(TimeSpan delay = default)
    {
        if (_api is not { } api || _context is not { } context) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, _stop.Token);
                await api.TestGroupAsync(MihomoConfig.PerSite, context.HealthUrl, _stop.Token);
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or ObjectDisposedException) { }
        });
    }

    private bool FindAdapters()
    {
        _adaptersChanged = false;
        var main = NetworkAdapters.Main(_settings.MainAdapter);
        var hotspot = NetworkAdapters.Hotspot();
        var changed = !(main is null ? _main is null : main.SameAs(_main)) || hotspot?.Name != _hotspot?.Name;
        (_main, _hotspot) = (main, hotspot);
        return changed;
    }

    private async Task LoopAsync()
    {
        Task<PhoneStatus?>? probe = null;
        var nextProbe = 0L;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                // The probe can take seconds when the app is paused, so it must not hold up the rest.
                if (_forwarder.Device is null) SetPhone(null);
                else if (probe is { IsCompleted: true })
                {
                    var finished = probe;
                    probe = null;
                    SetPhone(await finished);
                }
                if (probe is null && _forwarder.Device is { } device && Environment.TickCount64 >= nextProbe)
                {
                    probe = PhoneProbe.GetAsync(_options.UsbMux, device.DeviceId, _settings.PhonePort, _stop.Token);
                    nextProbe = Environment.TickCount64 + 3000;
                }
                await _gate.WaitAsync(_stop.Token);
                try { await TickAsync(_stop.Token); }
                finally { _gate.Release(); }
                await Task.Delay(1000, _stop.Token);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
            catch (Exception)
            {
                // Usually mihomo or an adapter going away mid-request. The next round sorts it out,
                // and this loop must not die because it is what notices problems.
                try { await Task.Delay(1000, _stop.Token); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    private void SetPhone(PhoneStatus? status)
    {
        var changed = (status is null) != (_phone is null);
        _phone = status;
        if (status is not null) _phoneUdp = status.Udp;
        if (changed) TestLinks();
    }

    private async Task TickAsync(CancellationToken ct)
    {
        if (_process is { Exited.IsCompleted: true } dead)
        {
            _error = $"The load balancer stopped unexpectedly. Normal networking is back.\n{dead.RecentLog}";
            await ShutDownAsync();
            _state = EngineState.Off;
        }
        var phoneChanged = _context is not null && _context.PhoneUdp != _phoneUdp;
        if (((_adaptersChanged && FindAdapters()) || phoneChanged) && _state == EngineState.On) await ReloadAsync(ct);
        await PublishAsync(ct);
    }

    private void SetState(EngineState state)
    {
        _state = state;
        Status = Status with { State = state, Error = _error };
        StatusChanged?.Invoke(Status);
    }

    private async Task PublishAsync(CancellationToken ct)
    {
        var main = new LinkStatus(_main is not null, _main?.Name ?? "Not connected");
        var phone = DescribePhone();
        if (_api is not null && _context is not null && _state == EngineState.On)
        {
            var traffic = await _api.GetTrafficAsync(ct);
            var (phoneUp, phoneDown) = PhoneBytes();
            var now = Environment.TickCount64;
            if (_last is { } l && now > l.Time)
            {
                double Rate(long bytes) => Math.Max(0, bytes) * 8000.0 / (now - l.Time);
                phone = phone with { UpBps = Rate(phoneUp - l.PhoneUp), DownBps = Rate(phoneDown - l.PhoneDown) };
                // mihomo counts everything together, so the main link is whatever the phone did not carry.
                main = main with
                {
                    UpBps = Rate(traffic.Up - l.Up - (phoneUp - l.PhoneUp)),
                    DownBps = Rate(traffic.Down - l.Down - (phoneDown - l.PhoneDown)),
                };
            }
            _last = (traffic.Up, traffic.Down, phoneUp, phoneDown, now);

            var onPhone = traffic.Connections.Count(c => MihomoConfig.IsPhone(c.Outbound));
            var mainHealth = await _api.GetHealthAsync(MihomoConfig.Main, _context.HealthUrl, ct);
            var phoneHealth = await _api.GetHealthAsync(MihomoConfig.Phone, _context.HealthUrl, ct);
            main = WithHealth(main with { Connections = traffic.Connections.Count - onPhone }, mainHealth);
            phone = WithHealth(phone with { Connections = onPhone }, phoneHealth);
        }
        Status = new EngineStatus(_state, main, phone, _error);
        StatusChanged?.Invoke(Status);

        static LinkStatus WithHealth(LinkStatus link, Health health) => link with
        {
            Ready = link.Ready && health.Alive,
            Detail = link.Ready && !health.Alive ? $"{link.Detail}, no internet" : link.Detail,
            LatencyMs = health.Alive ? health.LatencyMs : null,
        };
    }

    private LinkStatus DescribePhone()
    {
        if (_settings.PhoneSource == PhoneSource.Hotspot)
            return new(_hotspot is not null, _hotspot is null ? "Personal Hotspot is off or not plugged in" : "Personal Hotspot");
        if (_forwarder.Device is null) return new(false, "Not plugged in");
        if (_phone is null) return new(false, "Open Sidelink on the iPhone");
        if (!_phone.HasSignal) return new(false, "No cellular signal");
        return new(true, _phone.Udp ? _phone.Cellular : $"{_phone.Cellular}, update the app to carry UDP");
    }

    private (long Up, long Down) PhoneBytes()
    {
        if (_settings.PhoneSource == PhoneSource.App) return (_forwarder.BytesUp, _forwarder.BytesDown);
        var adapter = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Name == _hotspot?.Name);
        return adapter?.GetIPStatistics() is { } s ? (s.BytesSent, s.BytesReceived) : (0, 0);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public async ValueTask DisposeAsync()
    {
        NetworkChange.NetworkAddressChanged -= OnAddressChanged;
        await StopAsync();
        await _stop.CancelAsync();
        await _loop;
        await _forwarder.DisposeAsync();
    }

    [LibraryImport("dnsapi")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DnsFlushResolverCache();
}
