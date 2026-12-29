using System.Diagnostics;
using System.Text;
using Pdc.Core.Models;

namespace Pdc.Core.Launchers;

/// <summary>A process to start: kept as data so it can be unit tested without launching anything.</summary>
public sealed record LaunchCommand(string FileName, IReadOnlyList<string> Arguments, bool UseShellExecute = false)
{
    public ProcessStartInfo ToStartInfo()
    {
        var psi = new ProcessStartInfo(FileName) { UseShellExecute = UseShellExecute };
        if (UseShellExecute)
            psi.Arguments = string.Join(' ', Arguments.Select(QuoteArg));
        else
            foreach (var a in Arguments) psi.ArgumentList.Add(a);
        return psi;
    }

    public override string ToString() => FileName + " " + string.Join(' ', Arguments.Select(QuoteArg));

    internal static string QuoteArg(string a) =>
        a.Length > 0 && !a.Any(c => char.IsWhiteSpace(c) || c == '"') ? a : "\"" + a.Replace("\"", "\\\"") + "\"";
}

/// <summary>Where the SSH target for a node lives.</summary>
public sealed record SshTarget(string User, string Host, int Port)
{
    public bool IsRoot => User == "root";
}

/// <summary>
/// Builds command lines for native consoles: Windows Terminal + OpenSSH for shells,
/// mstsc for RDP, remote-viewer for SPICE, the default browser for the web console.
/// </summary>
public sealed class ConsoleLauncher(ToolLocator tools)
{
    public ToolLocator Tools { get; } = tools;

    /// <summary>Picks the SSH address for a node: per-node override, then cluster IP, then the profile host.</summary>
    public static SshTarget ResolveSshTarget(ServerProfile profile, string node, string? clusterIp)
    {
        var host = profile.NodeSshHosts.TryGetValue(node, out var o) && !string.IsNullOrWhiteSpace(o) ? o
            : !string.IsNullOrWhiteSpace(clusterIp) ? clusterIp
            : profile.Host;
        return new SshTarget(string.IsNullOrWhiteSpace(profile.SshUser) ? "root" : profile.SshUser, host, profile.SshPort);
    }

    /// <summary>
    /// A PVE API terminal (termproxy) in a terminal tab: pdc-term collects the session from the
    /// one-shot pipe PDC is serving. Uses the PDC login, so no SSH keys or host changes.
    /// </summary>
    public LaunchCommand ApiTerminal(string pipeName, string title) =>
        Terminal(title, [Tools.PdcTerm, "--pipe", pipeName]);

    /// <summary>Interactive shell on the node over SSH (fallback when the API shell isn't root).</summary>
    public LaunchCommand HostShell(SshTarget t, string node) =>
        Terminal($"{node}", SshArgs(t, tty: false));

    /// <summary>Root shell inside a container: ssh -t node [sudo] pct enter &lt;ctid&gt;.</summary>
    public LaunchCommand EnterContainer(SshTarget t, Guest ct) =>
        Terminal($"CT {ct.VmId} {ct.Name}".Trim(), [.. SshArgs(t, tty: true), .. Sudo(t), "pct", "enter", ct.VmId.ToString()]);

    /// <summary>Container tty console (login prompt): ssh -t node [sudo] pct console &lt;ctid&gt;.</summary>
    public LaunchCommand ContainerConsole(SshTarget t, Guest ct) =>
        Terminal($"CT {ct.VmId} console", [.. SshArgs(t, tty: true), .. Sudo(t), "pct", "console", ct.VmId.ToString()]);

    /// <summary>VM serial console: ssh -t node [sudo] qm terminal &lt;vmid&gt; (needs serial0).</summary>
    public LaunchCommand VmSerialConsole(SshTarget t, Guest vm) =>
        Terminal($"VM {vm.VmId} serial", [.. SshArgs(t, tty: true), .. Sudo(t), "qm", "terminal", vm.VmId.ToString()]);

    /// <summary>SSH straight into a guest at its own IP.</summary>
    public LaunchCommand GuestSsh(string user, string ip, string title) =>
        Terminal(title, SshArgs(new SshTarget(user, ip, 22), tty: false));

    /// <summary>A terminal tab on a Docker machine: args from DockerSsh.TerminalArgs.</summary>
    public LaunchCommand Docker(IReadOnlyList<string> args, string title) => Terminal(title, args);

    public LaunchCommand Rdp(string ip) => new(Tools.Mstsc, [$"/v:{ip}"]);

    public LaunchCommand Spice(string vvFile) =>
        new(Tools.RemoteViewer ?? throw new InvalidOperationException("remote-viewer.exe was not found. Install it with: winget install RedHat.VirtViewer"), [vvFile]);

    public static LaunchCommand Browser(string url) => new(url, [], UseShellExecute: true);

    /// <summary>URL of the PVE web console (noVNC for VMs, xterm.js for containers).</summary>
    public static string WebConsoleUrl(ServerProfile p, Guest g) =>
        g.Type == GuestType.Qemu
            ? $"{p.BaseUrl}/?console=kvm&novnc=1&vmid={g.VmId}&vmname={Uri.EscapeDataString(g.Name)}&node={g.Node}&resize=off&cmd="
            : $"{p.BaseUrl}/?console=lxc&xtermjs=1&vmid={g.VmId}&vmname={Uri.EscapeDataString(g.Name)}&node={g.Node}&cmd=";

    /// <summary>Writes a virt-viewer .vv file from spiceproxy output and returns its path.</summary>
    public static string WriteVvFile(IReadOnlyDictionary<string, string> spice, string? directory = null)
    {
        var sb = new StringBuilder("[virt-viewer]\r\n");
        foreach (var (k, v) in spice) sb.Append(k).Append('=').Append(v).Append("\r\n");
        var dir = directory ?? Path.Combine(Path.GetTempPath(), "PDC");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, $"spice-{Guid.NewGuid():N}.vv");
        File.WriteAllText(file, sb.ToString());
        return file;
    }

    public static Process? Start(LaunchCommand cmd) => Process.Start(cmd.ToStartInfo());

    /// <summary>
    /// Opens a terminal that installs the user's SSH public key on the node (creating an ed25519
    /// key first if they have none). The host password is asked for once, by ssh itself.
    /// </summary>
    public LaunchCommand SetupSshKey(SshTarget t, string node, string? scriptDirectory = null)
    {
        var dir = scriptDirectory ?? Path.Combine(Path.GetTempPath(), "PDC");
        Directory.CreateDirectory(dir);
        var script = Path.Combine(dir, $"setup-key-{Guid.NewGuid():N}.ps1");
        File.WriteAllText(script, BuildKeySetupScript(t, Tools.Ssh), new UTF8Encoding(true));
        return Terminal($"SSH key → {node}", ["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script]);
    }

    /// <summary>
    /// PowerShell 5.1 script: pick or create a key, append it to the remote authorized_keys without
    /// duplicating it, then verify key login works. On a PVE cluster root's authorized_keys is shared
    /// (/etc/pve/priv), so one run covers every node.
    /// </summary>
    public static string BuildKeySetupScript(SshTarget t, string sshExe)
    {
        static string Ps(string s) => "'" + s.Replace("'", "''") + "'";
        // Remote side: no double quotes (PowerShell 5.1 mangles them for native commands).
        const string remote =
            "umask 077; mkdir -p ~/.ssh; touch ~/.ssh/authorized_keys; t=$(mktemp); tr -d '\\r' > $t; " +
            "if grep -qxFf $t ~/.ssh/authorized_keys; then echo PDC: key already installed; " +
            "else cat $t >> ~/.ssh/authorized_keys; echo PDC: key installed; fi; rm -f $t";
        var target = $"{t.User}@{t.Host}";
        return $$"""
            $ErrorActionPreference = 'Stop'
            $ssh = {{Ps(sshExe)}}
            $target = {{Ps(target)}}
            $port = {{Ps(t.Port.ToString())}}
            $dir = Join-Path $HOME '.ssh'
            $pub = @('id_ed25519.pub','id_ecdsa.pub','id_rsa.pub') | ForEach-Object { Join-Path $dir $_ } | Where-Object { Test-Path $_ } | Select-Object -First 1
            if (-not $pub) {
                Write-Host 'No SSH key found, creating one (ed25519, no passphrase)...' -ForegroundColor Yellow
                New-Item -ItemType Directory -Force -Path $dir | Out-Null
                $keygen = if (Split-Path $ssh) { Join-Path (Split-Path $ssh) 'ssh-keygen.exe' } else { 'ssh-keygen.exe' }
                & $keygen -t ed25519 -f (Join-Path $dir 'id_ed25519') -N '""' -C "$env:USERNAME@$env:COMPUTERNAME (PDC)"
                $pub = Join-Path $dir 'id_ed25519.pub'
            }
            Write-Host "Installing $pub on $target" -ForegroundColor Cyan
            Write-Host 'Enter the host password when asked (this is the last time).' -ForegroundColor Cyan
            Get-Content $pub | & $ssh -o StrictHostKeyChecking=accept-new -p $port $target {{Ps(remote)}}
            Write-Host ''
            & $ssh -o BatchMode=yes -o ConnectTimeout=6 -p $port $target 'echo PDC: key login works on $(hostname)'
            if ($LASTEXITCODE -eq 0) { Write-Host 'Done. Shells and pct enter will no longer ask for a password.' -ForegroundColor Green }
            else { Write-Host 'Key login still fails. Check PermitRootLogin / PubkeyAuthentication in /etc/ssh/sshd_config on the host.' -ForegroundColor Red }
            Read-Host 'Press Enter to close'
            Remove-Item -LiteralPath $PSCommandPath -ErrorAction SilentlyContinue
            """;
    }

    // ------------------------------------------------------------------

    private IEnumerable<string> SshArgs(SshTarget t, bool tty)
    {
        var args = new List<string> { Tools.Ssh };
        if (tty) args.Add("-t");
        if (t.Port != 22) { args.Add("-p"); args.Add(t.Port.ToString()); }
        args.Add($"{t.User}@{t.Host}");
        return args;
    }

    private static IEnumerable<string> Sudo(SshTarget t) => t.IsRoot ? [] : ["sudo"];

    /// <summary>
    /// Opens the command in a new Windows Terminal tab, or a plain console window if wt.exe is missing.
    /// The first element of <paramref name="command"/> is the executable.
    /// </summary>
    private LaunchCommand Terminal(string title, IEnumerable<string> command)
    {
        var cmd = command.ToList();
        if (Tools.WindowsTerminal is { } wt)
        {
            // "-w 0" reuses the most recent window; ";" would split wt commands so we never pass one.
            return new LaunchCommand(wt, ["-w", "0", "new-tab", "--title", title, .. cmd]);
        }
        // UseShellExecute gives the console app its own window.
        return new LaunchCommand(cmd[0], cmd.Skip(1).ToList(), UseShellExecute: true);
    }
}
