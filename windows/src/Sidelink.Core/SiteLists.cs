using System.Globalization;

namespace Sidelink.Core;

/// <summary>The sites that get special treatment while balancing. An entry covers its subdomains too.</summary>
public static class SiteLists
{
    /// <summary>Servers that only hand out large files. Pages and sign-ins are on other names.</summary>
    public static readonly IReadOnlyList<string> DefaultDownloads =
    [
        // Steam
        "steamcontent.com", "cs.steampowered.com", "steampipe.akamaized.net", "steamcdn-a.akamaihd.net",
        // Steam caches inside internet providers' networks, which Steam often prefers to its own servers
        "steam-dns.top.comcast.net",
        // Other games
        "epicgames-download1.akamaized.net", "download.epicgames.com", "fastly-download.epicgames.com",
        "egdownload.fastly-edge.com", "gog-cdn-fastly.gog.com", "assets1.xboxlive.com", "blzddist1-a.akamaihd.net",
        "level3.blizzard.com", "origin-a.akamaihd.net", "dyn.riotcdn.net",
        // Models, code and drivers
        "huggingface.co", "hf.co", "release-assets.githubusercontent.com", "objects.githubusercontent.com",
        "files.pythonhosted.org", "download.pytorch.org", "production.cloudflare.docker.com", "download.nvidia.com",
        // Windows
        "dl.delivery.mp.microsoft.com", "download.windowsupdate.com", "download.microsoft.com",
    ];

    /// <summary>Sites that may object when an account's address keeps changing, with the other names each one uses.</summary>
    public static readonly IReadOnlyList<string> DefaultAccounts =
    [
        // Google. Video links only work from the address that asked for them, so both YouTube names belong here.
        "google.com", "gmail.com", "googleapis.com", "googleusercontent.com", "gstatic.com", "youtube.com", "googlevideo.com",
        // Music, video and chat
        "spotify.com", "scdn.co", "spotifycdn.com", "discord.com", "discord.gg", "discord.media", "discordapp.com",
        "discordapp.net", "netflix.com", "nflxvideo.net", "twitch.tv", "ttvnw.net", "zoom.us", "slack.com",
        // Genealogy
        "familysearch.org", "ancestry.com", "ancestrycdn.com", "myheritage.com", "findmypast.com",
        // Microsoft and Apple
        "live.com", "microsoftonline.com", "office.com", "office365.com", "outlook.com", "apple.com", "icloud.com",
        // Social
        "facebook.com", "fbcdn.net", "instagram.com", "cdninstagram.com", "whatsapp.com", "whatsapp.net", "reddit.com",
        "x.com", "twitter.com", "linkedin.com",
        // Shopping and payments
        "amazon.com", "ebay.com", "paypal.com",
        // Work
        "steampowered.com", "steamcommunity.com", "github.com", "openai.com", "chatgpt.com", "claude.ai", "anthropic.com",
    ];

    /// <summary>
    /// Download managers, which split files into parts. Each part is its own connection, so they gain the most
    /// from both links. Motrix runs aria2 underneath, so aria2c.exe covers it.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultDownloadApps =
        ["ABDownloadManager.exe", "fdm.exe", "aria2c.exe", "IDMan.exe", "qbittorrent.exe"];

    /// <summary>Reads one program per line: a name such as fdm.exe, or a whole path to one.</summary>
    public static (IReadOnlyList<string> Apps, IReadOnlyList<string> Rejected) ParseApps(string text)
    {
        var apps = new List<string>();
        var rejected = new List<string>();
        foreach (var entry in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (NormalizeApp(entry) is not { } app) rejected.Add(entry);
            else if (!apps.Contains(app, StringComparer.OrdinalIgnoreCase)) apps.Add(app);
        }
        return (apps, rejected);
    }

    /// <summary>"C:\Tools\aria2c" becomes "aria2c.exe". Null if it cannot be a program name.</summary>
    public static string? NormalizeApp(string? entry)
    {
        var name = (entry ?? "").Trim().Trim('"');
        name = name[(name.LastIndexOfAny(['\\', '/']) + 1)..].Trim();
        if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name += ".exe";
        // Commas and brackets have a meaning in the rules, so only plain names get through.
        var valid = name.Length is > 4 and <= 128 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ' ' or '+');
        return valid ? name : null;
    }

    /// <summary>Reads one site per line. Accepts whole web addresses, and reports what it cannot use.</summary>
    public static (IReadOnlyList<string> Sites, IReadOnlyList<string> Rejected) Parse(string text)
    {
        var sites = new List<string>();
        var rejected = new List<string>();
        foreach (var entry in text.Split(['\r', '\n', ',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (Normalize(entry) is not { } site) rejected.Add(entry);
            else if (!sites.Contains(site)) sites.Add(site);
        }
        return (sites, rejected);
    }

    /// <summary>"https://www.Example.com/page" becomes "example.com". Null if it is not a site name.</summary>
    public static string? Normalize(string? entry)
    {
        var name = entry?.Trim() ?? "";
        if (name.IndexOf("://", StringComparison.Ordinal) is >= 0 and var scheme) name = name[(scheme + 3)..];
        name = name.Split('/', '?', '#')[0];
        name = name[(name.LastIndexOf('@') + 1)..].Split(':')[0];
        if (name.StartsWith("*.", StringComparison.Ordinal)) name = name[2..];
        name = name.Trim('.');
        if (name.StartsWith("www.", StringComparison.OrdinalIgnoreCase) && name.Count(c => c == '.') > 1) name = name[4..];
        try { name = new IdnMapping().GetAscii(name).ToLowerInvariant(); }
        catch (ArgumentException) { return null; }
        // Only these characters may reach the rules, where commas and brackets have a meaning.
        var valid = name.Length <= 253 && name.Contains('.') && !name.Split('.').Any(p => p.Length is 0 or > 63)
            && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')
            && !name.Split('.')[^1].All(char.IsAsciiDigit); // An IP address
        return valid ? name : null;
    }
}
