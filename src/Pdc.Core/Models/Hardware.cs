using System.Globalization;
using System.Text.RegularExpressions;

namespace Pdc.Core.Models;

/// <summary>
/// A PVE property string such as "local-lvm:vm-101-disk-0,size=32G,discard=on", kept in order.
/// A leading bare value (the volume, or "1" for agent) is stored under the empty key "".
/// Editing keeps every option PDC doesn't know about.
/// </summary>
public sealed class PveProps
{
    private readonly List<KeyValuePair<string, string>> _items = [];

    public static PveProps Parse(string? s)
    {
        var p = new PveProps();
        if (string.IsNullOrWhiteSpace(s)) return p;
        foreach (var part in s.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var i = part.IndexOf('=');
            if (i > 0) p._items.Add(new(part[..i].Trim(), part[(i + 1)..].Trim()));
            else if (p._items.Count == 0) p._items.Add(new("", part.Trim()));
        }
        return p;
    }

    public string? this[string key]
    {
        get => _items.FirstOrDefault(kv => kv.Key == key).Value;
        set
        {
            var i = _items.FindIndex(kv => kv.Key == key);
            if (string.IsNullOrEmpty(value)) { if (i >= 0) _items.RemoveAt(i); return; }
            if (i >= 0) _items[i] = new(key, value);
            else if (key.Length == 0) _items.Insert(0, new(key, value));
            else _items.Add(new(key, value));
        }
    }

    public bool Has(string key) => _items.Any(kv => kv.Key == key);
    public IEnumerable<string> Keys => _items.Select(kv => kv.Key);

    /// <summary>The first key=value pair, e.g. "virtio=BC:24:11:..." on a VM network card.</summary>
    public KeyValuePair<string, string>? First => _items.Count > 0 ? _items[0] : null;

    public void RemoveFirst() { if (_items.Count > 0) _items.RemoveAt(0); }
    public void InsertFirst(string key, string value) => _items.Insert(0, new(key, value));

    public override string ToString() =>
        string.Join(',', _items.Select(kv => kv.Key.Length == 0 ? kv.Value : $"{kv.Key}={kv.Value}"));
}

public enum HwKind { Disk, CdRom, Unused, EfiDisk, Tpm, Net, Serial, Usb, Pci, Audio, Rng, Watchdog, RootFs, MountPoint }

/// <summary>One device line of a guest's config, ready to show.</summary>
public sealed record HwDevice(string Key, HwKind Kind, string Value, string Title, string Summary)
{
    /// <summary>The storage volume, e.g. "local-lvm:vm-101-disk-0" (disks, CDs, mount points).</summary>
    public string? Volume => PveProps.Parse(Value)[""];
    public string? Storage => Volume is { } v && v.Contains(':') ? v[..v.IndexOf(':')] : null;
    public bool IsBindMount => Kind == HwKind.MountPoint && Volume is { } v && v.StartsWith('/');
}

/// <summary>Reads a guest's devices from its config and builds new device strings.</summary>
public static partial class Hardware
{
    public static readonly string[] VmNicModels = ["virtio", "e1000", "e1000e", "rtl8139", "vmxnet3"];
    public static readonly string[] DiskBuses = ["scsi", "virtio", "sata", "ide"];

    private static readonly Dictionary<string, int> MaxIndex = new()
    {
        ["ide"] = 3, ["sata"] = 5, ["scsi"] = 30, ["virtio"] = 15, ["net"] = 31, ["serial"] = 3,
        ["usb"] = 13, ["hostpci"] = 15, ["mp"] = 255, ["unused"] = 255,
    };

    [GeneratedRegex(@"^(scsi|virtio|sata|ide)\d+$")] private static partial Regex DiskKeyRx();
    [GeneratedRegex(@"^([a-z]+)(\d+)$")] private static partial Regex KeyRx();

    public static bool IsDiskKey(string key) => DiskKeyRx().IsMatch(key);

    public static HwKind? Classify(string key, string value)
    {
        if (IsDiskKey(key)) return value.Contains("media=cdrom") ? HwKind.CdRom : HwKind.Disk;
        var m = KeyRx().Match(key);
        var prefix = m.Success ? m.Groups[1].Value : key;
        return prefix switch
        {
            "unused" => HwKind.Unused,
            "efidisk" => HwKind.EfiDisk,
            "tpmstate" => HwKind.Tpm,
            "net" => HwKind.Net,
            "serial" => HwKind.Serial,
            "usb" => HwKind.Usb,
            "hostpci" => HwKind.Pci,
            "audio" => HwKind.Audio,
            "rng" => HwKind.Rng,
            "watchdog" => HwKind.Watchdog,
            "rootfs" => HwKind.RootFs,
            "mp" => HwKind.MountPoint,
            _ => null,
        };
    }

    /// <summary>Every device in the config, in a sensible order (disks, CDs, network, the rest).</summary>
    public static IReadOnlyList<HwDevice> Devices(GuestType type, IReadOnlyDictionary<string, string> cfg)
    {
        var list = new List<HwDevice>();
        foreach (var (key, value) in cfg)
        {
            if (Classify(key, value) is not { } kind) continue;
            list.Add(new HwDevice(key, kind, value, Title(type, kind, key), Summary(type, kind, value)));
        }
        return list.OrderBy(d => d.Kind).ThenBy(d => Prefix(d.Key)).ThenBy(d => Index(d.Key)).ToList();
    }

    private static string Prefix(string key) => KeyRx().Match(key) is { Success: true } m ? m.Groups[1].Value : key;
    private static int Index(string key) => KeyRx().Match(key) is { Success: true } m ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 0;

    private static string Title(GuestType type, HwKind kind, string key) => kind switch
    {
        HwKind.Disk => $"Hard disk ({key})",
        HwKind.CdRom => $"CD/DVD drive ({key})",
        HwKind.Unused => $"Unused disk ({key})",
        HwKind.EfiDisk => "EFI disk",
        HwKind.Tpm => "TPM state",
        HwKind.Net => $"Network ({key})",
        HwKind.Serial => $"Serial port ({key})",
        HwKind.Usb => $"USB device ({key})",
        HwKind.Pci => $"PCI device ({key})",
        HwKind.Audio => "Audio device",
        HwKind.Rng => "Random number generator",
        HwKind.Watchdog => "Watchdog",
        HwKind.RootFs => "Root disk",
        HwKind.MountPoint => $"Mount point ({key})",
        _ => key,
    };

    public static string Summary(GuestType type, HwKind kind, string value)
    {
        var p = PveProps.Parse(value);
        var parts = new List<string>();
        void Add(string? s) { if (!string.IsNullOrEmpty(s)) parts.Add(s); }
        switch (kind)
        {
            case HwKind.Disk or HwKind.RootFs or HwKind.MountPoint or HwKind.Unused or HwKind.EfiDisk or HwKind.Tpm:
                Add(p[""]);
                if (kind == HwKind.MountPoint) Add(p["mp"] is { } mp ? $"→ {mp}" : null);
                Add(PrettySize(p["size"]));
                if (p["cache"] is { } c) Add($"cache={c}");
                if (p["discard"] == "on") Add("discard");
                if (p["ssd"] == "1") Add("SSD");
                if (p["iothread"] == "1") Add("IO thread");
                if (p["ro"] == "1") Add("read-only");
                if (p["backup"] == "0") Add("no backup");
                if (p["efitype"] is { } et) Add(et);
                if (p["version"] is { } tv) Add(tv);
                break;
            case HwKind.CdRom:
                var vol = p[""];
                Add(vol is null or "none" ? "Empty" : vol.Contains('/') ? vol[(vol.LastIndexOf('/') + 1)..] : vol);
                break;
            case HwKind.Net when type == GuestType.Qemu:
                if (p.First is { } first && VmNicModels.Contains(first.Key)) { Add(first.Key); Add(first.Value); }
                Add(p["bridge"]);
                if (p["tag"] is { } tag) Add($"VLAN {tag}");
                if (p["firewall"] == "1") Add("firewall");
                if (p["rate"] is { } rate) Add($"{rate} MB/s");
                if (p["link_down"] == "1") Add("disconnected");
                break;
            case HwKind.Net:
                Add(p["name"]);
                Add(p["bridge"]);
                Add(p["ip"] is { } ip ? (ip == "dhcp" ? "DHCP" : ip) : null);
                if (p["ip6"] is { } ip6) Add($"IPv6 {ip6}");
                if (p["tag"] is { } ctag) Add($"VLAN {ctag}");
                if (p["firewall"] == "1") Add("firewall");
                if (p["link_down"] == "1") Add("disconnected");
                break;
            case HwKind.Usb:
                Add(p["host"] is { } host ? $"host {host}" : null);
                Add(p["mapping"] is { } um ? $"mapping {um}" : null);
                if (p["usb3"] == "1") Add("USB 3");
                if (p["host"] is null && p["mapping"] is null) Add(value);
                break;
            case HwKind.Pci:
                Add(p[""] ?? p["host"] ?? (p["mapping"] is { } pm ? $"mapping {pm}" : null));
                if (p["pcie"] == "1") Add("PCIe");
                if (p["x-vga"] == "1") Add("primary GPU");
                if (p["rombar"] == "0") Add("no ROM-Bar");
                break;
            case HwKind.Audio:
                Add(p["device"]); Add(p["driver"]);
                break;
            case HwKind.Rng:
                Add(p["source"] ?? p[""]);
                break;
            case HwKind.Watchdog:
                Add(p["model"] ?? p[""]); Add(p["action"] is { } a ? $"on trigger: {a}" : null);
                break;
            default:
                Add(value);
                break;
        }
        return string.Join("  ·  ", parts);
    }

    /// <summary>"32G" → "32 GiB"; "512M" → "512 MiB".</summary>
    public static string? PrettySize(string? size)
    {
        if (string.IsNullOrEmpty(size)) return null;
        var unit = char.ToUpperInvariant(size[^1]);
        var num = size[..^1];
        return unit switch { 'K' => $"{num} KiB", 'M' => $"{num} MiB", 'G' => $"{num} GiB", 'T' => $"{num} TiB", _ => size };
    }

    /// <summary>First free key for a bus, e.g. "scsi1"; null when every slot is taken.</summary>
    public static string? NextFree(IReadOnlyDictionary<string, string> cfg, string prefix, int start = 0)
    {
        var max = MaxIndex.GetValueOrDefault(prefix, 31);
        for (var i = start; i <= max; i++)
            if (!cfg.ContainsKey($"{prefix}{i}")) return $"{prefix}{i}";
        return null;
    }

    // ---------------------------------------------------------------- builders

    /// <summary>A new VM disk: "local-lvm:32,discard=on,ssd=1,iothread=1".</summary>
    public static string NewDisk(string bus, string storage, int sizeGiB, string? cache = null, bool discard = true, bool ssd = true, bool iothread = true, bool backup = true)
    {
        var p = new PveProps { [""] = $"{storage}:{sizeGiB}" };
        p["cache"] = cache is "" or "default" ? null : cache;
        if (discard) p["discard"] = "on";
        if (ssd && bus is not "virtio") p["ssd"] = "1";           // virtio-blk has no ssd flag
        if (iothread && bus is "scsi" or "virtio") p["iothread"] = "1";
        if (!backup) p["backup"] = "0";
        return p.ToString();
    }

    /// <summary>"local:iso/debian.iso,media=cdrom", or an empty drive.</summary>
    public static string CdRom(string? isoVolume) => $"{(string.IsNullOrEmpty(isoVolume) ? "none" : isoVolume)},media=cdrom";

    /// <summary>Changes the ISO in a CD drive, keeping its other options.</summary>
    public static string WithIso(string cdValue, string? isoVolume)
    {
        var p = PveProps.Parse(cdValue);
        p[""] = string.IsNullOrEmpty(isoVolume) ? "none" : isoVolume;
        p["media"] = "cdrom";
        return p.ToString();
    }

    /// <summary>Sets a VM network card's fields, keeping the MAC (unless changed) and other options.</summary>
    public static string VmNic(string? existing, string model, string bridge, int? vlan, bool firewall, string? mac = null, double? rateMBs = null, bool linkDown = false)
    {
        var p = PveProps.Parse(existing);
        string? oldMac = null;
        if (p.First is { } first && VmNicModels.Contains(first.Key)) { oldMac = first.Value; p.RemoveFirst(); }
        var newMac = string.IsNullOrWhiteSpace(mac) ? oldMac : mac.Trim().ToUpperInvariant();
        if (newMac is not null) p.InsertFirst(model, newMac);
        else p.InsertFirst("model", model);
        p["bridge"] = bridge;
        p["tag"] = vlan is > 0 ? vlan.Value.ToString(CultureInfo.InvariantCulture) : null;
        p["firewall"] = firewall ? "1" : null;
        p["rate"] = rateMBs is > 0 ? rateMBs.Value.ToString(CultureInfo.InvariantCulture) : null;
        p["link_down"] = linkDown ? "1" : null;
        return p.ToString();
    }

    /// <summary>Sets a container network card. ip: "dhcp", "manual" or CIDR; ip6: "auto", "dhcp", "manual" or CIDR.</summary>
    public static string CtNic(string? existing, string name, string bridge, string? ip, string? gw, string? ip6, string? gw6, int? vlan, bool firewall, string? mac = null, bool linkDown = false)
    {
        var p = PveProps.Parse(existing);
        p["name"] = name;
        p["bridge"] = bridge;
        p["ip"] = string.IsNullOrWhiteSpace(ip) ? null : ip.Trim();
        p["gw"] = ip is "dhcp" or "manual" ? null : string.IsNullOrWhiteSpace(gw) ? null : gw.Trim();
        p["ip6"] = string.IsNullOrWhiteSpace(ip6) ? null : ip6.Trim();
        p["gw6"] = ip6 is "auto" or "dhcp" or "manual" ? null : string.IsNullOrWhiteSpace(gw6) ? null : gw6.Trim();
        p["tag"] = vlan is > 0 ? vlan.Value.ToString(CultureInfo.InvariantCulture) : null;
        p["firewall"] = firewall ? "1" : null;
        if (!string.IsNullOrWhiteSpace(mac)) p["hwaddr"] = mac.Trim().ToUpperInvariant();
        p["link_down"] = linkDown ? "1" : null;
        return p.ToString();
    }

    /// <summary>A container volume mount ("local-lvm:8,mp=/data") or bind mount ("/srv/x,mp=/data").</summary>
    public static string MountPoint(string source, string path, bool readOnly = false, bool backup = false, bool isBind = false)
    {
        var p = new PveProps { [""] = source, ["mp"] = path };
        if (readOnly) p["ro"] = "1";
        if (backup && !isBind) p["backup"] = "1";
        return p.ToString();
    }

    public static string Usb(string host, bool usb3) => usb3 ? $"host={host},usb3=1" : $"host={host}";

    public static string Pci(string id, bool pcie, bool primaryGpu, bool allFunctions, bool romBar = true)
    {
        var dev = allFunctions && id.Contains('.') ? id[..id.LastIndexOf('.')] : id;
        var p = new PveProps { [""] = dev };
        if (pcie) p["pcie"] = "1";
        if (primaryGpu) p["x-vga"] = "1";
        if (!romBar) p["rombar"] = "0";
        return p.ToString();
    }

    public static string EfiDisk(string storage, bool preEnrolledKeys = true) =>
        $"{storage}:1,efitype=4m" + (preEnrolledKeys ? ",pre-enrolled-keys=1" : "");

    public static string Tpm(string storage) => $"{storage}:1,version=v2.0";

    // ---------------------------------------------------------------- boot order

    /// <summary>Devices in boot order from "order=scsi0;ide2;net0". Empty for legacy or unset values.</summary>
    public static IReadOnlyList<string> BootOrder(IReadOnlyDictionary<string, string> cfg)
    {
        var boot = cfg.GetValueOrDefault("boot");
        var order = PveProps.Parse(boot)["order"];
        return order is null ? [] : order.Split(';', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>Devices that can be in the boot order: disks, CD drives, network cards, PCI and USB.</summary>
    public static IReadOnlyList<string> Bootable(IReadOnlyDictionary<string, string> cfg) =>
        cfg.Where(kv => Classify(kv.Key, kv.Value) is HwKind.Disk or HwKind.CdRom or HwKind.Net or HwKind.Pci or HwKind.Usb)
           .Select(kv => kv.Key).OrderBy(k => Prefix(k)).ThenBy(Index).ToList();

    public static string FormatBoot(IEnumerable<string> devices) => $"order={string.Join(';', devices)}";

    /// <summary>The "CPU and memory" line for a VM or container.</summary>
    public static string SystemSummary(GuestType type, IReadOnlyDictionary<string, string> cfg)
    {
        string? Get(string k) => cfg.TryGetValue(k, out var v) ? v : null;
        var cores = int.TryParse(Get("cores"), out var c) ? c : 1;
        var mem = Get("memory") ?? "512";
        if (type == GuestType.Lxc)
            return $"{cores} cores  ·  {mem} MiB memory  ·  {Get("swap") ?? "512"} MiB swap";
        var sockets = int.TryParse(Get("sockets"), out var s) ? s : 1;
        var cpu = PveProps.Parse(Get("cpu"))[""] ?? PveProps.Parse(Get("cpu"))["cputype"] ?? "default (kvm64 / x86-64-v2-AES)";
        var balloon = Get("balloon") switch { null => "", "0" => "  ·  no ballooning", var b => $"  ·  min {b} MiB" };
        return $"{sockets * cores} vCPU ({sockets}×{cores})  ·  {cpu}  ·  {mem} MiB{balloon}";
    }
}

/// <summary>A USB device plugged into the host (for passthrough).</summary>
public sealed record UsbDevice(string VendorId, string ProductId, string BusPort, string? Manufacturer, string? Product, int Speed)
{
    /// <summary>"1234:abcd": follows the device to any port.</summary>
    public string HostId => $"{VendorId}:{ProductId}";
    public string Label => $"{Manufacturer ?? "Unknown"} {Product ?? ""}".Trim() + $"  ({HostId}, port {BusPort})";
}

/// <summary>A PCI device on the host (for passthrough).</summary>
public sealed record PciDevice(string Id, string? Vendor, string? Device, int IommuGroup, string ClassCode)
{
    public string Label => $"{Id}  {Vendor ?? ""} {Device ?? ""}".TrimEnd() + (IommuGroup >= 0 ? $"  (IOMMU group {IommuGroup})" : "");
    public bool IsGpu => ClassCode.StartsWith("0x03", StringComparison.Ordinal);
}
