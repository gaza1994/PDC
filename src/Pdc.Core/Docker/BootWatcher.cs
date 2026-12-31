using System.Net.WebSockets;
using Pdc.Core.Api;
using Pdc.Core.Models;
using Pdc.Core.Terminal;

namespace Pdc.Core.Docker;

/// <summary>Watches a new VM's serial output through the PVE API until it says what its address is.</summary>
public static class BootWatcher
{
    public static async Task<CloudBootOutput> WatchAsync(PveClient client, Guest g, TimeSpan patience, CancellationToken ct = default)
    {
        var seen = new CloudBootOutput();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(patience);
        try
        {
            while (true)
            {
                try
                {
                    var session = await client.CreateTermSessionAsync($"{PveClient.GuestPath(g)}/termproxy", "boot", ct: limit.Token);
                    await using var term = await TermProxyConnection.ConnectAsync(session, limit.Token);
                    // True once there's nothing more to wait for.
                    bool Done(ReadOnlySpan<byte> bytes)
                    {
                        var had = seen.Ipv4 is not null;
                        seen.Saw(bytes);
                        if (seen.Ipv4 is not null && seen.HostKeys.Count > 0) return true;
                        if (seen.Ipv4 is not null && !had) limit.CancelAfter(TimeSpan.FromSeconds(45)); // the keys follow shortly, or not at all
                        return false;
                    }
                    if (Done(term.InitialOutput.Span)) return seen;
                    using var pinging = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
                    var ping = Task.Run(async () =>
                    {
                        try { while (true) { await Task.Delay(15000, pinging.Token); await term.PingAsync(pinging.Token); } }
                        catch { /* the reader notices */ }
                    }, CancellationToken.None);
                    var buf = new byte[16 * 1024];
                    try
                    {
                        int n;
                        while ((n = await term.ReceiveAsync(buf, limit.Token)) > 0)
                            if (Done(buf.AsSpan(0, n))) return seen;
                    }
                    finally { pinging.Cancel(); await ping; }
                }
                catch (Exception ex) when (ex is PveApiException or IOException or WebSocketException or HttpRequestException) { /* not up yet */ }
                await Task.Delay(1000, limit.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return seen; }
    }
}
