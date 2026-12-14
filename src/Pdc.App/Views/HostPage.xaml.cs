using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Models;

namespace Pdc.App.Views;

/// <summary>Everything about one node: summary and graphs, updates, repositories, services, logs, system settings, certificates.</summary>
public sealed partial class HostPage : Page
{
    private readonly AppState _state = AppState.Current;
    private string _node = "";
    /// <summary>The host this page shows.</summary>
    public string Node => _node;

    /// <summary>Switches to one of the tabs: summary, updates, repos, services, syslog, journal, system, network, disks, firewall, certs, report.</summary>
    public void ShowTab(string key) => _tabs.Show(key);
    private readonly Tabs _tabs = new();

    public HostPage() => InitializeComponent();

    private Pdc.Core.Api.PveClient Client => _state.Client ?? throw new InvalidOperationException("Not connected.");

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        _node = e.Parameter as string ?? _state.Nodes.FirstOrDefault()?.Name ?? "";
        TitleText.Text = _node;
        CrumbText.Text = _node;
        var info = _state.Nodes.FirstOrDefault(n => n.Name == _node);
        SubText.Text = info is null ? "" : info.IsOnline ? $"online · up {Fmt.Uptime(info.Uptime)}" : "offline";
        BuildHeader();
        _tabs.Add("summary", "Summary", SummaryView)
             .Add("updates", "Updates", UpdatesView)
             .Add("repos", "Repositories", ReposView)
             .Add("services", "Services", ServicesView)
             .Add("syslog", "System log", () => new TextSection { Title = "System log", Load = () => Client.GetSyslogAsync(_node, 2000) }.Build())
             .Add("journal", "Journal", () => new TextSection { Title = "Journal", Load = () => Client.GetJournalAsync(_node, 2000) }.Build())
             .Add("system", "Time, DNS, hosts", SystemView)
             .Add("network", "Network", NetworkView)
             .Add("disks", "Disks", DisksView)
             .Add("firewall", "Firewall", () => FirewallView.Build($"nodes/{_node}/firewall", FirewallLevel.Node))
             .Add("certs", "Certificates", CertificatesView)
             .Add("report", "Report", () => new TextSection
             {
                 Title = "System report", Tail = false,
                 Intro = "Everything support usually asks for, in one place. Select and copy what you need.",
                 Load = async () => (await Client.GetTextAsync($"nodes/{_node}/report")).Split('\n'),
             }.Build());
        Body.Content = _tabs.View;
        _tabs.Show("summary");
    }

    private void Back_Click(object sender, RoutedEventArgs e) => App.MainWindow?.Navigate("hosts");

    private void BuildHeader()
    {
        HeaderActions.Children.Clear();
        HeaderActions.Children.Add(Ui.Button("Open shell", () => { _state.OpenHostShell(_node); return Task.CompletedTask; }, primary: true));
        HeaderActions.Children.Add(Ui.Button("Start all", async () =>
        {
            if (await Dialogs.ConfirmAsync(XamlRoot, $"Start every guest on {_node}?", "Guests start in their startup order, including ones without start-at-boot.", "Start all"))
                await Ui.Run($"Start all guests on {_node}", c => c.BulkGuestsAsync(_node, "startall"));
        }));
        HeaderActions.Children.Add(Ui.Button("Shut down all", async () =>
        {
            if (await Dialogs.ConfirmAsync(XamlRoot, $"Shut down every guest on {_node}?", "Each guest gets a clean shutdown, in reverse startup order.", "Shut down all", destructive: true))
                await Ui.Run($"Stop all guests on {_node}", c => c.BulkGuestsAsync(_node, "stopall"));
        }));
        HeaderActions.Children.Add(Ui.Button("Reboot", async () =>
        {
            if (await Dialogs.ConfirmAsync(XamlRoot, $"Reboot {_node}?", "Running guests are shut down first and started again afterwards if they're set to start at boot. PDC loses the connection until the host is back.", "Reboot", destructive: true))
                await Ui.Do(_node, "Rebooting", c => c.NodePowerAsync(_node, "reboot"));
        }, danger: true));
        HeaderActions.Children.Add(Ui.Button("Shut down", async () =>
        {
            if (await Dialogs.ConfirmAsync(XamlRoot, $"Shut down {_node}?", "Running guests are shut down, then the host powers off. You'll need physical access or IPMI/WoL to turn it back on.", "Shut down", destructive: true))
                await Ui.Do(_node, "Shutting down", c => c.NodePowerAsync(_node, "shutdown"));
        }, danger: true));
    }

    // ---------------------------------------------------------------- summary

    private FrameworkElement SummaryView()
    {
        var root = new StackPanel { Spacing = 16 };
        var facts = new Grid { ColumnSpacing = 24, RowSpacing = 6 };
        facts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
        facts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(Ui.Caps("STATUS"));
        root.Children.Add(new Border { Background = Ui.Brush("PdcBgBrush"), CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 10, 14, 10), Child = facts });

        var range = "hour";
        var charts = new StackPanel { Spacing = 12 };
        var cpu = new MiniChart { Title = "CPU and IO delay" };
        var mem = new MiniChart { Title = "Memory" };
        var net = new MiniChart { Title = "Network  (in / out)" };
        var load = new MiniChart { Title = "Load average" };
        var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var chipList = new List<Button>();
        foreach (var (key, label) in new[] { ("hour", "Hour"), ("day", "Day"), ("week", "Week"), ("month", "Month"), ("year", "Year") })
        {
            var chip = new Button { Content = label, Tag = key, Style = Ui.Style("PdcChip"), Padding = new Thickness(8, 2, 8, 2) };
            chip.Click += async (_, _) => { range = key; foreach (var c in chipList) Ui.Highlight(c, (string)c.Tag == range); await LoadCharts(); };
            chipList.Add(chip);
            chips.Children.Add(chip);
        }
        foreach (var c in chipList) Ui.Highlight(c, (string)c.Tag == range);
        charts.Children.Add(chips);
        foreach (var c in new[] { cpu, mem, net, load }) charts.Children.Add(c);
        root.Children.Add(Ui.Caps("HISTORY"));
        root.Children.Add(new Border { Background = Ui.Brush("PdcBgBrush"), CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 10, 14, 10), Child = charts });

        async Task LoadFacts()
        {
            try
            {
                var s = await Client.GetNodeSummaryAsync(_node);
                SubText.Text = $"{s.PveVersion}  ·  up {Fmt.Uptime(s.Uptime)}";
                var rows = new (string, string)[]
                {
                    ("Version", s.PveVersion), ("Kernel", s.Kernel),
                    ("CPU", $"{s.CpuModel}  ({s.Cpus} threads, {s.Sockets} socket{(s.Sockets == 1 ? "" : "s")})"),
                    ("CPU use", $"{s.Cpu * 100:0.#}%  ·  IO delay {s.IoWait * 100:0.##}%"),
                    ("Load average", s.LoadAvg), ("Uptime", Fmt.Uptime(s.Uptime)),
                    ("Memory", $"{Fmt.Bytes(s.MemUsed)} of {Fmt.Bytes(s.MemTotal)}  ({Fmt.Percent(s.MemUsed, s.MemTotal):0}%)"),
                    ("Swap", s.SwapTotal > 0 ? $"{Fmt.Bytes(s.SwapUsed)} of {Fmt.Bytes(s.SwapTotal)}" : "none"),
                    ("Root disk", $"{Fmt.Bytes(s.RootUsed)} of {Fmt.Bytes(s.RootTotal)}  ({Fmt.Percent(s.RootUsed, s.RootTotal):0}%)"),
                    ("Boot mode", s.BootMode),
                };
                try
                {
                    var sub = await Client.GetObjectAsync($"nodes/{_node}/subscription");
                    rows = [.. rows, ("Subscription", sub.Get("status") is "active" or "Active" ? $"{sub.Get("productname")}, active until {sub.Get("nextduedate")}" : "none (no-subscription)")];
                }
                catch { }
                facts.Children.Clear();
                facts.RowDefinitions.Clear();
                for (var i = 0; i < rows.Length; i++)
                {
                    facts.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    var l = Ui.Label(rows[i].Item1);
                    var v = Ui.Mono(rows[i].Item2);
                    Grid.SetRow(l, i); Grid.SetRow(v, i); Grid.SetColumn(v, 1);
                    facts.Children.Add(l); facts.Children.Add(v);
                }
            }
            catch (Exception ex) { facts.Children.Clear(); facts.Children.Add(Ui.Label(ex.Message)); }
        }

        async Task LoadCharts()
        {
            try
            {
                var raw = await Client.GetRowsAsync($"nodes/{_node}/rrddata", new Dictionary<string, string?> { ["timeframe"] = range, ["cf"] = "AVERAGE" });
                static double D(Dictionary<string, string> r, string k) => r.TryGetValue(k, out var v) && double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : double.NaN;
                var pts = raw.OrderBy(r => D(r, "time")).ToList();
                static double Last(IEnumerable<double> v) => v.Where(x => !double.IsNaN(x)).DefaultIfEmpty(double.NaN).Last();
                var c = pts.Select(r => D(r, "cpu") * 100).ToList();
                var w = pts.Select(r => D(r, "iowait") * 100).ToList();
                var times = pts.Select(r => DateTimeOffset.FromUnixTimeSeconds((long)D(r, "time")).LocalDateTime).ToList();
                static string Rate(double v) => double.IsNaN(v) ? "–" : $"{Fmt.Bytes((long)v)}/s";
                cpu.Set($"now {Last(c):0.#}%  ·  IO delay {Last(w):0.##}%", 100, [(c, "PdcAccentBrush"), (w, "PdcDangerBrush")]);
                cpu.Hover(times, ("CPU     ", v => $"{v:0.#}%"), ("IO delay", v => $"{v:0.##}%"));
                var mu = pts.Select(r => D(r, "memused")).ToList();
                var mt = pts.Select(r => D(r, "memtotal")).Where(v => !double.IsNaN(v)).DefaultIfEmpty(0).Max();
                mem.Set($"{Fmt.Bytes((long)Last(mu))} of {Fmt.Bytes((long)mt)}", mt > 0 ? mt : null, [(mu, "PdcLxcBrush")]);
                mem.Hover(times, ("Used", v => Fmt.Bytes((long)v)));
                var ni = pts.Select(r => D(r, "netin")).ToList();
                var no = pts.Select(r => D(r, "netout")).ToList();
                net.Set($"{Fmt.Bytes((long)Last(ni))}/s in  ·  {Fmt.Bytes((long)Last(no))}/s out", null, [(ni, "PdcRunningBrush"), (no, "PdcAccentBrush")]);
                net.Hover(times, ("In ", Rate), ("Out", Rate));
                var la = pts.Select(r => D(r, "loadavg")).ToList();
                load.Set($"{Last(la):0.00}", null, [(la, "PdcAccentBrush")]);
                load.Hover(times, ("Load", v => $"{v:0.00}"));
            }
            catch (Exception ex) { _state.Error("Graphs", ex.Message); }
        }

        root.Loaded += async (_, _) => { await LoadFacts(); await LoadCharts(); };
        return root;
    }

    // ---------------------------------------------------------------- updates

    private FrameworkElement UpdatesView()
    {
        var list = new ListSection
        {
            Title = "Available updates",
            Intro = "Refresh downloads the latest package lists. Upgrade opens a root shell running apt dist-upgrade, so you can watch and answer any prompts.",
            Empty = "Everything is up to date (as of the last refresh).",
            Load = async () => (await Client.GetUpdatesAsync(_node)).Select(p => new Dictionary<string, string>
            {
                ["Package"] = p.Package, ["Title"] = p.Title, ["Old"] = p.OldVersion, ["New"] = p.Version, ["Priority"] = p.Priority,
            }).ToList(),
            Describe = r => new RowInfo(r["Package"], $"{r["Old"]}  →  {r["New"]}", "", r["Title"]),
            Banner = rows => rows.Count > 0 ? $"{rows.Count} package{(rows.Count == 1 ? "" : "s")} can be upgraded." : null,
            HeaderActions =
            [
                ("Refresh lists", () => Ui.Run($"Refresh package lists on {_node}", c => c.RefreshPackagesAsync(_node))),
                ("Upgrade…", async () =>
                {
                    if (!await Dialogs.ConfirmAsync(XamlRoot, $"Upgrade {_node}?", "A root shell opens and runs apt dist-upgrade. A new kernel needs a reboot afterwards.", "Open upgrade shell")) return false;
                    _state.RunInHostShell(_node, "apt-get update && apt-get dist-upgrade", "upgrade");
                    return false;
                }),
            ],
            Actions =
            [
                new RowAction("Changelog", async r =>
                {
                    try { await Dialogs.ShowTextAsync(XamlRoot, $"Changelog: {r["Package"]}", await Client.GetChangelogAsync(_node, r["Package"])); }
                    catch (Exception ex) { _state.Error("Changelog", ex.Message); }
                    return false;
                }),
            ],
        };
        return list.Build();
    }

    // ---------------------------------------------------------------- repositories

    private FrameworkElement ReposView()
    {
        var panel = new StackPanel { Spacing = 10 };
        async Task Reload()
        {
            panel.Children.Clear();
            panel.Children.Add(Ui.Ring());
            AptRepositories repos;
            try { repos = await Client.GetRepositoriesAsync(_node); }
            catch (Exception ex) { panel.Children.Clear(); panel.Children.Add(Ui.Label(ex.Message)); return; }
            panel.Children.Clear();
            panel.Children.Add(Ui.Caps("STANDARD REPOSITORIES"));
            panel.Children.Add(Ui.Label("Without a subscription, use No-Subscription and turn Enterprise off, or updates fail with 401 errors.", 12));
            foreach (var e in repos.Errors) panel.Children.Add(Ui.Banner(e));
            foreach (var s in repos.Standard)
            {
                var state = s.Enabled switch { true => "enabled", false => "disabled", null => "not configured" };
                var acts = new List<FrameworkElement>();
                if (s.Enabled is null)
                    acts.Add(Ui.Button("Add", async () => { if (await Ui.Do("Repositories", $"{s.Name} added", c => c.AddStandardRepositoryAsync(_node, s.Handle, repos.Digest))) await Reload(); }));
                panel.Children.Add(Ui.Row("", s.Name, state, acts, s.Info, muted: s.Enabled != true));
            }
            panel.Children.Add(Ui.Caps("CONFIGURED"));
            foreach (var f in repos.Files)
                foreach (var r in f.Repositories)
                {
                    var file = f; var repo = r;
                    var toggle = Ui.Button(r.Enabled ? "Disable" : "Enable", async () =>
                    {
                        if (await Ui.Do("Repositories", repo.Enabled ? "Disabled" : "Enabled", c => c.SetRepositoryEnabledAsync(_node, file.Path, repo.Index, !repo.Enabled, repos.Digest))) await Reload();
                    });
                    panel.Children.Add(Ui.Row("", r.Line, file.Path, [toggle], r.Comment, muted: !r.Enabled));
                }
            panel.Children.Add(Ui.Label("Refresh the package lists on the Updates tab after changing repositories.", 12));
        }
        panel.Loaded += async (_, _) => await Reload();
        return panel;
    }

    // ---------------------------------------------------------------- services

    private FrameworkElement ServicesView() => new ListSection
    {
        Title = "Services",
        Load = async () => (await Client.GetServicesAsync(_node)).Select(s => new Dictionary<string, string>
        {
            ["service"] = s.Service, ["name"] = s.Name, ["desc"] = s.Description, ["state"] = s.State, ["active"] = s.ActiveState, ["unit"] = s.UnitState,
        }).ToList(),
        Describe = r => new RowInfo(r["service"], $"{r["state"]}  ·  {r["unit"]}", "", r["desc"], Muted: r["state"] != "running",
            GlyphBrush: r["state"] == "running" ? "PdcRunningBrush" : "PdcAccentBrush"),
        Actions =
        [
            new RowAction("Start", r => Ui.Run($"Start {r["service"]}", c => c.ServiceActionAsync(_node, r["service"], "start")), r => r["state"] != "running"),
            new RowAction("Restart", r => Ui.Run($"Restart {r["service"]}", c => c.ServiceActionAsync(_node, r["service"], "restart")), r => r["state"] == "running"),
            new RowAction("Reload", r => Ui.Run($"Reload {r["service"]}", c => c.ServiceActionAsync(_node, r["service"], "reload")), r => r["state"] == "running"),
            new RowAction("Stop", async r =>
                await Dialogs.ConfirmAsync(XamlRoot, $"Stop {r["service"]}?", "Stopping core services (pveproxy, pvedaemon, corosync…) can cut PDC off from the host until it's restarted.", "Stop", destructive: true)
                && await Ui.Run($"Stop {r["service"]}", c => c.ServiceActionAsync(_node, r["service"], "stop")), r => r["state"] == "running", Danger: true),
            new RowAction("Log", async r =>
            {
                try { await Dialogs.ShowTextAsync(XamlRoot, $"Log: {r["service"]}", string.Join("\n", await Client.GetSyslogAsync(_node, 500, r["service"]))); }
                catch (Exception ex) { _state.Error("Log", ex.Message); }
                return false;
            }),
        ],
    }.Build();

    // ---------------------------------------------------------------- time, DNS, hosts

    private FrameworkElement SystemView()
    {
        var time = new ObjectSection
        {
            Title = "Time",
            Load = () => Client.GetObjectAsync($"nodes/{_node}/time"),
            Fields =
            [
                new Field("timezone", "Time zone", FieldKind.EditChoice)
                {
                    Options = Field.Opts("UTC", "Europe/London", "Europe/Dublin", "Europe/Paris", "Europe/Berlin", "America/New_York", "America/Chicago", "America/Los_Angeles", "Asia/Tokyo", "Australia/Sydney"),
                    Hint = "Any tz database name, e.g. Europe/London.",
                },
                new Field("localtime", "Local time", FieldKind.Info),
            ],
            Show = (f, r) => f.Key == "localtime" ? Ui.Time(r.Get("localtime")) is { Length: > 0 } t ? t : r.Get("localtime") : r.Get(f.Key, "–"),
            Save = form => Client.PutAsync($"nodes/{_node}/time", form),
        };
        var dns = new ObjectSection
        {
            Title = "DNS",
            Load = () => Client.GetObjectAsync($"nodes/{_node}/dns"),
            Fields =
            [
                new Field("search", "Search domain") { Required = true },
                new Field("dns1", "DNS server 1"),
                new Field("dns2", "DNS server 2"),
                new Field("dns3", "DNS server 3"),
            ],
            Save = form =>
            {
                // DNS is replaced as a whole: send every field, not just the changed ones.
                return SaveDnsAsync(form);
            },
        };
        var hosts = new ObjectSection
        {
            Title = "Hosts file",
            Intro = "/etc/hosts on the node.",
            Load = () => Client.GetObjectAsync($"nodes/{_node}/hosts"),
            Fields = [new Field("data", "Contents", FieldKind.Multiline)],
            Show = (_, r) => r.Get("data"),
            Save = form => Client.PostAsync($"nodes/{_node}/hosts", form),
        };
        return Stack.Of(time.Build(), dns.Build(), hosts.Build());
    }

    private async Task SaveDnsAsync(Dictionary<string, string?> changes)
    {
        var cur = await Client.GetObjectAsync($"nodes/{_node}/dns");
        var form = new Dictionary<string, string?>();
        var delete = (changes.GetValueOrDefault("delete") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        foreach (var k in new[] { "search", "dns1", "dns2", "dns3" })
        {
            var v = changes.TryGetValue(k, out var nv) ? nv : delete.Contains(k) ? null : cur.Get(k);
            if (!string.IsNullOrEmpty(v)) form[k] = v;
        }
        if (delete.Count > 0) form["delete"] = string.Join(',', delete);
        await Client.PutAsync($"nodes/{_node}/dns", form);
    }

    // ---------------------------------------------------------------- certificates

    private FrameworkElement CertificatesView() => Stack.Of(CertificateList(), AcmeDomains());

    /// <summary>The node's ACME account and domains (acme and acmedomain0..5 in the node config), and ordering.</summary>
    private FrameworkElement AcmeDomains() => new ObjectSection
    {
        Title = "ACME (Let's Encrypt)",
        Intro = "Set up an account on the Datacenter page's ACME tab first. Each domain must point at this host, or use a DNS plugin.",
        Load = () => Client.GetObjectAsync($"nodes/{_node}/config"),
        Fields =
        [
            new Field("acme", "Account") { Placeholder = "account=default" },
            .. Enumerable.Range(0, 3).Select(i => new Field($"acmedomain{i}", $"Domain {i + 1}") { Placeholder = i == 0 ? "domain=pve.example.com,plugin=cloudflare" : "" }),
        ],
        Save = form => Client.PutAsync($"nodes/{_node}/config", form),
        Actions =
        [
            ("Order certificate", () => Ui.Run($"Order certificate for {_node}", c => c.PostTaskAsync($"nodes/{_node}/certificates/acme/certificate", new Dictionary<string, string?> { ["force"] = "1" }))),
            ("Renew", () => Ui.Run($"Renew certificate for {_node}", c => c.PutTaskAsync($"nodes/{_node}/certificates/acme/certificate", new Dictionary<string, string?> { ["force"] = "1" }))),
        ],
    }.Build();

    private FrameworkElement CertificateList() => new ListSection
    {
        Title = "Certificates",
        Intro = "The certificate the web UI and PDC see. If you replace it, PDC asks you to trust the new one on the next connect.",
        Load = async () => (await Client.GetCertificatesAsync(_node)).Select(c => new Dictionary<string, string>
        {
            ["file"] = c.FileName, ["subject"] = c.Subject, ["issuer"] = c.Issuer, ["expires"] = c.Expires.ToString("dd MMM yyyy"),
            ["days"] = c.DaysLeft.ToString(), ["fp"] = c.Fingerprint, ["san"] = string.Join(", ", c.San),
        }).ToList(),
        Describe = r => new RowInfo(r["file"], $"{r["subject"]}  ·  expires {r["expires"]} ({r["days"]} days)", "", $"Issuer {r["issuer"]}\nSAN {r["san"]}\nSHA-256 {r["fp"]}",
            GlyphBrush: int.TryParse(r["days"], out var d) && d < 30 ? "PdcDangerBrush" : "PdcAccentBrush"),
        HeaderActions =
        [
            ("Upload custom…", async () =>
            {
                var form = await Form.ShowAsync(XamlRoot, "Upload custom certificate",
                [
                    new Field("certificates", "Certificate chain (PEM)", FieldKind.Multiline) { Required = true, Placeholder = "-----BEGIN CERTIFICATE-----" },
                    new Field("key", "Private key (PEM)", FieldKind.Multiline) { Placeholder = "-----BEGIN PRIVATE KEY-----", Hint = "Leave empty to keep the current key." },
                ], null, "Upload", "The web service restarts with the new certificate.");
                if (form is null) return false;
                return await Ui.Do("Certificate", "Uploaded", c => c.UploadCertificateAsync(_node, form["certificates"]!, form.GetValueOrDefault("key")));
            }),
            ("Remove custom", async () =>
                await Dialogs.ConfirmAsync(XamlRoot, "Remove the custom certificate?", "The node goes back to its self-signed certificate.", "Remove", destructive: true)
                && await Ui.Do("Certificate", "Removed", c => c.DeleteCustomCertificateAsync(_node))),
        ],
    }.Build();
}
