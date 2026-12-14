namespace Pdc.Core.Models;

/// <summary>A well-known cloud image to start VMs from.</summary>
public sealed record CloudImage(string Name, string Url, string FileName, string OsType = "l26");

/// <summary>Cloud-init helpers: ipconfig strings, SSH key encoding, the image catalogue and the create form.</summary>
public static class CloudInit
{
    public static readonly IReadOnlyList<CloudImage> Images =
    [
        new("Debian 13 (Trixie)", "https://cloud.debian.org/images/cloud/trixie/latest/debian-13-genericcloud-amd64.qcow2", "debian-13-genericcloud-amd64.qcow2"),
        new("Debian 12 (Bookworm)", "https://cloud.debian.org/images/cloud/bookworm/latest/debian-12-genericcloud-amd64.qcow2", "debian-12-genericcloud-amd64.qcow2"),
        new("Ubuntu 24.04 LTS (Noble)", "https://cloud-images.ubuntu.com/noble/current/noble-server-cloudimg-amd64.img", "noble-server-cloudimg-amd64.qcow2"),
        new("Ubuntu 22.04 LTS (Jammy)", "https://cloud-images.ubuntu.com/jammy/current/jammy-server-cloudimg-amd64.img", "jammy-server-cloudimg-amd64.qcow2"),
        new("Rocky Linux 9", "https://dl.rockylinux.org/pub/rocky/9/images/x86_64/Rocky-9-GenericCloud-Base.latest.x86_64.qcow2", "Rocky-9-GenericCloud-Base.latest.x86_64.qcow2"),
        new("AlmaLinux 9", "https://repo.almalinux.org/almalinux/9/cloud/x86_64/images/AlmaLinux-9-GenericCloud-latest.x86_64.qcow2", "AlmaLinux-9-GenericCloud-latest.x86_64.qcow2"),
    ];

    /// <summary>A file name the import content type accepts (.qcow2), from any URL.</summary>
    public static string ImportFileName(string url)
    {
        var name = Uri.TryCreate(url, UriKind.Absolute, out var u) ? Path.GetFileName(u.AbsolutePath) : Path.GetFileName(url);
        if (string.IsNullOrEmpty(name)) name = "cloud-image";
        var ext = Path.GetExtension(name).ToLowerInvariant();
        return ext is ".qcow2" or ".raw" or ".vmdk" ? name : Path.GetFileNameWithoutExtension(name) + ".qcow2";
    }

    /// <summary>"ip=dhcp,ip6=auto" or "ip=10.0.0.5/24,gw=10.0.0.1". v4/v6: "dhcp", "auto" (v6 only), CIDR, or empty for none.</summary>
    public static string IpConfig(string? v4, string? gw, string? v6, string? gw6)
    {
        var p = new PveProps();
        if (!string.IsNullOrWhiteSpace(v4)) p["ip"] = v4.Trim();
        if (v4 is not null && v4.Contains('/') && !string.IsNullOrWhiteSpace(gw)) p["gw"] = gw.Trim();
        if (!string.IsNullOrWhiteSpace(v6)) p["ip6"] = v6.Trim();
        if (v6 is not null && v6.Contains('/') && !string.IsNullOrWhiteSpace(gw6)) p["gw6"] = gw6.Trim();
        return p.ToString();
    }

    /// <summary>PVE stores SSH keys URL-encoded.</summary>
    public static string EncodeKeys(string keys) => Uri.EscapeDataString(keys.Replace("\r\n", "\n").Trim());
    public static string DecodeKeys(string stored) => Uri.UnescapeDataString(stored);

    /// <summary>The cloud-init drive's key, if the VM has one (e.g. "ide2" with "local-lvm:vm-101-cloudinit").</summary>
    public static string? DriveKey(IReadOnlyDictionary<string, string> cfg) =>
        cfg.FirstOrDefault(kv => Hardware.IsDiskKey(kv.Key) && kv.Value.Contains("cloudinit", StringComparison.Ordinal)).Key;

    /// <summary>The POST nodes/{n}/qemu form for a VM booting from an imported cloud image.</summary>
    public static Dictionary<string, string?> VmFromImage(int vmid, string name, string importVolume, string diskStorage, int cores, int memoryMiB,
        string bridge, string? user, string? sshKeys, string ipConfig, string osType = "l26")
        => new()
        {
            ["vmid"] = vmid.ToString(),
            ["name"] = name,
            ["ostype"] = osType,
            ["cores"] = cores.ToString(),
            ["memory"] = memoryMiB.ToString(),
            ["cpu"] = "host",
            ["agent"] = "1",
            ["scsihw"] = "virtio-scsi-single",
            ["scsi0"] = $"{diskStorage}:0,import-from={importVolume},discard=on,ssd=1,iothread=1",
            ["ide2"] = $"{diskStorage}:cloudinit",
            ["boot"] = "order=scsi0",
            ["serial0"] = "socket",
            ["vga"] = "serial0",
            ["net0"] = $"virtio,bridge={bridge}",
            ["ciuser"] = string.IsNullOrWhiteSpace(user) ? null : user.Trim(),
            ["sshkeys"] = string.IsNullOrWhiteSpace(sshKeys) ? null : EncodeKeys(sshKeys),
            ["ipconfig0"] = ipConfig,
        };
}
