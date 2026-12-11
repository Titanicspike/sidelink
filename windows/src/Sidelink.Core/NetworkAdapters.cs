using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Sidelink.Core;

public sealed record Adapter(string Name, string Description, bool IsWireless, IReadOnlyList<string> DnsServers)
{
    public bool SameAs(Adapter? other) =>
        other is not null && Name == other.Name && DnsServers.SequenceEqual(other.DnsServers);
}

public static class NetworkAdapters
{
    private const string AppleHotspot = "Apple Mobile Device Ethernet";

    // VPNs and tunnels, which run on top of a real connection rather than being one.
    private static readonly string[] Tunnels =
        ["Wintun", "WireGuard", "NordLynx", "Tailscale", "ZeroTier", "TAP-", "OpenVPN", "AnyConnect", "Meta Tunnel", "Sidelink"];

    /// <summary>Adapters that can be the main connection, best first: wired before wireless.</summary>
    public static IReadOnlyList<Adapter> Candidates() => Connected()
        .Where(n => !Mentions(n, AppleHotspot) && !Tunnels.Any(t => Mentions(n, t)))
        .Select(ToAdapter)
        .OrderBy(a => a.IsWireless)
        .ToList();

    public static Adapter? Main(string? preferred)
    {
        var all = Candidates();
        return all.FirstOrDefault(a => a.Name == preferred) ?? all.FirstOrDefault();
    }

    public static Adapter? Hotspot() => Connected().Where(n => Mentions(n, AppleHotspot)).Select(ToAdapter).FirstOrDefault();

    /// <summary>A VPN that is on now, or null. Tailscale is left out because it only carries its own addresses.</summary>
    public static string? ActiveVpn() => NetworkInterface.GetAllNetworkInterfaces()
        .FirstOrDefault(n => n.OperationalStatus == OperationalStatus.Up
            && !Mentions(n, "Tailscale") && !Mentions(n, "ZeroTier") && !Mentions(n, "Sidelink") && Tunnels.Any(t => Mentions(n, t)))?.Name;

    private static IEnumerable<NetworkInterface> Connected() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up
            && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            // Virtual machine networks have no gateway, so this leaves them out.
            && n.GetIPProperties().GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any) && !g.Address.Equals(IPAddress.IPv6Any)));

    private static bool Mentions(NetworkInterface n, string text) =>
        n.Description.Contains(text, StringComparison.OrdinalIgnoreCase) || n.Name.Contains(text, StringComparison.OrdinalIgnoreCase);

    private static Adapter ToAdapter(NetworkInterface n) => new(
        n.Name, n.Description, n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211,
        n.GetIPProperties().DnsAddresses
            // Scoped and site-local IPv6 servers cannot be written portably in a config file.
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork || a is { IsIPv6LinkLocal: false, IsIPv6SiteLocal: false })
            .Select(a => a.ToString()).Distinct().ToList());
}
