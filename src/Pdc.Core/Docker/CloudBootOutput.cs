using System.Text;
using System.Text.RegularExpressions;

namespace Pdc.Core.Docker;

/// <summary>
/// Reads what cloud-init prints on a new VM's serial console while it boots: its network addresses
/// ("ci-info" table) and its public SSH host keys. That gives PDC the address of a VM that has no
/// guest agent yet, and lets it check it's talking to that same VM when it connects.
/// </summary>
public sealed partial class CloudBootOutput
{
    private readonly StringBuilder _text = new();
    private readonly Decoder _utf8 = Encoding.UTF8.GetDecoder();

    public string? Ipv4 { get; private set; }
    /// <summary>"ssh-ed25519 AAAA…" lines, without the comment.</summary>
    public IReadOnlyList<string> HostKeys { get; private set; } = [];
    public string Text => _text.ToString();

    public void Saw(ReadOnlySpan<byte> bytes)
    {
        var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
        var n = _utf8.GetChars(bytes, chars, flush: false);
        _text.Append(chars, 0, n);
        var clean = Escapes().Replace(_text.ToString(), "");

        foreach (Match m in Address().Matches(clean))
        {
            var (iface, ip) = (m.Groups[1].Value, m.Groups[2].Value);
            if (iface == "lo" || iface.StartsWith("docker", StringComparison.Ordinal) || ip.StartsWith("127.") || ip.StartsWith("169.254.")) continue;
            Ipv4 = ip; // a later table (after a reboot) wins
        }
        HostKeys = HostKey().Matches(clean).Select(m => $"{m.Groups[1].Value} {m.Groups[2].Value}").Distinct().ToList();
    }

    /// <summary>known_hosts lines that pin this VM's keys to its address.</summary>
    public string KnownHosts(string address) => string.Concat(HostKeys.Select(k => $"{address} {k}\n"));

    [GeneratedRegex(@"\x1b\[[0-9;?]*[ -/]*[@-~]|\x1b[@-Z\\-_]")]
    private static partial Regex Escapes();

    // ci-info: | ens18 | True | 192.168.1.45 | 255.255.255.0 | global | bc:24:11:… |
    [GeneratedRegex(@"ci-info:\s*\|\s*([\w.@-]+)\s*\|\s*True\s*\|\s*(\d{1,3}(?:\.\d{1,3}){3})\s*\|")]
    private static partial Regex Address();

    // The end of the key must have arrived, or half a key would be pinned.
    [GeneratedRegex(@"(ssh-ed25519|ecdsa-sha2-nistp256|ssh-rsa) (AAAA[0-9A-Za-z+/]+={0,2})(?=\s)")]
    private static partial Regex HostKey();
}
