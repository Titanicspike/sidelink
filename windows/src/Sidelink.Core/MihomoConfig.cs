using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace Sidelink.Core;

/// <summary>Everything the config depends on that is not a user setting.</summary>
public sealed record EngineContext
{
    public required int ControllerPort { get; init; }
    public required string Secret { get; init; }
    /// <summary>Local port that leads to the phone's SOCKS5 proxy.</summary>
    public required int PhoneProxyPort { get; init; }
    public Adapter? Main { get; init; }
    public Adapter? Hotspot { get; init; }
    /// <summary>Whether the phone app can carry UDP, which changes how mihomo talks to it.</summary>
    public bool PhoneUdp { get; init; }
    public bool UseTun { get; init; } = true;
    /// <summary>When set, also opens a normal proxy port. Used for tests, which run without the tunnel.</summary>
    public int? MixedPort { get; init; }
    /// <summary>Proxy port whose connections always use the main link, whatever the mode. Null for none.</summary>
    public int? MainOnlyPort { get; init; } = MihomoConfig.DefaultMainOnlyPort;
    /// <summary>Proxy port whose connections always use the phone, whatever the mode. Null for none.</summary>
    public int? PhoneOnlyPort { get; init; } = MihomoConfig.DefaultPhoneOnlyPort;
    public string HealthUrl { get; init; } = "http://cp.cloudflare.com/generate_204";
    public int HealthInterval { get; init; } = 15;
    /// <summary>Files the speed test downloads, tried in order.</summary>
    public IReadOnlyList<string> SpeedTestUrls { get; init; } = SpeedTest.DefaultUrls;
}

/// <summary>
/// Builds the mihomo configuration. It is written as JSON, which is valid YAML, so adapter names
/// and the like never need special quoting.
/// </summary>
public static class MihomoConfig
{
    public const string TunName = "Sidelink";

    // Outbounds and groups, as they appear in mihomo's API.
    public const string Main = "main";
    public const string Phone = "phone";
    public const string PerSite = "per-site";
    public const string PerConnection = "per-connection";
    public const string TcpGroup = "tcp";
    public const string UdpGroup = "udp";
    public const string QuicGroup = "quic";
    public const string DownloadGroup = "downloads";
    public const string AccountGroup = "accounts";
    /// <summary>The main link, or the phone while the main link is down.</summary>
    public const string MainFirst = "main-first";
    private const string Reject = "REJECT";

    // Ports a program can use to choose a link itself, for example to keep each of its downloads on a
    // known address. They take SOCKS5 and HTTP proxy requests, on this PC only.
    public const int DefaultMainOnlyPort = 10801;
    public const int DefaultPhoneOnlyPort = 10802;
    public const string MainOnlyListener = "only-main";
    public const string PhoneOnlyListener = "only-phone";

    /// <summary>Whether a connection came in on one of the ports that pick a link.</summary>
    public static bool IsPinned(string inbound) => inbound is MainOnlyListener or PhoneOnlyListener;

    private static readonly string[] PrivateRanges =
    [
        "10.0.0.0/8", "100.64.0.0/10", "169.254.0.0/16", "172.16.0.0/12", "192.168.0.0/16", "224.0.0.0/4",
        "255.255.255.255/32", "fc00::/7", "fe80::/10", "ff00::/8",
    ];

    // Names that need their real address: local devices, Tailscale, clocks, calls, and the check
    // Windows uses to decide whether it is online.
    private static readonly string[] RealAddressNames =
    [
        "*", "+.lan", "+.local", "+.localdomain", "+.home.arpa", "+.internal", "+.ts.net",
        "+.msftconnecttest.com", "+.msftncsi.com", "time.*.com", "+.pool.ntp.org", "stun.*.*", "stun.*.*.*",
    ];

    /// <summary>The option each selector group should be on for these settings.</summary>
    /// <param name="phoneUdp">Whether the phone app can carry UDP.</param>
    public static IReadOnlyDictionary<string, string> Selections(Settings s, bool phoneUdp)
    {
        var tcp = s.Mode switch
        {
            BalanceMode.PerSite => PerSite,
            BalanceMode.PerConnection => PerConnection,
            BalanceMode.MainOnly => Main,
            _ => Phone,
        };
        var balancing = s.Mode is BalanceMode.PerSite or BalanceMode.PerConnection;
        // The single-link modes mean what they say, so the site lists only matter while balancing.
        var result = new Dictionary<string, string>
        {
            [TcpGroup] = tcp,
            [DownloadGroup] = balancing ? PerConnection : tcp,
            [AccountGroup] = balancing ? MainFirst : tcp,
        };
        if (phoneUdp || s.PhoneSource == PhoneSource.Hotspot)
        {
            result[UdpGroup] = result[QuicGroup] = tcp;
            return result;
        }

        // An older app carries TCP only. "Phone only" then refuses UDP rather than leak it to the main
        // link, and balancing refuses QUIC so that browsers fall back to TCP, which can use both links.
        var udp = s.Mode == BalanceMode.PhoneOnly ? Reject : Main;
        result[UdpGroup] = udp;
        result[QuicGroup] = balancing ? Reject : udp;
        return result;
    }

    public static string Build(Settings s, EngineContext c)
    {
        // A link's share is how many times it appears in the group.
        var mainNames = Numbered(Main, s.MainShare);
        var phoneNames = Numbered(Phone, s.PhoneShare);
        var selections = Selections(s, c.PhoneUdp);

        var dns = c.Main is { DnsServers.Count: > 0 }
            ? c.Main.DnsServers.Select(d => (IPAddress.TryParse(d, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{d}]" : d) + $"#{Main}").ToArray()
            // With no main link, the phone has to carry lookups too. The app cannot do UDP.
            : [$"tcp://1.1.1.1#{Phone}"];

        var config = new Dictionary<string, object>
        {
            ["mode"] = "rule",
            ["log-level"] = "warning",
            ["ipv6"] = true,
            ["allow-lan"] = false,
            ["bind-address"] = "127.0.0.1",
            ["external-controller"] = $"127.0.0.1:{c.ControllerPort}",
            ["secret"] = c.Secret,
            ["find-process-mode"] = "strict",
            ["profile"] = new Dictionary<string, object> { ["store-selected"] = false, ["store-fake-ip"] = false },
            ["tun"] = new Dictionary<string, object>
            {
                ["enable"] = c.UseTun,
                ["device"] = TunName,
                ["stack"] = "mips",
                ["auto-route"] = true,
                // mihomo binds its own traffic to the real adapter, so it never re-enters the tunnel.
                ["auto-detect-interface"] = true,
                ["strict-route"] = false, // Strict blocks other adapters' DNS, which breaks Tailscale and VMs.
                ["dns-mode"] = "native",
                ["dns-hijack"] = new[] { "any:53", "tcp://any:53" },
            },
            ["dns"] = new Dictionary<string, object>
            {
                ["enable"] = true,
                ["ipv6"] = false,
                // Programs get a placeholder address, and the link that carries the connection does the real lookup.
                ["enhanced-mode"] = "fake-ip",
                ["fake-ip-range"] = "198.18.0.1/16",
                ["fake-ip-filter"] = RealAddressNames,
                ["default-nameserver"] = dns,
                ["nameserver"] = dns,
            },
            ["sniffer"] = new Dictionary<string, object>
            {
                // Recovers the site name when a program looked the address up some other way.
                ["enable"] = true,
                ["parse-pure-ip"] = true,
                ["override-destination"] = true,
                ["sniff"] = new Dictionary<string, object>
                {
                    ["TLS"] = new { ports = new[] { 443 } },
                    ["HTTP"] = new { ports = new[] { 80 } },
                    ["QUIC"] = new { ports = new[] { 443 } },
                },
                ["skip-domain"] = RealAddressNames,
            },
            ["proxies"] = mainNames.Select(n => Direct(n, c.Main))
                .Concat(phoneNames.Select(n => s.PhoneSource == PhoneSource.Hotspot
                    ? Direct(n, c.Hotspot)
                    : c.PhoneUdp
                        // Shadowsocks without encryption is just the address and then the data, and its
                        // UDP over TCP mode carries packets through the USB connection. The app speaks
                        // this as well as SOCKS5, on the same port.
                        ? new Dictionary<string, object>
                        {
                            ["name"] = n, ["type"] = "ss", ["server"] = "127.0.0.1", ["port"] = c.PhoneProxyPort,
                            ["cipher"] = "none", ["password"] = "sidelink", ["udp"] = true,
                            ["udp-over-tcp"] = true, ["udp-over-tcp-version"] = 2,
                        }
                        : new Dictionary<string, object>
                        {
                            ["name"] = n, ["type"] = "socks5", ["server"] = "127.0.0.1", ["port"] = c.PhoneProxyPort, ["udp"] = false,
                        }))
                .ToList(),
            ["proxy-groups"] = new List<object>
            {
                Balance(PerSite, "consistent-hashing"),
                Balance(PerConnection, "round-robin"),
                new Dictionary<string, object>
                {
                    ["name"] = MainFirst, ["type"] = "fallback", ["proxies"] = new[] { Main, Phone },
                    ["url"] = c.HealthUrl, ["interval"] = c.HealthInterval, ["timeout"] = 4000,
                    ["expected-status"] = "204", ["lazy"] = false, ["max-failed-times"] = 2,
                },
                Select(DownloadGroup, [PerConnection, Main, Phone]),
                Select(AccountGroup, [MainFirst, Main, Phone]),
                Select(TcpGroup, [PerSite, PerConnection, Main, Phone]),
                Select(UdpGroup, [PerSite, PerConnection, Main, Phone, Reject]),
                Select(QuicGroup, [PerSite, PerConnection, Main, Phone, Reject]),
            },
            ["rules"] = PrivateRanges.Select(r => $"{(r.Contains(':') ? "IP-CIDR6" : "IP-CIDR")},{r},{Main},no-resolve")
                .Append($"PROCESS-NAME,tailscaled.exe,{Main}")
                // Cleaned up again here, because a stray comma or bracket would change the meaning of a rule.
                .Concat((s.DownloadApps ?? SiteLists.DefaultDownloadApps).Select(SiteLists.NormalizeApp).OfType<string>()
                    .Distinct(StringComparer.OrdinalIgnoreCase).Select(a => $"AND,((NETWORK,TCP),(PROCESS-NAME,{a})),{DownloadGroup}"))
                .Concat(SiteRules(s))
                .Append($"AND,((NETWORK,UDP),(DST-PORT,443)),{QuicGroup}")
                .Append($"NETWORK,UDP,{UdpGroup}")
                .Append($"MATCH,{TcpGroup}")
                .ToList(),
        };
        if (c.MixedPort is { } port) config["mixed-port"] = port;
        // No failover here: a program that asked for one link would rather get an error than the other.
        // A port already in use only disables that listener, which mihomo logs.
        var pinned = new[] { (Name: MainOnlyListener, Port: c.MainOnlyPort, Outbound: Main), (Name: PhoneOnlyListener, Port: c.PhoneOnlyPort, Outbound: Phone) }
            .Where(l => l.Port is not null)
            .Select(l => new Dictionary<string, object>
            {
                ["name"] = l.Name, ["type"] = "mixed", ["listen"] = "127.0.0.1", ["port"] = l.Port!.Value, ["proxy"] = l.Outbound,
            })
            .ToList();
        if (pinned.Count > 0) config["listeners"] = pinned;
        return JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });

        // Selectors start on their first option, so the chosen one goes first.
        object Select(string name, string[] options) => new Dictionary<string, object>
        {
            ["name"] = name, ["type"] = "select",
            ["proxies"] = options.OrderBy(o => o != selections[name]).ToList(),
        };

        object Balance(string name, string strategy) => new Dictionary<string, object>
        {
            ["name"] = name, ["type"] = "load-balance", ["strategy"] = strategy,
            // Main comes first because mihomo uses the first entry when every link looks down.
            ["proxies"] = mainNames.Concat(phoneNames).ToList(),
            ["url"] = c.HealthUrl, ["interval"] = c.HealthInterval, ["timeout"] = 4000,
            ["expected-status"] = "204", ["lazy"] = false, ["max-failed-times"] = 2,
        };
    }

    // Download programs come before the site lists: someone who hands a download to one wants it fast,
    // even from a site on the account list.

    /// <summary>Rules for the two site lists. The most specific name wins, and accounts win a tie.</summary>
    private static IEnumerable<string> SiteRules(Settings s)
    {
        var accounts = Clean(s.AccountSites ?? SiteLists.DefaultAccounts).Select(d => (Site: d, Download: false));
        var downloads = Clean(s.DownloadSites ?? SiteLists.DefaultDownloads).Select(d => (Site: d, Download: true));
        return accounts.Concat(downloads).OrderByDescending(r => r.Site.Length).Select(r => r.Download
            // TCP only: a UDP download is a single flow, which the ordinary rules handle.
            ? $"AND,((NETWORK,TCP),(DOMAIN-SUFFIX,{r.Site})),{DownloadGroup}"
            : $"DOMAIN-SUFFIX,{r.Site},{AccountGroup}");

        static IEnumerable<string> Clean(IEnumerable<string> sites) => sites.Select(SiteLists.Normalize).OfType<string>().Distinct();
    }

    /// <summary>Which link a connection used, given its outbound's name.</summary>
    public static bool IsPhone(string outbound) => outbound == Phone || outbound.StartsWith(Phone + "-", StringComparison.Ordinal);

    private static List<string> Numbered(string name, int count) =>
        Enumerable.Range(1, count).Select(i => i == 1 ? name : $"{name}-{i}").ToList();

    private static Dictionary<string, object> Direct(string name, Adapter? adapter)
    {
        var proxy = new Dictionary<string, object> { ["name"] = name, ["type"] = "direct", ["udp"] = true };
        // A missing adapter must fail health checks, not silently fall back to the other link.
        proxy["interface-name"] = adapter?.Name ?? "sidelink-not-connected";
        return proxy;
    }

}
