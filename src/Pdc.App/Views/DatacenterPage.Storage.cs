using Microsoft.UI.Xaml;
using Pdc.App.Services;
using Pdc.App.Views.Kit;

namespace Pdc.App.Views;

/// <summary>Datacenter options, storage definitions and resource pools.</summary>
public sealed partial class DatacenterPage
{
    private static readonly string[] PropKeys = ["next-id", "tag-style", "user-tag-access", "migration", "bwlimit", "ha", "crs", "notify", "webauthn", "u2f"];

    private FrameworkElement OptionsView() => new ObjectSection
    {
        Title = "Datacenter options",
        Load = async () =>
        {
            var o = await Client.GetObjectAsync("cluster/options");
            foreach (var k in PropKeys) if (o.TryGetValue(k, out var v)) o[k] = JsonProps(v);
            return o;
        },
        Fields =
        [
            new Field("console", "Default console", FieldKind.Choice) { Options = [("", "Default (xterm.js / noVNC)"), ("html5", "noVNC"), ("xtermjs", "xterm.js"), ("vv", "SPICE"), ("applet", "Java applet")] },
            new Field("keyboard", "Keyboard layout", FieldKind.EditChoice) { Options = Field.Opts("en-gb", "en-us", "de", "fr", "es", "it", "nl", "sv", "pl", "pt", "ja") },
            new Field("language", "Web UI language", FieldKind.EditChoice) { Options = Field.Opts("en", "de", "fr", "es", "it", "nl", "pl", "ja", "zh_CN") },
            new Field("email_from", "Email from address") { Placeholder = "root@$hostname" },
            new Field("http_proxy", "HTTP proxy") { Placeholder = "http://proxy:3128" },
            new Field("mac_prefix", "MAC address prefix") { Placeholder = "BC:24:11" },
            new Field("next-id", "Next free ID range") { Placeholder = "lower=100,upper=1000000" },
            new Field("max_workers", "Max parallel workers", FieldKind.Number) { Hint = "For bulk actions like start all / stop all." },
            new Field("tag-style", "Tag style") { Placeholder = "shape=full,ordering=config", Hint = "e.g. case-sensitive=0,ordering=alphabetical,shape=circle,color-map=prod:ff0000" },
            new Field("user-tag-access", "Who can set tags") { Placeholder = "user-allow=free" },
            new Field("registered-tags", "Registered tags") { Placeholder = "prod;dev", Hint = "Separated by semicolons." },
            new Field("bwlimit", "Bandwidth limits") { Placeholder = "default=100000 (KiB/s)", Hint = "clone=, default=, migration=, move=, restore=" },
            new Field("migration", "Migration settings") { Placeholder = "type=secure" },
            new Field("description", "Notes", FieldKind.Multiline),
        ],
        Save = form => Client.PutAsync("cluster/options", form),
    }.Build();

    private static readonly IReadOnlyList<(string, string)> ContentTypes =
        [("images", "Disk images"), ("rootdir", "Container disks"), ("iso", "ISO images"), ("vztmpl", "CT templates"), ("backup", "Backups"), ("snippets", "Snippets"), ("import", "Import")];

    private static readonly IReadOnlyList<(string, string)> StorageTypes =
        [("dir", "Directory"), ("nfs", "NFS"), ("cifs", "SMB/CIFS"), ("pbs", "Proxmox Backup Server"), ("lvm", "LVM"), ("lvmthin", "LVM-Thin"),
         ("zfspool", "ZFS"), ("btrfs", "BTRFS"), ("iscsi", "iSCSI"), ("cephfs", "CephFS"), ("rbd", "Ceph RBD")];

    private IReadOnlyList<Field> StorageFields(Dictionary<string, string>? row)
    {
        string[] T(params string[] t) => t;
        return
        [
            new Field("storage", "ID") { Required = true, CreateOnly = true, Placeholder = "nas-backups" },
            new Field("type", "Type", FieldKind.Choice) { Options = StorageTypes, Default = "dir", CreateOnly = true },
            new Field("path", "Directory") { ShowIf = ("type", T("dir", "btrfs")), CreateOnly = true, Placeholder = "/mnt/data" },
            new Field("server", "Server") { ShowIf = ("type", T("nfs", "cifs", "pbs")), Placeholder = "nas.lan" },
            new Field("export", "Export") { ShowIf = ("type", T("nfs")), CreateOnly = true, Placeholder = "/volume1/pve" },
            new Field("share", "Share") { ShowIf = ("type", T("cifs")), CreateOnly = true },
            new Field("subdir", "Subdirectory") { ShowIf = ("type", T("cifs")) },
            new Field("domain", "Domain") { ShowIf = ("type", T("cifs")) },
            new Field("datastore", "Datastore") { ShowIf = ("type", T("pbs")), CreateOnly = true },
            new Field("namespace", "Namespace") { ShowIf = ("type", T("pbs")) },
            new Field("username", "Username") { ShowIf = ("type", T("cifs", "pbs")), Placeholder = "backup@pbs" },
            new Field("password", "Password", FieldKind.Password) { ShowIf = ("type", T("cifs", "pbs")), KeepWhenEmpty = true, Hint = "Stored on the node, never in PDC." },
            new Field("fingerprint", "Server fingerprint") { ShowIf = ("type", T("pbs")), Hint = "From the PBS dashboard; needed for self-signed certificates." },
            new Field("vgname", "Volume group") { ShowIf = ("type", T("lvm", "lvmthin")), CreateOnly = true },
            new Field("thinpool", "Thin pool") { ShowIf = ("type", T("lvmthin")), CreateOnly = true },
            new Field("pool", "ZFS pool") { ShowIf = ("type", T("zfspool")), CreateOnly = true, Placeholder = "rpool/data" },
            new Field("sparse", "Thin provisioning", FieldKind.Bool) { ShowIf = ("type", T("zfspool")) },
            new Field("blocksize", "Block size") { ShowIf = ("type", T("zfspool")), Placeholder = "16k" },
            new Field("portal", "Portal") { ShowIf = ("type", T("iscsi")), CreateOnly = true },
            new Field("target", "Target") { ShowIf = ("type", T("iscsi")), CreateOnly = true },
            new Field("monhost", "Monitors") { ShowIf = ("type", T("cephfs", "rbd")) },
            new Field("content", "Content", FieldKind.Multi) { Options = ContentTypes, Group = "USE" },
            new Field("nodes", "Only on nodes", FieldKind.Multi) { LoadOptions = () => Task.FromResult<IReadOnlyList<(string, string)>>(_state.Nodes.Select(n => (n.Name, n.Name)).ToList()), Hint = "None ticked means all nodes." },
            new Field("shared", "Shared (same storage on every node)", FieldKind.Bool) { ShowIf = ("type", T("dir", "lvm", "iscsi")) },
            new Field("prune-backups", "Keep backups") { Placeholder = "keep-last=3,keep-weekly=4", Hint = "Only used for backups taken to this storage without a job retention." },
            new Field("disable", "Disabled", FieldKind.Bool),
        ];
    }

    private FrameworkElement StorageView() => new ListSection
    {
        Title = "Storage",
        Intro = "Storage definitions. Removing one only forgets it; the data on it is left alone.",
        Load = async () =>
        {
            var rows = (await Client.GetRowsAsync("storage")).ToList();
            var node = _state.Nodes.FirstOrDefault(n => n.IsOnline)?.Name;
            if (node is not null)
            {
                try
                {
                    var use = (await Client.GetStoragesAsync(node)).ToDictionary(s => s.Storage);
                    foreach (var r in rows)
                        if (use.TryGetValue(r.Get("storage"), out var s) && s.Total > 0)
                            r["usage"] = $"{Fmt.Bytes(s.Total - s.Avail)} of {Fmt.Bytes(s.Total)} used";
                }
                catch { }
            }
            return rows;
        },
        Describe = r => new RowInfo(r.Get("storage"),
            $"{StorageTypes.FirstOrDefault(t => t.Item1 == r.Get("type")).Item2 ?? r.Get("type")}  ·  {r.Get("content").Replace(",", ", ")}",
            "", string.Join("  ·  ", new[] { r.Get("path"), r.Get("server"), r.Get("pool"), r.Get("vgname"), r.Get("usage") }.Where(s => s.Length > 0)),
            Muted: r.On("disable")),
        AddLabel = "Storage",
        Fields = StorageFields,
        LoadForEdit = r => Client.GetObjectAsync($"storage/{Pdc.Core.Api.PveClient.Seg(r.Get("storage"))}"),
        Create = form => Client.PostAsync("storage", form),
        Update = (r, form) => Client.PutAsync($"storage/{Pdc.Core.Api.PveClient.Seg(r.Get("storage"))}", form),
        Delete = r => Client.DeleteAsync($"storage/{Pdc.Core.Api.PveClient.Seg(r.Get("storage"))}"),
        DeleteWarning = r => "PDC removes the storage definition only. Files, disks and backups on it stay where they are, but guests using it lose access until it's added back.",
        HeaderActions = [("Scan…", ScanAsync)],
    }.Build();

    /// <summary>Asks a node what an NFS/SMB/PBS server offers, or which LVM/ZFS pools exist locally.</summary>
    private async Task<bool> ScanAsync()
    {
        var node = _state.Nodes.FirstOrDefault(n => n.IsOnline)?.Name;
        if (node is null) return false;
        string[] remote = ["nfs", "cifs", "pbs"];
        var form = await Form.ShowAsync(XamlRoot, "Scan for storage",
        [
            new Field("kind", "What", FieldKind.Choice) { Options = [("nfs", "NFS exports"), ("cifs", "SMB shares"), ("pbs", "PBS datastores"), ("lvm", "LVM volume groups"), ("lvmthin", "LVM thin pools"), ("zfs", "ZFS pools")], Default = "nfs" },
            new Field("server", "Server") { ShowIf = ("kind", remote) },
            new Field("username", "Username") { ShowIf = ("kind", ["cifs", "pbs"]) },
            new Field("password", "Password", FieldKind.Password) { ShowIf = ("kind", ["cifs", "pbs"]) },
            new Field("vg", "Volume group") { ShowIf = ("kind", ["lvmthin"]) },
        ], null, "Scan", $"Runs on {node}.");
        if (form is null) return false;
        var kind = form.GetValueOrDefault("kind") ?? "nfs";
        var q = new Dictionary<string, string?>();
        if (remote.Contains(kind)) q["server"] = form.GetValueOrDefault("server");
        if (kind is "cifs" or "pbs") { q["username"] = form.GetValueOrDefault("username"); q["password"] = form.GetValueOrDefault("password"); }
        if (kind == "lvmthin") q["vg"] = form.GetValueOrDefault("vg");
        try
        {
            var rows = await Client.GetRowsAsync($"nodes/{node}/scan/{kind}", q.Where(kv => !string.IsNullOrEmpty(kv.Value)).ToDictionary());
            var text = rows.Count == 0 ? "Nothing found." : string.Join("\n", rows.Select(r => string.Join("  ", r.Where(kv => kv.Value.Length > 0).Select(kv => $"{kv.Key}={kv.Value}"))));
            await Dialogs.ShowTextAsync(XamlRoot, "Scan results", text);
        }
        catch (Exception ex) { _state.Error("Scan", ex.Message); }
        return false;
    }

    private FrameworkElement PoolsView() => new ListSection
    {
        Title = "Resource pools",
        Intro = "Groups of guests and storage, mostly used to give people permissions on a set of them.",
        Empty = "No pools.",
        Load = () => Client.GetRowsAsync("pools"),
        Describe = r => new RowInfo(r.Get("poolid"), r.Get("comment"), ""),
        AddLabel = "Pool",
        Fields = _ => [new Field("poolid", "Name") { Required = true, CreateOnly = true }, new Field("comment", "Comment")],
        Create = form => Client.PostAsync("pools", form),
        Update = (r, form) => Client.PutAsync($"pools/{Pdc.Core.Api.PveClient.Seg(r.Get("poolid"))}", form),
        Delete = r => Client.DeleteAsync($"pools/{Pdc.Core.Api.PveClient.Seg(r.Get("poolid"))}"),
        DeleteWarning = _ => "The pool must be empty. Guests and storage in it are not affected.",
        Actions = [new RowAction("Members", r => PoolMembersAsync(r.Get("poolid")))],
    }.Build();

    private async Task<bool> PoolMembersAsync(string pool)
    {
        System.Text.Json.JsonElement info;
        try { info = await Client.GetAsync($"pools/{Pdc.Core.Api.PveClient.Seg(pool)}"); }
        catch (Exception ex) { _state.Error(pool, ex.Message); return false; }
        var vms = new List<string>(); var stores = new List<string>();
        if (info.TryGetProperty("members", out var m))
            foreach (var e in m.EnumerateArray())
            {
                var type = e.TryGetProperty("type", out var t) ? t.GetString() : "";
                if (type == "storage" && e.TryGetProperty("storage", out var s)) stores.Add(s.GetString() ?? "");
                else if (e.TryGetProperty("vmid", out var v)) vms.Add(v.ToString());
            }
        var current = new Dictionary<string, string> { ["vms"] = string.Join(',', vms), ["storage"] = string.Join(',', stores) };
        var node = _state.Nodes.FirstOrDefault(n => n.IsOnline)?.Name;
        var form = await Form.ShowAsync(XamlRoot, $"Members of {pool}",
        [
            new Field("vms", "Guests", FieldKind.Multi) { Options = _state.Guests.OrderBy(g => g.VmId).Select(g => (g.VmId.ToString(), $"{g.VmId} {g.Name}")).ToList() },
            new Field("storage", "Storage", FieldKind.Multi)
            {
                LoadOptions = async () => node is null ? [] : (await Client.GetStoragesAsync(node)).Select(s => (s.Storage, s.Storage)).ToList(),
            },
        ], current, "Save", "A guest can only be in one pool.");
        if (form is null || form.Count == 0) return false;
        string[] Set(string k) => (form.TryGetValue(k, out var v) ? v ?? "" : current[k]).Split(',', StringSplitOptions.RemoveEmptyEntries);
        var addVms = Set("vms").Except(vms).ToList(); var delVms = vms.Except(Set("vms")).ToList();
        var addSt = Set("storage").Except(stores).ToList(); var delSt = stores.Except(Set("storage")).ToList();
        var path = $"pools/{Pdc.Core.Api.PveClient.Seg(pool)}";
        return await Ui.Do(pool, "Members updated", async c =>
        {
            if (addVms.Count > 0 || addSt.Count > 0)
                await c.PutAsync(path, new Dictionary<string, string?> { ["vms"] = addVms.Count > 0 ? string.Join(',', addVms) : null, ["storage"] = addSt.Count > 0 ? string.Join(',', addSt) : null, ["allow-move"] = "1" });
            if (delVms.Count > 0 || delSt.Count > 0)
                await c.PutAsync(path, new Dictionary<string, string?> { ["vms"] = delVms.Count > 0 ? string.Join(',', delVms) : null, ["storage"] = delSt.Count > 0 ? string.Join(',', delSt) : null, ["delete"] = "1" });
        });
    }
}
