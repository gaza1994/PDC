using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using Pdc.Core.Api;
using Pdc.Core.Docker;
using Pdc.Core.Models;
using Pdc.Core.Terminal;

namespace Pdc.Core.Mcp;

/// <summary>Code is null when it hadn't finished in time.</summary>
public sealed record LxcRunResult(int? Code, string Output);

/// <summary>
/// Runs a script in an LXC container. PVE has no API for that, so PDC opens the host's own terminal
/// (as root, like "Host shell") and has it run "pct exec". What's typed on the host is written here
/// and nothing in the script can add to it: the script travels as base64.
/// </summary>
public static partial class LxcRun
{
    [GeneratedRegex(@"\x1b\[[0-9;?]*[ -/]*[@-~]|\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)|\x1b[()][0-9A-Za-z]|\x1b[0-?@-Z\\-_]")] private static partial Regex Escapes();

    /// <summary>
    /// The lines to type. They don't end with "exit": when its shell goes, the node's terminal drops whatever
    /// it hadn't passed on yet, which is the end mark. PDC hangs up once it has seen that, and the shell goes with it.
    /// mark makes the start and end findable; it's typed in two halves so the echo can't be mistaken for it.
    /// </summary>
    internal static string Typed(int vmid, string script, string mark)
    {
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(script.ReplaceLineEndings("\n")));
        var sb = new StringBuilder(" unset HISTFILE; stty -echo; PS2=; f=$(mktemp)\n cat > $f <<'PDCEND'\n");
        for (var i = 0; i < b64.Length; i += 500) sb.Append(b64.AsSpan(i, Math.Min(500, b64.Length - i))).Append('\n');
        sb.Append("PDCEND\n");
        sb.Append($" printf '\\n%s%s\\n' PDCB {mark}; base64 -d $f | pct exec {vmid} -- {DockerStacks.RunScript} 2>&1; r=$?; rm -f $f; printf '\\n%s%s:%s:\\n' PDCE {mark} $r\n");
        return sb.ToString();
    }

    /// <summary>What was printed between the marks, and the exit code once the end is there. Null before it starts.</summary>
    internal static LxcRunResult? Read(string seen, string mark)
    {
        var start = seen.IndexOf("PDCB" + mark, StringComparison.Ordinal);
        if (start < 0) return null;
        start += 4 + mark.Length;
        var end = seen.IndexOf("PDCE" + mark + ":", start, StringComparison.Ordinal);
        var code = end < 0 ? null : Regex.Match(seen[(end + 5 + mark.Length)..], @"^(\d+):") is { Success: true } m ? int.Parse(m.Groups[1].Value) : (int?)null;
        var text = Escapes().Replace(seen[start..(end < 0 ? seen.Length : end)], "");
        // Every terminal on the way adds a \r to a line's end, so there can be several. Any other \r means that
        // what follows is written over the line, as progress is.
        text = Regex.Replace(text, @"\r+\n", "\n");
        return new(code, Regex.Replace(text, @"[^\n]*\r(?=[^\r\n])", "").Trim('\n', '\r'));
    }

    /// <summary>The newest part of what it has printed so far, without half an end mark.</summary>
    internal static string? Live(string seen, string mark)
    {
        var start = seen.IndexOf("PDCB" + mark, StringComparison.Ordinal);
        if (start < 0) return null;
        start += 4 + mark.Length;
        // From a whole line, so a colour code isn't cut in two.
        if (seen.Length - start > 60_000) start = seen.IndexOf('\n', seen.Length - 60_000) is >= 0 and var line ? line : seen.Length - 60_000;
        var text = Read($"PDCB{mark}{seen[start..]}", mark)!.Output;
        return text.LastIndexOf("PDCE", StringComparison.Ordinal) is >= 0 and var half && ("PDCE" + mark + ":").StartsWith(text[half..], StringComparison.Ordinal) ? text[..half].TrimEnd('\n') : text;
    }

    /// <param name="live">Gets what has been printed so far, a few times a second while there's more.</param>
    public static async Task<LxcRunResult> RunAsync(PveClient client, Guest g, string script, TimeSpan patience, Action<string>? live = null, CancellationToken ct = default)
    {
        if (!client.HasRootShell) throw new McpProblem("Running commands in a container goes through the host's shell, and PDC is only allowed to do that when it's signed in as root@pam.");
        var mark = Guid.NewGuid().ToString("N");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(patience);
        var seen = new StringBuilder();
        LxcRunResult? got = null;
        try
        {
            var session = await client.CreateTermSessionAsync($"nodes/{PveClient.Seg(g.Node)}/termproxy", "run", ct: limit.Token);
            await using var term = await TermProxyConnection.ConnectAsync(session, limit.Token);
            var utf8 = Encoding.UTF8.GetDecoder();
            void Saw(ReadOnlySpan<byte> bytes)
            {
                var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
                lock (seen) seen.Append(chars, 0, utf8.GetChars(bytes, chars, false));
            }
            Saw(term.InitialOutput.Span);
            await term.ResizeAsync(200, 50, limit.Token);
            using var typing = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
            var type = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(700, typing.Token); // let the shell put its prompt up
                    // A line at a time: a terminal can only hold so much that hasn't been read yet.
                    foreach (var line in Typed(g.VmId, script, mark).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    {
                        await term.SendInputAsync(line + "\r", typing.Token);
                        await Task.Delay(15, typing.Token);
                    }
                    while (true) { await Task.Delay(15000, typing.Token); await term.PingAsync(typing.Token); }
                }
                catch { /* the reader notices */ }
            }, CancellationToken.None);
            async Task Tell()
            {
                var told = 0;
                try
                {
                    while (true)
                    {
                        await Task.Delay(300, typing.Token);
                        string? now = null;
                        lock (seen) if (seen.Length != told) (now, told) = (seen.ToString(), seen.Length);
                        if (now is not null && Live(now, mark) is { Length: > 0 } text) live(text);
                    }
                }
                catch (OperationCanceledException) { /* it's over */ }
            }
            var telling = live is null ? Task.CompletedTask : Tell();
            var buf = new byte[16 * 1024];
            try
            {
                int n;
                while ((n = await term.ReceiveAsync(buf, limit.Token)) > 0)
                {
                    Saw(buf.AsSpan(0, n));
                    if (seen.Length > 4_000_000) throw new McpProblem("It printed more than PDC can take in, so it was stopped.");
                    // Only the end is worth searching each time.
                    if (seen.ToString(Math.Max(0, seen.Length - n - 100), Math.Min(seen.Length, n + 100)).Contains("PDCE" + mark, StringComparison.Ordinal) && (got = Read(seen.ToString(), mark))?.Code is not null) break;
                }
            }
            finally { typing.Cancel(); await type; await telling; }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(null, Read(seen.ToString(), mark)?.Output ?? ""); }
        catch (WebSocketException ex) { throw new McpProblem($"The connection to the host's shell broke: {ex.Message}"); }
        got ??= Read(seen.ToString(), mark);
        return got is { Code: not null } ? got : throw new McpProblem("The host's shell closed before PDC saw the script finish. It may have worked, or stopped part way.", got is null ? null : McpLook.Log(got.Output));
    }
}
