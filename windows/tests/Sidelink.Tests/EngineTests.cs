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
    private readonly NamedUdpServer _mainUdp = new("main");
    private readonly NamedUdpServer _phoneUdp = new("phone");
    private readonly FakeDns _dns = new();
    private readonly FakePhone _phone;
    private readonly string _dir = Directory.CreateTempSubdirectory("sidelink-test").FullName;
    private readonly int _proxyPort = FreePort();
    private readonly int _mainOnlyPort = FreePort();
    private readonly int _phoneOnlyPort = FreePort();
    private Engine _engine = null!;

    public EngineTests() => _phone = new FakePhone(_phoneWeb.Port, _phoneUdp.Port);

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
                // Not the usual ports, which a running Sidelink may hold.
                MainOnlyPort = _mainOnlyPort,
                PhoneOnlyPort = _phoneOnlyPort,
                // Present even on a machine with no network. Loopback traffic is never bound to it.
                Main = (c.Main ?? new Adapter("Loopback Pseudo-Interface 1", "", false, [])) with { DnsServers = [_dns.Address] },
                HealthUrl = $"http://health.test:{_mainWeb.Port}/health",
                HealthInterval = 2,
                SpeedTestUrls = [$"http://speed.test:{_mainWeb.Port}/file"],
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
        _mainUdp.Dispose();
        _phoneUdp.Dispose();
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
    public async Task Site_lists_decide_before_the_mode()
    {
        var lists = Settings with { DownloadSites = ["files.test", "cdn.shop.test"], AccountSites = ["shop.test"] };
        await _engine.ApplyAsync(lists with { Mode = BalanceMode.PerSite });
        // Round-robin, even though this mode keeps other sites on one link.
        Assert.Equal(5, (await RequestsAsync(_ => "a.files.test", 10)).Count(u => u == "phone"));
        Assert.Equal(5, (await RequestsAsync(_ => "cdn.shop.test", 10)).Count(u => u == "phone")); // More specific than shop.test.
        await _engine.ApplyAsync(lists with { Mode = BalanceMode.PerConnection });
        Assert.All(await RequestsAsync(i => i % 2 == 0 ? "shop.test" : "www.shop.test", 8), u => Assert.Equal("main", u));
        Assert.Contains("phone", await RequestsAsync(_ => "notshop.test", 4)); // Only whole names match.
        // The single-link modes ignore the lists.
        await _engine.ApplyAsync(lists with { Mode = BalanceMode.PhoneOnly });
        Assert.All(await RequestsAsync(i => i % 2 == 0 ? "shop.test" : "a.files.test", 6), u => Assert.Equal("phone", u));
        await _engine.ApplyAsync(lists with { Mode = BalanceMode.MainOnly });
        Assert.All(await RequestsAsync(_ => "a.files.test", 4), u => Assert.Equal("main", u));
    }

    [Fact]
    public async Task Download_programs_take_turns_on_any_site()
    {
        // The requests come from this test process, so naming it makes it a download program.
        var self = Environment.ProcessPath!;
        var lists = Settings with { Mode = BalanceMode.PerSite, AccountSites = ["shop.test"], DownloadApps = [self] };
        await _engine.ApplyAsync(lists);
        Assert.Equal(5, (await RequestsAsync(_ => "one.test", 10)).Count(u => u == "phone"));
        Assert.Equal(5, (await RequestsAsync(_ => "shop.test", 10)).Count(u => u == "phone")); // Beats the account list.
        await _engine.ApplyAsync(lists with { DownloadApps = ["something-else.exe"] });
        Assert.Single((await RequestsAsync(_ => "one.test", 6)).Distinct()); // Back to one link per site.
        Assert.All(await RequestsAsync(_ => "shop.test", 4), u => Assert.Equal("main", u));
    }

    [Theory]
    [InlineData("fdm.exe", "fdm.exe")]
    [InlineData(@"C:\Program Files\Softdeluxe\Free Download Manager\fdm.exe", "fdm.exe")]
    [InlineData("aria2c", "aria2c.exe")]
    [InlineData("\"My App.exe\"", "My App.exe")]
    [InlineData("bad,(name).exe", null)]
    [InlineData("", null)]
    public void Program_names_are_cleaned_up(string entry, string? expected) => Assert.Equal(expected, SiteLists.NormalizeApp(entry));

    [Theory]
    [InlineData("https://www.Example.com/some/page?x=1", "example.com")]
    [InlineData("*.cdn.example.com", "cdn.example.com")]
    [InlineData("example.co.uk:8443", "example.co.uk")]
    [InlineData("www.com", "www.com")]
    [InlineData("bücher.de", "xn--bcher-kva.de")]
    [InlineData("localhost", null)]
    [InlineData("1.2.3.4", null)]
    [InlineData("a.com),(x", null)]
    [InlineData("", null)]
    public void Site_names_are_cleaned_up(string entry, string? expected) => Assert.Equal(expected, SiteLists.Normalize(entry));

    [Fact]
    public void Built_in_sites_are_valid()
    {
        foreach (var list in new[] { SiteLists.DefaultDownloads, SiteLists.DefaultAccounts })
        {
            Assert.All(list, s => Assert.Equal(s, SiteLists.Normalize(s)));
            Assert.Equal(list.Count, list.Distinct().Count());
        }
        Assert.Empty(SiteLists.DefaultDownloads.Intersect(SiteLists.DefaultAccounts));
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
        foreach (var p in Process.GetProcessesByName("mihomo").Where(IsOurs)) p.Kill();
        await WaitAsync(() => _engine.Status is { State: EngineState.Off, Error: not null }, "the crash to be noticed");
    }

    [Fact]
    public void Phone_only_never_lets_udp_out_of_the_main_link()
    {
        var s = MihomoConfig.Selections(Settings with { Mode = BalanceMode.PhoneOnly }, phoneUdp: false);
        Assert.Equal("REJECT", s[MihomoConfig.UdpGroup]);
        Assert.Equal("REJECT", s[MihomoConfig.QuicGroup]);
        s = MihomoConfig.Selections(Settings with { Mode = BalanceMode.PhoneOnly }, phoneUdp: true);
        Assert.Equal(MihomoConfig.Phone, s[MihomoConfig.UdpGroup]);
    }

    [Fact]
    public async Task Udp_follows_the_mode()
    {
        await _engine.ApplyAsync(Settings with { Mode = BalanceMode.PhoneOnly });
        Assert.All(await UdpRequestsAsync(4), u => Assert.Equal("phone", u));
        await _engine.ApplyAsync(Settings with { Mode = BalanceMode.MainOnly });
        Assert.All(await UdpRequestsAsync(4), u => Assert.Equal("main", u));
        await _engine.ApplyAsync(Settings with { Mode = BalanceMode.PerConnection });
        var used = await UdpRequestsAsync(8);
        Assert.Equal(4, used.Count(u => u == "phone"));
        Assert.Equal(4, used.Count(u => u == "main"));
    }

    [Theory]
    [InlineData(BalanceMode.PerConnection)]
    [InlineData(BalanceMode.PerSite)]
    [InlineData(BalanceMode.MainOnly)]
    [InlineData(BalanceMode.PhoneOnly)]
    public async Task Pinned_ports_use_their_link_in_every_mode(BalanceMode mode)
    {
        // Lists too, which must not override the choice either.
        await _engine.ApplyAsync(Settings with { Mode = mode, DownloadSites = ["files.test"], AccountSites = ["shop.test"] });
        Assert.All(await RequestsAsync(i => i % 2 == 0 ? "files.test" : "one.test", 6, _mainOnlyPort), u => Assert.Equal("main", u));
        Assert.All(await RequestsAsync(i => i % 2 == 0 ? "shop.test" : "one.test", 6, _phoneOnlyPort), u => Assert.Equal("phone", u));
    }

    [Theory]
    [InlineData(BalanceMode.MainOnly)]
    [InlineData(BalanceMode.PhoneOnly)]
    public async Task Speed_test_reaches_each_link_in_any_mode(BalanceMode mode)
    {
        await _engine.ApplyAsync(Settings with { Mode = mode });
        var (main, phone) = (_mainWeb.Requests, _phoneWeb.Requests);
        Assert.True(await _engine.TestSpeedAsync(phone: false, TimeSpan.FromSeconds(1)) > 0);
        Assert.True(_mainWeb.Requests > main);
        Assert.Equal(phone, _phoneWeb.Requests);
        // Requests already on their way through mihomo when the test stopped still arrive afterwards.
        main = await SettledAsync(() => _mainWeb.Requests);
        Assert.True(await _engine.TestSpeedAsync(phone: true, TimeSpan.FromSeconds(1)) > 0);
        Assert.True(_phoneWeb.Requests > phone);
        Assert.Equal(main, _mainWeb.Requests);
    }

    [Fact]
    public async Task Changing_mode_keeps_pinned_connections_open()
    {
        await _engine.ApplyAsync(Settings with { Mode = BalanceMode.PhoneOnly });
        using var pinned = await OpenGreetingAsync(_phoneOnlyPort);
        using var ordinary = await OpenGreetingAsync(_proxyPort);
        await _engine.ApplyAsync(Settings with { Mode = BalanceMode.MainOnly });
        Assert.True(await ClosesAsync(ordinary)); // Shows that the mode change did close the phone's connections.
        Assert.False(await ClosesAsync(pinned));
    }

    /// <summary>A connection through the phone that stays open until one side closes it.</summary>
    private static async Task<TcpClient> OpenGreetingAsync(int port)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var s = client.GetStream();
        byte[] request = [5, 1, 0, 5, 1, 0, 3, 10, .. "greet.test"u8, 0, 25];
        await s.WriteAsync(request);
        await s.ReadExactlyAsync(new byte[12]);
        await s.ReadExactlyAsync(new byte["hi from phone".Length]);
        return client;
    }

    private static async Task<bool> ClosesAsync(TcpClient client)
    {
        using var timeout = new CancellationTokenSource(2000);
        try { return await client.GetStream().ReadAsync(new byte[16], timeout.Token) == 0; }
        catch (OperationCanceledException) { return false; }
        catch (IOException) { return true; }
    }

    [Fact]
    public async Task Servers_that_speak_first_work_through_the_phone()
    {
        await _engine.ApplyAsync(Settings with { Mode = BalanceMode.PhoneOnly });
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _proxyPort);
        var s = client.GetStream();
        byte[] request = [5, 1, 0, 5, 1, 0, 3, 10, .. "greet.test"u8, 0, 25];
        await s.WriteAsync(request);
        await s.ReadExactlyAsync(new byte[12]);
        var buffer = new byte[64];
        using var timeout = new CancellationTokenSource(5000);
        var n = await s.ReadAsync(buffer, timeout.Token);
        Assert.Equal("hi from phone", System.Text.Encoding.ASCII.GetString(buffer, 0, n));
    }

    [Fact]
    public async Task Udp_stays_off_the_phone_with_an_older_app()
    {
        _phone.Udp = false;
        await WaitAsync(() => _engine.Status.Phone.Detail.Contains("update"), "the old app to be noticed");
        await Task.Delay(1500); // The reload follows the status.
        await _engine.ApplyAsync(Settings with { Mode = BalanceMode.PerConnection });
        Assert.All(await UdpRequestsAsync(6), u => Assert.Equal("main", u));
        Assert.Contains("phone", await RequestsAsync(_ => "one.test", 4)); // TCP still uses the phone.
        await _engine.ApplyAsync(Settings with { Mode = BalanceMode.PhoneOnly });
        Assert.Equal("no reply", await UdpRequestAsync());
    }

    private async Task<List<string>> UdpRequestsAsync(int count)
    {
        var used = new List<string>();
        for (var i = 0; i < count; i++) used.Add(await UdpRequestAsync());
        return used;
    }

    /// <summary>Sends one packet through mihomo's SOCKS5 UDP support, from a new socket so it counts as a new flow.</summary>
    private async Task<string> UdpRequestAsync()
    {
        using var control = new TcpClient();
        await control.ConnectAsync(IPAddress.Loopback, _proxyPort);
        var s = control.GetStream();
        await s.WriteAsync(new byte[] { 5, 1, 0, 5, 3, 0, 1, 0, 0, 0, 0, 0, 0 });
        var reply = new byte[12];
        await s.ReadExactlyAsync(reply);
        Assert.Equal(0, reply[3]);
        var relay = new IPEndPoint(IPAddress.Loopback, reply[10] << 8 | reply[11]);
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var host = "udp.test"u8.ToArray();
        byte[] packet = [0, 0, 0, 3, (byte)host.Length, .. host, (byte)(_mainUdp.Port >> 8), (byte)_mainUdp.Port, .. "hello"u8];
        await udp.SendAsync(packet, relay);
        using var timeout = new CancellationTokenSource(3000);
        try
        {
            var answer = (await udp.ReceiveAsync(timeout.Token)).Buffer;
            // Skip the SOCKS UDP header: 3 bytes, then the address.
            var start = answer[3] switch { 1 => 10, 4 => 22, _ => 7 + answer[4] };
            return System.Text.Encoding.ASCII.GetString(answer, start, answer.Length - start);
        }
        catch (OperationCanceledException) { return "no reply"; }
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
                    new Settings { Mode = mode, PhoneSource = source, MainShare = 3, DownloadApps = ["fdm.exe", "My App+.exe"] },
                    new EngineContext
                    {
                        ControllerPort = 1, Secret = "x", PhoneProxyPort = 2, PhoneUdp = mode != BalanceMode.MainOnly,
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

    private async Task<List<string>> RequestsAsync(Func<int, string> host, int count, int? port = null)
    {
        var used = new List<string>();
        for (var i = 0; i < count; i++) used.Add(await RequestAsync(host(i), port));
        return used;
    }

    private async Task<string> RequestAsync(string host, int? port = null)
    {
        using var http = new HttpClient(new SocketsHttpHandler { Proxy = new WebProxy($"socks5://127.0.0.1:{port ?? _proxyPort}"), UseProxy = true })
        {
            Timeout = TimeSpan.FromSeconds(10),
        };
        return await http.GetStringAsync($"http://{host}:{_mainWeb.Port}/");
    }

    // Only ever touch the mihomo this test started, never one the user is running.
    // One the user runs as administrator cannot even be inspected, which also rules it out.
    private bool IsOurs(Process p)
    {
        try
        {
            return p.MainModule?.FileName == FindMihomo()
                && p.StartTime >= Process.GetCurrentProcess().StartTime && File.Exists(Path.Combine(_dir, "config.yaml"));
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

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

    /// <summary>Waits until a count has stopped changing, then returns it.</summary>
    private static async Task<int> SettledAsync(Func<int> count)
    {
        var last = count();
        for (var i = 0; i < 50; i++)
        {
            await Task.Delay(300);
            var now = count();
            if (now == last) return now;
            last = now;
        }
        Assert.Fail("Timed out waiting for requests to stop arriving");
        return last;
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
