using System.Text.RegularExpressions;

namespace Pdc.Core.Docker;

/// <summary>The small decisions behind adding a Docker machine you already have.</summary>
public static partial class DockerJoin
{
    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?$")] private static partial Regex Host();

    /// <summary>"192.168.1.20", "docker.lan" or either with ":2222". Null when it's none of those.</summary>
    public static (string Host, int Port)? Address(string typed)
    {
        var p = typed.Trim().Split(':');
        var port = 22;
        // It ends up in an ssh config file, so nothing but a plain name or address gets through.
        if (p.Length > 2 || !Host().IsMatch(p[0]) || (p.Length == 2 && !(int.TryParse(p[1], out port) && port is > 0 and < 65536))) return null;
        return (p[0], port);
    }

    /// <summary>The machine's SSH identity, from what <see cref="DockerScripts.LetInScript"/> printed. Null when it didn't let PDC in.</summary>
    public static IReadOnlyList<string>? HostKeys(string output)
    {
        var lines = output.Split('\n').Select(l => l.Trim()).ToList();
        var at = lines.IndexOf(DockerScripts.LetIn);
        return at < 0 ? null : lines.Skip(at + 1).Select(l => l.Split(' ')).Where(p => p.Length >= 2 && (p[0].StartsWith("ssh-", StringComparison.Ordinal) || p[0].StartsWith("ecdsa-", StringComparison.Ordinal))).Select(p => $"{p[0]} {p[1]}").ToList();
    }

    /// <summary>The address to use when a guest has several. Docker's own networks are listed too, always after the real one.</summary>
    public static string? Best(IEnumerable<string> addresses) =>
        addresses.FirstOrDefault(ip => !ip.StartsWith("127.", StringComparison.Ordinal) && !ip.StartsWith("169.254.", StringComparison.Ordinal));
}
