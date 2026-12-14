using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pdc.App.Views.Kit;
using Pdc.Core.Models;

namespace Pdc.App.Views;

/// <summary>The VM Cloud-init tab: user, password, SSH keys, IP per network card, DNS, and the drive itself.</summary>
public sealed partial class InventoryPage
{
    private void BuildCloudInit(Guest g)
    {
        if (_state.Client is not { } client) return;
        var root = new StackPanel { Spacing = 22 };
        CloudInitPanel.Content = root;
        root.Loaded += async (_, _) =>
        {
            Dictionary<string, string> cfg;
            try { cfg = await client.GetConfigAsync(g); }
            catch (Exception ex) { root.Children.Add(Ui.Label(ex.Message)); return; }
            if (CloudInit.DriveKey(cfg) is not { } drive)
            {
                root.Children.Add(Ui.Label("This VM has no cloud-init drive. Cloud-init sets the user, SSH keys and network of cloud images (and of VMs that have cloud-init installed) on first boot."));
                root.Children.Add(Ui.Button("Add cloud-init drive", async () =>
                {
                    var form = await Form.ShowAsync(XamlRoot, "Add cloud-init drive",
                    [
                        new Field("storage", "Storage", FieldKind.Choice)
                        {
                            Required = true,
                            LoadOptions = async () => (await client.GetStoragesAsync(g.Node, "images")).Select(s => (s.Storage, s.Storage)).ToList(),
                        },
                    ], null, "Add");
                    if (form?.GetValueOrDefault("storage") is not { Length: > 0 } st) return;
                    var key = !cfg.ContainsKey("ide2") ? "ide2" : Hardware.NextFree(cfg, "sata") ?? Hardware.NextFree(cfg, "scsi");
                    if (await Ui.Do(g.DisplayName, "Cloud-init drive added", c => c.SetConfigAsync(g, new Dictionary<string, string?> { [key!] = $"{st}:cloudinit" })))
                        BuildCloudInit(g);
                }, primary: true));
                return;
            }

            var settings = new ObjectSection
            {
                Title = "Cloud-init",
                Intro = $"Drive {drive}. Applied when the VM starts; already-installed guests only pick up some changes (cloud-init runs most modules once).",
                Load = () => client.GetConfigAsync(g),
                Fields =
                [
                    new Field("ciuser", "User") { Placeholder = "the image's default (e.g. debian, ubuntu)" },
                    new Field("cipassword", "Password", FieldKind.Password) { KeepWhenEmpty = true, Hint = "Leave empty to keep the current one. Prefer SSH keys." },
                    new Field("sshkeys", "SSH public keys", FieldKind.Multiline) { Encode = CloudInit.EncodeKeys, Decode = CloudInit.DecodeKeys, Placeholder = "ssh-ed25519 AAAA… you@pc" },
                    new Field("nameserver", "DNS servers") { Placeholder = "the host's" },
                    new Field("searchdomain", "Search domain") { Placeholder = "the host's" },
                    new Field("ciupgrade", "Upgrade packages on first boot", FieldKind.Bool) { Default = "1" },
                    new Field("citype", "Format", FieldKind.Choice) { Options = [("", "Automatic"), ("nocloud", "NoCloud"), ("configdrive2", "ConfigDrive v2"), ("opennebula", "OpenNebula")] },
                ],
                Show = (f, r) => f.Key == "sshkeys" ? CloudInit.DecodeKeys(r.Get("sshkeys")).Split('\n').Select(k => k.Length > 60 ? k[..30] + "…" + k[^25..] : k).DefaultIfEmpty("–").Aggregate((a, b) => a + "\n" + b)
                    : f.Key == "ciupgrade" ? (r.Get("ciupgrade", "1") == "1" ? "Yes" : "No")
                    : f.Key == "citype" ? r.Get("citype", "Automatic") : r.Get(f.Key, "–"),
                Save = form => client.SetConfigAsync(g, form),
                Actions =
                [
                    ("Regenerate drive", () => Ui.Do(g.DisplayName, "Cloud-init drive regenerated", c => c.RegenerateCloudInitAsync(g))),
                    ("Preview", async () =>
                    {
                        try
                        {
                            var user = await client.DumpCloudInitAsync(g, "user");
                            var net = await client.DumpCloudInitAsync(g, "network");
                            await Services.Dialogs.ShowTextAsync(XamlRoot, "What cloud-init will get", $"# user-data\n{user}\n\n# network-config\n{net}");
                        }
                        catch (Exception ex) { _state.Error("Preview", ex.Message); }
                        return false;
                    }),
                ],
            };

            var nets = new ListSection
            {
                Title = "IP configuration",
                Intro = "One entry per network card.",
                Empty = "This VM has no network cards.",
                Load = async () =>
                {
                    var c = await client.GetConfigAsync(g);
                    return c.Keys.Where(k => Hardware.Classify(k, c[k]) == HwKind.Net).OrderBy(k => k.Length).ThenBy(k => k)
                        .Select(k => new Dictionary<string, string> { ["net"] = k, ["nic"] = c[k], ["ipconfig"] = c.GetValueOrDefault("ipconfig" + k[3..], ""), ["digest"] = c.GetValueOrDefault("digest", "") })
                        .ToList();
                },
                Describe = r => new RowInfo(r["net"], r["ipconfig"].Length > 0 ? r["ipconfig"] : "not set (no address)", "", Hardware.Summary(GuestType.Qemu, HwKind.Net, r["nic"])),
                Actions =
                [
                    new RowAction("Edit", async r =>
                    {
                        var cur = PveProps.Parse(r["ipconfig"]);
                        var v4 = cur["ip"]; var v6 = cur["ip6"];
                        var current = new Dictionary<string, string>
                        {
                            ["mode4"] = v4 switch { null => "none", "dhcp" => "dhcp", _ => "static" }, ["ip"] = v4 is { } a && a.Contains('/') ? a : "", ["gw"] = cur["gw"] ?? "",
                            ["mode6"] = v6 switch { null => "none", "dhcp" => "dhcp", "auto" => "auto", _ => "static" }, ["ip6"] = v6 is { } b && b.Contains('/') ? b : "", ["gw6"] = cur["gw6"] ?? "",
                        };
                        var form = await Form.ShowAsync(XamlRoot, $"IP for {r["net"]}",
                        [
                            new Field("mode4", "IPv4", FieldKind.Choice) { Options = [("dhcp", "DHCP"), ("static", "Static"), ("none", "None")] },
                            new Field("ip", "Address (CIDR)") { Placeholder = "192.168.1.50/24", ShowIf = ("mode4", ["static"]) },
                            new Field("gw", "Gateway") { Placeholder = "192.168.1.1", ShowIf = ("mode4", ["static"]) },
                            new Field("mode6", "IPv6", FieldKind.Choice) { Options = [("auto", "SLAAC"), ("dhcp", "DHCPv6"), ("static", "Static"), ("none", "None")] },
                            new Field("ip6", "IPv6 address (CIDR)", FieldKind.Text) { ShowIf = ("mode6", ["static"]) },
                            new Field("gw6", "IPv6 gateway") { ShowIf = ("mode6", ["static"]) },
                        ], current, "Save");
                        if (form is null) return false;
                        string? Val(string k) => form.TryGetValue(k, out var v) ? v : current[k];
                        var m4 = Val("mode4"); var m6 = Val("mode6");
                        var ip = CloudInit.IpConfig(m4 switch { "dhcp" => "dhcp", "static" => Val("ip"), _ => null }, Val("gw"),
                            m6 switch { "dhcp" => "dhcp", "auto" => "auto", "static" => Val("ip6"), _ => null }, Val("gw6"));
                        var key = "ipconfig" + r["net"][3..];
                        var change = ip.Length > 0 ? new Dictionary<string, string?> { [key] = ip } : new Dictionary<string, string?> { ["delete"] = key };
                        if (r["digest"].Length > 0) change["digest"] = r["digest"];
                        return await Ui.Do(g.DisplayName, "IP configuration saved", c => c.SetConfigAsync(g, change));
                    }),
                ],
            };
            root.Children.Add(settings.Build());
            root.Children.Add(nets.Build());
        };
    }

    private async void NewCloudVm_Click(object sender, RoutedEventArgs e) => await GuestDialogs.CloudImageVmAsync(XamlRoot);
}
