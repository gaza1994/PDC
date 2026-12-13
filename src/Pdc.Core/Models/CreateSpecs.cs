using System.Globalization;

namespace Pdc.Core.Models;

/// <summary>Inputs for POST /nodes/{node}/lxc.</summary>
public sealed class LxcSpec
{
    public int VmId { get; set; }
    public string Hostname { get; set; } = "";
    /// <summary>volid, e.g. "local:vztmpl/debian-12-standard_12.7-1_amd64.tar.zst".</summary>
    public string Template { get; set; } = "";
    public string RootStorage { get; set; } = "local-lvm";
    public int DiskGb { get; set; } = 8;
    public int Cores { get; set; } = 1;
    public int MemoryMb { get; set; } = 512;
    public int SwapMb { get; set; } = 512;
    public string Bridge { get; set; } = "vmbr0";
    /// <summary>"dhcp" or CIDR like "192.168.1.50/24".</summary>
    public string Ipv4 { get; set; } = "dhcp";
    public string? Gateway { get; set; }
    public string? Password { get; set; }
    public string? SshPublicKeys { get; set; }
    public bool Unprivileged { get; set; } = true;
    public bool Nesting { get; set; } = true;
    public bool StartAfterCreate { get; set; } = true;

    public Dictionary<string, string?> ToParameters()
    {
        var net = $"name=eth0,bridge={Bridge},ip={(string.IsNullOrWhiteSpace(Ipv4) ? "dhcp" : Ipv4)}";
        if (!string.Equals(Ipv4, "dhcp", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(Gateway))
            net += $",gw={Gateway}";
        return new Dictionary<string, string?>
        {
            ["vmid"] = I(VmId),
            ["hostname"] = Hostname,
            ["ostemplate"] = Template,
            ["rootfs"] = $"{RootStorage}:{I(DiskGb)}",
            ["cores"] = I(Cores),
            ["memory"] = I(MemoryMb),
            ["swap"] = I(SwapMb),
            ["net0"] = net,
            ["password"] = string.IsNullOrEmpty(Password) ? null : Password,
            ["ssh-public-keys"] = string.IsNullOrWhiteSpace(SshPublicKeys) ? null : SshPublicKeys.Trim(),
            ["unprivileged"] = Unprivileged ? "1" : "0",
            ["features"] = Nesting ? "nesting=1" : null,
            ["onboot"] = "0",
            ["start"] = StartAfterCreate ? "1" : "0",
        };
    }

    private static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
}

public enum VmOsKind { Linux, Windows, Other }

/// <summary>Inputs for POST /nodes/{node}/qemu.</summary>
public sealed class VmSpec
{
    public int VmId { get; set; }
    public string Name { get; set; } = "";
    public VmOsKind Os { get; set; } = VmOsKind.Linux;
    /// <summary>ISO volid, e.g. "local:iso/ubuntu-24.04-live-server-amd64.iso". Optional.</summary>
    public string? Iso { get; set; }
    /// <summary>VirtIO driver ISO volid for Windows guests. Optional.</summary>
    public string? VirtioIso { get; set; }
    public string DiskStorage { get; set; } = "local-lvm";
    public int DiskGb { get; set; } = 32;
    public int Cores { get; set; } = 2;
    public int Sockets { get; set; } = 1;
    public int MemoryMb { get; set; } = 2048;
    public string Bridge { get; set; } = "vmbr0";
    public bool QemuAgent { get; set; } = true;
    public bool StartAfterCreate { get; set; }

    public Dictionary<string, string?> ToParameters()
    {
        var p = new Dictionary<string, string?>
        {
            ["vmid"] = I(VmId),
            ["name"] = Name,
            ["cores"] = I(Cores),
            ["sockets"] = I(Sockets),
            ["memory"] = I(MemoryMb),
            ["cpu"] = "x86-64-v2-AES",
            ["scsihw"] = "virtio-scsi-single",
            ["net0"] = $"virtio,bridge={Bridge}",
            ["agent"] = QemuAgent ? "enabled=1" : null,
            ["start"] = StartAfterCreate ? "1" : "0",
        };

        if (!string.IsNullOrWhiteSpace(Iso)) p["ide2"] = $"{Iso},media=cdrom";

        if (Os == VmOsKind.Windows)
        {
            p["ostype"] = "win11";
            p["machine"] = "q35";
            p["bios"] = "ovmf";
            p["efidisk0"] = $"{DiskStorage}:1,efitype=4m,pre-enrolled-keys=1";
            p["tpmstate0"] = $"{DiskStorage}:1,version=v2.0";
            p["vga"] = "qxl";
            // Windows has no VirtIO SCSI driver until the VirtIO ISO is loaded; SATA boots out of the box.
            p["sata0"] = $"{DiskStorage}:{I(DiskGb)}";
            if (!string.IsNullOrWhiteSpace(VirtioIso)) p["ide0"] = $"{VirtioIso},media=cdrom";
            p["boot"] = string.IsNullOrWhiteSpace(Iso) ? "order=sata0" : "order=sata0;ide2";
        }
        else
        {
            p["ostype"] = Os == VmOsKind.Linux ? "l26" : "other";
            p["scsi0"] = $"{DiskStorage}:{I(DiskGb)},iothread=1,discard=on";
            p["serial0"] = "socket";
            p["boot"] = string.IsNullOrWhiteSpace(Iso) ? "order=scsi0" : "order=scsi0;ide2";
        }
        return p;
    }

    private static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
}
