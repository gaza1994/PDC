using Pdc.Core.Api;
using Pdc.Core.Models;

namespace Pdc.Core.Tests;

public class HardwareTests
{
    private static readonly Dictionary<string, string> VmCfg = new()
    {
        ["scsi0"] = "local-lvm:vm-101-disk-0,discard=on,iothread=1,size=32G,ssd=1",
        ["scsi1"] = "local-lvm:vm-101-disk-1,size=100G,backup=0",
        ["ide2"] = "local:iso/debian-13.iso,media=cdrom,size=700M",
        ["ide0"] = "none,media=cdrom",
        ["net0"] = "virtio=BC:24:11:AA:BB:CC,bridge=vmbr0,firewall=1,tag=20",
        ["unused0"] = "local-lvm:vm-101-disk-2",
        ["efidisk0"] = "local-lvm:vm-101-disk-3,efitype=4m,pre-enrolled-keys=1,size=4M",
        ["serial0"] = "socket",
        ["usb0"] = "host=1234:abcd,usb3=1",
        ["hostpci0"] = "0000:01:00,pcie=1,x-vga=1",
        ["boot"] = "order=scsi0;ide2;net0",
        ["cores"] = "4", ["sockets"] = "1", ["memory"] = "8192", ["cpu"] = "host",
        ["name"] = "web",
    };

    [Fact]
    public void Devices_are_classified_and_ordered()
    {
        var d = Hardware.Devices(GuestType.Qemu, VmCfg);
        Assert.Equal(["scsi0", "scsi1", "ide0", "ide2", "unused0", "efidisk0", "net0", "serial0", "usb0", "hostpci0"], d.Select(x => x.Key));
        Assert.Equal(HwKind.CdRom, d.Single(x => x.Key == "ide2").Kind);
        Assert.Equal("local-lvm", d[0].Storage);
        Assert.Contains("32 GiB", d[0].Summary);
        Assert.Contains("no backup", d[1].Summary);
        Assert.Equal("debian-13.iso", d.Single(x => x.Key == "ide2").Summary);
        Assert.Equal("Empty", d.Single(x => x.Key == "ide0").Summary);
        Assert.Contains("VLAN 20", d.Single(x => x.Key == "net0").Summary);
        Assert.Contains("primary GPU", d.Single(x => x.Key == "hostpci0").Summary);
    }

    [Fact]
    public void Props_round_trip_unknown_options()
    {
        var v = "local-lvm:vm-101-disk-0,discard=on,mbps_rd=100,size=32G";
        var p = PveProps.Parse(v);
        Assert.Equal(v, p.ToString());
        p["discard"] = null;
        p["cache"] = "writeback";
        Assert.Equal("local-lvm:vm-101-disk-0,mbps_rd=100,size=32G,cache=writeback", p.ToString());
    }

    [Fact]
    public void Next_free_slot()
    {
        Assert.Equal("scsi2", Hardware.NextFree(VmCfg, "scsi"));
        Assert.Equal("ide1", Hardware.NextFree(VmCfg, "ide"));
        Assert.Equal("net1", Hardware.NextFree(VmCfg, "net"));
        var full = Enumerable.Range(0, 4).ToDictionary(i => $"ide{i}", _ => "x");
        Assert.Null(Hardware.NextFree(full, "ide"));
    }

    [Fact]
    public void New_disk_drops_flags_the_bus_cannot_take()
    {
        Assert.Equal("local-lvm:32,discard=on,ssd=1,iothread=1", Hardware.NewDisk("scsi", "local-lvm", 32));
        Assert.Equal("local-lvm:32,discard=on,iothread=1", Hardware.NewDisk("virtio", "local-lvm", 32));
        Assert.Equal("local-lvm:8,discard=on,ssd=1", Hardware.NewDisk("sata", "local-lvm", 8));
        Assert.Equal("tank:50,cache=writeback,backup=0", Hardware.NewDisk("scsi", "tank", 50, "writeback", discard: false, ssd: false, iothread: false, backup: false));
    }

    [Fact]
    public void Cd_iso_swap_keeps_other_options()
    {
        Assert.Equal("none,media=cdrom", Hardware.CdRom(null));
        Assert.Equal("local:iso/a.iso,media=cdrom", Hardware.CdRom("local:iso/a.iso"));
        Assert.Equal("none,media=cdrom,size=700M", Hardware.WithIso(VmCfg["ide2"], null));
        Assert.Equal("local:iso/b.iso,media=cdrom", Hardware.WithIso("none,media=cdrom", "local:iso/b.iso"));
    }

    [Fact]
    public void Vm_nic_keeps_mac_and_unknown_options()
    {
        var edited = Hardware.VmNic(VmCfg["net0"] + ",queues=4", "virtio", "vmbr1", vlan: null, firewall: false);
        Assert.Equal("virtio=BC:24:11:AA:BB:CC,bridge=vmbr1,queues=4", edited);
        var model = Hardware.VmNic(VmCfg["net0"], "e1000", "vmbr0", 20, true);
        Assert.StartsWith("e1000=BC:24:11:AA:BB:CC,", model);
        Assert.Equal("model=virtio,bridge=vmbr0,firewall=1", Hardware.VmNic(null, "virtio", "vmbr0", null, true));
        Assert.Equal("virtio=02:00:00:00:00:01,bridge=vmbr0,link_down=1", Hardware.VmNic(null, "virtio", "vmbr0", null, false, "02:00:00:00:00:01", linkDown: true));
    }

    [Fact]
    public void Ct_nic_builds_static_and_dhcp()
    {
        Assert.Equal("name=eth0,bridge=vmbr0,ip=dhcp,ip6=auto,firewall=1",
            Hardware.CtNic(null, "eth0", "vmbr0", "dhcp", "10.0.0.1", "auto", null, null, true));
        var stat = Hardware.CtNic("name=eth0,bridge=vmbr0,hwaddr=BC:24:11:00:00:01,ip=dhcp,type=veth", "eth0", "vmbr0", "10.0.0.5/24", "10.0.0.1", null, null, 30, false);
        Assert.Equal("name=eth0,bridge=vmbr0,hwaddr=BC:24:11:00:00:01,ip=10.0.0.5/24,type=veth,gw=10.0.0.1,tag=30", stat);
    }

    [Fact]
    public void Mount_points_pci_usb_efi_tpm()
    {
        Assert.Equal("local-lvm:8,mp=/data,backup=1", Hardware.MountPoint("local-lvm:8", "/data", backup: true));
        Assert.Equal("/srv/media,mp=/media,ro=1", Hardware.MountPoint("/srv/media", "/media", readOnly: true, backup: true, isBind: true));
        Assert.Equal("0000:01:00,pcie=1,x-vga=1", Hardware.Pci("0000:01:00.0", true, true, allFunctions: true));
        Assert.Equal("0000:02:00.1,rombar=0", Hardware.Pci("0000:02:00.1", false, false, false, romBar: false));
        Assert.Equal("host=1234:abcd,usb3=1", Hardware.Usb("1234:abcd", true));
        Assert.Equal("local-lvm:1,efitype=4m,pre-enrolled-keys=1", Hardware.EfiDisk("local-lvm"));
        Assert.Equal("local-lvm:1,version=v2.0", Hardware.Tpm("local-lvm"));
    }

    [Fact]
    public void Boot_order_and_bootable()
    {
        Assert.Equal(["scsi0", "ide2", "net0"], Hardware.BootOrder(VmCfg));
        Assert.Empty(Hardware.BootOrder(new Dictionary<string, string> { ["boot"] = "cdn" }));
        Assert.Equal(["hostpci0", "ide0", "ide2", "net0", "scsi0", "scsi1", "usb0"], Hardware.Bootable(VmCfg));
        Assert.Equal("order=ide2;scsi0", Hardware.FormatBoot(["ide2", "scsi0"]));
    }

    [Fact]
    public void System_summary()
    {
        Assert.Equal("4 vCPU (1×4)  ·  host  ·  8192 MiB", Hardware.SystemSummary(GuestType.Qemu, VmCfg));
        Assert.Equal("2 cores  ·  1024 MiB memory  ·  512 MiB swap",
            Hardware.SystemSummary(GuestType.Lxc, new Dictionary<string, string> { ["cores"] = "2", ["memory"] = "1024" }));
    }

    private const string Api = "/api2/json/";

    private static (PveClient, FakeHandler) LoggedIn()
    {
        var h = new FakeHandler().On("POST", Api + "access/ticket",
            """{"data":{"ticket":"PVE:root@pam:1","CSRFPreventionToken":"csrf","username":"root@pam"}}""");
        var c = new PveClient(new ServerProfile { Host = "pve.lan", User = "root", Realm = "pam" }, h);
        c.LoginAsync("pw").GetAwaiter().GetResult();
        return (c, h);
    }

    [Fact]
    public async Task Move_disk_uses_the_right_endpoint_per_type()
    {
        var (c, h) = LoggedIn();
        h.On("POST", Api + "nodes/pve1/qemu/101/move_disk", """{"data":"UPID:pve1:1:2:3:qmmove:101:root@pam:"}""");
        h.On("POST", Api + "nodes/pve1/lxc/200/move_volume", """{"data":"UPID:pve1:1:2:3:move_volume:200:root@pam:"}""");
        var ct = TestContext.Current.CancellationToken;
        await c.MoveDiskAsync(new Guest { Type = GuestType.Qemu, VmId = 101, Node = "pve1" }, "scsi0", "tank", true, ct);
        Assert.Contains("disk=scsi0", h.Requests.Last().Body);
        Assert.Contains("delete=1", h.Requests.Last().Body);
        await c.MoveDiskAsync(new Guest { Type = GuestType.Lxc, VmId = 200, Node = "pve1" }, "mp0", "tank", false, ct);
        Assert.Contains("volume=mp0", h.Requests.Last().Body);
    }

    [Fact]
    public async Task Usb_and_pci_lists()
    {
        var (c, h) = LoggedIn();
        h.On("GET", Api + "nodes/pve1/hardware/usb", """
            {"data":[{"busnum":1,"devnum":1,"class":9,"vendid":"1d6b","prodid":"0002","product":"Hub"},
                     {"busnum":1,"devnum":3,"class":0,"vendid":"0x0781","prodid":"0x5583","manufacturer":"SanDisk","product":"Ultra Fit","usbpath":"2","speed":"5000"}]}
            """);
        h.On("GET", Api + "nodes/pve1/hardware/pci", """
            {"data":[{"id":"0000:01:00.0","class":"0x030000","vendor_name":"NVIDIA","device_name":"GA106","iommugroup":14},
                     {"id":"0000:00:1f.3","class":"0x040300","vendor_name":"Intel","device_name":"Audio","iommugroup":9}]}
            """);
        var ct = TestContext.Current.CancellationToken;
        var usb = Assert.Single(await c.GetUsbDevicesAsync("pve1", ct));
        Assert.Equal("0781:5583", usb.HostId);
        Assert.Contains("SanDisk Ultra Fit", usb.Label);
        var pci = await c.GetPciDevicesAsync("pve1", ct);
        Assert.Equal("0000:00:1f.3", pci[0].Id);
        Assert.True(pci[1].IsGpu);
        Assert.Contains("IOMMU group 14", pci[1].Label);
    }
}
