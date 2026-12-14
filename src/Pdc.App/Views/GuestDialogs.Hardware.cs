using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pdc.Core.Models;

namespace Pdc.App.Views;

/// <summary>
/// Hardware dialogs (VM devices, container resources). Most return the config changes to make,
/// or null when cancelled; the Hardware tab sends them with the config digest.
/// Move and resize run as tasks themselves.
/// </summary>
public static partial class GuestDialogs
{
    private static readonly string[] CacheModes = ["default", "none", "writethrough", "writeback", "directsync", "unsafe"];
    private static readonly string[] CpuTypes = ["host", "x86-64-v2-AES", "x86-64-v3", "x86-64-v4", "kvm64", "qemu64", "max"];

    private static readonly (string Value, string Label)[] Displays =
    [
        ("", "Default"), ("std", "Standard VGA"), ("qxl", "SPICE (qxl)"), ("qxl2", "SPICE dual monitor (qxl2)"),
        ("virtio", "VirtIO-GPU"), ("virtio-gl", "VirtIO-GPU with 3D (virgl)"), ("vmware", "VMware compatible"),
        ("serial0", "Serial terminal 0"), ("none", "None"),
    ];

    private static CheckBox Check(string text, bool on) => new() { Content = text, IsChecked = on };
    private static TextBlock Hint(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12,
        Style = (Style)Application.Current.Resources["PdcLabel"],
    };

    private static async Task<bool> ShowFormAsync(XamlRoot root, string title, Panel form, string primary)
        => await FormDialog(root, title, form, primary).ShowAsync() == ContentDialogResult.Primary;

    private static async Task FillStoragesAsync(ComboBox box, string node, string content, string? preferred = null)
    {
        try
        {
            var stores = await State.Client!.GetStoragesAsync(node, content);
            Fill(box, stores.Select(s => s.Storage), preferred ?? stores.OrderByDescending(s => s.Avail).FirstOrDefault()?.Storage);
        }
        catch (Exception ex) { State.Error("Storage list", ex.Message); }
    }

    // ---------------------------------------------------------------- disks

    public static async Task<Dictionary<string, string?>?> AddVmDiskAsync(XamlRoot root, Guest g, IReadOnlyDictionary<string, string> cfg)
    {
        var bus = Combo("Bus");
        Fill(bus, Hardware.DiskBuses, "scsi");
        var storage = Combo("Storage");
        await FillStoragesAsync(storage, g.Node, "images");
        var size = Num("Size (GiB)", 32, 1, 131072);
        var cache = Combo("Cache");
        Fill(cache, CacheModes, "default");
        var discard = Check("Discard (TRIM): frees space on thin storage when the guest deletes files", true);
        var ssd = Check("Show as SSD to the guest", true);
        var iothread = Check("IO thread (faster; scsi and virtio only)", true);
        var backup = Check("Include in backups", true);
        var slot = new TextBlock { Style = (Style)Application.Current.Resources["PdcMono"] };
        void UpdateSlot() => slot.Text = Hardware.NextFree(cfg, bus.SelectedItem as string ?? "scsi") is { } k ? $"Will be added as {k}" : "No free slot on this bus";
        bus.SelectionChanged += (_, _) => UpdateSlot();
        UpdateSlot();

        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(Row(bus, storage, size));
        form.Children.Add(slot);
        form.Children.Add(cache);
        foreach (var c in new[] { discard, ssd, iothread, backup }) form.Children.Add(c);
        if (g.IsRunning) form.Children.Add(Hint("The VM is running: the disk is hot-plugged if disk hotplug is on (Options tab), otherwise it's added at the next restart."));
        if (!await ShowFormAsync(root, $"Add disk: {g.DisplayName}", form, "Add")) return null;

        var b = bus.SelectedItem as string ?? "scsi";
        if (Hardware.NextFree(cfg, b) is not { } key || storage.SelectedItem is not string st) { State.Error("Add disk", "Pick a storage and a bus with a free slot."); return null; }
        return new() { [key] = Hardware.NewDisk(b, st, I(size), cache.SelectedItem as string, discard.IsChecked == true, ssd.IsChecked == true, iothread.IsChecked == true, backup.IsChecked == true) };
    }

    public static async Task<Dictionary<string, string?>?> EditVmDiskAsync(XamlRoot root, Guest g, HwDevice disk)
    {
        var p = PveProps.Parse(disk.Value);
        var bus = disk.Key.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
        var cache = Combo("Cache");
        Fill(cache, CacheModes, p["cache"] ?? "default");
        var discard = Check("Discard (TRIM)", p["discard"] == "on");
        var ssd = Check("Show as SSD", p["ssd"] == "1") ;
        ssd.IsEnabled = bus != "virtio";
        var iothread = Check("IO thread", p["iothread"] == "1");
        iothread.IsEnabled = bus is "scsi" or "virtio";
        var backup = Check("Include in backups", p["backup"] != "0");
        var ro = Check("Read-only", p["ro"] == "1");
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(new TextBlock { Text = disk.Volume, Style = (Style)Application.Current.Resources["PdcMono"] });
        form.Children.Add(cache);
        foreach (var c in new[] { discard, ssd, iothread, backup, ro }) form.Children.Add(c);
        form.Children.Add(Hint("Changes to a running VM's disk apply at the next restart."));
        if (!await ShowFormAsync(root, $"Disk options: {disk.Key}", form, "Save")) return null;

        p["cache"] = cache.SelectedItem is string c0 && c0 != "default" ? c0 : null;
        p["discard"] = discard.IsChecked == true ? "on" : null;
        p["ssd"] = ssd.IsChecked == true && bus != "virtio" ? "1" : null;
        p["iothread"] = iothread.IsChecked == true && bus is "scsi" or "virtio" ? "1" : null;
        p["backup"] = backup.IsChecked == true ? null : "0";
        p["ro"] = ro.IsChecked == true ? "1" : null;
        var value = p.ToString();
        return value == disk.Value ? [] : new() { [disk.Key] = value };
    }

    public static async Task<bool> ResizeDiskAsync(XamlRoot root, Guest g, HwDevice disk)
    {
        var add = Num("Add (GiB)", 8, 1, 131072);
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(new TextBlock { Text = $"{disk.Volume}  ·  now {Hardware.PrettySize(PveProps.Parse(disk.Value)["size"]) ?? "?"}", Style = (Style)Application.Current.Resources["PdcMono"] });
        form.Children.Add(add);
        form.Children.Add(Hint(g.Type == GuestType.Qemu
            ? "Disks can only grow. Afterwards, extend the partition and filesystem inside the guest (growpart / resize2fs, or Disk Management on Windows)."
            : "Disks can only grow. The container's filesystem is extended automatically."));
        if (!await ShowFormAsync(root, $"Grow {disk.Key}", form, "Grow")) return false;
        try
        {
            await State.Client!.ResizeDiskAsync(g, disk.Key, $"+{I(add)}G");
            State.Info(g.DisplayName, $"{disk.Key} grown by {I(add)} GiB");
            return true;
        }
        catch (Exception ex) { State.Error("Grow disk", ex.Message); return false; }
    }

    public static async Task<bool> MoveDiskAsync(XamlRoot root, Guest g, HwDevice disk)
    {
        var storage = Combo("Move to storage");
        await FillStoragesAsync(storage, g.Node, g.Type == GuestType.Qemu ? "images" : "rootdir");
        if (disk.Storage is { } current && storage.Items.Contains(current)) storage.Items.Remove(current);
        storage.SelectedIndex = storage.Items.Count > 0 ? 0 : -1;
        var delete = Check("Delete the original after copying", true);
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(new TextBlock { Text = disk.Volume, Style = (Style)Application.Current.Resources["PdcMono"] });
        form.Children.Add(storage);
        form.Children.Add(delete);
        form.Children.Add(Hint(g.Type == GuestType.Qemu
            ? "Works while the VM runs (live disk move). Unticking keeps the old copy as an unused disk."
            : "The container must be stopped to move a volume."));
        if (!await ShowFormAsync(root, $"Move {disk.Key}", form, "Move")) return false;
        if (storage.SelectedItem is not string st) return false;
        await State.RunTaskAsync($"Move {disk.Key} of {g.DisplayName} to {st}", c => c.MoveDiskAsync(g, disk.Key, st, delete.IsChecked == true));
        return true;
    }

    /// <summary>Puts an unused disk back on a bus. PVE drops the unusedN entry itself.</summary>
    public static async Task<Dictionary<string, string?>?> ReattachAsync(XamlRoot root, Guest g, IReadOnlyDictionary<string, string> cfg, HwDevice unused)
    {
        var bus = Combo(g.Type == GuestType.Qemu ? "Attach on bus" : "Attach as");
        if (g.Type == GuestType.Qemu) Fill(bus, Hardware.DiskBuses, "scsi");
        var path = new TextBox { Header = "Mount path in the container", PlaceholderText = "/data" };
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(new TextBlock { Text = unused.Volume, Style = (Style)Application.Current.Resources["PdcMono"] });
        form.Children.Add(g.Type == GuestType.Qemu ? bus : path);
        if (!await ShowFormAsync(root, $"Reattach {unused.Key}", form, "Attach")) return null;
        if (g.Type == GuestType.Qemu)
        {
            var b = bus.SelectedItem as string ?? "scsi";
            if (Hardware.NextFree(cfg, b) is not { } key) { State.Error("Reattach", $"No free {b} slot."); return null; }
            return new() { [key] = unused.Volume };
        }
        if (string.IsNullOrWhiteSpace(path.Text) || Hardware.NextFree(cfg, "mp") is not { } mp) { State.Error("Reattach", "Enter a mount path."); return null; }
        return new() { [mp] = Hardware.MountPoint(unused.Volume!, path.Text.Trim()) };
    }

    // ---------------------------------------------------------------- container mount points

    public static async Task<Dictionary<string, string?>?> AddMountPointAsync(XamlRoot root, Guest g, IReadOnlyDictionary<string, string> cfg)
    {
        var kind = new RadioButtons { Header = "Type", MaxColumns = 2 };
        kind.Items.Add("New volume");
        kind.Items.Add("Bind mount (host folder)");
        kind.SelectedIndex = 0;
        var storage = Combo("Storage");
        await FillStoragesAsync(storage, g.Node, "rootdir");
        var size = Num("Size (GiB)", 8, 1, 131072);
        var hostPath = new TextBox { Header = "Host folder", PlaceholderText = "/srv/media", Visibility = Visibility.Collapsed };
        var path = new TextBox { Header = "Mount path in the container", PlaceholderText = "/data" };
        var ro = Check("Read-only", false);
        var backup = Check("Include in backups", false);
        var bindHint = Hint("Bind mounts need root@pam. In an unprivileged container, files owned by host users show as nobody unless you map IDs.");
        bindHint.Visibility = Visibility.Collapsed;
        var volumeRow = Row(storage, size);
        kind.SelectionChanged += (_, _) =>
        {
            var bind = kind.SelectedIndex == 1;
            volumeRow.Visibility = bind ? Visibility.Collapsed : Visibility.Visible;
            hostPath.Visibility = bindHint.Visibility = bind ? Visibility.Visible : Visibility.Collapsed;
            backup.Visibility = bind ? Visibility.Collapsed : Visibility.Visible;
        };
        var form = new StackPanel { Spacing = 12 };
        foreach (var e in new FrameworkElement[] { kind, volumeRow, hostPath, bindHint, path, ro, backup }) form.Children.Add(e);
        if (!await ShowFormAsync(root, $"Add mount point: {g.DisplayName}", form, "Add")) return null;

        if (string.IsNullOrWhiteSpace(path.Text) || !path.Text.Trim().StartsWith('/')) { State.Error("Mount point", "The mount path must start with /."); return null; }
        if (Hardware.NextFree(cfg, "mp") is not { } key) return null;
        if (kind.SelectedIndex == 1)
        {
            if (!hostPath.Text.Trim().StartsWith('/')) { State.Error("Mount point", "The host folder must start with /."); return null; }
            return new() { [key] = Hardware.MountPoint(hostPath.Text.Trim(), path.Text.Trim(), ro.IsChecked == true, isBind: true) };
        }
        if (storage.SelectedItem is not string st) return null;
        return new() { [key] = Hardware.MountPoint($"{st}:{I(size)}", path.Text.Trim(), ro.IsChecked == true, backup.IsChecked == true) };
    }

    public static async Task<Dictionary<string, string?>?> EditMountPointAsync(XamlRoot root, Guest g, HwDevice mp)
    {
        var p = PveProps.Parse(mp.Value);
        var path = new TextBox { Header = "Mount path in the container", Text = p["mp"] ?? "" };
        var ro = Check("Read-only", p["ro"] == "1");
        var backup = Check("Include in backups", p["backup"] == "1");
        backup.IsEnabled = !mp.IsBindMount;
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(new TextBlock { Text = mp.Volume, Style = (Style)Application.Current.Resources["PdcMono"] });
        foreach (var e in new FrameworkElement[] { path, ro, backup }) form.Children.Add(e);
        form.Children.Add(Hint("Changes apply after the container restarts."));
        if (!await ShowFormAsync(root, $"Mount point {mp.Key}", form, "Save")) return null;
        p["mp"] = path.Text.Trim();
        p["ro"] = ro.IsChecked == true ? "1" : null;
        p["backup"] = backup.IsChecked == true && !mp.IsBindMount ? "1" : null;
        var value = p.ToString();
        return value == mp.Value ? [] : new() { [mp.Key] = value };
    }

    // ---------------------------------------------------------------- CD/DVD

    public static async Task<Dictionary<string, string?>?> CdAsync(XamlRoot root, Guest g, IReadOnlyDictionary<string, string> cfg, HwDevice? drive)
    {
        var iso = Combo("ISO image");
        iso.Items.Add("(empty drive)");
        try { foreach (var v in await ContentAcrossStorages(g.Node, "iso")) iso.Items.Add(v); }
        catch (Exception ex) { State.Error("ISO list", ex.Message); }
        iso.SelectedItem = drive?.Volume is { } cur && iso.Items.Contains(cur) ? cur : iso.Items[0];
        var bus = Combo("Bus");
        Fill(bus, ["ide", "sata", "scsi"], "ide");
        var form = new StackPanel { Spacing = 12 };
        if (drive is null) form.Children.Add(bus);
        form.Children.Add(iso);
        if (iso.Items.Count == 1) form.Children.Add(Hint("No ISO images on this node yet. Add one on the Images page."));
        if (!await ShowFormAsync(root, drive is null ? $"Add CD/DVD drive: {g.DisplayName}" : $"Change disc: {drive.Key}", form, drive is null ? "Add" : "Insert")) return null;

        var volume = iso.SelectedIndex > 0 ? iso.SelectedItem as string : null;
        if (drive is not null) return new() { [drive.Key] = Hardware.WithIso(drive.Value, volume) };
        var b = bus.SelectedItem as string ?? "ide";
        var key = b == "ide" && !cfg.ContainsKey("ide2") ? "ide2" : Hardware.NextFree(cfg, b);
        if (key is null) { State.Error("CD/DVD", $"No free {b} slot."); return null; }
        return new() { [key] = Hardware.CdRom(volume) };
    }

    // ---------------------------------------------------------------- network

    public static async Task<Dictionary<string, string?>?> NicAsync(XamlRoot root, Guest g, IReadOnlyDictionary<string, string> cfg, HwDevice? nic)
    {
        var key = nic?.Key ?? Hardware.NextFree(cfg, "net");
        if (key is null) { State.Error("Network", "No free network slot."); return null; }
        var p = PveProps.Parse(nic?.Value);
        var bridge = Combo("Bridge");
        try { Fill(bridge, await State.Client!.GetBridgesAsync(g.Node), p["bridge"] ?? "vmbr0"); }
        catch (Exception ex) { State.Error("Bridges", ex.Message); }
        var vlan = Num("VLAN tag", int.TryParse(p["tag"], out var t) ? t : double.NaN, 1, 4094);
        vlan.PlaceholderText = "none";
        var firewall = Check("Firewall", nic is null || p["firewall"] == "1");
        var linkDown = Check("Disconnect (link down)", p["link_down"] == "1");
        var mac = new TextBox { Header = "MAC address", PlaceholderText = "automatic" };
        var form = new StackPanel { Spacing = 12 };

        if (g.Type == GuestType.Qemu)
        {
            var model = Combo("Model");
            var first = p.First;
            var curModel = first is { } f && Hardware.VmNicModels.Contains(f.Key) ? f.Key : p["model"] ?? "virtio";
            Fill(model, Hardware.VmNicModels, curModel);
            mac.Text = first is { } f2 && Hardware.VmNicModels.Contains(f2.Key) ? f2.Value : "";
            var rate = Num("Rate limit (MB/s)", double.TryParse(p["rate"], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var r) ? r : double.NaN, 0, 100000);
            rate.PlaceholderText = "unlimited";
            form.Children.Add(Row(model, bridge, vlan));
            form.Children.Add(Row(mac, rate));
            form.Children.Add(firewall);
            form.Children.Add(linkDown);
            form.Children.Add(Hint("VirtIO is fastest. Windows needs the VirtIO drivers for it; pick Intel E1000 if the guest has none."));
            if (!await ShowFormAsync(root, nic is null ? $"Add network card: {g.DisplayName}" : $"Network card {key}", form, nic is null ? "Add" : "Save")) return null;
            int? tag = double.IsNaN(vlan.Value) ? null : (int)vlan.Value;
            double? rateVal = double.IsNaN(rate.Value) ? null : rate.Value;
            return new() { [key] = Hardware.VmNic(nic?.Value, model.SelectedItem as string ?? "virtio", bridge.SelectedItem as string ?? "vmbr0", tag, firewall.IsChecked == true, mac.Text, rateVal, linkDown.IsChecked == true) };
        }

        var name = new TextBox { Header = "Name in the container", Text = p["name"] ?? $"eth{key[3..]}" };
        mac.Text = p["hwaddr"] ?? "";
        var ipMode = Combo("IPv4");
        Fill(ipMode, ["DHCP", "Static", "None"], p["ip"] switch { null or "manual" => nic is null ? "DHCP" : "None", "dhcp" => "DHCP", _ => "Static" });
        var ip = new TextBox { Header = "Address (CIDR)", PlaceholderText = "192.168.1.50/24", Text = p["ip"] is { } i4 && i4.Contains('/') ? i4 : "" };
        var gw = new TextBox { Header = "Gateway", PlaceholderText = "192.168.1.1", Text = p["gw"] ?? "" };
        var ip6Mode = Combo("IPv6");
        Fill(ip6Mode, ["SLAAC", "DHCPv6", "Static", "None"], p["ip6"] switch { "auto" => "SLAAC", "dhcp" => "DHCPv6", null or "manual" => "None", _ => "Static" });
        var ip6 = new TextBox { Header = "IPv6 address (CIDR)", Text = p["ip6"] is { } i6 && i6.Contains('/') ? i6 : "" };
        var gw6 = new TextBox { Header = "IPv6 gateway", Text = p["gw6"] ?? "" };
        var staticRow = Row(ip, gw);
        var static6Row = Row(ip6, gw6);
        void Sync()
        {
            staticRow.Visibility = ipMode.SelectedItem as string == "Static" ? Visibility.Visible : Visibility.Collapsed;
            static6Row.Visibility = ip6Mode.SelectedItem as string == "Static" ? Visibility.Visible : Visibility.Collapsed;
        }
        ipMode.SelectionChanged += (_, _) => Sync();
        ip6Mode.SelectionChanged += (_, _) => Sync();
        Sync();
        form.Children.Add(Row(name, bridge, vlan));
        form.Children.Add(Row(ipMode, ip6Mode));
        form.Children.Add(staticRow);
        form.Children.Add(static6Row);
        form.Children.Add(mac);
        form.Children.Add(firewall);
        form.Children.Add(linkDown);
        if (!await ShowFormAsync(root, nic is null ? $"Add network card: {g.DisplayName}" : $"Network card {key}", form, nic is null ? "Add" : "Save")) return null;

        string? v4 = ipMode.SelectedItem switch { "DHCP" => "dhcp", "Static" => ip.Text, _ => null };
        string? v6 = ip6Mode.SelectedItem switch { "SLAAC" => "auto", "DHCPv6" => "dhcp", "Static" => ip6.Text, _ => null };
        if (ipMode.SelectedItem as string == "Static" && !ip.Text.Contains('/')) { State.Error("Network", "Static IPv4 needs CIDR form, e.g. 192.168.1.50/24."); return null; }
        int? ctag = double.IsNaN(vlan.Value) ? null : (int)vlan.Value;
        return new() { [key] = Hardware.CtNic(nic?.Value, name.Text.Trim(), bridge.SelectedItem as string ?? "vmbr0", v4, gw.Text, v6, gw6.Text, ctag, firewall.IsChecked == true, mac.Text, linkDown.IsChecked == true) };
    }

    public static async Task<Dictionary<string, string?>?> DnsAsync(XamlRoot root, Guest g, IReadOnlyDictionary<string, string> cfg)
    {
        var domain = new TextBox { Header = "Search domain", Text = cfg.GetValueOrDefault("searchdomain") ?? "", PlaceholderText = "use the host's" };
        var servers = new TextBox { Header = "DNS servers (space separated)", Text = cfg.GetValueOrDefault("nameserver") ?? "", PlaceholderText = "use the host's" };
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(domain);
        form.Children.Add(servers);
        if (!await ShowFormAsync(root, $"DNS: {g.DisplayName}", form, "Save")) return null;
        var changes = new Dictionary<string, string?>();
        var delete = new List<string>();
        void Set(string k, string v)
        {
            v = v.Trim();
            if (v == (cfg.GetValueOrDefault(k) ?? "")) return;
            if (v.Length == 0) delete.Add(k); else changes[k] = v;
        }
        Set("searchdomain", domain.Text);
        Set("nameserver", servers.Text);
        if (delete.Count > 0) changes["delete"] = string.Join(',', delete);
        return changes;
    }

    // ---------------------------------------------------------------- passthrough

    public static async Task<Dictionary<string, string?>?> UsbAsync(XamlRoot root, Guest g, IReadOnlyDictionary<string, string> cfg)
    {
        if (Hardware.NextFree(cfg, "usb") is not { } key) { State.Error("USB", "No free USB slot."); return null; }
        IReadOnlyList<UsbDevice> devices;
        try { devices = await State.Client!.GetUsbDevicesAsync(g.Node); }
        catch (Exception ex) { State.Error("USB devices", ex.Message); return null; }
        var list = Combo("Device on the host");
        foreach (var d in devices) list.Items.Add(new ComboBoxItem { Content = d.Label, Tag = d.HostId });
        list.SelectedIndex = devices.Count > 0 ? 0 : -1;
        var usb3 = Check("USB 3", true);
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(list);
        form.Children.Add(usb3);
        form.Children.Add(Hint(devices.Count == 0
            ? "No USB devices found on this host."
            : "Passed through by vendor:product ID, so it follows the device to any port. Needs root@pam."));
        if (!await ShowFormAsync(root, $"Add USB device: {g.DisplayName}", form, "Add")) return null;
        return list.SelectedItem is ComboBoxItem { Tag: string id } ? new() { [key] = Hardware.Usb(id, usb3.IsChecked == true) } : null;
    }

    public static async Task<Dictionary<string, string?>?> PciAsync(XamlRoot root, Guest g, IReadOnlyDictionary<string, string> cfg)
    {
        if (Hardware.NextFree(cfg, "hostpci") is not { } key) { State.Error("PCI", "No free PCI slot."); return null; }
        IReadOnlyList<PciDevice> devices;
        try { devices = await State.Client!.GetPciDevicesAsync(g.Node); }
        catch (Exception ex) { State.Error("PCI devices", ex.Message); return null; }
        var list = Combo("Device on the host");
        foreach (var d in devices.OrderByDescending(d => d.IsGpu)) list.Items.Add(new ComboBoxItem { Content = d.Label, Tag = d });
        list.SelectedIndex = devices.Count > 0 ? 0 : -1;
        var allFn = Check("All functions (e.g. a GPU's audio too)", true);
        var pcie = Check("PCI Express (needs the q35 machine type)", cfg.GetValueOrDefault("machine")?.Contains("q35") == true);
        var gpu = Check("Primary GPU (replaces the virtual display)", false);
        var rombar = Check("ROM-Bar", true);
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(list);
        foreach (var c in new[] { allFn, pcie, gpu, rombar }) form.Children.Add(c);
        form.Children.Add(Hint("Needs IOMMU turned on in the host's BIOS and kernel. A device can only be used by one running VM, and the host loses it while the VM runs."));
        if (!await ShowFormAsync(root, $"Add PCI device: {g.DisplayName}", form, "Add")) return null;
        return list.SelectedItem is ComboBoxItem { Tag: PciDevice dev }
            ? new() { [key] = Hardware.Pci(dev.Id, pcie.IsChecked == true, gpu.IsChecked == true, allFn.IsChecked == true, rombar.IsChecked == true) }
            : null;
    }

    // ---------------------------------------------------------------- EFI / TPM

    public static async Task<Dictionary<string, string?>?> EfiOrTpmAsync(XamlRoot root, Guest g, bool tpm)
    {
        var storage = Combo("Storage");
        await FillStoragesAsync(storage, g.Node, "images");
        var keys = Check("Pre-enrolled Secure Boot keys (Microsoft)", true);
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(storage);
        if (!tpm) form.Children.Add(keys);
        form.Children.Add(Hint(tpm ? "TPM 2.0, needed by Windows 11." : "Stores UEFI settings. Needed with the OVMF (UEFI) BIOS."));
        if (!await ShowFormAsync(root, tpm ? "Add TPM" : "Add EFI disk", form, "Add")) return null;
        if (storage.SelectedItem is not string st) return null;
        return tpm ? new() { ["tpmstate0"] = Hardware.Tpm(st) } : new() { ["efidisk0"] = Hardware.EfiDisk(st, keys.IsChecked == true) };
    }

    // ---------------------------------------------------------------- CPU and memory

    public static async Task<Dictionary<string, string?>?> CpuMemoryAsync(XamlRoot root, Guest g, IReadOnlyDictionary<string, string> cfg)
    {
        int Cfg(string key, int fallback) => cfg.TryGetValue(key, out var v) && int.TryParse(v, out var i) ? i : fallback;
        var changes = new Dictionary<string, string?>();
        var form = new StackPanel { Spacing = 12 };
        var cores = Num("Cores", Cfg("cores", 1), 1, 512);
        var memory = Num("Memory (MiB)", Cfg("memory", 512), 16, 4_194_304);

        if (g.Type == GuestType.Lxc)
        {
            var swap = Num("Swap (MiB)", Cfg("swap", 512), 0, 4_194_304);
            var limit = Num("CPU limit (cores, 0 = none)", double.TryParse(cfg.GetValueOrDefault("cpulimit"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var cl) ? cl : 0, 0, 512);
            form.Children.Add(Row(cores, limit));
            form.Children.Add(Row(memory, swap));
            form.Children.Add(Hint("Changes apply to a running container straight away."));
            if (!await ShowFormAsync(root, $"CPU and memory: {g.DisplayName}", form, "Save")) return null;
            void Ct(string k, NumberBox b, int old) { if (I(b) != old) changes[k] = I(b).ToString(); }
            Ct("cores", cores, Cfg("cores", 1));
            Ct("memory", memory, Cfg("memory", 512));
            Ct("swap", swap, Cfg("swap", 512));
            var newLimit = double.IsNaN(limit.Value) ? 0 : limit.Value;
            if (Math.Abs(newLimit - cl) > 0.001) changes["cpulimit"] = newLimit.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return changes;
        }

        var sockets = Num("Sockets", Cfg("sockets", 1), 1, 16);
        var cpuProps = PveProps.Parse(cfg.GetValueOrDefault("cpu"));
        var cpuType = new ComboBox { Header = "CPU type", IsEditable = true, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var t in CpuTypes) cpuType.Items.Add(t);
        cpuType.Text = cpuProps[""] ?? cpuProps["cputype"] ?? "";
        cpuType.PlaceholderText = "default";
        var numa = Check("NUMA", cfg.GetValueOrDefault("numa") == "1");
        var balloonOn = Check("Ballooning (memory can shrink when the host needs it)", cfg.GetValueOrDefault("balloon") != "0");
        var minMem = Num("Minimum memory (MiB)", Cfg("balloon", Cfg("memory", 512)), 0, 4_194_304);
        form.Children.Add(Row(sockets, cores, cpuType));
        form.Children.Add(numa);
        form.Children.Add(memory);
        form.Children.Add(balloonOn);
        form.Children.Add(minMem);
        form.Children.Add(Hint("\"host\" gives the best speed but stops live migration between different CPUs. Most changes apply at the next restart unless CPU/memory hotplug is on."));
        if (!await ShowFormAsync(root, $"CPU and memory: {g.DisplayName}", form, "Save")) return null;

        void Vm(string k, NumberBox b, int old) { if (I(b) != old) changes[k] = I(b).ToString(); }
        Vm("cores", cores, Cfg("cores", 1));
        Vm("sockets", sockets, Cfg("sockets", 1));
        Vm("memory", memory, Cfg("memory", 512));
        var newType = (cpuType.Text ?? "").Trim();
        var oldType = cpuProps[""] ?? cpuProps["cputype"] ?? "";
        var delete = new List<string>();
        if (newType != oldType)
        {
            if (newType.Length == 0) delete.Add("cpu");
            else
            {
                if (cpuProps.Has("cputype")) cpuProps["cputype"] = newType; else cpuProps[""] = newType;
                changes["cpu"] = cpuProps.ToString();
            }
        }
        if ((cfg.GetValueOrDefault("numa") == "1") != (numa.IsChecked == true)) changes["numa"] = numa.IsChecked == true ? "1" : "0";
        if (balloonOn.IsChecked != true) { if (cfg.GetValueOrDefault("balloon") != "0") changes["balloon"] = "0"; }
        else if (I(minMem) >= I(memory)) { if (cfg.ContainsKey("balloon")) delete.Add("balloon"); }
        else if (I(minMem).ToString() != cfg.GetValueOrDefault("balloon")) changes["balloon"] = I(minMem).ToString();
        if (delete.Count > 0) changes["delete"] = string.Join(',', delete);
        return changes;
    }

    // ---------------------------------------------------------------- firmware and display

    public static async Task<Dictionary<string, string?>?> SystemAsync(XamlRoot root, Guest g, IReadOnlyDictionary<string, string> cfg)
    {
        var bios = Combo("BIOS");
        Fill(bios, ["SeaBIOS (legacy)", "OVMF (UEFI)"], cfg.GetValueOrDefault("bios") == "ovmf" ? "OVMF (UEFI)" : "SeaBIOS (legacy)");
        var machine = Combo("Machine");
        var curMachine = cfg.GetValueOrDefault("machine") ?? "";
        Fill(machine, ["i440fx (default)", "q35"], curMachine.Contains("q35") ? "q35" : "i440fx (default)");
        var vgaProps = PveProps.Parse(cfg.GetValueOrDefault("vga"));
        var display = Combo("Display");
        foreach (var (v, l) in Displays) display.Items.Add(new ComboBoxItem { Content = l, Tag = v });
        display.SelectedItem = display.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == (vgaProps[""] ?? vgaProps["type"] ?? "")) ?? display.Items[0];
        var vmem = Num("Display memory (MiB)", int.TryParse(vgaProps["memory"], out var vm) ? vm : double.NaN, 4, 512);
        vmem.PlaceholderText = "default";
        var efiStorage = Combo("EFI disk storage");
        await FillStoragesAsync(efiStorage, g.Node, "images");
        var hasEfi = cfg.ContainsKey("efidisk0");
        efiStorage.Visibility = Visibility.Collapsed;
        bios.SelectionChanged += (_, _) => efiStorage.Visibility = bios.SelectedIndex == 1 && !hasEfi ? Visibility.Visible : Visibility.Collapsed;
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(Row(bios, machine));
        form.Children.Add(efiStorage);
        form.Children.Add(Row(display, vmem));
        form.Children.Add(Hint("SPICE (qxl) enables PDC's SPICE console. \"Serial terminal\" needs a serial port and makes the web console a text console. Changing BIOS on an installed OS usually stops it booting. Applies at the next restart."));
        if (!await ShowFormAsync(root, $"Firmware and display: {g.DisplayName}", form, "Save")) return null;

        var changes = new Dictionary<string, string?>();
        var delete = new List<string>();
        var wantOvmf = bios.SelectedIndex == 1;
        if (wantOvmf != (cfg.GetValueOrDefault("bios") == "ovmf"))
        {
            if (wantOvmf) changes["bios"] = "ovmf"; else delete.Add("bios");
            if (wantOvmf && !hasEfi && efiStorage.SelectedItem is string st) changes["efidisk0"] = Hardware.EfiDisk(st);
        }
        var wantQ35 = machine.SelectedIndex == 1;
        if (wantQ35 != curMachine.Contains("q35"))
        {
            if (wantQ35) changes["machine"] = "q35"; else delete.Add("machine");
        }
        var type = (display.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        var mem = double.IsNaN(vmem.Value) ? null : ((int)vmem.Value).ToString();
        var newVga = new PveProps();
        if (type.Length > 0) newVga[""] = type;
        newVga["memory"] = mem;
        foreach (var k in vgaProps.Keys.Where(k => k is not "" and not "type" and not "memory")) newVga[k] = vgaProps[k];
        var vga = newVga.ToString();
        if (vga != (cfg.GetValueOrDefault("vga") ?? ""))
        {
            if (vga.Length == 0) delete.Add("vga"); else changes["vga"] = vga;
        }
        if (type == "serial0" && !cfg.ContainsKey("serial0")) changes["serial0"] = "socket";
        if (delete.Count > 0) changes["delete"] = string.Join(',', delete);
        return changes;
    }

    // ---------------------------------------------------------------- boot order

    public static async Task<Dictionary<string, string?>?> BootOrderAsync(XamlRoot root, Guest g, IReadOnlyDictionary<string, string> cfg)
    {
        var current = Hardware.BootOrder(cfg).ToList();
        var all = Hardware.Bootable(cfg);
        var items = current.Where(all.Contains).Select(k => (Key: k, On: true))
            .Concat(all.Where(k => !current.Contains(k)).Select(k => (Key: k, On: false))).ToList();
        var list = new StackPanel { Spacing = 4 };
        var checks = new List<(string Key, CheckBox Box)>();

        string Describe(string k)
        {
            var v = cfg[k];
            var kind = Hardware.Classify(k, v);
            return $"{k}  ·  {kind switch { HwKind.CdRom => "CD/DVD", HwKind.Net => "network (PXE)", HwKind.Disk => "disk", HwKind.Pci => "PCI", HwKind.Usb => "USB", _ => "" }}  ·  {Hardware.Summary(g.Type, kind ?? HwKind.Disk, v)}";
        }

        void Render()
        {
            list.Children.Clear();
            for (var i = 0; i < checks.Count; i++)
            {
                var idx = i;
                var row = new Grid { ColumnSpacing = 6 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(checks[i].Box);
                var up = new Button { Content = new FontIcon { Glyph = "", FontSize = 12 }, IsEnabled = i > 0, Padding = new Thickness(8, 4, 8, 4) };
                var down = new Button { Content = new FontIcon { Glyph = "", FontSize = 12 }, IsEnabled = i < checks.Count - 1, Padding = new Thickness(8, 4, 8, 4) };
                ToolTipService.SetToolTip(up, "Earlier");
                ToolTipService.SetToolTip(down, "Later");
                up.Click += (_, _) => { (checks[idx - 1], checks[idx]) = (checks[idx], checks[idx - 1]); Render(); };
                down.Click += (_, _) => { (checks[idx + 1], checks[idx]) = (checks[idx], checks[idx + 1]); Render(); };
                Grid.SetColumn(up, 1);
                Grid.SetColumn(down, 2);
                row.Children.Add(up);
                row.Children.Add(down);
                list.Children.Add(row);
            }
        }
        foreach (var (k, on) in items) checks.Add((k, new CheckBox { Content = Describe(k), IsChecked = on }));
        Render();

        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(Hint("Ticked devices are tried in this order. Applies at the next start."));
        form.Children.Add(list);
        if (!await ShowFormAsync(root, $"Boot order: {g.DisplayName}", form, "Save")) return null;
        var order = checks.Where(c => c.Box.IsChecked == true).Select(c => c.Key).ToList();
        if (order.SequenceEqual(current)) return [];
        if (order.Count == 0) { State.Error("Boot order", "Tick at least one device."); return null; }
        return new() { ["boot"] = Hardware.FormatBoot(order) };
    }
}
