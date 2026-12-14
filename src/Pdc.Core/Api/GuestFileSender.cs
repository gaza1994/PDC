using Pdc.Core.Models;

namespace Pdc.Core.Api;

/// <summary>
/// Copies a file from this PC into a running VM through the QEMU guest agent, so it needs no
/// network path, SSH or shared folder. PVE takes at most 60 KiB per agent write, so bigger files go
/// in numbered parts that a command inside the guest joins into the destination and then deletes.
/// </summary>
public sealed class GuestFileSender(PveClient client)
{
    /// <summary>Bytes per write: the largest that still fits PVE's 61440-character base64 limit.</summary>
    public const int ChunkBytes = PveClient.AgentFileWriteMaxBase64 / 4 * 3;

    public static int PartsFor(long bytes) => bytes <= ChunkBytes ? 1 : (int)((bytes + ChunkBytes - 1) / ChunkBytes);

    /// <summary>The usual place to drop a file: /tmp on Linux, the public Downloads folder on Windows.</summary>
    public static string DefaultDestination(string fileName, bool windows) =>
        windows ? $@"C:\Users\Public\Downloads\{fileName}" : $"/tmp/{fileName}";

    /// <summary>
    /// Sends <paramref name="content"/> to <paramref name="destination"/> in the guest. Progress goes
    /// from 0 to 1. The destination's folder must already exist; an existing file there is replaced.
    /// </summary>
    public async Task SendAsync(Guest g, Stream content, long length, string destination, bool windows,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var parts = PartsFor(length);
        var buffer = new byte[ChunkBytes];
        if (parts == 1)
        {
            var n = await ReadChunkAsync(content, buffer, ct);
            await client.AgentFileWriteAsync(g, destination, Convert.ToBase64String(buffer, 0, n), ct);
            progress?.Report(1);
            return;
        }

        // Parts go next to nothing else: a unique prefix in the guest's temp folder.
        var id = Guid.NewGuid().ToString("N")[..12];
        var prefix = windows ? $@"C:\Windows\Temp\pdc-upload-{id}" : $"/tmp/.pdc-upload-{id}";
        try
        {
            for (var i = 0; i < parts; i++)
            {
                var n = await ReadChunkAsync(content, buffer, ct);
                await client.AgentFileWriteAsync(g, PartName(prefix, i), Convert.ToBase64String(buffer, 0, n), ct);
                progress?.Report((i + 1) / (double)(parts + 1));
            }
            var join = await client.AgentExecAsync(g, JoinCommand(prefix, destination, windows), TimeSpan.FromMinutes(5), ct);
            if (!join.Exited) throw new PveApiException(System.Net.HttpStatusCode.OK, "Joining the file's parts inside the guest didn't finish within 5 minutes.");
            if (join.ExitCode != 0 || !join.Output.Contains("PDC-OK"))
                throw new PveApiException(System.Net.HttpStatusCode.OK, $"Couldn't join the file's parts inside the guest: {(join.Error.Length > 0 ? join.Error : join.Output).Trim()}");
            progress?.Report(1);
        }
        catch
        {
            // Don't leave parts behind in the guest's temp folder.
            try { await client.AgentExecAsync(g, CleanupCommand(prefix, windows), TimeSpan.FromSeconds(30), CancellationToken.None); }
            catch { /* best effort */ }
            throw;
        }
    }

    /// <summary>Part file names: zero-padded so they sort in order.</summary>
    public static string PartName(string prefix, int index) => $"{prefix}.{index:D6}";

    /// <summary>Joins the parts in order into the destination, deletes them, and prints PDC-OK.</summary>
    public static string[] JoinCommand(string prefix, string destination, bool windows)
    {
        if (!windows)
            // Paths go as arguments ($1, $2), not into the script, so names with spaces or quotes are safe.
            return ["sh", "-c", "set -e; cat \"$1\".[0-9]* > \"$2\"; rm -f \"$1\".[0-9]*; echo PDC-OK", "sh", prefix, destination];

        static string Q(string s) => "'" + s.Replace("'", "''") + "'";
        var dir = Path.GetDirectoryName(prefix.Replace('/', '\\')) ?? @"C:\Windows\Temp";
        var name = prefix[(prefix.LastIndexOf('\\') + 1)..];
        var script =
            "$ErrorActionPreference='Stop'; " +
            $"$parts = Get-ChildItem -LiteralPath {Q(dir)} -Filter {Q(name + ".*")} | Sort-Object Name; " +
            $"$out = [IO.File]::Create({Q(destination)}); " +
            "try { foreach ($p in $parts) { $b = [IO.File]::ReadAllBytes($p.FullName); $out.Write($b, 0, $b.Length) } } finally { $out.Close() }; " +
            "$parts | Remove-Item -Force; 'PDC-OK'";
        return ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", script];
    }

    private static string[] CleanupCommand(string prefix, bool windows) => windows
        ? ["cmd.exe", "/c", $"del /q \"{prefix}.*\""]
        : ["sh", "-c", "rm -f \"$1\".[0-9]*", "sh", prefix];

    private static async Task<int> ReadChunkAsync(Stream s, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await s.ReadAsync(buffer.AsMemory(total), ct);
            if (n == 0) break;
            total += n;
        }
        return total;
    }
}
