using Pdc.Core.Models;
using Pdc.Core.Storage;

namespace Pdc.Core.Tests;

public class SpecTests
{
    [Fact]
    public void Lxc_spec_dhcp_defaults()
    {
        var p = new LxcSpec { VmId = 110, Hostname = "web", Template = "local:vztmpl/debian.tar.zst", Password = "pw" }.ToParameters();

        Assert.Equal("110", p["vmid"]);
        Assert.Equal("local-lvm:8", p["rootfs"]);
        Assert.Equal("name=eth0,bridge=vmbr0,ip=dhcp", p["net0"]);
        Assert.Equal("nesting=1", p["features"]);
        Assert.Equal("1", p["unprivileged"]);
        Assert.Null(p["ssh-public-keys"]);
    }

    [Fact]
    public void Lxc_spec_static_ip_adds_gateway()
    {
        var p = new LxcSpec { Ipv4 = "192.168.1.50/24", Gateway = "192.168.1.1" }.ToParameters();
        Assert.Equal("name=eth0,bridge=vmbr0,ip=192.168.1.50/24,gw=192.168.1.1", p["net0"]);
    }

    [Fact]
    public void Windows_vm_spec_uses_uefi_tpm_sata_and_spice()
    {
        var p = new VmSpec { VmId = 120, Name = "win", Os = VmOsKind.Windows, Iso = "local:iso/win11.iso", VirtioIso = "local:iso/virtio.iso" }.ToParameters();

        Assert.Equal("win11", p["ostype"]);
        Assert.Equal("ovmf", p["bios"]);
        Assert.StartsWith("local-lvm:1,", p["tpmstate0"]);
        Assert.Equal("local-lvm:32", p["sata0"]);
        Assert.Equal("qxl", p["vga"]);
        Assert.Equal("local:iso/virtio.iso,media=cdrom", p["ide0"]);
        Assert.Equal("order=sata0;ide2", p["boot"]);
        Assert.False(p.ContainsKey("scsi0"));
    }

    [Fact]
    public void Linux_vm_spec_uses_virtio_scsi_and_serial()
    {
        var p = new VmSpec { VmId = 121, Name = "ubuntu" }.ToParameters();
        Assert.Equal("l26", p["ostype"]);
        Assert.StartsWith("local-lvm:32", p["scsi0"]);
        Assert.Equal("socket", p["serial0"]);
        Assert.Equal("order=scsi0", p["boot"]);
    }

    [Fact]
    public void Profile_store_round_trips_without_secrets()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pdc-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ProfileStore(dir);
            var s = new AppSettings();
            s.Profiles.Add(new ServerProfile { Name = "Home", Host = "pve.lan", AuthMode = AuthMode.ApiToken, NodeSshHosts = { ["pve1"] = "10.0.0.2" } });
            store.Save(s);

            var loaded = store.Load();
            Assert.Equal("pve.lan", loaded.Profiles.Single().Host);
            Assert.Equal(AuthMode.ApiToken, loaded.Profiles.Single().AuthMode);
            Assert.Equal("10.0.0.2", loaded.Profiles.Single().NodeSshHosts["PVE1"]);
            Assert.DoesNotContain("password", File.ReadAllText(store.FilePath), StringComparison.OrdinalIgnoreCase);
        }
        finally { Directory.Delete(dir, true); }
    }
}
