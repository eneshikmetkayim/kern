using System.Net;
using System.Net.Sockets;

namespace SentinelDriver.Core.Services;

/// <summary>
/// Ephemeral local 127.0.0.1 HTTP loopback server serving deterministic throttled byte streams
/// for safe read-only verification of real HTTP streaming downloads, speed/ETA, pause/resume,
/// and SHA-256 verification without touching external servers or host OS drivers.
/// </summary>
public sealed class DryRunLoopbackServer : IDisposable
{
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;

    public string BaseUrl { get; }

    public DryRunLoopbackServer(int payloadBytes = 3 * 1024 * 1024, int chunkDelayMs = 35)
    {
        int port = FindFreePort();
        BaseUrl = $"http://127.0.0.1:{port}/";
        _listener = new HttpListener();
        _listener.Prefixes.Add(BaseUrl);
        _listener.Start();
        _acceptLoop = Task.Run(() => ServeLoopAsync(payloadBytes, chunkDelayMs, _cts.Token));
    }

    public string GetPackageUrl(string fileName) => $"{BaseUrl}{Uri.EscapeDataString(fileName)}";

    private async Task ServeLoopAsync(int defaultBytes, int chunkDelayMs, CancellationToken ct)
    {
        var chunk = new byte[65536];
        for (int i = 0; i < chunk.Length; i++)
            chunk[i] = (byte)((i * 31 + 17) & 0xFF);

        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync().WaitAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                break;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    int total = defaultBytes;
                    if (int.TryParse(ctx.Request.QueryString["bytes"], out int qBytes) && qBytes > 0)
                        total = Math.Clamp(qBytes, 1024, 32 * 1024 * 1024);
                    int delay = chunkDelayMs;
                    if (int.TryParse(ctx.Request.QueryString["delay"], out int qDelay) && qDelay >= 0)
                        delay = Math.Clamp(qDelay, 0, 500);

                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/octet-stream";
                    ctx.Response.ContentLength64 = total;

                    int sent = 0;
                    while (sent < total && !ct.IsCancellationRequested)
                    {
                        int toSend = Math.Min(chunk.Length, total - sent);
                        await ctx.Response.OutputStream.WriteAsync(chunk.AsMemory(0, toSend), ct).ConfigureAwait(false);
                        sent += toSend;
                        if (delay > 0 && sent < total)
                            await Task.Delay(delay, ct).ConfigureAwait(false);
                    }
                    ctx.Response.OutputStream.Close();
                }
                catch
                {
                    try { ctx.Response.Abort(); } catch { }
                }
            }, ct);
        }
    }

    private static int FindFreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); _listener.Close(); } catch { }
        try { _acceptLoop.Wait(500); } catch { }
        _cts.Dispose();
    }
}
