using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Api;

namespace Pdc.App.Views;

/// <summary>Notifications, metric servers, ACME, device mappings and SDN.</summary>
public sealed partial class DatacenterPage
{
    partial void AddMoreTabs(Tabs tabs)
    {
        tabs.Add("notify", "Notifications", NotificationsView)
            .Add("metrics", "Metric servers", MetricsView)
            .Add("acme", "ACME", AcmeView)
            .Add("mapping", "Device mappings", MappingsView)
            .Add("sdn", "SDN", SdnView);
    }

    /// <summary>JSON arrays from the API → one item per line, for "[]" array fields.</summary>
    private static string Lines(string raw)
    {
        if (!raw.StartsWith('[')) return raw;
        try { return string.Join('\n', JsonDocument.Parse(raw).RootElement.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : e.ToString())); }
        catch { return raw; }
    }

    /// <summary>Loads an object and exposes its array properties under "key[]" for the form.</summary>
    private async Task<Dictionary<string, string>> WithArrays(string path, params string[] arrays)
    {
        var o = await Client.GetObjectAsync(path);
        foreach (var a in arrays) if (o.TryGetValue(a, out var v)) o[a + "[]"] = Lines(v);
        return o;
    }

    /// <summary>Clearing an array field must delete the real key, not "key[]".</summary>
    private static Dictionary<string, string?> FixDelete(Dictionary<string, string?> form)
    {
        if (form.TryGetValue("delete", out var d) && d is not null) form["delete"] = string.Join(',', d.Split(',').Select(k => k.EndsWith("[]") ? k[..^2] : k));
        return form;
    }

    // ---------------------------------------------------------------- notifications

    private FrameworkElement NotificationsView()
    {
        string[] mail = ["sendmail", "smtp"];
        var targets = new ListSection
        {
            Title = "Targets", Intro = "Where notifications go. mail-to-root (built in) emails root@pam's address.",
            Load = () => Client.GetRowsAsync("cluster/notifications/targets"),
            Describe = r => new RowInfo(r.Get("name"), r.Get("type") + (r.Get("origin") == "builtin" ? "  ·  built in" : ""), "\uE715", r.Get("comment"), Muted: r.On("disable")),
            AddLabel = "Target",
            Fields = row =>
            [
                new Field("type", "Type", FieldKind.Choice) { Options = [("sendmail", "Sendmail (local mail)"), ("smtp", "SMTP server"), ("gotify", "Gotify"), ("webhook", "Webhook")], Default = "smtp", CreateOnly = true },
                new Field("name", "Name") { Required = true, CreateOnly = true },
                new Field("mailto-user[]", "Send to users", FieldKind.Multi) { ShowIf = ("type", mail), Separator = "\n", LoadOptions = () => Options("access/users", "userid"), Hint = "Their email address from the Users tab." },
                new Field("mailto[]", "Send to addresses", FieldKind.Multiline) { ShowIf = ("type", mail), Placeholder = "one per line" },
                new Field("from-address", "From address") { ShowIf = ("type", mail) },
                new Field("author", "Author") { ShowIf = ("type", mail), Placeholder = "Proxmox VE" },
                new Field("server", "Server") { ShowIf = ("type", ["smtp", "gotify"]), Placeholder = "smtp.example.com / https://gotify.example.com" },
                new Field("port", "Port", FieldKind.Number) { ShowIf = ("type", ["smtp"]) },
                new Field("mode", "Encryption", FieldKind.Choice) { ShowIf = ("type", ["smtp"]), Options = [("tls", "TLS"), ("starttls", "STARTTLS"), ("insecure", "None")], Default = "tls" },
                new Field("username", "Username") { ShowIf = ("type", ["smtp"]) },
                new Field("password", "Password", FieldKind.Password) { ShowIf = ("type", ["smtp"]), KeepWhenEmpty = true },
                new Field("token", "App token", FieldKind.Password) { ShowIf = ("type", ["gotify"]), KeepWhenEmpty = true },
                new Field("url", "URL") { ShowIf = ("type", ["webhook"]), Placeholder = "https://hooks.example.com/…" },
                new Field("method", "Method", FieldKind.Choice) { ShowIf = ("type", ["webhook"]), Options = Field.Opts("post", "put", "get"), Default = "post" },
                new Field("body", "Body (base64)", FieldKind.Multiline) { ShowIf = ("type", ["webhook"]), Encode = s => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)), Decode = s => { try { return Encoding.UTF8.GetString(Convert.FromBase64String(s)); } catch { return s; } }, Hint = "Templates like {{ title }} and {{ message }} are filled in." },
                new Field("disable", "Disabled", FieldKind.Bool),
                new Field("comment", "Comment"),
            ],
            Create = form => { var t = form["type"]!; form.Remove("type"); return Client.PostAsync($"cluster/notifications/endpoints/{t}", form); },
            LoadForEdit = async r => { var o = await WithArrays($"cluster/notifications/endpoints/{r.Get("type")}/{PveClient.Seg(r.Get("name"))}", "mailto", "mailto-user"); o["type"] = r.Get("type"); return o; },
            Update = (r, form) => Client.PutAsync($"cluster/notifications/endpoints/{r.Get("type")}/{PveClient.Seg(r.Get("name"))}", FixDelete(form)),
            CanDelete = r => r.Get("origin") != "builtin",
            Delete = r => Client.DeleteAsync($"cluster/notifications/endpoints/{r.Get("type")}/{PveClient.Seg(r.Get("name"))}"),
            Actions = [new RowAction("Send test", r => Ui.Do(r.Get("name"), "Test notification sent", c => c.PostAsync($"cluster/notifications/targets/{PveClient.Seg(r.Get("name"))}/test")))],
        };
        var matchers = new ListSection
        {
            Title = "Matchers", Intro = "Which notifications go to which targets. default-matcher sends everything to mail-to-root.",
            Load = () => Client.GetRowsAsync("cluster/notifications/matchers"),
            Describe = r => new RowInfo(r.Get("name"), "→ " + Lines(r.Get("target")).Replace("\n", ", "), "\uE71C",
                string.Join("  ·  ", new[] { Lines(r.Get("match-severity")).Replace("\n", ", "), Lines(r.Get("match-field")).Replace("\n", ", "), r.Get("comment") }.Where(x => x.Length > 0)), Muted: r.On("disable")),
            AddLabel = "Matcher",
            Fields = _ =>
            [
                new Field("name", "Name") { Required = true, CreateOnly = true },
                new Field("target[]", "Send to", FieldKind.Multi) { Separator = "\n", LoadOptions = () => Options("cluster/notifications/targets", "name") },
                new Field("match-severity[]", "Severities", FieldKind.Multi) { Separator = "\n", Options = Field.Opts("info", "notice", "warning", "error", "unknown"), Hint = "None ticked means all." },
                new Field("match-field[]", "Field matches", FieldKind.Multiline) { Placeholder = "exact:type=vzdump\nregex:hostname=^pve", Hint = "One per line." },
                new Field("mode", "Combine with", FieldKind.Choice) { Options = [("all", "All must match"), ("any", "Any can match")], Default = "all" },
                new Field("invert-match", "Invert", FieldKind.Bool),
                new Field("disable", "Disabled", FieldKind.Bool),
                new Field("comment", "Comment"),
            ],
            Create = form => Client.PostAsync("cluster/notifications/matchers", form),
            LoadForEdit = r => WithArrays($"cluster/notifications/matchers/{PveClient.Seg(r.Get("name"))}", "target", "match-severity", "match-field"),
            Update = (r, form) => Client.PutAsync($"cluster/notifications/matchers/{PveClient.Seg(r.Get("name"))}", FixDelete(form)),
            CanDelete = r => r.Get("origin") != "builtin",
            Delete = r => Client.DeleteAsync($"cluster/notifications/matchers/{PveClient.Seg(r.Get("name"))}"),
        };
        return Stack.Of(targets.Build(), matchers.Build());
    }

    // ---------------------------------------------------------------- metric servers

    private FrameworkElement MetricsView() => new ListSection
    {
        Title = "Metric servers", Intro = "Send host and guest statistics to InfluxDB, Graphite or OpenTelemetry for long-term graphs (e.g. Grafana).", Empty = "None.",
        Load = () => Client.GetRowsAsync("cluster/metrics/server"),
        Describe = r => new RowInfo(r.Get("id"), $"{r.Get("type")}  ·  {r.Get("server")}:{r.Get("port")}", "\uE9D9", Muted: r.On("disable")),
        AddLabel = "Metric server",
        Fields = _ =>
        [
            new Field("id", "Name") { Required = true, CreateOnly = true },
            new Field("type", "Type", FieldKind.Choice) { Options = [("influxdb", "InfluxDB"), ("graphite", "Graphite"), ("opentelemetry", "OpenTelemetry")], Default = "influxdb", CreateOnly = true },
            new Field("server", "Server") { Required = true },
            new Field("port", "Port", FieldKind.Number) { Required = true, Default = "8086" },
            new Field("influxdbproto", "Protocol", FieldKind.Choice) { ShowIf = ("type", ["influxdb"]), Options = Field.Opts("udp", "http", "https"), Default = "http" },
            new Field("organization", "Organization") { ShowIf = ("type", ["influxdb"]) },
            new Field("bucket", "Bucket") { ShowIf = ("type", ["influxdb"]) },
            new Field("token", "Token", FieldKind.Password) { ShowIf = ("type", ["influxdb"]), KeepWhenEmpty = true },
            new Field("proto", "Protocol", FieldKind.Choice) { ShowIf = ("type", ["graphite"]), Options = Field.Opts("udp", "tcp"), Default = "udp" },
            new Field("path", "Path prefix") { ShowIf = ("type", ["graphite"]), Placeholder = "proxmox" },
            new Field("disable", "Disabled", FieldKind.Bool),
        ],
        Create = form => { var id = form["id"]!; form.Remove("id"); return Client.PostAsync($"cluster/metrics/server/{PveClient.Seg(id)}", form); },
        LoadForEdit = async r => { var o = await Client.GetObjectAsync($"cluster/metrics/server/{PveClient.Seg(r.Get("id"))}"); o["id"] = r.Get("id"); return o; },
        Update = (r, form) => Client.PutAsync($"cluster/metrics/server/{PveClient.Seg(r.Get("id"))}", form),
        Delete = r => Client.DeleteAsync($"cluster/metrics/server/{PveClient.Seg(r.Get("id"))}"),
    }.Build();

    // ---------------------------------------------------------------- ACME

    private FrameworkElement AcmeView()
    {
        var accounts = new ListSection
        {
            Title = "ACME accounts", Intro = "Let's Encrypt (or another ACME CA) accounts. Then set each host's domains on its Certificates tab and order.", Empty = "No accounts.",
            Load = () => Client.GetRowsAsync("cluster/acme/account"),
            Describe = r => new RowInfo(r.Get("name"), "account", "\uE77B"),
            AddLabel = "Account",
            Fields = _ =>
            [
                new Field("name", "Name") { Required = true, Default = "default" },
                new Field("contact", "Email") { Required = true },
                new Field("directory", "CA", FieldKind.EditChoice)
                {
                    Default = "https://acme-v02.api.letsencrypt.org/directory",
                    LoadOptions = async () => (await Client.GetRowsAsync("cluster/acme/directories")).Select(d => (d.Get("url"), d.Get("name"))).ToList(),
                },
                new Field("agree", "I accept the CA's terms of service", FieldKind.Bool) { Default = "0" },
            ],
            Validate = f => f.GetValueOrDefault("agree") == "1" ? null : "You need to accept the terms of service.",
            Create = async form =>
            {
                var dir = form.GetValueOrDefault("directory");
                var tos = await Client.GetAsync("cluster/acme/tos", new Dictionary<string, string?> { ["directory"] = dir });
                await Ui.Run($"Register ACME account {form["name"]}", c => c.PostTaskAsync("cluster/acme/account", new Dictionary<string, string?>
                {
                    ["name"] = form["name"], ["contact"] = form["contact"], ["directory"] = dir, ["tos_url"] = tos.ValueKind == JsonValueKind.String ? tos.GetString() : null,
                }));
            },
            Delete = async r => { await Ui.Run($"Deactivate ACME account {r.Get("name")}", c => c.DeleteTaskAsync($"cluster/acme/account/{PveClient.Seg(r.Get("name"))}")); },
        };
        var plugins = new ListSection
        {
            Title = "Challenge plugins", Intro = "For DNS validation (needed when the host isn't reachable from the internet on port 80).", Empty = "None; the built-in standalone HTTP challenge is used.",
            Load = () => Client.GetRowsAsync("cluster/acme/plugins"),
            Describe = r => new RowInfo(r.Get("plugin"), $"{r.Get("type")}  ·  {r.Get("api")}", "\uE943", Muted: r.On("disable")),
            AddLabel = "DNS plugin",
            Fields = _ =>
            [
                new Field("id", "Name") { Required = true, CreateOnly = true },
                new Field("api", "DNS provider", FieldKind.EditChoice) { Required = true, LoadOptions = async () => (await Client.GetRowsAsync("cluster/acme/challenge-schema")).Select(s => (s.Get("id"), s.Get("name", s.Get("id")))).ToList() },
                new Field("data", "Credentials", FieldKind.Multiline)
                {
                    Placeholder = "CF_Token=…\nCF_Account_ID=…", Hint = "KEY=value, one per line, as the acme.sh DNS API for your provider expects.",
                    Encode = s => Convert.ToBase64String(Encoding.UTF8.GetBytes(s.Replace("\r\n", "\n"))),
                    Decode = s => { try { return Encoding.UTF8.GetString(Convert.FromBase64String(s)); } catch { return s; } },
                },
                new Field("validation-delay", "Wait before validating (s)", FieldKind.Number) { Default = "30" },
            ],
            Create = form => { form["type"] = "dns"; return Client.PostAsync("cluster/acme/plugins", form); },
            LoadForEdit = r => Client.GetObjectAsync($"cluster/acme/plugins/{PveClient.Seg(r.Get("plugin"))}"),
            Update = (r, form) => Client.PutAsync($"cluster/acme/plugins/{PveClient.Seg(r.Get("plugin"))}", form),
            CanEdit = r => r.Get("type") == "dns",
            CanDelete = r => r.Get("type") == "dns",
            Delete = r => Client.DeleteAsync($"cluster/acme/plugins/{PveClient.Seg(r.Get("plugin"))}"),
        };
        return Stack.Of(accounts.Build(), plugins.Build());
    }

    // ---------------------------------------------------------------- device mappings

    private FrameworkElement MappingsView() => Stack.Of(Mapping("pci", "PCI mappings", "0000:01:00.0", "10de:2204"), Mapping("usb", "USB mappings", "1-2", "046d:c52b"));

    private FrameworkElement Mapping(string kind, string title, string pathEg, string idEg) => new ListSection
    {
        Title = title,
        Intro = "Named devices that guests can use without knowing the host's bus address, and that non-root users can be given access to.",
        Empty = "None.",
        Load = () => Client.GetRowsAsync($"cluster/mapping/{kind}"),
        Describe = r => new RowInfo(r.Get("id"), Lines(r.Get("map")).Replace("\n", "   "), kind == "pci" ? "\uE950" : "\uE88E", r.Get("description")),
        AddLabel = kind.ToUpperInvariant() + " mapping",
        Fields = _ =>
        [
            new Field("id", "Name") { Required = true, CreateOnly = true, Placeholder = kind == "pci" ? "gpu" : "zigbee" },
            new Field("map[]", "Per host", FieldKind.Multiline) { Required = true, Placeholder = $"node=pve1,path={pathEg},id={idEg}", Hint = "One line per host. The Hardware tab's device pickers show each device's path and id." },
            new Field("mdev", "Mediated devices (vGPU)", FieldKind.Bool) { ShowIf = null, Default = "0" },
            new Field("description", "Description"),
        ],
        Create = form => { if (kind == "usb") form.Remove("mdev"); return Client.PostAsync($"cluster/mapping/{kind}", form); },
        LoadForEdit = r => WithArrays($"cluster/mapping/{kind}/{PveClient.Seg(r.Get("id"))}", "map"),
        Update = (r, form) => { if (kind == "usb") form.Remove("mdev"); return Client.PutAsync($"cluster/mapping/{kind}/{PveClient.Seg(r.Get("id"))}", FixDelete(form)); },
        Delete = r => Client.DeleteAsync($"cluster/mapping/{kind}/{PveClient.Seg(r.Get("id"))}"),
    }.Build();

    // ---------------------------------------------------------------- SDN

    private FrameworkElement SdnView()
    {
        var subnets = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        string[] tagged = ["vlan", "qinq"]; string[] overlay = ["vxlan", "evpn"];
        var zones = new ListSection
        {
            Title = "Zones", Intro = "Software-defined networks. Changes are staged: press Apply SDN to make them live on every host.", Empty = "No zones.",
            Load = () => Client.GetRowsAsync("cluster/sdn/zones"),
            Describe = r => new RowInfo(r.Get("zone"), r.Get("type") + (r.Get("pending").Length > 0 || r.Get("state") is { Length: > 0 } st && st != "applied" ? "  ·  not applied" : ""), "\uE968",
                string.Join("  ·  ", new[] { r.Get("bridge"), r.Get("peers"), r.Get("ipam") }.Where(x => x.Length > 0))),
            AddLabel = "Zone",
            Fields = _ =>
            [
                new Field("zone", "Name") { Required = true, CreateOnly = true, Hint = "Up to 8 letters/digits." },
                new Field("type", "Type", FieldKind.Choice) { Options = [("simple", "Simple (isolated bridge, optional NAT)"), ("vlan", "VLAN"), ("qinq", "QinQ"), ("vxlan", "VXLAN"), ("evpn", "EVPN")], Default = "simple", CreateOnly = true },
                new Field("bridge", "Bridge") { ShowIf = ("type", tagged), Placeholder = "vmbr0" },
                new Field("tag", "Service VLAN", FieldKind.Number) { ShowIf = ("type", ["qinq"]) },
                new Field("peers", "Peers") { ShowIf = ("type", ["vxlan"]), Placeholder = "10.0.0.1,10.0.0.2" },
                new Field("controller", "Controller") { ShowIf = ("type", ["evpn"]) },
                new Field("mtu", "MTU", FieldKind.Number),
                new Field("dhcp", "Automatic DHCP", FieldKind.Choice) { ShowIf = ("type", ["simple"]), Options = [("", "Off"), ("dnsmasq", "dnsmasq")] },
                new Field("ipam", "IPAM", FieldKind.EditChoice) { Options = Field.Opts("pve"), Default = "pve" },
                new Field("nodes", "Only on hosts", FieldKind.Multi) { LoadOptions = () => Task.FromResult<IReadOnlyList<(string, string)>>(_state.Nodes.Select(n => (n.Name, n.Name)).ToList()) },
            ],
            Create = form => Client.PostAsync("cluster/sdn/zones", form),
            LoadForEdit = r => Client.GetObjectAsync($"cluster/sdn/zones/{PveClient.Seg(r.Get("zone"))}"),
            Update = (r, form) => Client.PutAsync($"cluster/sdn/zones/{PveClient.Seg(r.Get("zone"))}", form),
            Delete = r => Client.DeleteAsync($"cluster/sdn/zones/{PveClient.Seg(r.Get("zone"))}"),
            DeleteWarning = _ => "The zone must have no VNets.",
            HeaderActions = [("Apply SDN", () => Ui.Run("Apply SDN", c => c.PutTaskAsync("cluster/sdn")))],
        };
        var vnets = new ListSection
        {
            Title = "VNets", Intro = "Virtual networks inside a zone; guests attach to them like a bridge.", Empty = "No VNets.",
            Load = () => Client.GetRowsAsync("cluster/sdn/vnets"),
            Describe = r => new RowInfo(r.Get("vnet"), $"zone {r.Get("zone")}{(r.Get("tag") is { Length: > 0 } t ? "  ·  tag " + t : "")}", "\uE968", r.Get("alias")),
            AddLabel = "VNet",
            Fields = _ =>
            [
                new Field("vnet", "Name") { Required = true, CreateOnly = true },
                new Field("zone", "Zone", FieldKind.Choice) { Required = true, LoadOptions = () => Options("cluster/sdn/zones", "zone") },
                new Field("tag", "Tag (VLAN/VXLAN id)", FieldKind.Number),
                new Field("alias", "Alias"),
                new Field("vlanaware", "VLAN aware", FieldKind.Bool),
            ],
            Create = form => Client.PostAsync("cluster/sdn/vnets", form),
            LoadForEdit = r => Client.GetObjectAsync($"cluster/sdn/vnets/{PveClient.Seg(r.Get("vnet"))}"),
            Update = (r, form) => Client.PutAsync($"cluster/sdn/vnets/{PveClient.Seg(r.Get("vnet"))}", form),
            Delete = r => Client.DeleteAsync($"cluster/sdn/vnets/{PveClient.Seg(r.Get("vnet"))}"),
            Actions = [new RowAction("Subnets", r => { subnets.Content = SubnetsView(r.Get("vnet")); return Task.FromResult(false); })],
        };
        return Stack.Of(zones.Build(), vnets.Build(), subnets);
    }

    private FrameworkElement SubnetsView(string vnet)
    {
        var path = $"cluster/sdn/vnets/{PveClient.Seg(vnet)}/subnets";
        return new ListSection
        {
            Title = $"Subnets of {vnet}", Empty = "No subnets.",
            Load = () => Client.GetRowsAsync(path),
            Describe = r => new RowInfo(r.Get("cidr", r.Get("subnet")), string.Join("  ·  ", new[] { r.Get("gateway") is { Length: > 0 } g ? "gw " + g : "", r.On("snat") ? "SNAT" : "", Lines(r.Get("dhcp-range")).Replace("\n", ", ") }.Where(x => x.Length > 0)), "\uE71D"),
            AddLabel = "Subnet",
            Fields = _ =>
            [
                new Field("subnet", "Subnet (CIDR)") { Required = true, CreateOnly = true, Placeholder = "10.10.0.0/24" },
                new Field("gateway", "Gateway") { Placeholder = "10.10.0.1" },
                new Field("snat", "SNAT (internet access through the host)", FieldKind.Bool),
                new Field("dhcp-range[]", "DHCP ranges", FieldKind.Multiline) { Placeholder = "start-address=10.10.0.100,end-address=10.10.0.200" },
                new Field("dnszoneprefix", "DNS zone prefix"),
            ],
            Create = form => { form["type"] = "subnet"; return Client.PostAsync(path, form); },
            LoadForEdit = r => WithArrays($"{path}/{PveClient.Seg(r.Get("subnet"))}", "dhcp-range"),
            Update = (r, form) => Client.PutAsync($"{path}/{PveClient.Seg(r.Get("subnet"))}", FixDelete(form)),
            Delete = r => Client.DeleteAsync($"{path}/{PveClient.Seg(r.Get("subnet"))}"),
        }.Build();
    }
}
