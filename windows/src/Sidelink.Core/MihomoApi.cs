using System.Net.Http.Json;
using System.Text.Json;

namespace Sidelink.Core;

internal sealed record Connection(string Id, string Outbound, string Inbound);
internal sealed record Traffic(long Up, long Down, IReadOnlyList<Connection> Connections);
internal sealed record Health(bool Alive, int? LatencyMs);

/// <summary>Client for mihomo's local control API.</summary>
internal sealed class MihomoApi : IDisposable
{
    private readonly HttpClient _http;

    public MihomoApi(int port, string secret)
    {
        _http = new HttpClient(new SocketsHttpHandler { UseProxy = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
            Timeout = TimeSpan.FromSeconds(10),
        };
        _http.DefaultRequestHeaders.Authorization = new("Bearer", secret);
    }

    /// <summary>Whether the tunnel, and the proxy port if there is one, are open.</summary>
    public async Task<bool> IsReadyAsync(EngineContext context, CancellationToken ct)
    {
        try
        {
            using var json = await GetAsync("configs", ct);
            return (!context.UseTun || json.RootElement.GetProperty("tun").GetProperty("enable").GetBoolean())
                && (context.MixedPort is not { } port || json.RootElement.GetProperty("mixed-port").GetInt32() == port);
        }
        catch (HttpRequestException) { return false; }
    }

    public Task TurnTunOffAsync(CancellationToken ct) =>
        SendAsync(HttpMethod.Patch, "configs", new { tun = new { enable = false } }, ct);

    public Task ReloadAsync(string config, CancellationToken ct) =>
        SendAsync(HttpMethod.Put, "configs?force=true", new { payload = config }, ct);

    public Task SelectAsync(string group, string option, CancellationToken ct) =>
        SendAsync(HttpMethod.Put, $"proxies/{group}", new { name = option }, ct);

    public Task CloseConnectionAsync(string id, CancellationToken ct) =>
        SendAsync(HttpMethod.Delete, $"connections/{id}", null, ct);

    /// <summary>Tests every link in a group now. Needed because a dead link is otherwise only noticed at the next interval.</summary>
    public async Task TestGroupAsync(string group, string url, CancellationToken ct)
    {
        // Replies with an error when every link fails, which is a valid result here.
        using var _ = await _http.GetAsync($"group/{group}/delay?timeout=4000&expected=204&url={Uri.EscapeDataString(url)}", ct);
    }

    public async Task<Traffic> GetTrafficAsync(CancellationToken ct)
    {
        using var json = await GetAsync("connections", ct);
        var root = json.RootElement;
        var connections = root.GetProperty("connections") is { ValueKind: JsonValueKind.Array } list
            ? list.EnumerateArray().Select(c => new Connection(
                c.GetProperty("id").GetString()!, c.GetProperty("chains")[0].GetString()!,
                c.GetProperty("metadata").TryGetProperty("inboundName", out var inbound) ? inbound.GetString() ?? "" : "")).ToList()
            : [];
        return new Traffic(root.GetProperty("uploadTotal").GetInt64(), root.GetProperty("downloadTotal").GetInt64(), connections);
    }

    public async Task<Health> GetHealthAsync(string proxy, string url, CancellationToken ct)
    {
        using var json = await GetAsync($"proxies/{proxy}", ct);
        // Results are kept per test address. Before the first test the link counts as alive.
        if (!json.RootElement.GetProperty("extra").TryGetProperty(url, out var result)) return new Health(true, null);
        var last = result.GetProperty("history").EnumerateArray().LastOrDefault();
        var delay = last.ValueKind == JsonValueKind.Object ? last.GetProperty("delay").GetInt32() : 0;
        return new Health(result.GetProperty("alive").GetBoolean(), delay > 0 ? delay : null);
    }

    private async Task<JsonDocument> GetAsync(string path, CancellationToken ct) =>
        await JsonDocument.ParseAsync(await _http.GetStreamAsync(path, ct), cancellationToken: ct);

    private async Task SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        using var response = await _http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"mihomo refused {method} {path}: {await response.Content.ReadAsStringAsync(ct)}");
    }

    public void Dispose() => _http.Dispose();
}
