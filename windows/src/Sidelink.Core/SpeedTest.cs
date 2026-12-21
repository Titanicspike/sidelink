using System.Diagnostics;
using System.Net;

namespace Sidelink.Core;

/// <summary>
/// Measures one link's download speed through its pinned proxy port, so the result is that link alone
/// whatever the mode. Several connections at once, because one connection rarely fills a link.
/// </summary>
public static class SpeedTest
{
    /// <summary>Large files on fast servers. Tried in order until one answers.</summary>
    public static readonly IReadOnlyList<string> DefaultUrls =
    [
        "https://ash-speed.hetzner.com/1GB.bin",
        "https://hil-speed.hetzner.com/1GB.bin",
        "https://proof.ovh.net/files/1Gb.dat",
    ];

    /// <summary>Returns the download speed in bits per second.</summary>
    public static async Task<double> RunAsync(int proxyPort, IReadOnlyList<string> urls, TimeSpan duration, int connections, CancellationToken ct)
    {
        using var http = new HttpClient(new SocketsHttpHandler
        {
            Proxy = new WebProxy($"http://127.0.0.1:{proxyPort}"),
            UseProxy = true,
            MaxConnectionsPerServer = connections,
            PooledConnectionLifetime = TimeSpan.Zero, // Each request opens a new connection, so the test sees a fresh one.
        })
        { Timeout = Timeout.InfiniteTimeSpan };

        var url = await FirstWorkingAsync(http, urls, ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        long bytes = 0;
        var watch = Stopwatch.StartNew();
        var workers = Enumerable.Range(0, connections).Select(_ => Task.Run(async () =>
        {
            var buffer = new byte[64 * 1024];
            // A file that ends before the time is up is fetched again.
            while (!stop.IsCancellationRequested)
            {
                using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, stop.Token);
                response.EnsureSuccessStatusCode();
                await using var body = await response.Content.ReadAsStreamAsync(stop.Token);
                int n;
                while ((n = await body.ReadAsync(buffer, stop.Token)) > 0) Interlocked.Add(ref bytes, n);
            }
        }, stop.Token)).ToList();

        // The first moments are connection setup and TCP ramping up, which would understate the link.
        var warmUp = duration / 4;
        var start = (Bytes: 0L, Time: TimeSpan.Zero);
        var failed = Task.WhenAny(workers);
        if (await Task.WhenAny(failed, Task.Delay(warmUp, ct)) != failed)
        {
            start = (Interlocked.Read(ref bytes), watch.Elapsed);
            await Task.WhenAny(failed, Task.Delay(duration - warmUp, ct));
        }
        var end = (Bytes: Interlocked.Read(ref bytes), Time: watch.Elapsed);
        await stop.CancelAsync();
        // Ends the test with the first real error, unless some data got through anyway.
        var errors = new List<Exception>();
        foreach (var w in workers)
        {
            try { await w; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception e) { errors.Add(e); }
        }
        ct.ThrowIfCancellationRequested();
        if (end.Bytes == 0 && errors.Count > 0) throw errors[0];
        var seconds = (end.Time - start.Time).TotalSeconds;
        return seconds > 0 ? (end.Bytes - start.Bytes) * 8 / seconds : 0;
    }

    private static async Task<string> FirstWorkingAsync(HttpClient http, IReadOnlyList<string> urls, CancellationToken ct)
    {
        Exception? last = null;
        foreach (var url in urls)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Head, url);
                using var response = await http.SendAsync(request, timeout.Token);
                if (response.IsSuccessStatusCode) return url;
                last = new HttpRequestException($"{new Uri(url).Host} answered {(int)response.StatusCode}.");
            }
            catch (Exception e) when (e is HttpRequestException || (e is OperationCanceledException && !ct.IsCancellationRequested))
            {
                last = e is OperationCanceledException ? new TimeoutException($"{new Uri(url).Host} did not answer.") : e;
            }
        }
        throw new HttpRequestException($"No test server could be reached through this link. {last?.Message}", last);
    }
}
