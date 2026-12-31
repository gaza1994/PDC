using Pdc.Core.Api;
using Pdc.Core.Models;

namespace Pdc.Core.Mcp;

/// <summary>
/// Runs a script in a Linux VM through its guest agent. The agent only hands over output once the script has
/// ended, so it's kept in a file in the VM meanwhile and PDC reads that. Without the file it still runs.
/// </summary>
public static class VmRun
{
    /// <summary>More than this and it's no longer read while it runs: the agent sends the whole file each time.</summary>
    private const int MostLive = 1_000_000;

    /// <summary>$1 is the file, which only root can read and which goes when the script ends. $2 is the script, just as it was approved.</summary>
    internal const string Wrapper =
        "u=$(umask); umask 077; if ! (set -C; : > \"$1\") 2>/dev/null; then umask \"$u\"; exec /bin/sh -c \"$2\"; fi; " +
        "(umask \"$u\"; exec /bin/sh -c \"$2\") > \"$1\" 2>&1; r=$?; cat \"$1\"; rm -f \"$1\"; exit \"$r\"";

    public static async Task<AgentExecResult> RunAsync(PveClient client, Guest g, string script, TimeSpan patience, Action<string> seen, TimeSpan every, CancellationToken ct)
    {
        var file = $"/tmp/.pdc-{Guid.NewGuid():N}";
        var text = "";
        var work = client.AgentExecAsync(g, ["/bin/sh", "-c", Wrapper, "sh", file, script], patience, ct);
        var misses = 0;
        while (misses < 3 && text.Length < MostLive && await Task.WhenAny(work, Task.Delay(every, ct)) != work)
        {
            try
            {
                var r = await client.GetAsync($"nodes/{PveClient.Seg(g.Node)}/qemu/{g.VmId}/agent/file-read", new Dictionary<string, string?> { ["file"] = file }, ct);
                misses = 0;
                if (r.TryGetProperty("content", out var c) && c.GetString() is { } now && now.Length > text.Length) seen(text = now);
            }
            // Not there yet, just gone, or this sign-in may not read files.
            catch (Exception ex) when (ex is PveApiException or HttpRequestException) { misses++; }
        }
        var done = await work;
        // Given up on: what it had printed is worth having.
        return done.Exited ? done : done with { Output = text };
    }
}
