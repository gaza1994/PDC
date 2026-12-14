using Pdc.Core.Models;

namespace Pdc.Core.Tests;

public class CloudInitTests
{
    [Fact]
    public void Ip_config_strings()
    {
        Assert.Equal("ip=dhcp,ip6=auto", CloudInit.IpConfig("dhcp", "10.0.0.1", "auto", null));
        Assert.Equal("ip=10.0.0.5/24,gw=10.0.0.1", CloudInit.IpConfig("10.0.0.5/24", "10.0.0.1", null, null));
        Assert.Equal("", CloudInit.IpConfig(null, null, "", null));
    }

    [Fact]
    public void Ssh_keys_round_trip_url_encoded()
    {
        var keys = "ssh-ed25519 AAAA+x/y= me@pc\r\nssh-rsa BBBB you@pc";
        var enc = CloudInit.EncodeKeys(keys);
        Assert.DoesNotContain(" ", enc);
        Assert.Contains("%2B", enc);
        Assert.Equal(keys.Replace("\r\n", "\n"), CloudInit.DecodeKeys(enc));
    }

    [Fact]
    public void Import_file_names_end_in_qcow2()
    {
        Assert.Equal("noble-server-cloudimg-amd64.qcow2", CloudInit.ImportFileName("https://x/noble-server-cloudimg-amd64.img"));
        Assert.Equal("a.qcow2", CloudInit.ImportFileName("https://x/a.qcow2?y=1"));
        Assert.All(CloudInit.Images, i => Assert.EndsWith(".qcow2", i.FileName));
    }

    [Fact]
    public void Vm_form_imports_the_disk_and_adds_a_drive()
    {
        var f = CloudInit.VmFromImage(120, "web", "local:import/debian.qcow2", "local-lvm", 2, 2048, "vmbr0", "gareth", "ssh-ed25519 A b", "ip=dhcp");
        Assert.Equal("local-lvm:0,import-from=local:import/debian.qcow2,discard=on,ssd=1,iothread=1", f["scsi0"]);
        Assert.Equal("local-lvm:cloudinit", f["ide2"]);
        Assert.Equal("ssh-ed25519%20A%20b", f["sshkeys"]);
        Assert.Equal("serial0", f["vga"]);
    }

    [Fact]
    public void Drive_key_finds_the_cloudinit_disk()
    {
        Assert.Equal("ide2", CloudInit.DriveKey(new Dictionary<string, string> { ["scsi0"] = "local-lvm:vm-1-disk-0", ["ide2"] = "local-lvm:vm-1-cloudinit,media=cdrom" }));
        Assert.Null(CloudInit.DriveKey(new Dictionary<string, string> { ["scsi0"] = "x" }));
    }
}
