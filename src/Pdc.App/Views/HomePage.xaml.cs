using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Models;

namespace Pdc.App.Views;

/// <summary>
/// Home: four tiles (guests, host, storage, backups), what needs attention with a one-click fix,
/// the host's load over the last day, the busiest guests and recent activity. Guests, hosts and
/// tasks redraw as they change; updates, certificates, storage and backup coverage every minute.
/// </summary>
public sealed partial class HomePage : Page
{
    private readonly AppState _state = AppState.Current;
    private readonly DispatcherTimer _slow = new() { Interval = TimeSpan.FromSeconds(60) };

    // Slow data, loaded in the background.
    private readonly Dictionary<string, IReadOnlyList<PackageUpdate>> _updates = [];
    private readonly Dictionary<string, int> _certDays = [];
    private List<StorageInfo> _storages = [];
    private IReadOnlyList<NotBackedUp> _notBackedUp = [];
    private DateTime? _nextBackup;
    private IReadOnlyList<RrdPoint> _load = [];
    private string? _loadNode;
    private DateTime _updated = DateTime.Now;


    public HomePage()
    {
        InitializeComponent();
        _slow.Tick += async (_, _) => await LoadSlowAsync();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        _state.InventoryChanged += OnChanged;
        _state.TasksChanged += OnChanged;
        _state.Docker.Changed += Render;
        _slow.Start();
        Render();
        _ = LoadSlowAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _state.InventoryChanged -= OnChanged;
        _state.TasksChanged -= OnChanged;
        _state.Docker.Changed -= Render;
        _slow.Stop();
    }

    private void OnChanged(object? sender, EventArgs e) { _updated = DateTime.Now; Render(); }

    private async Task LoadSlowAsync()
    {
        if (_state.Client is not { } client) return;
        var nodes = _state.Nodes.Where(n => n.IsOnline).Select(n => n.Name).ToList();
        foreach (var n in nodes)
        {
            try { _updates[n] = await client.GetUpdatesAsync(n); } catch { /* needs Sys.Modify; skip */ }
            try
            {
                var certs = await client.GetCertificatesAsync(n);
                var web = certs.FirstOrDefault(c => c.FileName.Contains("pveproxy")) ?? certs.FirstOrDefault(c => c.FileName.Contains("pve-ssl.pem"));
                if (web is not null) _certDays[n] = web.DaysLeft;
            }
            catch { /* skip */ }
        }
        try
        {
            // Storage is per node; shared storage shows on every node, so count each name once.
            var all = new List<StorageInfo>();
            foreach (var n in nodes) all.AddRange(await client.GetStoragesAsync(n));
            _storages = all.Where(s => s.Total > 0).GroupBy(s => s.Storage).Select(g => g.First()).ToList();
        }
        catch { /* skip */ }
        try { _notBackedUp = await client.GetNotBackedUpAsync(); } catch { /* skip */ }
        try { _nextBackup = (await client.GetBackupJobsAsync()).Where(j => j.Enabled && j.NextRun is not null).Select(j => j.NextRun).Min(); } catch { /* skip */ }
        _loadNode = nodes.FirstOrDefault();
        if (_loadNode is not null)
            try { _load = await client.GetNodeRrdAsync(_loadNode, "day"); } catch { _load = []; }
        _updated = DateTime.Now;
        Render();
    }

    // ---------------------------------------------------------------- layout

    private static Brush Res(string key) => (Brush)Application.Current.Resources[key];
    private static FontFamily Mono => (FontFamily)Application.Current.Resources["PdcMonoFont"];
    private static void Go(string key, object? arg = null) => App.MainWindow?.Navigate(key, arg);

    private void Render()
    {
        if (_state.Client is null) return;
        Body.Children.Clear();
        Body.Children.Add(Safe("header", Header));
        Body.Children.Add(Safe("quick actions", () => _quick ??= QuickActions()));
        Body.Children.Add(Safe("tiles", Tiles));

        var cols = new Grid { ColumnSpacing = 16 };
        cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var left = new StackPanel { Spacing = 16 };
        left.Children.Add(Safe("attention", Attention));
        left.Children.Add(Safe("load", LoadCard));
        var right = new StackPanel { Spacing = 16 };
        right.Children.Add(Safe("busiest", Busiest));
        right.Children.Add(Safe("activity", Activity));
        Grid.SetColumn(right, 1);
        cols.Children.Add(left);
        cols.Children.Add(right);
        Body.Children.Add(cols);
    }

    /// <summary>Builds one section; if it fails, that section says so and the rest still draw.</summary>
    private static FrameworkElement Safe(string name, Func<FrameworkElement> build)
    {
        try { return build(); }
        catch (Exception ex)
        {
            Log.Write($"Home: {name} failed: {ex}");
            return new TextBlock { Text = $"Couldn't show {name}: {ex.Message}", Foreground = Res("PdcDangerBrush"), TextWrapping = TextWrapping.Wrap };
        }
    }

    private PageBanner? _banner;
    private FrameworkElement? _quick;

    private FrameworkElement Header()
    {
        var nodes = _state.Nodes.Count;
        var hour = DateTime.Now.Hour;
        var greeting = hour < 12 ? "Good morning" : hour < 18 ? "Good afternoon" : "Good evening";
        var subtitle = $"Here's how {_state.Profile?.Name ?? "your lab"} is doing · {nodes} host{(nodes == 1 ? "" : "s")} · updated {_updated:HH:mm:ss}";
        if (_banner is not null)
        {
            // Kept between redraws so the illustration isn't reloaded every refresh.
            _banner.Title = greeting;
            _banner.Subtitle = subtitle;
            return _banner;
        }
        var banner = _banner = new PageBanner { Title = greeting, Subtitle = subtitle, Glyph = "\uE80F", Art = "home" };
        return banner;
    }

    /// <summary>The four things you most often start from here, as icon tiles.</summary>
    private FrameworkElement QuickActions()
    {
        var grid = new Grid { ColumnSpacing = 12 };
        for (var i = 0; i < 4; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var items = new (string Glyph, string Title, string Hint, bool Primary, Func<Task> Run)[]
        {
            ("\uE756", "Host shell", "Root shell on the host · Ctrl+Shift+T", true, () =>
            {
                if (_state.Nodes.FirstOrDefault(n => n.IsOnline) is { } n) _state.OpenHostShell(n.Name);
                return Task.CompletedTask;
            }),
            ("\uE7B8", "New container", "From a template, in a minute", false, async () => await GuestDialogs.CreateLxcAsync(XamlRoot)),
            ("\uE7F4", "New VM", "Linux or Windows, from an ISO", false, async () => await GuestDialogs.CreateVmAsync(XamlRoot)),
            ("\uE74E", "Back up now", "Pick guests and a storage", false, async () => await GuestDialogs.BackupNowAsync(XamlRoot, null)),
        };
        for (var i = 0; i < items.Length; i++)
        {
            var (glyph, title, hint, primary, run) = items[i];
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new Border
            {
                Width = 38, Height = 38, CornerRadius = new CornerRadius(10), VerticalAlignment = VerticalAlignment.Center,
                Background = primary ? Res("PdcAccentBrush") : Res("PdcAccentSubtleBrush"),
                Child = new FontIcon { Glyph = glyph, FontSize = 17, Foreground = primary ? new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 0x1A, 0x1A, 0x1A)) : Res("PdcAccentTextBrush") },
            });
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
            text.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 14 });
            text.Children.Add(new TextBlock { Text = hint, FontSize = 12, Foreground = Res("PdcTextSecondaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis });
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            var b = new Button
            {
                Content = row, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(12, 10, 12, 10), CornerRadius = new CornerRadius(8), Background = Res("PdcSurfaceBrush"),
                BorderBrush = primary ? new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0x80, 0xE2, 0x6D, 0x00)) : Res("PdcBorderBrush"),
                BorderThickness = new Thickness(1),
            };
            b.Click += async (_, _) => await run();
            Grid.SetColumn(b, i);
            grid.Children.Add(b);
        }
        return grid;
    }

    // ---------------------------------------------------------------- tiles

    private FrameworkElement Tiles()
    {
        var guests = _state.Guests.Where(g => !g.IsTemplate).ToList();
        var running = guests.Count(g => g.IsRunning);
        var vms = guests.Count(g => g.Type == GuestType.Qemu);
        var cts = guests.Count - vms;
        var busy = guests.Count(g => _state.RunningTaskFor(g.VmId) is not null || (g.IsLocked && g.Lock != "suspended"));

        var grid = new Grid { ColumnSpacing = 12 };
        for (var i = 0; i < 4; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        Add(0, Tile("\uE7F4", "Guests", $"{running} of {guests.Count} running",
            $"{vms} VM{(vms == 1 ? "" : "s")} · {cts} container{(cts == 1 ? "" : "s")}" + (busy > 0 ? $" · {busy} busy" : ""),
            Fmt.Percent(running, guests.Count), "PdcAccentBrush", () => Go("guests")));

        var nodes = _state.Nodes;
        if (nodes.Count == 1)
        {
            var n = nodes[0];
            var upd = _updates.TryGetValue(n.Name, out var u) ? u.Count : 0;
            Add(1, Tile("\uE968", $"Host {n.Name}", n.IsOnline ? $"{n.Cpu * 100:0}% CPU · {Fmt.Percent(n.Mem, n.MaxMem):0}% RAM" : "offline",
                n.IsOnline ? $"online · up {Fmt.Uptime(n.Uptime)}" + (upd > 0 ? $" · {upd} updates" : "") : "not responding",
                Fmt.Percent(n.Mem, n.MaxMem), "PdcAccentBrush", () => Go("host", n.Name)));
        }
        else
        {
            var online = nodes.Count(n => n.IsOnline);
            var cpu = nodes.Where(n => n.IsOnline).Select(n => n.Cpu * 100).DefaultIfEmpty(0).Average();
            Add(1, Tile("\uE968", "Hosts", $"{online} of {nodes.Count} online", $"average CPU {cpu:0}%", Fmt.Percent(online, nodes.Count), "PdcRunningBrush", () => Go("hosts")));
        }

        if (_storages.Count > 0)
        {
            long used = _storages.Sum(s => s.Total - s.Avail), total = _storages.Sum(s => s.Total);
            var fullest = _storages.OrderByDescending(s => Fmt.Percent(s.Total - s.Avail, s.Total)).First();
            Add(2, Tile("\uEDA2", "Storage", $"{Fmt.Bytes(used)} of {Fmt.Bytes(total)}",
                $"fullest: {fullest.Storage} at {Fmt.Percent(fullest.Total - fullest.Avail, fullest.Total):0}%",
                Fmt.Percent(used, total), "PdcAccentBrush", () => Go("images")));
        }
        else Add(2, Tile("\uEDA2", "Storage", "…", "loading", null, "PdcAccentBrush", () => Go("images")));

        var since = DateTime.Now.AddHours(-24);
        var backups = _state.Tasks.Where(t => t.Type == "vzdump" && t.Started >= since).ToList();
        var ok = backups.Count(t => !t.IsRunning && t.Succeeded);
        var done = backups.Count(t => !t.IsRunning);
        var next = _nextBackup is { } nb ? $"next {(nb.Date == DateTime.Today ? "today" : nb.Date == DateTime.Today.AddDays(1) ? "tomorrow" : nb.ToString("ddd"))} {nb:HH:mm}" : "no scheduled job";
        Add(3, Tile("\uE74E", "Backups, last 24 hours",
            backups.Count == 0 ? "None run" : backups.Any(t => t.IsRunning) && done == 0 ? "Running now" : $"{ok} of {done} OK",
            next, done == 0 ? null : Fmt.Percent(ok, done), ok == done ? "PdcRunningBrush" : "PdcDangerBrush", () => Go("backups")));
        return grid;

        void Add(int col, FrameworkElement e) { Grid.SetColumn(e, col); grid.Children.Add(e); }
    }

    private static Button Tile(string glyph, string label, string big, string sub, double? pct, string barBrush, Action click)
    {
        var s = new StackPanel { Spacing = 8 };
        var head = new Grid();
        head.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = Res("PdcTextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center });
        head.Children.Add(new Border
        {
            Width = 30, Height = 30, CornerRadius = new CornerRadius(8), HorizontalAlignment = HorizontalAlignment.Right,
            Background = Res("PdcAccentSubtleBrush"),
            Child = new FontIcon { Glyph = glyph, FontSize = 14, Foreground = Res("PdcAccentTextBrush") },
        });
        s.Children.Add(head);
        s.Children.Add(new TextBlock { Text = big, FontSize = 22, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        if (pct is { } p) s.Children.Add(Bar(p, barBrush));
        s.Children.Add(new TextBlock { Text = sub, FontSize = 12, Foreground = Res("PdcTextSecondaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis });
        var b = new Button
        {
            Content = s, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(16), CornerRadius = new CornerRadius(8), Background = Res("PdcSurfaceBrush"),
            BorderBrush = Res("PdcBorderBrush"), BorderThickness = new Thickness(1),
        };
        b.Click += (_, _) => click();
        return b;
    }

    private static Grid Bar(double pct, string brush)
    {
        var g = new Grid { Height = 4 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(pct, 0.001), GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(100 - pct, 0.001), GridUnitType.Star) });
        g.Children.Add(new Rectangle { Fill = Res(brush), RadiusX = 2, RadiusY = 2 });
        var rest = new Rectangle { Fill = Res("PdcTrackBrush"), RadiusX = 2, RadiusY = 2 };
        Grid.SetColumn(rest, 1);
        g.Children.Add(rest);
        return g;
    }

    // ---------------------------------------------------------------- cards

    private static Border Card(string glyph, string title, FrameworkElement body, string? linkText = null, Action? link = null)
    {
        var head = new Grid { Padding = new Thickness(14, 11, 14, 11), BorderBrush = Res("PdcBorderBrush"), BorderThickness = new Thickness(0, 0, 0, 1) };
        var t = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9 };
        t.Children.Add(new FontIcon { Glyph = glyph, FontSize = 14, Foreground = Res("PdcAccentTextBrush"), VerticalAlignment = VerticalAlignment.Center });
        t.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        head.Children.Add(t);
        if (linkText is not null && link is not null)
        {
            var h = new HyperlinkButton { Content = linkText, Padding = new Thickness(0), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right, Foreground = Res("PdcAccentTextBrush") };
            h.Click += (_, _) => link();
            head.Children.Add(h);
        }
        var s = new StackPanel();
        s.Children.Add(head);
        s.Children.Add(body);
        return new Border { Child = s, Background = Res("PdcSurfaceBrush"), BorderBrush = Res("PdcBorderBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8) };
    }

    private sealed record Issue(string Kind, string Text, string Action, Action Run);

    private Border Attention()
    {
        var issues = new List<Issue>();
        foreach (var n in _state.Nodes.Where(n => !n.IsOnline))
            issues.Add(new("bad", $"Host {n.Name} is offline", "Hosts", () => Go("hosts")));
        foreach (var (node, list) in _updates.Where(u => u.Value.Count > 0).OrderBy(u => u.Key))
        {
            var kernel = list.Any(p => p.Package.Contains("kernel", StringComparison.OrdinalIgnoreCase));
            issues.Add(new("warn", $"{list.Count} package update{(list.Count == 1 ? "" : "s")} on {node}{(kernel ? ", including a new kernel" : "")}", "Review", () => App.MainWindow?.Navigate("host", node, "updates")));
        }
        if (_notBackedUp.Count == 1)
        {
            var nb = _notBackedUp[0];
            issues.Add(new("bad", $"{(string.IsNullOrWhiteSpace(nb.Name) ? nb.VmId.ToString() : nb.Name)} ({(nb.Type == "lxc" ? "CT" : "VM")} {nb.VmId}) isn't in any backup job", "Backups", () => Go("backups")));
        }
        else if (_notBackedUp.Count > 1)
            issues.Add(new("bad", $"{_notBackedUp.Count} guests aren't in any backup job: {string.Join(", ", _notBackedUp.Take(3).Select(x => string.IsNullOrWhiteSpace(x.Name) ? x.VmId.ToString() : x.Name))}{(_notBackedUp.Count > 3 ? "…" : "")}", "Backups", () => Go("backups")));
        foreach (var (node, days) in _certDays.Where(c => c.Value < 30))
            issues.Add(new(days < 7 ? "bad" : "warn", days < 0 ? $"The certificate on {node} has expired" : $"The certificate on {node} expires in {days} day{(days == 1 ? "" : "s")}", "Renew", () => App.MainWindow?.Navigate("host", node, "certs")));
        foreach (var s in _storages.Where(s => Fmt.Percent(s.Total - s.Avail, s.Total) >= 85))
            issues.Add(new(Fmt.Percent(s.Total - s.Avail, s.Total) >= 95 ? "bad" : "warn", $"Storage {s.Storage} is {Fmt.Percent(s.Total - s.Avail, s.Total):0}% full", "Storage", () => Go("images")));
        AddDocker(issues);
        var since = DateTime.Now.AddHours(-24);
        foreach (var t in _state.Tasks.Where(t => !t.IsRunning && !t.Succeeded && t.Started >= since && !AppState.IsConsoleTask(t.Type)).Take(3))
            issues.Add(new("bad", $"{t.Title} failed: {t.Status}", "Activity", () => Go("activity")));
        foreach (var g in _state.Guests.Where(g => g.Lock == "backup"))
            issues.Add(new("info", $"{(string.IsNullOrWhiteSpace(g.Name) ? g.VmId.ToString() : g.Name)} ({(g.Type == GuestType.Lxc ? "CT" : "VM")} {g.VmId}) is being backed up now", "Activity", () => Go("activity")));

        var list2 = new StackPanel();
        if (issues.Count == 0)
            list2.Children.Add(IssueRow(new("ok", "All clear: hosts online, guests backed up, nothing waiting.", "", () => { }), last: true));
        for (var i = 0; i < issues.Count; i++) list2.Children.Add(IssueRow(issues[i], i == issues.Count - 1));
        var card = Card("\uE7BA", issues.Count == 0 ? "Needs attention" : $"Needs attention · {issues.Count}", list2);
        return card;
    }

    private void AddDocker(List<Issue> issues)
    {
        var d = _state.Docker;
        if (d.Machine is not { Ready: true } m) return;
        void Docker(string? tab = null) => App.MainWindow?.Navigate("docker", null, tab);
        // A machine that's switched off isn't a problem; one that's on but doesn't answer is.
        if (d.Session is null && d.ConnectError is not null && (m.VmId == 0 || d.Vm is { IsRunning: true }))
            issues.Add(new("warn", $"PDC can't reach the Docker machine {m.Name}", "Docker", () => Docker()));
        var failed = d.Containers.Where(c => c.Failed).ToList();
        foreach (var c in failed.Take(failed.Count > 3 ? 2 : 3))
            issues.Add(new("bad", c.State == "restarting" ? $"Container {c.Name} keeps restarting" : $"Container {c.Name} stopped with an error", "See its log", () => App.MainWindow?.Navigate("container", c.Name, "logs")));
        if (failed.Count > 3) issues.Add(new("bad", $"{failed.Count - 2} more containers stopped with an error", "Containers", () => Docker("containers")));
        foreach (var t in d.Tight) issues.Add(new("warn", $"Docker machine {m.Name}: {t}", "Look", () => Docker("overview")));
        if (d.Newer.Count > 0)
            issues.Add(new("info", d.Newer.Count == 1 ? $"The image {d.Newer[0].Name} has a newer version" : $"{d.Newer.Count} Docker images have newer versions", "Look", () => Docker("images")));
    }

    private static Grid IssueRow(Issue i, bool last)
    {
        var g = new Grid { ColumnSpacing = 10, Padding = new Thickness(14, 10, 14, 10), BorderBrush = Res("PdcBorderBrush"), BorderThickness = new Thickness(0, 0, 0, last ? 0 : 1) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var color = i.Kind switch { "bad" => "PdcDangerBrush", "warn" => "PdcLxcBrush", "info" => "PdcBusyBrush", _ => "PdcRunningBrush" };
        g.Children.Add(new Ellipse { Width = 8, Height = 8, Fill = Res(color), VerticalAlignment = VerticalAlignment.Center });
        var t = new TextBlock { Text = i.Text, FontSize = 13, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(t, 1);
        g.Children.Add(t);
        if (i.Action.Length > 0)
        {
            var h = new HyperlinkButton { Content = i.Action, Padding = new Thickness(0), FontSize = 13, Foreground = Res("PdcAccentTextBrush") };
            h.Click += (_, _) => i.Run();
            Grid.SetColumn(h, 2);
            g.Children.Add(h);
        }
        return g;
    }

    private Border LoadCard()
    {
        var body = new StackPanel { Padding = new Thickness(14, 12, 14, 12), Spacing = 8 };
        var pts = _load.Where(p => !double.IsNaN(p.Cpu)).ToList();
        if (pts.Count == 0)
            body.Children.Add(new TextBlock { Text = _loadNode is null ? "No host online." : "Loading the last day's history…", Foreground = Res("PdcTextSecondaryBrush"), FontSize = 12 });
        else
        {
            var cpu = pts.Select(p => p.Cpu * 100).ToList();
            var mem = pts.Select(p => Fmt.Percent(p.Mem, p.MaxMem)).ToList();
            // A fresh chart each redraw: an element can't be added while it still belongs to the last copy of this card.
            var chart = new MiniChart { Title = "CPU and memory" };
            chart.Set($"CPU peak {cpu.Max():0}% · memory {mem.Last():0}%", 100, [(cpu, "PdcAccentBrush"), (mem, "PdcBusyBrush")]);
            chart.Hover(pts.Select(p => p.Time).ToList(), ("CPU   ", v => $"{v:0.#}%"), ("Memory", v => $"{v:0}%"));
            body.Children.Add(chart);
            var legend = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
            legend.Children.Add(Legend("CPU", "PdcAccentBrush"));
            legend.Children.Add(Legend("Memory", "PdcBusyBrush"));
            body.Children.Add(legend);
        }
        return Card("\uE9D2", _loadNode is null ? "Host load, last 24 hours" : $"{_loadNode} load, last 24 hours", body, "Host page", _loadNode is null ? null : () => Go("host", _loadNode));
    }

    private static StackPanel Legend(string text, string brush)
    {
        var s = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        s.Children.Add(new Rectangle { Width = 10, Height = 10, Fill = Res(brush), RadiusX = 2, RadiusY = 2, VerticalAlignment = VerticalAlignment.Center });
        s.Children.Add(new TextBlock { Text = text, FontSize = 12, Foreground = Res("PdcTextSecondaryBrush") });
        return s;
    }

    private Border Busiest()
    {
        var list = new StackPanel();
        var top = _state.Guests.Where(g => g.IsRunning).OrderByDescending(g => g.Cpu).ThenByDescending(g => g.Mem).Take(5).ToList();
        if (top.Count == 0)
            list.Children.Add(new TextBlock { Text = "Nothing is running.", Margin = new Thickness(14, 12, 14, 12), Foreground = Res("PdcTextSecondaryBrush") });
        for (var i = 0; i < top.Count; i++)
        {
            var g = top[i];
            var row = new Grid { ColumnSpacing = 12, Padding = new Thickness(14, 9, 14, 9), BorderBrush = Res("PdcBorderBrush"), BorderThickness = new Thickness(0, 0, 0, i == top.Count - 1 ? 0 : 1) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.3, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.5, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
            var name = new HyperlinkButton
            {
                Content = string.IsNullOrWhiteSpace(g.Name) ? g.VmId.ToString() : g.Name, Padding = new Thickness(0),
                Foreground = Res("PdcTextBrush"), FontWeight = FontWeights.SemiBold,
            };
            name.Click += (_, _) => Go("guest", g.VmId);
            row.Children.Add(name);
            Cell(row, 1, new TextBlock { Text = g.Type == GuestType.Lxc ? "LXC" : "VM", FontSize = 12, Foreground = Res("PdcTextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center });
            var cpu = new Grid { ColumnSpacing = 8 };
            cpu.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            cpu.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
            var bar = Bar(Math.Clamp(g.Cpu * 100, 0, 100), "PdcAccentBrush");
            bar.VerticalAlignment = VerticalAlignment.Center;
            cpu.Children.Add(bar);
            Cell(cpu, 1, new TextBlock { Text = $"{g.Cpu * 100:0.#}%", FontFamily = Mono, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right });
            Cell(row, 2, cpu);
            Cell(row, 3, new TextBlock { Text = Fmt.Bytes(g.Mem), FontFamily = Mono, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center });
            list.Children.Add(row);
        }
        return Card("\uE945", "Busiest guests", list, "All guests", () => Go("guests"));
    }

    private Border Activity()
    {
        var list = new StackPanel();
        var tasks = _state.Tasks.Where(t => !AppState.IsConsoleTask(t.Type)).OrderByDescending(t => t.Started).Take(6).ToList();
        if (tasks.Count == 0)
            list.Children.Add(new TextBlock { Text = "No recent tasks.", Margin = new Thickness(14, 12, 14, 12), Foreground = Res("PdcTextSecondaryBrush") });
        for (var i = 0; i < tasks.Count; i++)
        {
            var t = tasks[i];
            var row = new Grid { ColumnSpacing = 12, Padding = new Thickness(14, 9, 14, 9), BorderBrush = Res("PdcBorderBrush"), BorderThickness = new Thickness(0, 0, 0, i == tasks.Count - 1 ? 0 : 1) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
            row.Children.Add(new TextBlock { Text = t.Title, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            var when = t.Started.Date == DateTime.Today ? t.Started.ToString("HH:mm") : t.Started.Date == DateTime.Today.AddDays(-1) ? $"yesterday {t.Started:HH:mm}" : t.Started.ToString("dd MMM HH:mm");
            Cell(row, 1, new TextBlock { Text = when, FontFamily = Mono, FontSize = 12, Foreground = Res("PdcTextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center });
            Cell(row, 2, new TextBlock
            {
                Text = t.IsRunning ? "running" : t.Succeeded ? "OK" : t.Status, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = Res(t.IsRunning ? "PdcBusyBrush" : t.Succeeded ? "PdcRunningBrush" : "PdcDangerBrush"), VerticalAlignment = VerticalAlignment.Center,
            });
            list.Children.Add(row);
        }
        return Card("\uE81C", "Recent activity", list, "Activity", () => Go("activity"));
    }

    private static void Cell(Grid g, int col, FrameworkElement e) { Grid.SetColumn(e, col); g.Children.Add(e); }
}
