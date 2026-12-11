using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Sidelink.Core;

namespace Sidelink.Tests;

/// <summary>Runs the real mihomo without the tunnel, between a simulated phone and a local web server.</summary>
public sealed class EngineTests : IAsyncLifetime
{
    private readonly FakeUsbMux _usb = new();
    private readonly NamedWebServer _mainWeb = new("main");
    private readonly NamedWebServer _phoneWeb = new("phone");
    private readonly FakeDns _dns = new();
    private readonly FakePhone _phone;
    private readonly string _dir = Directory.CreateTempSubdirectory("sidelink-test").FullName;
    private readonly int _proxyPort = FreePort();
    private Engine _engine = null!;

    public EngineTests() => _phone = new FakePhone(_phoneWeb.Port);

    private Settings Settings => new() { PhonePort = _phone.Port, Mode = BalanceMode.PerConnection };

    public async Task InitializeAsync()
    {
        _engine = new Engine(new EngineOptions
        {
            MihomoPath = FindMihomo(),
            WorkDir = _dir,
            UsbMux = new UsbMux(_usb.Endpoint),
            Customize = c => c with
            {
                UseTun = false,
                MixedPort = _proxyPort,
                // Present even on a machine with no network. Loopback traffic is never bound to it.
                Main = (c.Main ?? new Adapter("Loopback Pseudo-Interface 1", "", false, [])) with { DnsServers = [_dns.Address] },
                HealthUrl = $"http://health.test:{_mainWeb.Port}/health",
                HealthInterval = 2,
            },
        }, Settings);
        await WaitAsync(() => _engine.Status.Phone.Ready, "the phone to be found");
        await _engine.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _engine.DisposeAsync();
        _usb.Dispose();
        _phone.Dispose();
        _dns.Dispose();
        _mainWeb.Dispose();
        _phoneWeb.Dispose();
        Directory.Delete(_dir, true);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 1)]
    [InlineData(1, 2)]
    public async Task Per_connection_follows_the_ratio(int main, int phone)
    {
        await _engine.ApplyAsync(Settings with { MainShare = main, PhoneShare = phone });
        var rounds = 10;
        var used = await RequestsAsync(_ => "one.test", (main + phone) * rounds);
        Assert.Equal(main * rounds, used.Count(u => u == "main"));
        Assert.Equal(phone * rounds, used.Count(u => u == "phone"));
    }

    [Fact]
    public async Task Per_site_spreads_sites_but_keeps_each_on_one_link()
    {
        await _engine.ApplyAsync(Settings with { Mode = BalanceMode.PerSite });
        var perSite = new Dictionary<int, List<string>>();
        for (var site = 0; site < 40; site++)
            perSite[site] = await RequestsAsync(i => $"host{i}.site{site}.test", 3);
        Assert.All(perSite.Values, used => Assert.Single(used.Distinct()));
        Assert.InRange(perSite.Values.Count(u => u[0] == "phone"), 8, 32);
    }

    [Fact]
    public async Task Single_link_modes_use_only_that_link()
    {
        await _engine.ApplyAsync(Settings with { Mode = BalanceMode.PhoneOnly });
        Assert.All(await RequestsAsync(_ => "one.test", 6), u => Assert.Equal("phone", u));
        await _engine.ApplyAsync(Settings with { Mode = BalanceMode.MainOnly });
        Assert.All(await RequestsAsync(_ => "one.test", 6), u => Assert.Equal("main", u));
    }

    [Theory]
    [InlineData("unplugged")]
    [InlineData("closed")]
    [InlineData("paused")]
    public async Task Phone_is_dropped_when_lost_and_comes_back(string how)
    {
        await WaitAsync(() => _engine.Status.Phone.LatencyMs is not null, "the first health check");
        var clock = Stopwatch.StartNew();
        if (how == "unplugged") await _usb.SetAttachedAsync(false);
        if (how == "closed") _phone.Close();
        if (how == "paused") _phone.Paused = true;
        await WaitAsync(() => !_engine.Status.Phone.Ready, "the phone to be dropped");
        Assert.InRange(clock.Elapsed.TotalSeconds, 0, 12);
        await Task.Delay(1500); // The status can be a moment ahead of the balancer.
        Assert.All(await RequestsAsync(_ => "one.test", 8), u => Assert.Equal("main", u));

        if (how == "unplugged") await _usb.SetAttachedAsync(true);
        if (how == "closed") _phone.Open();
        if (how == "paused") _phone.Paused = false;
        await WaitAsync(() => _engine.Status.Phone.Ready, "the phone to come back");
        await WaitForPhoneTrafficAsync();
    }

    [Fact]
    public async Task Stopping_ends_mihomo_and_it_can_start_again()
    {
        await _engine.StopAsync();
        Assert.Equal(EngineState.Off, _engine.Status.State);
        await Assert.ThrowsAnyAsync<Exception>(() => RequestAsync("one.test"));
        await _engine.StartAsync();
        Assert.Contains("phone", await RequestsAsync(_ => "one.test", 4));
    }

    [Fact]
    public async Task Reports_when_mihomo_dies()
    {
        foreach (var p in Process.GetProcessesByName("mihomo").Where(p => p.MainModule?.FileName == FindMihomo()))
            if (ParentStarted(p)) p.Kill();
        await WaitAsync(() => _engine.Status is { State: EngineState.Off, Error: not null }, "the crash to be noticed");
    }

    [Fact]
    public void Phone_only_never_lets_udp_out_of_the_main_link()
    {
        var s = MihomoConfig.Selections(Settings with { Mode = BalanceMode.PhoneOnly });
        Assert.Equal("REJECT", s[MihomoConfig.UdpGroup]);
        Assert.Equal("REJECT", s[MihomoConfig.QuicGroup]);
    }

    [Fact]
    public async Task Mihomo_accepts_the_full_tunnel_config()
    {
        foreach (var source in Enum.GetValues<PhoneSource>())
        {
            foreach (var mode in Enum.GetValues<BalanceMode>())
            {
                var path = Path.Combine(_dir, $"{source}-{mode}.yaml");
                await File.WriteAllTextAsync(path, MihomoConfig.Build(
                    new Settings { Mode = mode, PhoneSource = source, MainShare = 3 },
                    new EngineContext
                    {
                        ControllerPort = 1, Secret = "x", PhoneProxyPort = 2,
                        Main = new Adapter("Ethernet \"2\"", "", false, ["192.168.1.1", "2001:db8::1"]),
                    }));
                // Checks the file without starting anything.
                using var p = Process.Start(new ProcessStartInfo(FindMihomo(), ["-t", "-d", _dir, "-f", path]) { RedirectStandardOutput = true })!;
                var output = await p.StandardOutput.ReadToEndAsync();
                await p.WaitForExitAsync();
                Assert.True(p.ExitCode == 0, output);
            }
        }
    }

    private async Task WaitForPhoneTrafficAsync()
    {
        for (var i = 0; i < 20; i++)
        {
            if ((await RequestsAsync(_ => "one.test", 4)).Contains("phone")) return;
            await Task.Delay(250);
        }
        Assert.Fail("The phone was never used again");
    }

    private async Task<List<string>> RequestsAsync(Func<int, string> host, int count)
    {
        var used = new List<string>();
        for (var i = 0; i < count; i++) used.Add(await RequestAsync(host(i)));
        return used;
    }

    private async Task<string> RequestAsync(string host)
    {
        using var http = new HttpClient(new SocketsHttpHandler { Proxy = new WebProxy($"socks5://127.0.0.1:{_proxyPort}"), UseProxy = true })
        {
            Timeout = TimeSpan.FromSeconds(10),
        };
        return await http.GetStringAsync($"http://{host}:{_mainWeb.Port}/");
    }

    // Only ever touch the mihomo this test started, never one the user is running.
    private bool ParentStarted(Process p) =>
        p.StartTime >= Process.GetCurrentProcess().StartTime && File.Exists(Path.Combine(_dir, "config.yaml"));

    private static string FindMihomo()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "vendor", "mihomo.exe");
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException("Run windows/get-mihomo.ps1 first");
    }

    // mihomo opens this port for both TCP and UDP, and closes both if it cannot have the UDP one.
    private static int FreePort()
    {
        while (true)
        {
            using var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            try
            {
                using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
                return port;
            }
            catch (SocketException) { }
        }
    }

    private static async Task WaitAsync(Func<bool> condition, string what)
    {
        for (var i = 0; i < 300; i++)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        Assert.Fail($"Timed out waiting for {what}");
    }
}
