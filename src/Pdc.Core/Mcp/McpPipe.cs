using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pdc.Core.Mcp;

/// <summary>
/// How pdc-mcp.exe and PDC talk: one JSON object per line over a named pipe that only this Windows
/// user can open. First {"app","version"}, then {"id","tool","arguments"} answered by {"id","text","error"}.
/// Compiled into both programs.
/// </summary>
public static class McpPipe
{
    public const int MaxLine = 4 * 1024 * 1024;

    /// <summary>One name per Windows user and data folder, so a demo copy of PDC doesn't answer for the real one.</summary>
    public static string Name(string dataDir)
    {
        var who = $"{Environment.UserDomainName}\\{Environment.UserName}|{Path.GetFullPath(dataDir).TrimEnd('\\', '/')}".ToLowerInvariant();
        return "pdc-mcp-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(who)))[..16];
    }

    public static async Task WriteAsync(Stream s, JsonObject message, CancellationToken ct = default)
    {
        await s.WriteAsync(Encoding.UTF8.GetBytes(message.ToJsonString() + "\n"), ct);
        await s.FlushAsync(ct);
    }

    /// <summary>The next message, or null when the other side has gone. Throws for one that isn't JSON or is far too long.</summary>
    public static async Task<JsonObject?> ReadAsync(Reader r, CancellationToken ct = default) =>
        await r.LineAsync(ct) is { } line ? JsonNode.Parse(line) as JsonObject ?? throw new JsonException("Not a message.") : null;

    /// <summary>Reads lines, giving up on one that never ends.</summary>
    public sealed class Reader(Stream s)
    {
        private readonly byte[] _buf = new byte[16 * 1024];
        private int _at, _end;

        public async Task<string?> LineAsync(CancellationToken ct)
        {
            using var line = new MemoryStream();
            while (true)
            {
                if (_at == _end)
                {
                    (_at, _end) = (0, await s.ReadAsync(_buf, ct));
                    if (_end == 0) return null;
                }
                var nl = Array.IndexOf(_buf, (byte)'\n', _at, _end - _at);
                var upTo = nl < 0 ? _end : nl;
                line.Write(_buf, _at, upTo - _at);
                if (line.Length > MaxLine) throw new InvalidDataException("That message is too long.");
                _at = nl < 0 ? _end : nl + 1;
                if (nl >= 0) return Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length);
            }
        }
    }
}
