using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Api;

namespace Pdc.App.Views;

/// <summary>Cluster status and creation/joining, high availability, replication and Ceph (read only).</summary>
public sealed partial class DatacenterPage
{
    partial void AddClusterTabs(Tabs tabs)
    {
        tabs.Add("cluster", "Cluster", ClusterView)
            .Add("ha", "HA", HaView)
            .Add("replication", "Replication", ReplicationView)
            .Add("ceph", "Ceph", CephView);
    }

    private bool SingleNode => _state.Nodes.Count <= 1;

    private FrameworkElement ClusterView()
    {
        var root = new StackPanel { Spacing = 12 };
        root.Loaded += async (_, _) =>
        {
            root.Children.Clear();
            List<Dictionary<string, string>> status;
            try { status = (await Client.GetRowsAsync("cluster/status")).ToList(); }
            catch (Exception ex) { root.Children.Add(Ui.Label(ex.Message)); return; }
            var cluster = status.FirstOrDefault(r => r.Get("type") == "cluster");
            root.Children.Add(Ui.Caps("STATUS"));
            if (cluster is null)
            {
                root.Children.Add(Ui.Label("This host isn't in a cluster. That's fine for a single machine: everything else in PDC works the same. A cluster lets you migrate guests between hosts and use HA, replication and shared storage."));
                var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                bar.Children.Add(Ui.Button("Create cluster…", CreateClusterAsync));
                bar.Children.Add(Ui.Button("Join a cluster…", JoinClusterAsync));
                root.Children.Add(bar);
            }
            else
            {
                root.Children.Add(Ui.Row("\uE912", cluster.Get("name"), $"{cluster.Get("nodes")} nodes  ·  {(cluster.On("quorate") ? "quorate" : "NOT quorate")}  ·  config version {cluster.Get("version")}", [], glyphBrush: cluster.On("quorate") ? "PdcRunningBrush" : "PdcDangerBrush"));
                foreach (var n in status.Where(r => r.Get("type") == "node"))
                    root.Children.Add(Ui.Row("\uE7F8", n.Get("name"), $"{n.Get("ip")}  ·  {(n.On("online") ? "online" : "offline")}{(n.On("local") ? "  ·  this host" : "")}", [], muted: !n.On("online"), glyphBrush: n.On("online") ? "PdcRunningBrush" : "PdcDangerBrush"));
                root.Children.Add(Ui.Button("Join information…", async () =>
                {
                    try
                    {
                        var j = await Client.GetAsync("cluster/config/join");
                        var info = new System.Text.StringBuilder();
                        if (j.TryGetProperty("nodelist", out var nl))
                            foreach (var n in nl.EnumerateArray())
                                info.AppendLine($"{n.GetProperty("name").GetString()}  {(n.TryGetProperty("pve_addr", out var a) ? a.GetString() : "")}  fingerprint {(n.TryGetProperty("pve_fp", out var fp) ? fp.GetString() : "")}");
                        await Dialogs.ShowTextAsync(XamlRoot, "Join information", "To add another host, use \"Join a cluster\" on it with one of these addresses, the fingerprint and root's password.\n\n" + info);
                    }
                    catch (Exception ex) { _state.Error("Join information", ex.Message); }
                }));
            }
        };
        return root;
    }

    private async Task CreateClusterAsync()
    {
        var form = await Form.ShowAsync(XamlRoot, "Create cluster",
        [
            new Field("clustername", "Cluster name") { Required = true, Placeholder = "homelab" },
            new Field("link0", "Cluster network address") { Placeholder = "this host's IP (default)", Hint = "Corosync traffic; a dedicated network is best." },
        ], null, "Create", "Turns this host into the first member of a new cluster. It can't easily be undone, but nothing about your guests changes.");
        if (form is null) return;
        await Ui.Run($"Create cluster {form["clustername"]}", c => c.PostTaskAsync("cluster/config", form));
    }

    private async Task JoinClusterAsync()
    {
        var form = await Form.ShowAsync(XamlRoot, "Join a cluster",
        [
            new Field("hostname", "Address of a cluster member") { Required = true },
            new Field("fingerprint", "Its certificate fingerprint") { Required = true, Hint = "From \"Join information\" on that cluster." },
            new Field("password", "Its root password", FieldKind.Password) { Required = true },
            new Field("link0", "This host's cluster network address"),
            new Field("force", "Force (host was in a cluster before)", FieldKind.Bool) { Default = "0" },
            new Field("confirm", "Type JOIN to confirm") { Required = true },
        ], null, "Join",
        "This host must have no guests (their IDs could clash) and becomes part of the other cluster. Its own settings (storage, users, firewall) are replaced by the cluster's. PDC loses its connection while it joins.",
        f => f.GetValueOrDefault("confirm")?.Trim() == "JOIN" ? null : "Type JOIN to confirm.");
        if (form is null) return;
        form.Remove("confirm");
        await Ui.Run("Join cluster", c => c.PostTaskAsync("cluster/config/join", form));
    }

    private FrameworkElement NeedsCluster(string what, Func<FrameworkElement> real) =>
        SingleNode ? Ui.Label($"{what} needs at least two hosts in a cluster. With one host there's nothing to fail over or replicate to.") : real();

    private FrameworkElement HaView() => NeedsCluster("High availability", () =>
    {
        var status = new TextSection
        {
            Title = "HA status", Tail = false,
            Load = async () => (await Client.GetRowsAsync("cluster/ha/status/current")).Select(r => $"{r.Get("id"),-24} {r.Get("status")}").ToList(),
        };
        var resources = new ListSection
        {
            Title = "HA resources", Intro = "Guests that are restarted on another host if theirs fails. Needs shared or replicated storage and at least three votes.", Empty = "None.",
            Load = () => Client.GetRowsAsync("cluster/ha/resources"),
            Describe = r => new RowInfo(r.Get("sid"), $"{r.Get("state", "started")}{(r.Get("group") is { Length: > 0 } g ? "  ·  group " + g : "")}", "\uE83D", r.Get("comment")),
            AddLabel = "Resource",
            Fields = _ =>
            [
                new Field("sid", "Guest", FieldKind.Choice) { Required = true, CreateOnly = true, Options = _state.Guests.OrderBy(g => g.VmId).Select(g => ($"{(g.Type == Pdc.Core.Models.GuestType.Lxc ? "ct" : "vm")}:{g.VmId}", $"{g.VmId} {g.Name}")).ToList() },
                new Field("state", "Requested state", FieldKind.Choice) { Options = Field.Opts("started", "stopped", "disabled", "ignored"), Default = "started" },
                new Field("max_restart", "Max restarts", FieldKind.Number) { Default = "1" },
                new Field("max_relocate", "Max relocations", FieldKind.Number) { Default = "1" },
                new Field("comment", "Comment"),
            ],
            Create = form => Client.PostAsync("cluster/ha/resources", form),
            LoadForEdit = r => Client.GetObjectAsync($"cluster/ha/resources/{PveClient.Seg(r.Get("sid"))}"),
            Update = (r, form) => Client.PutAsync($"cluster/ha/resources/{PveClient.Seg(r.Get("sid"))}", form),
            Delete = r => Client.DeleteAsync($"cluster/ha/resources/{PveClient.Seg(r.Get("sid"))}"),
            DeleteWarning = _ => "The guest keeps running; it just isn't managed by HA any more.",
        };
        return Stack.Of(status.Build(), resources.Build());
    });

    private FrameworkElement ReplicationView() => NeedsCluster("Replication", () => new ListSection
    {
        Title = "Replication jobs", Intro = "Copies a guest's ZFS disks to another host on a schedule, for fast migration and HA.", Empty = "None.",
        Load = () => Client.GetRowsAsync("cluster/replication"),
        Describe = r => new RowInfo(r.Get("id"), $"to {r.Get("target")}  ·  {r.Get("schedule", "*/15")}", "\uE8AB", r.Get("comment"), Muted: r.On("disable")),
        AddLabel = "Job",
        Fields = _ =>
        [
            new Field("id", "Job ID") { Required = true, CreateOnly = true, Placeholder = "100-0 (guest ID, dash, number)" },
            new Field("target", "Target host", FieldKind.Choice) { Required = true, Options = _state.Nodes.Select(n => (n.Name, n.Name)).ToList() },
            new Field("schedule", "Schedule") { Placeholder = "*/15" },
            new Field("rate", "Rate limit (MB/s)", FieldKind.Number),
            new Field("disable", "Disabled", FieldKind.Bool),
            new Field("comment", "Comment"),
        ],
        Create = form => { form["type"] = "local"; return Client.PostAsync("cluster/replication", form); },
        LoadForEdit = r => Client.GetObjectAsync($"cluster/replication/{PveClient.Seg(r.Get("id"))}"),
        Update = (r, form) => Client.PutAsync($"cluster/replication/{PveClient.Seg(r.Get("id"))}", form),
        Delete = r => Client.DeleteAsync($"cluster/replication/{PveClient.Seg(r.Get("id"))}"),
    }.Build());

    private FrameworkElement CephView() => new TextSection
    {
        Title = "Ceph", Tail = false,
        Intro = "Read only. Ceph is set up and managed in the web UI.",
        Load = async () =>
        {
            try
            {
                var s = await Client.GetAsync("cluster/ceph/status");
                var health = s.TryGetProperty("health", out var h) && h.TryGetProperty("status", out var st) ? st.GetString() : "?";
                var lines = new List<string> { $"Health: {health}" };
                if (s.TryGetProperty("health", out h) && h.TryGetProperty("checks", out var checks) && checks.ValueKind == JsonValueKind.Object)
                    foreach (var c in checks.EnumerateObject())
                        lines.Add($"  {c.Name}: {(c.Value.TryGetProperty("summary", out var sm) && sm.TryGetProperty("message", out var m) ? m.GetString() : "")}");
                if (s.TryGetProperty("pgmap", out var pg))
                    lines.Add($"Data: {Fmt.Bytes(pg.TryGetProperty("bytes_used", out var u) ? u.GetInt64() : 0)} used of {Fmt.Bytes(pg.TryGetProperty("bytes_total", out var t) ? t.GetInt64() : 0)}");
                return lines;
            }
            catch { return ["Ceph isn't installed on this cluster."]; }
        },
    }.Build();
}
