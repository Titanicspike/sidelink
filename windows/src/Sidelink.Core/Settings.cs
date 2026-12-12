using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sidelink.Core;

[JsonConverter(typeof(JsonStringEnumConverter<BalanceMode>))]
public enum BalanceMode
{
    /// <summary>Spread sites over both links, keeping each site on one of them.</summary>
    PerSite,
    /// <summary>Spread every connection over both links in turn.</summary>
    PerConnection,
    MainOnly,
    PhoneOnly,
}

[JsonConverter(typeof(JsonStringEnumConverter<PhoneSource>))]
public enum PhoneSource
{
    /// <summary>The Sidelink iOS app, over usbmux.</summary>
    App,
    /// <summary>Personal Hotspot over USB, which Windows sees as a network adapter.</summary>
    Hotspot,
}

public sealed record Settings
{
    public BalanceMode Mode { get; init; } = BalanceMode.PerSite;
    /// <summary>Connections sent to the main link for every <see cref="PhoneShare"/> sent to the phone.</summary>
    public int MainShare { get; init; } = 1;
    public int PhoneShare { get; init; } = 1;
    /// <summary>Name of the network adapter to use, or null to pick one automatically.</summary>
    public string? MainAdapter { get; init; }
    public PhoneSource PhoneSource { get; init; } = PhoneSource.App;
    public int PhonePort { get; init; } = 47080;
    /// <summary>Sites whose connections always take turns on both links. Null means the built-in list, so it can improve with updates.</summary>
    public IReadOnlyList<string>? DownloadSites { get; init; }
    /// <summary>Sites that stay on the main link. Null means the built-in list.</summary>
    public IReadOnlyList<string>? AccountSites { get; init; }
    /// <summary>Programs whose connections always take turns on both links, whatever the site. Null means the built-in list.</summary>
    public IReadOnlyList<string>? DownloadApps { get; init; }

    public static Settings Load(string path)
    {
        try { return (JsonSerializer.Deserialize<Settings>(File.ReadAllText(path)) ?? new()).Valid(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Written beside the original first, so a crash cannot leave half a file.
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    private Settings Valid() => this with
    {
        MainShare = Math.Clamp(MainShare, 1, 8),
        PhoneShare = Math.Clamp(PhoneShare, 1, 8),
        // The file can be edited by hand, and these end up in mihomo's rules.
        DownloadSites = DownloadSites?.Select(SiteLists.Normalize).OfType<string>().Distinct().ToList(),
        AccountSites = AccountSites?.Select(SiteLists.Normalize).OfType<string>().Distinct().ToList(),
        DownloadApps = DownloadApps?.Select(SiteLists.NormalizeApp).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        PhonePort = PhonePort is >= 1024 and <= 65535 ? PhonePort : 47080,
    };
}
