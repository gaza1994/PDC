using Pdc.Core.Api;
using Pdc.Core.Launchers;
using Pdc.Core.Models;

namespace Pdc.Core.Tests;

public class LauncherTests
{
    private static readonly ToolLocator WithWt = new() { Ssh = "ssh.exe", WindowsTerminal = "wt.exe", Mstsc = "mstsc.exe" };
    private static readonly ToolLocator NoWt = new() { Ssh = "ssh.exe", Mstsc = "mstsc.exe" };
    private static readonly Guest Ct = new() { Type = GuestType.Lxc, VmId = 101, Node = "pve1", Name = "dns" };

    [Fact]
    public void Enter_container_as_root_runs_pct_enter_in_windows_terminal()
    {
        var cmd = new ConsoleLauncher(WithWt).EnterContainer(new SshTarget("root", "10.0.0.2", 22), Ct);

        Assert.Equal("wt.exe", cmd.FileName);
        Assert.Equal(["-w", "0", "new-tab", "--title", "CT 101 dns", "ssh.exe", "-t", "root@10.0.0.2", "pct", "enter", "101"], cmd.Arguments);
    }

    [Fact]
    public void Enter_container_as_non_root_adds_sudo_and_port()
    {
        var cmd = new ConsoleLauncher(WithWt).EnterContainer(new SshTarget("gareth", "pve1.lan", 2222), Ct);

        Assert.Equal(["ssh.exe", "-t", "-p", "2222", "gareth@pve1.lan", "sudo", "pct", "enter", "101"], cmd.Arguments.Skip(5));
    }

    [Fact]
    public void Without_windows_terminal_ssh_runs_in_its_own_window()
    {
        var cmd = new ConsoleLauncher(NoWt).HostShell(new SshTarget("root", "pve1.lan", 22), "pve1");

        Assert.Equal("ssh.exe", cmd.FileName);
        Assert.True(cmd.UseShellExecute);
        Assert.Equal(["root@pve1.lan"], cmd.Arguments);
    }

    [Fact]
    public void Console_and_serial_commands()
    {
        var l = new ConsoleLauncher(WithWt);
        var t = new SshTarget("root", "h", 22);
        Assert.EndsWith("pct console 101", l.ContainerConsole(t, Ct).ToString());
        var vm = Ct with { Type = GuestType.Qemu, VmId = 200 };
        Assert.EndsWith("qm terminal 200", l.VmSerialConsole(t, vm).ToString());
        Assert.Equal("mstsc.exe /v:10.0.0.9", l.Rdp("10.0.0.9").ToString());
    }

    [Theory]
    [InlineData("pve1", "10.0.0.2", "override.lan", "override.lan")]
    [InlineData("pve1", "10.0.0.2", null, "10.0.0.2")]
    [InlineData("pve1", null, null, "cluster.lan")]
    public void Ssh_target_resolution_order(string node, string? clusterIp, string? overrideHost, string expected)
    {
        var p = new ServerProfile { Host = "cluster.lan", SshUser = "root" };
        if (overrideHost is not null) p.NodeSshHosts[node] = overrideHost;
        Assert.Equal(expected, ConsoleLauncher.ResolveSshTarget(p, node, clusterIp).Host);
    }

    [Fact]
    public void Vv_file_has_virt_viewer_section()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pdc-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var file = ConsoleLauncher.WriteVvFile(new Dictionary<string, string> { ["type"] = "spice", ["host"] = "pvespiceproxy:abc" }, dir);
            var text = File.ReadAllText(file);
            Assert.StartsWith("[virt-viewer]", text);
            Assert.Contains("type=spice", text);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Web_console_url_targets_guest()
    {
        var url = ConsoleLauncher.WebConsoleUrl(new ServerProfile { Host = "pve.lan" }, Ct with { Type = GuestType.Qemu });
        Assert.StartsWith("https://pve.lan:8006/?console=kvm&novnc=1&vmid=101", url);
    }

    [Fact]
    public void Certificate_fingerprints_compare_loosely() =>
        Assert.True(CertificatePinning.FingerprintsMatch("AB:CD:01", "abcd01"));
}

public class KeySetupTests
{
    [Fact]
    public void Script_targets_host_and_avoids_duplicate_keys()
    {
        var s = ConsoleLauncher.BuildKeySetupScript(new SshTarget("root", "10.0.0.2", 2222), @"C:\Windows\System32\OpenSSH\ssh.exe");
        Assert.Contains("$target = 'root@10.0.0.2'", s);
        Assert.Contains("$port = '2222'", s);
        Assert.Contains("grep -qxFf", s);
        Assert.Contains("tr -d ''\\r''", s); // single quotes doubled inside the PowerShell literal
        Assert.Contains("BatchMode=yes", s);
    }

    [Fact]
    public void Setup_opens_powershell_tab()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pdc-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cmd = new ConsoleLauncher(new ToolLocator { WindowsTerminal = "wt.exe" }).SetupSshKey(new SshTarget("root", "h", 22), "pve1", dir);
            Assert.Equal("wt.exe", cmd.FileName);
            Assert.Contains("powershell.exe", cmd.Arguments);
            Assert.True(File.Exists(cmd.Arguments[^1]));
        }
        finally { Directory.Delete(dir, true); }
    }
}
