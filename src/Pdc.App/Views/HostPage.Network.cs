using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pdc.App.Services;
using Pdc.App.Views.Kit;

namespace Pdc.App.Views;

/// <summary>Host network interfaces (staged, then applied) and physical disks with ZFS/LVM/directory storage creation.</summary>
public sealed partial class HostPage
{
    private static readonly IReadOnlyList<(string, string)> IfaceTypes =
        [("bridge", "Linux bridge"), ("bond", "Linux bond"), ("vlan", "Linux VLAN"), ("OVSBridge", "OVS bridge"), ("OVSBond", "OVS bond"), ("OVSIntPort", "OVS internal port")];

    private FrameworkElement NetworkView()
    {
        var root = new StackPanel { Spacing = 12 };
        var pending = new StackPanel { Spacing = 8 };
        root.Children.Add(pending);
        ListSection? list = null;

        async Task CheckPending()
        {
            pending.Children.Clear();
            try
            {
                var r = await Client.GetRootAsync($"nodes/{_node}/network");
                if (r.TryGetProperty("changes", out var ch) && ch.ValueKind == JsonValueKind.String && ch.GetString() is { Length: > 0 } diff)
                {
                    pending.Children.Add(Ui.Banner("You have network changes that aren't applied yet. Apply makes them live (guests may briefly lose connectivity); Revert throws them away."));
                    pending.Children.Add(new Border
                    {
                        Background = Ui.Brush("PdcBgBrush"), CornerRadius = new CornerRadius(8), Padding = new Thickness(12),
                        Child = new TextBlock { Text = diff.TrimEnd(), Style = Ui.Style("PdcMono"), FontSize = 12, IsTextSelectionEnabled = true },
                    });
                    var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    bar.Children.Add(Ui.Button("Apply configuration", async () =>
                    {
                        if (!await Dialogs.ConfirmAsync(XamlRoot, "Apply network changes?", "The host reloads its network. If the change cuts off the address PDC uses, you'll need console access to fix it.", "Apply", destructive: true)) return;
                        if (await Ui.Run($"Apply network on {_node}", c => c.PutTaskAsync($"nodes/{_node}/network"))) { await CheckPending(); if (list is not null) await list.ReloadAsync(); }
                    }, primary: true));
                    bar.Children.Add(Ui.Button("Revert", async () =>
                    {
                        if (await Ui.Do(_node, "Pending network changes discarded", c => c.DeleteAsync($"nodes/{_node}/network"))) { await CheckPending(); if (list is not null) await list.ReloadAsync(); }
                    }));
                    pending.Children.Add(bar);
                }
            }
            catch { }
        }

        static string Addr(Dictionary<string, string> r) => string.Join("  ", new[] { r.Get("cidr"), r.Get("cidr6") }.Where(a => a.Length > 0)) is { Length: > 0 } a ? a
            : r.Get("method") is "dhcp" ? "DHCP" : "";

        list = new ListSection
        {
            Title = "Interfaces",
            Intro = "Changes are staged first and only go live when you apply them.",
            Load = async () => (await Client.GetRowsAsync($"nodes/{_node}/network")).OrderBy(r => r.Get("type") switch { "eth" => 0, "bridge" => 1, "bond" => 2, _ => 3 }).ThenBy(r => r.Get("iface")).ToList(),
            Describe = r => new RowInfo(r.Get("iface"),
                $"{IfaceTypes.FirstOrDefault(t => t.Item1 == r.Get("type")).Item2 ?? (r.Get("type") == "eth" ? "Network device" : r.Get("type"))}  ·  {(r.On("active") ? "active" : "inactive")}{(r.On("autostart") ? "  ·  autostart" : "")}",
                r.Get("type") == "eth" ? "\uE839" : "\uE968",
                string.Join("  ·  ", new[] { Addr(r), r.Get("gateway") is { Length: > 0 } gw ? "gw " + gw : "", r.Get("bridge_ports") is { Length: > 0 } bp ? "ports " + bp : "",
                    r.Get("slaves") is { Length: > 0 } sl ? "slaves " + sl : "", r.On("bridge_vlan_aware") ? "VLAN aware" : "", r.Get("comments") }.Where(s => s.Length > 0)),
                Muted: !r.On("active"), GlyphBrush: r.On("active") ? "PdcRunningBrush" : "PdcAccentBrush"),
            AddLabel = "Interface",
            Fields = row =>
            {
                var t = row?.Get("type") ?? "";
                string[] bridges = ["bridge", "OVSBridge"]; string[] bonds = ["bond", "OVSBond"];
                return
                [
                    new Field("type", "Type", FieldKind.Choice) { Options = row is null ? IfaceTypes : [.. IfaceTypes, ("eth", "Network device")], Default = "bridge", CreateOnly = true },
                    new Field("iface", "Name") { Required = true, CreateOnly = true, Placeholder = "vmbr1 / bond0 / vmbr0.20" },
                    new Field("cidr", "IPv4 address (CIDR)") { Placeholder = "192.168.1.10/24" },
                    new Field("gateway", "IPv4 gateway") { Hint = "Only one interface can have the default gateway." },
                    new Field("cidr6", "IPv6 address (CIDR)"),
                    new Field("gateway6", "IPv6 gateway"),
                    new Field("bridge_ports", "Bridge ports") { ShowIf = ("type", bridges), Placeholder = "enp1s0", Hint = "Space-separated." },
                    new Field("bridge_vlan_aware", "VLAN aware", FieldKind.Bool) { ShowIf = ("type", ["bridge"]) },
                    new Field("slaves", "Bond members") { ShowIf = ("type", ["bond"]), Placeholder = "enp1s0 enp2s0" },
                    new Field("bond_mode", "Bond mode", FieldKind.Choice) { ShowIf = ("type", bonds), Options = Field.Opts("active-backup", "balance-rr", "balance-xor", "broadcast", "802.3ad", "balance-tlb", "balance-alb"), Default = "active-backup" },
                    new Field("bond-primary", "Primary member") { ShowIf = ("type", ["bond"]) },
                    new Field("bond_xmit_hash_policy", "Hash policy", FieldKind.Choice) { ShowIf = ("type", ["bond"]), Options = [("", "Default"), ("layer2", "layer2"), ("layer2+3", "layer2+3"), ("layer3+4", "layer3+4")] },
                    new Field("vlan-raw-device", "VLAN parent") { ShowIf = ("type", ["vlan"]), Placeholder = "vmbr0 (or use a name like vmbr0.20)" },
                    new Field("vlan-id", "VLAN tag", FieldKind.Number) { ShowIf = ("type", ["vlan"]) },
                    new Field("ovs_bridge", "OVS bridge") { ShowIf = ("type", ["OVSIntPort", "OVSBond"]) },
                    new Field("mtu", "MTU", FieldKind.Number) { Placeholder = "1500" },
                    new Field("autostart", "Start at boot", FieldKind.Bool) { Default = "1" },
                    new Field("comments", "Comment"),
                ];
            },
            Create = async form => { await Client.PostAsync($"nodes/{_node}/network", form); await CheckPending(); },
            Update = async (r, form) =>
            {
                form["type"] = r.Get("type"); // required on every update
                await Client.PutAsync($"nodes/{_node}/network/{Pdc.Core.Api.PveClient.Seg(r.Get("iface"))}", form);
                await CheckPending();
            },
            LoadForEdit = r => Client.GetObjectAsync($"nodes/{_node}/network/{Pdc.Core.Api.PveClient.Seg(r.Get("iface"))}"),
            CanDelete = r => r.Get("type") != "eth",
            Delete = async r => { await Client.DeleteAsync($"nodes/{_node}/network/{Pdc.Core.Api.PveClient.Seg(r.Get("iface"))}"); await CheckPending(); },
            DeleteWarning = r => "Staged until you apply. Guests attached to it lose their network when applied.",
        };
        root.Children.Add(list.Build());
        root.Loaded += async (_, _) => await CheckPending();
        return root;
    }

    // ---------------------------------------------------------------- disks

    private FrameworkElement DisksView()
    {
        Func<Task<IReadOnlyList<(string, string)>>> unused = async () =>
            (await Client.GetRowsAsync($"nodes/{_node}/disks/list", new Dictionary<string, string?> { ["type"] = "unused" }))
                .Select(d => (d.Get("devpath"), $"{d.Get("devpath")}  {Fmt.Bytes(long.TryParse(d.Get("size"), out var s) ? s : 0)}  {d.Get("model")}")).ToList();

        var disks = new ListSection
        {
            Title = "Disks",
            Load = () => Client.GetRowsAsync($"nodes/{_node}/disks/list"),
            Describe = r => new RowInfo($"{r.Get("devpath")}  {r.Get("model")}",
                $"{Fmt.Bytes(long.TryParse(r.Get("size"), out var s) ? s : 0)}  ·  {r.Get("type").ToUpperInvariant()}  ·  {(r.Get("used") is { Length: > 0 } u ? "used by " + u : "unused")}",
                "\uEDA2",
                string.Join("  ·  ", new[] { "health " + r.Get("health", "?"), r.Get("wearout") is { Length: > 0 } w && w != "N/A" ? $"wearout {w}%" : "", r.Get("serial") is { Length: > 0 } sn ? "S/N " + sn : "", r.On("gpt") ? "GPT" : "" }.Where(x => x.Length > 0)),
                GlyphBrush: r.Get("health") is "PASSED" or "OK" or "" ? "PdcRunningBrush" : "PdcDangerBrush"),
            Actions =
            [
                new RowAction("SMART", async r =>
                {
                    try
                    {
                        var smart = await Client.GetAsync($"nodes/{_node}/disks/smart", new Dictionary<string, string?> { ["disk"] = r.Get("devpath") });
                        string text;
                        if (smart.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String) text = t.GetString() ?? "";
                        else if (smart.TryGetProperty("attributes", out var a) && a.ValueKind == JsonValueKind.Array)
                            text = $"Health: {(smart.TryGetProperty("health", out var h) ? h.GetString() : "?")}\n\n" + string.Join("\n", a.EnumerateArray().Select(x =>
                                $"{(x.TryGetProperty("id", out var id) ? id.ToString() : ""),4}  {(x.TryGetProperty("name", out var n) ? n.GetString() : ""),-32} {(x.TryGetProperty("raw", out var raw) ? raw.ToString() : "")}"));
                        else text = smart.ToString();
                        await Dialogs.ShowTextAsync(XamlRoot, $"SMART: {r.Get("devpath")}", text);
                    }
                    catch (Exception ex) { _state.Error("SMART", ex.Message); }
                    return false;
                }),
                new RowAction("Initialize GPT", async r =>
                    await Dialogs.ConfirmAsync(XamlRoot, $"Initialize {r.Get("devpath")} with GPT?", "Writes a new, empty partition table.", "Initialize", destructive: true)
                    && await Ui.Run($"Initialize {r.Get("devpath")}", c => c.PostTaskAsync($"nodes/{_node}/disks/initgpt", new Dictionary<string, string?> { ["disk"] = r.Get("devpath") })),
                    r => r.Get("used").Length == 0 && !r.On("gpt")),
                new RowAction("Wipe", async r =>
                {
                    var f = await Form.ShowAsync(XamlRoot, $"Wipe {r.Get("devpath")}?", [new Field("confirm", $"Type {r.Get("devpath")} to confirm") { Required = true }], null, "Wipe",
                        $"Erases partition tables and signatures on {r.Get("devpath")} ({r.Get("model")}). Everything on it is lost.",
                        x => x.GetValueOrDefault("confirm")?.Trim() == r.Get("devpath") ? null : "The name doesn't match.");
                    return f is not null && await Ui.Run($"Wipe {r.Get("devpath")}", c => c.PutTaskAsync($"nodes/{_node}/disks/wipedisk", new Dictionary<string, string?> { ["disk"] = r.Get("devpath") }));
                }, r => !r.Get("used").Contains("mounted") && r.Get("used") is not ("ZFS" or "LVM" or "BIOS boot" or "EFI"), Danger: true),
            ],
        };

        ListSection Pool(string kind, string title, string intro, IReadOnlyList<Field> fields, Func<Dictionary<string, string>, RowInfo> describe, string idKey = "name") => new()
        {
            Title = title, Intro = intro, Empty = "None.",
            Load = () => Client.GetRowsAsync($"nodes/{_node}/disks/{kind}"),
            Describe = describe,
            AddLabel = title.TrimEnd('s') switch { var t => t },
            Fields = _ => fields,
            Create = async form => { await Ui.Run($"Create {kind} {form.GetValueOrDefault("name")}", c => c.PostTaskAsync($"nodes/{_node}/disks/{kind}", form)); },
            Delete = async r =>
            {
                var id = kind == "directory" ? r.Get("path").TrimEnd('/').Split('/').Last() : r.Get(idKey);
                var q = new Dictionary<string, string?> { ["cleanup-config"] = "1", ["cleanup-disks"] = "1" };
                if (kind == "lvmthin") q["volume-group"] = r.Get("vg");
                await Ui.Run($"Remove {kind} {id}", c => c.DeleteTaskAsync($"nodes/{_node}/disks/{kind}/{Pdc.Core.Api.PveClient.Seg(id)}", q));
            },
            DeleteWarning = r => $"Destroys {r.Get(idKey)}, removes its storage entry and wipes its disks. Everything on it is lost.",
            Actions = kind == "zfs" ? [new RowAction("Status", async r =>
            {
                try
                {
                    var z = await Client.GetAsync($"nodes/{_node}/disks/zfs/{Pdc.Core.Api.PveClient.Seg(r.Get("name"))}");
                    static IEnumerable<string> Tree(JsonElement e, int depth)
                    {
                        yield return $"{new string(' ', depth * 2)}{(e.TryGetProperty("name", out var n) ? n.GetString() : "")}  {(e.TryGetProperty("state", out var s) ? s.GetString() : "")}  {(e.TryGetProperty("msg", out var m) ? m.GetString() : "")}";
                        if (e.TryGetProperty("children", out var ch) && ch.ValueKind == JsonValueKind.Array) foreach (var c in ch.EnumerateArray()) foreach (var l in Tree(c, depth + 1)) yield return l;
                    }
                    var head = string.Join("\n", new[] { "state", "status", "action", "scan", "errors" }.Where(k => z.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String).Select(k => $"{k}: {z.GetProperty(k).GetString()}"));
                    await Dialogs.ShowTextAsync(XamlRoot, $"ZFS pool {r.Get("name")}", head + "\n\n" + string.Join("\n", Tree(z, 0)));
                }
                catch (Exception ex) { _state.Error("ZFS", ex.Message); }
                return false;
            })] : [],
        };

        var devicesMulti = new Field("devices", "Disks", FieldKind.Multi) { LoadOptions = unused, Separator = " ", Hint = "Only unused disks are listed. Their contents are erased." };
        var deviceOne = new Field("device", "Disk", FieldKind.Choice) { LoadOptions = unused, Required = true, Hint = "Its contents are erased." };
        var addStorage = new Field("add_storage", "Add as storage", FieldKind.Bool) { Default = "1" };

        var zfs = Pool("zfs", "ZFS pools", "Mirrors and RAID-Z across whole disks.",
        [
            new Field("name", "Name") { Required = true, Placeholder = "tank" },
            new Field("raidlevel", "RAID level", FieldKind.Choice) { Options = [("single", "Single disk"), ("mirror", "Mirror"), ("raid10", "RAID10"), ("raidz", "RAID-Z"), ("raidz2", "RAID-Z2"), ("raidz3", "RAID-Z3")], Default = "mirror" },
            devicesMulti,
            new Field("compression", "Compression", FieldKind.Choice) { Options = Field.Opts("on", "lz4", "zstd", "off"), Default = "on" },
            new Field("ashift", "ashift", FieldKind.Number) { Default = "12" },
            addStorage,
        ], r => new RowInfo(r.Get("name"), $"{Fmt.Bytes(long.TryParse(r.Get("size"), out var s) ? s : 0)}  ·  {r.Get("health")}", "\uE7F8",
            $"{Fmt.Bytes(long.TryParse(r.Get("alloc"), out var a) ? a : 0)} allocated  ·  {r.Get("frag")}% fragmented  ·  dedup {r.Get("dedup")}",
            GlyphBrush: r.Get("health") == "ONLINE" ? "PdcRunningBrush" : "PdcDangerBrush"));
        var lvm = Pool("lvm", "LVM volume groups", "Thick LVM on one disk.",
            [new Field("name", "Name") { Required = true }, deviceOne, addStorage],
            r => new RowInfo(r.Get("name"), $"{Fmt.Bytes(long.TryParse(r.Get("size"), out var s) ? s : 0)}  ·  {Fmt.Bytes(long.TryParse(r.Get("free"), out var f) ? f : 0)} free", "\uE7F8"));
        var thin = Pool("lvmthin", "LVM thin pools", "Thin-provisioned LVM with snapshots.",
            [new Field("name", "Name") { Required = true }, deviceOne, addStorage],
            r => new RowInfo(r.Get("lv"), $"VG {r.Get("vg")}  ·  {Fmt.Bytes(long.TryParse(r.Get("lv_size"), out var s) ? s : 0)}  ·  {(double.TryParse(r.Get("usage"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var u) ? u * 100 : 0):0}% used", "\uE7F8"),
            "lv");
        var dir = Pool("directory", "Directories", "A formatted disk mounted as a directory storage.",
            [new Field("name", "Name") { Required = true }, deviceOne, new Field("filesystem", "Filesystem", FieldKind.Choice) { Options = Field.Opts("ext4", "xfs"), Default = "ext4" }, addStorage],
            r => new RowInfo(r.Get("path"), $"{r.Get("device")}  ·  {r.Get("type")}", "\uE8B7", r.Get("options")), "path");

        return Stack.Of(disks.Build(), zfs.Build(), lvm.Build(), thin.Build(), dir.Build());
    }
}
