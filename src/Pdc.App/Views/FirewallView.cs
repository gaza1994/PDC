using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Api;

namespace Pdc.App.Views;

public enum FirewallLevel { Datacenter, Node, Guest }

/// <summary>
/// Firewall for one level: rules (with move up/down), options, and per level the extras the API
/// offers there: security groups, IP sets and aliases (datacenter), IP sets and aliases (guest), log.
/// </summary>
public static class FirewallView
{
    private static AppState State => AppState.Current;
    private static PveClient Client => State.Client ?? throw new InvalidOperationException("Not connected.");

    public static FrameworkElement Build(string basePath, FirewallLevel level)
    {
        var tabs = new Tabs();
        tabs.Add("rules", "Rules", () => Rules(basePath + "/rules", level, level == FirewallLevel.Datacenter ? "Datacenter rules apply to every node and guest." : null));
        tabs.Add("options", "Options", () => Options(basePath, level));
        if (level == FirewallLevel.Datacenter) tabs.Add("groups", "Security groups", Groups);
        if (level != FirewallLevel.Node)
        {
            tabs.Add("ipset", "IP sets", () => IpSets(basePath + "/ipset"));
            tabs.Add("aliases", "Aliases", () => Aliases(basePath + "/aliases"));
        }
        if (level != FirewallLevel.Datacenter)
            tabs.Add("log", "Log", () => new TextSection { Title = "Firewall log", Load = async () => (await Client.GetRowsAsync(basePath + "/log", new Dictionary<string, string?> { ["limit"] = "1000" })).Select(r => r.Get("t")).ToList() }.Build());
        tabs.Show("rules");
        return tabs.View;
    }

    private static readonly IReadOnlyList<(string, string)> Actions = [("ACCEPT", "Accept"), ("DROP", "Drop"), ("REJECT", "Reject")];

    private static IReadOnlyList<Field> RuleFields(bool allowGroup) =>
    [
        new Field("type", "Direction", FieldKind.Choice) { Options = allowGroup ? [("in", "In"), ("out", "Out"), ("forward", "Forward"), ("group", "Security group")] : [("in", "In"), ("out", "Out"), ("forward", "Forward")], Default = "in" },
        new Field("action", "Action", FieldKind.Choice) { Options = Actions, Default = "ACCEPT", ShowIf = ("type", ["in", "out", "forward"]) },
        new Field("groupname", "Group", FieldKind.Choice)
        {
            ShowIf = ("type", ["group"]),
            LoadOptions = async () => (await Client.GetRowsAsync("cluster/firewall/groups")).Select(g => (g.Get("group"), g.Get("group"))).ToList(),
        },
        new Field("enable", "Enabled", FieldKind.Bool) { Default = "1" },
        new Field("macro", "Macro", FieldKind.EditChoice)
        {
            ShowIf = ("type", ["in", "out", "forward"]), Hint = "A predefined service, e.g. SSH, HTTPS, Ping. Leave empty to give a protocol and ports.",
            LoadOptions = async () => (await Client.GetRowsAsync("cluster/firewall/macros")).Select(m => (m.Get("macro"), $"{m.Get("macro")}  –  {m.Get("descr")}")).Prepend(("", "None")).ToList(),
        },
        new Field("proto", "Protocol", FieldKind.EditChoice) { ShowIf = ("type", ["in", "out", "forward"]), Options = [("", "Any"), ("tcp", "tcp"), ("udp", "udp"), ("icmp", "icmp"), ("ipv6-icmp", "ipv6-icmp")] },
        new Field("source", "Source") { ShowIf = ("type", ["in", "out", "forward"]), Placeholder = "any, 192.168.1.0/24, +ipset, alias" },
        new Field("sport", "Source port") { ShowIf = ("type", ["in", "out", "forward"]) },
        new Field("dest", "Destination") { ShowIf = ("type", ["in", "out", "forward"]), Placeholder = "any" },
        new Field("dport", "Destination port") { ShowIf = ("type", ["in", "out", "forward"]), Placeholder = "22, 80:90" },
        new Field("iface", "Interface") { Placeholder = "net0 (guests) / vmbr0 (hosts)" },
        new Field("log", "Log level", FieldKind.Choice) { Options = [("", "Default (nolog)"), ("nolog", "nolog"), ("info", "info"), ("notice", "notice"), ("warning", "warning"), ("err", "err")], ShowIf = ("type", ["in", "out", "forward"]) },
        new Field("comment", "Comment"),
    ];

    /// <summary>Rules for a rules endpoint (datacenter, node, guest, or a security group).</summary>
    public static FrameworkElement Rules(string path, FirewallLevel level, string? intro = null)
    {
        ListSection? list = null;
        list = new ListSection
        {
            Title = "Rules", Intro = (intro is null ? "" : intro + " ") + "Rules are checked top to bottom; the first match wins.", Empty = "No rules.",
            Load = async () => (await Client.GetRowsAsync(path)).OrderBy(r => int.TryParse(r.Get("pos"), out var p) ? p : 0).ToList(),
            Describe = r =>
            {
                var what = r.Get("type") == "group" ? $"group {r.Get("action")}"
                    : $"{r.Get("action")}  {(r.Get("macro") is { Length: > 0 } m ? m : r.Get("proto", "any"))}{(r.Get("dport") is { Length: > 0 } dp ? " port " + dp : "")}";
                var flow = string.Join("  ", new[] { r.Get("source") is { Length: > 0 } s ? "from " + s : "", r.Get("dest") is { Length: > 0 } d ? "to " + d : "", r.Get("iface") is { Length: > 0 } i ? "on " + i : "" }.Where(x => x.Length > 0));
                return new RowInfo($"{r.Get("pos")}.  {r.Get("type").ToUpperInvariant()}  {what}", flow.Length > 0 ? flow : "any", "", r.Get("comment"), Muted: !r.On("enable"),
                    GlyphBrush: r.Get("action") == "ACCEPT" ? "PdcRunningBrush" : r.Get("type") == "group" ? "PdcAccentBrush" : "PdcDangerBrush");
            },
            AddLabel = "Rule",
            Fields = _ => RuleFields(level != FirewallLevel.Datacenter || !path.Contains("/groups/")),
            Create = form => Client.PostAsync(path, GroupToAction(form, null)),
            LoadForEdit = async r =>
            {
                var o = await Client.GetObjectAsync($"{path}/{r.Get("pos")}");
                if (o.Get("type") == "group") o["groupname"] = o.Get("action");
                return o;
            },
            Update = (r, form) => Client.PutAsync($"{path}/{r.Get("pos")}", GroupToAction(form, r)),
            Delete = r => Client.DeleteAsync($"{path}/{r.Get("pos")}"),
            DeleteWarning = _ => "Takes effect straight away.",
            Actions =
            [
                new RowAction("↑", r => Ui.Do("Firewall", "Moved", c => c.PutAsync($"{path}/{r.Get("pos")}", new Dictionary<string, string?> { ["moveto"] = (int.Parse(r.Get("pos")) - 1).ToString() })), r => r.Get("pos") != "0"),
                new RowAction("↓", r => Ui.Do("Firewall", "Moved", c => c.PutAsync($"{path}/{r.Get("pos")}", new Dictionary<string, string?> { ["moveto"] = (int.Parse(r.Get("pos")) + 2).ToString() }))),
                new RowAction("Enable", r => Ui.Do("Firewall", "Enabled", c => c.PutAsync($"{path}/{r.Get("pos")}", new Dictionary<string, string?> { ["enable"] = "1" })), r => !r.On("enable")),
                new RowAction("Disable", r => Ui.Do("Firewall", "Disabled", c => c.PutAsync($"{path}/{r.Get("pos")}", new Dictionary<string, string?> { ["enable"] = "0" })), r => r.On("enable")),
            ],
        };
        return list.Build();
    }

    /// <summary>The form keeps the group choice apart from the action choice; the API uses "action" for both.</summary>
    private static Dictionary<string, string?> GroupToAction(Dictionary<string, string?> form, Dictionary<string, string>? row)
    {
        var f = new Dictionary<string, string?>(form);
        if (f.Remove("groupname", out var g) && (f.GetValueOrDefault("type") ?? row?.Get("type")) == "group") f["action"] = g;
        if (f.TryGetValue("delete", out var del) && del is not null)
        {
            var keys = del.Split(',').Where(k => k != "groupname").ToList();
            if (keys.Count > 0) f["delete"] = string.Join(',', keys); else f.Remove("delete");
        }
        return f;
    }

    private static FrameworkElement Options(string basePath, FirewallLevel level)
    {
        var policy = new[] { ("ACCEPT", "Accept"), ("DROP", "Drop"), ("REJECT", "Reject") };
        var logLevels = new[] { ("nolog", "nolog"), ("info", "info"), ("notice", "notice"), ("warning", "warning"), ("err", "err"), ("crit", "crit"), ("alert", "alert"), ("emerg", "emerg"), ("debug", "debug") };
        List<Field> fields = [new Field("enable", "Firewall enabled", FieldKind.Bool) { Default = "0", Hint = level == FirewallLevel.Datacenter ? "Off at datacenter level means no firewall anywhere." : null }];
        switch (level)
        {
            case FirewallLevel.Datacenter:
                fields.AddRange(
                [
                    new Field("policy_in", "Inbound policy", FieldKind.Choice) { Options = policy, Default = "DROP", Hint = "Before enabling, make sure a rule allows 8006 and 22 from where you manage from, or you lock yourself out." },
                    new Field("policy_out", "Outbound policy", FieldKind.Choice) { Options = policy, Default = "ACCEPT" },
                    new Field("policy_forward", "Forward policy", FieldKind.Choice) { Options = policy, Default = "ACCEPT" },
                    new Field("ebtables", "ebtables", FieldKind.Bool) { Default = "1" },
                    new Field("log_ratelimit", "Log rate limit") { Placeholder = "enable=1,rate=1/second,burst=5" },
                ]);
                break;
            case FirewallLevel.Node:
                fields.AddRange(
                [
                    new Field("log_level_in", "Log level in", FieldKind.Choice) { Options = logLevels, Default = "nolog" },
                    new Field("log_level_out", "Log level out", FieldKind.Choice) { Options = logLevels, Default = "nolog" },
                    new Field("log_level_forward", "Log level forward", FieldKind.Choice) { Options = logLevels, Default = "nolog" },
                    new Field("nosmurfs", "SMURFS filter", FieldKind.Bool) { Default = "1" },
                    new Field("tcpflags", "TCP flags filter", FieldKind.Bool) { Default = "0" },
                    new Field("ndp", "Allow NDP", FieldKind.Bool) { Default = "1" },
                    new Field("nftables", "Use nftables (tech preview)", FieldKind.Bool) { Default = "0" },
                    new Field("nf_conntrack_max", "nf_conntrack_max", FieldKind.Number) { Default = "262144" },
                ]);
                break;
            case FirewallLevel.Guest:
                fields.AddRange(
                [
                    new Field("policy_in", "Inbound policy", FieldKind.Choice) { Options = policy, Default = "DROP" },
                    new Field("policy_out", "Outbound policy", FieldKind.Choice) { Options = policy, Default = "ACCEPT" },
                    new Field("dhcp", "Allow DHCP", FieldKind.Bool) { Default = "1" },
                    new Field("ndp", "Allow NDP", FieldKind.Bool) { Default = "1" },
                    new Field("radv", "Allow router advertisement", FieldKind.Bool) { Default = "0" },
                    new Field("macfilter", "MAC filter", FieldKind.Bool) { Default = "1" },
                    new Field("ipfilter", "IP filter", FieldKind.Bool) { Default = "0" },
                    new Field("log_level_in", "Log level in", FieldKind.Choice) { Options = logLevels, Default = "nolog" },
                    new Field("log_level_out", "Log level out", FieldKind.Choice) { Options = logLevels, Default = "nolog" },
                ]);
                break;
        }
        return new ObjectSection
        {
            Title = "Firewall options",
            Intro = level == FirewallLevel.Guest ? "Also tick \"Firewall\" on the guest's network card (Hardware tab) for rules to apply to it." : null,
            Load = () => Client.GetObjectAsync(basePath + "/options"),
            Fields = fields,
            Save = form => Client.PutAsync(basePath + "/options", form),
        }.Build();
    }

    private static FrameworkElement Groups()
    {
        var detail = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var list = new ListSection
        {
            Title = "Security groups", Intro = "Named sets of rules you can add to any host or guest with a single \"group\" rule.", Empty = "No security groups.",
            Load = () => Client.GetRowsAsync("cluster/firewall/groups"),
            Describe = r => new RowInfo(r.Get("group"), r.Get("comment"), ""),
            AddLabel = "Group",
            Fields = _ => [new Field("group", "Name") { Required = true, CreateOnly = true, Placeholder = "webserver" }, new Field("comment", "Comment")],
            Create = form => Client.PostAsync("cluster/firewall/groups", form),
            Update = (r, form) => Client.PostAsync("cluster/firewall/groups", new Dictionary<string, string?>(form) { ["group"] = r.Get("group"), ["rename"] = r.Get("group") }),
            Delete = r => Client.DeleteAsync($"cluster/firewall/groups/{PveClient.Seg(r.Get("group"))}"),
            DeleteWarning = _ => "The group must be empty and unused.",
            Actions = [new RowAction("Rules", r => { detail.Content = Rules($"cluster/firewall/groups/{PveClient.Seg(r.Get("group"))}", FirewallLevel.Datacenter, $"Rules in group {r.Get("group")}."); return Task.FromResult(false); })],
        };
        return Stack.Of(list.Build(), detail);
    }

    private static FrameworkElement IpSets(string path)
    {
        var detail = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var list = new ListSection
        {
            Title = "IP sets", Intro = "Named lists of addresses, used in rules as +name.", Empty = "No IP sets.",
            Load = () => Client.GetRowsAsync(path),
            Describe = r => new RowInfo(r.Get("name"), r.Get("comment"), ""),
            AddLabel = "IP set",
            Fields = _ => [new Field("name", "Name") { Required = true, CreateOnly = true }, new Field("comment", "Comment")],
            Create = form => Client.PostAsync(path, form),
            Update = (r, form) => Client.PostAsync(path, new Dictionary<string, string?>(form) { ["name"] = r.Get("name"), ["rename"] = r.Get("name") }),
            Delete = r => Client.DeleteAsync($"{path}/{PveClient.Seg(r.Get("name"))}", new Dictionary<string, string?> { ["force"] = "1" }),
            Actions = [new RowAction("Entries", r => { detail.Content = Entries($"{path}/{PveClient.Seg(r.Get("name"))}", r.Get("name")); return Task.FromResult(false); })],
        };
        return Stack.Of(list.Build(), detail);
    }

    private static FrameworkElement Entries(string path, string name) => new ListSection
    {
        Title = $"Entries in {name}", Empty = "Empty.",
        Load = () => Client.GetRowsAsync(path),
        Describe = r => new RowInfo((r.On("nomatch") ? "! " : "") + r.Get("cidr"), r.Get("comment"), ""),
        AddLabel = "Entry",
        Fields = _ => [new Field("cidr", "Address or network") { Required = true, CreateOnly = true, Placeholder = "192.168.1.0/24" }, new Field("nomatch", "Exclude (nomatch)", FieldKind.Bool) { Default = "0" }, new Field("comment", "Comment")],
        Create = form => Client.PostAsync(path, form),
        Update = (r, form) => Client.PutAsync($"{path}/{PveClient.Seg(r.Get("cidr"))}", form),
        Delete = r => Client.DeleteAsync($"{path}/{PveClient.Seg(r.Get("cidr"))}"),
    }.Build();

    private static FrameworkElement Aliases(string path) => new ListSection
    {
        Title = "Aliases", Intro = "Names for addresses, usable as source or destination in rules.", Empty = "No aliases.",
        Load = () => Client.GetRowsAsync(path),
        Describe = r => new RowInfo(r.Get("name"), r.Get("cidr"), "", r.Get("comment")),
        AddLabel = "Alias",
        Fields = _ => [new Field("name", "Name") { Required = true }, new Field("cidr", "Address or network") { Required = true }, new Field("comment", "Comment")],
        Create = form => Client.PostAsync(path, form),
        Update = (r, form) => Client.PutAsync($"{path}/{PveClient.Seg(r.Get("name"))}", new Dictionary<string, string?>(form) { ["cidr"] = form.GetValueOrDefault("cidr") ?? r.Get("cidr"), ["rename"] = form.GetValueOrDefault("name") }),
        Delete = r => Client.DeleteAsync($"{path}/{PveClient.Seg(r.Get("name"))}"),
    }.Build();
}
