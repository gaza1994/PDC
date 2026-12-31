using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Docker;
using Pdc.Core.Launchers;
using Pdc.Core.Models;
using static Pdc.App.Views.DockerUi;

namespace Pdc.App.Views;

/// <summary>The machine once it's running: overview (resources, stacks, attention) and containers.</summary>
public sealed partial class DockerPage
{
    private string _tab = "overview";
    private string _filter = "all", _search = "";
    private ContentControl _tabHost = new();
    private Button _overviewTab = new(), _stacksTab = new(), _containersTab = new(), _imagesTab = new(), _volumesTab = new(), _networksTab = new();
    private string _shown = "";
    private readonly Dictionary<string, (TextBlock Cpu, TextBlock Memory)> _cells = [];
    private readonly StackPanel _resources = new() { Spacing = 14 };
    private StackPanel _top = new();
    private string _adviceShown = "";
    private readonly ContentControl _advice = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly Grid _gauges = new() { ColumnSpacing = 18 };

    private void BuildMachine()
    {
        _banner.Actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8,
            Children =
            {
                Ui.Button("New stack", () => { App.MainWindow?.Navigate("stack"); return Task.CompletedTask; }, primary: true, tip: "Containers that belong together, from a compose file, a form or a docker run command"),
                Ui.Button("New container", () => ContainerDialog.NewAsync(XamlRoot, Docker), tip: "One container on its own, from a form or a docker run command"),
                Ui.Button("Machine shell", () => { Docker.OpenTerminal(Docker.Machine!.Name); return Task.CompletedTask; }, tip: "A terminal on the Docker machine, signed in and ready for docker commands"),
                OpenVm(), MachinesMenu(),
            },
        };
        _overviewTab = new Button { Content = "Overview", Style = Ui.Style("PdcTab") };
        _stacksTab = new Button { Content = "Stacks", Style = Ui.Style("PdcTab") };
        _stacksTab.Click += (_, _) => { _tab = "stacks"; _shown = ""; UpdateMachine(); };
        _containersTab = new Button { Content = "Containers", Style = Ui.Style("PdcTab") };
        _overviewTab.Click += (_, _) => { _tab = "overview"; _shown = ""; UpdateMachine(); };
        _containersTab.Click += (_, _) => { _tab = "containers"; _shown = ""; UpdateMachine(); };
        Button Tab(string key, string label)
        {
            var b = new Button { Content = label, Style = Ui.Style("PdcTab") };
            b.Click += (_, _) => Open(key);
            return b;
        }
        (_imagesTab, _volumesTab, _networksTab) = (Tab("images", "Images"), Tab("volumes", "Volumes"), Tab("networks", "Networks"));
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Children = { _overviewTab, _stacksTab, _containersTab, _imagesTab, _volumesTab, _networksTab } };
        Body.Children.Add(new Border { Child = bar, BorderThickness = new Thickness(0, 0, 0, 1), BorderBrush = Ui.Brush("PdcBorderBrush") });
        _tabHost.Content = null;
        _tabHost = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        Body.Children.Add(_tabHost);
        _shown = "";
    }

    private void Open(string tab)
    {
        _tab = tab;
        _shown = "";
        UpdateMachine();
        if (tab is "images" or "volumes" or "networks") _ = Docker.RefreshThingsAsync();
    }

    private void UpdateMachine()
    {
        var m = Docker.Machine!;
        var all = Docker.Containers;
        _banner.Subtitle = $"{m.Name}{(m.VmId > 0 ? $" ({Kind} {m.VmId}) on {m.Node}" : "")} · {m.Address} · " + (all.Count == 0 ? "no containers yet" : $"{all.Count(c => c.IsRunning)} of {all.Count} container{(all.Count == 1 ? "" : "s")} running");
        _containersTab.Content = all.Count == 0 ? "Containers" : $"Containers {all.Count}";
        Ui.Highlight(_overviewTab, _tab == "overview");
        var stacks = Docker.AllStacks;
        _stacksTab.Content = stacks.Count == 0 ? "Stacks" : $"Stacks {stacks.Count}";
        Ui.Highlight(_stacksTab, _tab == "stacks");
        Ui.Highlight(_containersTab, _tab == "containers");
        foreach (var (b, key, label, count) in new[] { (_imagesTab, "images", "Images", Docker.Things?.Images.Count), (_volumesTab, "volumes", "Volumes", Docker.Things?.Volumes.Count), (_networksTab, "networks", "Networks", Docker.Things?.Networks.Count) })
        {
            b.Content = (count > 0 ? $"{label} {count}" : label) + (key == "images" && Docker.Newer.Count is > 0 and var n ? $" · {n} update{(n == 1 ? "" : "s")}" : "");
            Ui.Highlight(b, _tab == key);
        }

        // Redraw only when something other than the figures changed.
        var sig = $"{_tab}|{_filter}|{_search}|{Docker.Room}|{Docker.Week.Count}|{string.Join(";", all.Select(DockerService.Signature))}|{string.Join(",", Docker.Busy)}|{string.Join(",", stacks.Select(s => s.Name + s.File))}|{Docker.Things?.Signature}|{Docker.ThingsProblem}|{Docker.NewerSignature}|{Docker.ImageCheckProblem}";
        if (sig == _shown) return;
        _shown = sig;
        _cells.Clear();
        if (_tab == "overview") ShowOverview();
        else if (_tab == "stacks") ShowStacks(stacks);
        else if (_tab is "images" or "volumes" or "networks") ShowThings();
        else ShowContainers();
        UpdateFigures();
    }

    // ---------------------------------------------------------------- overview

    private bool _overviewBuilt;
    private readonly ContentControl _below = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };

    private void ShowOverview()
    {
        if (!_overviewBuilt)
        {
            _overviewBuilt = true;
            _resources.Children.Add(_gauges);
            _resources.Children.Add(_advice);
            for (var i = 0; i < 3; i++) _gauges.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _overview = Stacked(16, Card("Resources", _resources, Docker.Machine!.Added ? null : Ui.Label("White line = peak this week", 12)), _below);
        }
        if (!ReferenceEquals(_tabHost.Content, _overview)) _tabHost.Content = _overview;

        var all = Docker.Containers;
        if (all.Count == 0)
        {
            _below.Content = Card("Containers", Stacked(10,
                Ui.Label("Nothing is running here yet. Make a stack to start something. You can paste a docker run command from any guide."),
                new StackPanel { Orientation = Orientation.Horizontal, Children = { Ui.Button("New stack", () => { App.MainWindow?.Navigate("stack"); return Task.CompletedTask; }, primary: true) } }));
            return;
        }

        var left = new StackPanel { Spacing = 0 };
        foreach (var s in all.GroupBy(c => c.Stack.Length > 0 ? c.Stack : ""))
        {
            var up = s.Count(c => c.IsRunning);
            var g = Row([2, 1.6, 1.2], last: false);
            Put(g, 0, s.Key.Length > 0 ? Go(s.Key, () => App.MainWindow?.Navigate("stack", s.Key)) : Text("On their own"));
            Put(g, 1, State(up == s.Count() ? "running" : up == 0 ? "stopped" : $"{s.Count() - up} stopped", up == s.Count() ? "PdcRunningBrush" : s.Any(c => c.Failed) ? "PdcDangerBrush" : "PdcLxcBrush"));
            Put(g, 2, Text($"{up} of {s.Count()}", size: 13));
            left.Children.Add(g);
        }

        var needs = new StackPanel { Spacing = 10 };
        foreach (var c in all.Where(c => c.Failed))
            needs.Children.Add(Attention("PdcDangerBrush", c.State == "restarting" ? $"{c.Name} keeps restarting" : $"{c.Name} stopped with an error", "See logs", () => { App.MainWindow?.Navigate("container", c.Name, "logs"); return Task.CompletedTask; }));
        if (Docker.Newer.Count is > 0 and var newer)
            needs.Children.Add(Attention("PdcBusyBrush", $"{newer} image{(newer == 1 ? " has a newer version" : "s have newer versions")}", "Look at images", () => { Open("images"); return Task.CompletedTask; }));
        if (needs.Children.Count == 0 && Docker.Machine!.BackupNote is null) needs.Children.Add(Ui.Label("Nothing right now."));
        if (Docker.Machine!.BackupNote is { Length: > 0 } note)
            needs.Children.Add(note == "Not backed up"
                ? Attention("PdcLxcBrush", "This machine isn't backed up", "Backups", () => { App.MainWindow?.Navigate("backups"); return Task.CompletedTask; })
                : Attention("PdcRunningBrush", $"Backed up: {note}", "Backups", () => { App.MainWindow?.Navigate("backups"); return Task.CompletedTask; }));

        var allLink = new HyperlinkButton { Content = "All containers", Padding = new Thickness(0), FontSize = 12 };
        allLink.Click += (_, _) => { _tab = "containers"; UpdateMachine(); };
        _top = new StackPanel { Spacing = 10 }; // new each time: a panel can only sit in one card
        _below.Content = Columns(1, 1, Card("Stacks", left, allLink), Stacked(16, Card("Using the most memory", _top), Card("Needs attention", needs)));
    }

    private FrameworkElement? _overview;

    /// <summary>The parts that move every few seconds: gauges, per-container figures and the memory list.</summary>
    private void UpdateFigures()
    {
        if (_view != View.Machine) return;
        var f = Docker.Session?.Latest;
        foreach (var (id, cell) in _cells)
        {
            var known = f?.Containers.TryGetValue(id, out var x) == true ? x : ((double, long)?)null;
            cell.Cpu.Text = known is { } k ? $"{k.Item1:0.0}%" : "–";
            cell.Memory.Text = known is { } y ? Fmt.Bytes(y.Item2) : "–";
        }
        if (_tab != "overview") return;

        _gauges.Children.Clear();
        var own = Docker.Machine is { Added: true };
        // PDC doesn't know what a machine it didn't make could grow to, so it only shows what's used.
        var has = own && f is { Machine: var w } ? new DockerRoom((int)Math.Round(w.MemTotalKb / 1048576.0), w.Cores, (int)Math.Round(w.DiskTotalKb / 1048576.0), 0, 0, 0) : Docker.Room;
        if (f is null || has is not { } room)
        {
            var problem = Docker.Session?.FiguresProblem ?? (has is null ? Docker.RoomProblem : null);
            FrameworkElement waiting = problem is null ? Ui.Ring() : Ui.Label(problem);
            Grid.SetColumnSpan(waiting, 3);
            _gauges.Children.Add(waiting);
            _advice.Content = null;
            _adviceShown = "";
            return;
        }
        var now = f.Machine;
        var views = DockerAdvice.For(Docker.Week, now, room);
        const double Gb = 1048576;
        string[] titles = ["Memory", $"CPU, {now.Cores} core{(now.Cores == 1 ? "" : "s")}", "Disk"];
        string[] big = [$"{now.MemUsedKb / Gb:0.0} of {room.MemoryGb} GB", $"{views[1].Now:0}%", $"{now.DiskUsedKb / Gb:0} of {room.DiskGb} GB"];
        for (var i = 0; i < 3; i++)
        {
            var v = views[i];
            var s = Stacked(4,
                Text(titles[i], "PdcTextSecondaryBrush", 12), Ui.Strong(big[i], 20),
                Bar(v.Now, v.Tight ? "PdcLxcBrush" : "PdcAccentBrush", Docker.Week.Count > 0 ? v.Peak : null),
                Text(own ? $"{v.Now:0}% used" : Docker.Week.Count > 0 ? $"Peak this week {v.Peak:0}%" : "Peaks show after a few minutes", "PdcTextSecondaryBrush", 12),
                Text(v.Tight ? "Getting tight" : v.Plenty ? "Plenty" : "Fine", v.Tight ? "PdcLxcBrush" : "PdcRunningBrush", 12));
            Put(_gauges, i, s);
        }
        if (!own) ShowAdvice(views, room);
        else _advice.Content ??= Ui.Label("PDC only advises on machines it set up, and never changes this one." + (Docker.Vm is null ? "" : " You can change its size on its own page."), 12);

        _top.Children.Clear();
        var top = Docker.Containers.Select(c => (c.Name, Memory: f.Containers.TryGetValue(c.Id, out var u) ? u.Memory : 0)).Where(x => x.Memory > 0).OrderByDescending(x => x.Memory).Take(5).ToList();
        if (top.Count == 0) _top.Children.Add(Ui.Label("Nothing is running."));
        foreach (var (name, memory) in top)
        {
            var g = Columns3(1.1, 2, 80);
            Put(g, 0, Go(name, () => App.MainWindow?.Navigate("container", name)));
            Put(g, 1, Bar(Fmt.Percent(memory, top[0].Memory), "PdcAccentBrush", height: 5));
            var t = Text(Fmt.Bytes(memory), size: 12, mono: true);
            t.HorizontalAlignment = HorizontalAlignment.Right;
            Put(g, 2, t);
            _top.Children.Add(g);
        }
    }

    // ---------------------------------------------------------------- advice

    private static string Size(Resource r, int n) => r == Resource.Cores ? $"{n} core{(n == 1 ? "" : "s")}" : $"{n} GB";

    private void ShowAdvice(IReadOnlyList<ResourceView> views, DockerRoom room)
    {
        var tight = views.FirstOrDefault(v => v.Tight);
        var less = views.FirstOrDefault(v => v.Less is not null);
        // Peaks wobble; the advice only changes when what it says does.
        var sig = $"{tight?.Kind}|{tight?.Next}|{(int)(tight?.Peak ?? 0)}|{less?.Kind}|{less?.Less}|{room}";
        if (sig == _adviceShown) return;
        _adviceShown = sig;

        var choose = Ui.Button("Change size…", () => ChooseAsync(null));
        if (tight is null)
        {
            var quiet = less is { Less: { } l }
                ? $"It never used more than {less.Peak:0}% of its {(less.Kind == Resource.Memory ? "memory" : "processor")} this week. {Size(less.Kind, l)} would do, if you want some back."
                : "It has enough of everything.";
            var g = Columns3(1, 0, 0);
            Put(g, 0, Ui.Label(quiet, 12));
            ((FrameworkElement)g.Children[0]).VerticalAlignment = VerticalAlignment.Center;
            Put(g, 2, choose);
            g.ColumnDefinitions[2].Width = GridLength.Auto;
            _advice.Content = g;
            return;
        }

        var what = tight.Kind switch { Resource.Memory => "Memory", Resource.Cores => "The processor", _ => "The disk" };
        var title = tight.Next is { } n ? $"{what} is getting tight. Go from {tight.Has} to {Size(tight.Kind, n)}?" : $"{what} is getting tight, but {tight.Why}.";
        var why = tight.Kind switch
        {
            Resource.Memory => $"It peaked at {tight.Peak:0}% this week. {Docker.Machine!.Node} has {room.SpareMemoryGb} GB to spare" + (tight.Next is null ? "." : ", and nothing needs to restart."),
            Resource.Cores => "It was flat out for half an hour or more this week." + (tight.Next is null ? "" : " Nothing needs to restart."),
            _ => $"It's {tight.Now:0}% full. Images nothing uses may be taking some of that." + (tight.Next is null ? "" : " A disk can grow while running, but never shrink."),
        };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center, Children = { choose } };
        if (tight.Kind == Resource.Disk) actions.Children.Add(Ui.Button("Look at images", () => { Open("images"); return Task.CompletedTask; }));
        if (tight.Next is { } next)
            actions.Children.Add(Ui.Button($"Bump it up to {Size(tight.Kind, next)}", () => ResizeAsync(
                tight.Kind == Resource.Memory ? next : room.MemoryGb, tight.Kind == Resource.Cores ? next : room.Cores, tight.Kind == Resource.Disk ? next : room.DiskGb), primary: true));
        var box = new Grid { ColumnSpacing = 14 };
        box.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        box.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        box.Children.Add(Stacked(3, Ui.Strong(title), new TextBlock { Text = why, FontSize = 13, TextWrapping = TextWrapping.Wrap }));
        Put(box, 1, actions);
        _advice.Content = new Border { Background = Ui.Brush("PdcAccentSubtleBrush"), BorderBrush = Ui.Brush("PdcAccentBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(16, 12, 16, 12), Child = box };
    }

    private async Task ChooseAsync(string? _)
    {
        if (Docker.Room is not { } room) return;
        var memory = Number("Memory (GB)", room.MemoryGb, 2, Math.Max(room.MemoryGb, room.MemoryGb + room.SpareMemoryGb));
        var cores = Number("Cores", room.Cores, 1, Math.Max(room.Cores, room.HostCores));
        var disk = Number("Disk (GB)", room.DiskGb, room.DiskGb, Math.Max(room.DiskGb, room.DiskGb + room.SpareDiskGb - 5), 10);
        var note = Ui.Label("", 12);
        void Explain()
        {
            var down = memory.Value < room.MemoryGb || cores.Value < room.Cores;
            note.Text = down ? "Taking memory or cores away restarts the VM, so your containers stop for a minute."
                : $"Growing happens while it runs. The most this host can spare is {room.MemoryGb + room.SpareMemoryGb} GB memory and {room.HostCores} cores. A disk can't be made smaller again.";
            note.Foreground = Ui.Brush(down ? "PdcLxcBrush" : "PdcTextSecondaryBrush");
        }
        memory.ValueChanged += (_, _) => Explain();
        cores.ValueChanged += (_, _) => Explain();
        Explain();
        var row = new Grid { ColumnSpacing = 12 };
        for (var i = 0; i < 3; i++) row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Put(row, 0, memory); Put(row, 1, cores); Put(row, 2, disk);
        var dlg = Dialogs.Create(XamlRoot, $"Change the size of {Docker.Machine!.Name}", Stacked(12, row, note), "Change it");
        if (await dlg.ShowAsync() != ContentDialogResult.Primary || double.IsNaN(memory.Value + cores.Value + disk.Value)) return;
        await ResizeAsync((int)memory.Value, (int)cores.Value, (int)disk.Value);
    }

    private async Task ResizeAsync(int memory, int cores, int disk)
    {
        if (Docker.Room is not { } r || (memory, cores, disk) == (r.MemoryGb, r.Cores, r.DiskGb)) return;
        try
        {
            var said = await Dialogs.WhileWorkingAsync(XamlRoot, "Changing its size", $"Giving {Docker.Machine!.Name} {memory} GB memory, {Size(Resource.Cores, cores)} and {disk} GB disk…", Docker.ResizeAsync(memory, cores, disk));
            _state.Info("Docker", said);
        }
        catch (Exception ex) { _state.Error("Changing its size", ex.Message); }
    }

    // ---------------------------------------------------------------- containers

    private FrameworkElement? _containersView;
    private readonly StackPanel _filters = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly ContentControl _list = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private static readonly double[] Widths = [1.5, 1, 1.1, 1.9, 1, 0.65, 0.85];

    private void ShowContainers()
    {
        if (_containersView is null)
        {
            var box = new TextBox { PlaceholderText = "Name, image or stack", Width = 240, CornerRadius = new CornerRadius(6), HorizontalAlignment = HorizontalAlignment.Right };
            box.TextChanged += (_, _) => { _search = box.Text.Trim(); UpdateMachine(); };
            foreach (var (key, label) in new[] { ("all", "All"), ("running", "Running"), ("stopped", "Stopped") })
            {
                var chip = new Button { Content = label, Tag = key, Style = Ui.Style("PdcChip") };
                chip.Click += (_, _) => { _filter = key; UpdateMachine(); };
                _filters.Children.Add(chip);
            }
            var top = new Grid();
            top.Children.Add(_filters);
            top.Children.Add(box);
            _containersView = Stacked(14, top, _list);
        }
        if (!ReferenceEquals(_tabHost.Content, _containersView)) _tabHost.Content = _containersView;
        foreach (var c in _filters.Children.OfType<Button>()) Ui.Highlight(c, (string)c.Tag == _filter);

        var shown = Docker.Containers
            .Where(c => _filter == "all" || c.IsRunning == (_filter == "running"))
            .Where(c => _search.Length == 0 || $"{c.Name} {c.Service} {c.Image} {c.Stack}".Contains(_search, StringComparison.OrdinalIgnoreCase)).ToList();
        var rows = new StackPanel();
        var head = Row([.. Widths, -1], last: false);
        foreach (var (t, i) in new[] { "NAME", "STACK", "STATE", "IMAGE", "PORT", "CPU", "MEMORY" }.Select((t, i) => (t, i)))
            Put(head, i, new TextBlock { Text = t, Style = Ui.Style("PdcCaps") });
        rows.Children.Add(head);
        foreach (var c in shown) rows.Children.Add(ContainerRow(c, c == shown[^1]));
        if (shown.Count == 0)
            rows.Children.Add(new Border { Padding = new Thickness(0, 12, 0, 0), Child = Ui.Label(Docker.Containers.Count == 0 ? "No containers yet. New container starts one, and New stack several together." : "No containers match.") });
        _list.Content = Card("Containers", rows, Ui.Label("Click a port to open it in your browser", 12));
    }

    private Grid ContainerRow(DockerContainer c, bool last)
    {
        var busy = Docker.Busy.GetValueOrDefault(c.Id);
        var g = Row([.. Widths, -1], last);
        Put(g, 0, Go(c.Name, () => App.MainWindow?.Navigate("container", c.Name)));
        Put(g, 1, c.Stack.Length > 0 ? Go(c.Stack, () => App.MainWindow?.Navigate("stack", c.Stack)) : Text("–", "PdcTextSecondaryBrush"));
        var (said, brush) = StateOf(c, busy);
        var state = State(said, brush);
        ToolTipService.SetToolTip(state, c.Status);
        Put(g, 2, state);
        var image = Text(c.Image, size: 12, mono: true);
        ToolTipService.SetToolTip(image, c.Image);
        Put(g, 3, Marked(image, Docker.HasNewer(c)));
        Put(g, 4, Ports(Docker, c, 3));
        var (cpu, memory) = (Text("–", size: 12, mono: true), Text("–", size: 12, mono: true));
        Put(g, 5, cpu);
        Put(g, 6, memory);
        if (c.IsRunning) _cells[c.Id] = (cpu, memory);

        var acts = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        if (!c.IsRunning) acts.Children.Add(Ui.Button("Start", () => Docker.ActAsync(c, "start")));
        acts.Children.Add(Ui.Button("Logs", () => { App.MainWindow?.Navigate("container", c.Name, "logs"); return Task.CompletedTask; }));
        if (c.IsRunning) acts.Children.Add(Ui.Button("Shell", () => { Docker.OpenTerminal(c.Name, "pdc-shell", c.Id[..12]); return Task.CompletedTask; }, tip: "A shell inside the container, in your terminal"));
        var menu = new MenuFlyout();
        void Item(string text, Func<Task> act)
        {
            var i = new MenuFlyoutItem { Text = text };
            i.Click += async (_, _) => await act();
            menu.Items.Add(i);
        }
        if (c.IsRunning)
        {
            Item("Restart", () => Docker.ActAsync(c, "restart"));
            Item("Stop", () => Docker.ActAsync(c, "stop"));
        }
        Item("Follow logs in a terminal", () => { Docker.OpenTerminal($"{c.Name} logs", "pdc-logs", c.Id[..12]); return Task.CompletedTask; });
        menu.Items.Add(new MenuFlyoutSeparator());
        Item("Delete…", () => DeleteAsync(XamlRoot, Docker, c));
        var more = new Button { Content = new FontIcon { Glyph = "\uE712", FontSize = 13 }, Style = Ui.Style("PdcButton"), Padding = new Thickness(8, 6, 8, 6), Flyout = menu };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(more, $"More for {c.Name}");
        acts.Children.Add(more);
        foreach (var b in acts.Children.OfType<Button>()) b.IsEnabled = busy is null;
        Put(g, 7, acts);
        return g;
    }

    // ---------------------------------------------------------------- stacks

    private void ShowStacks(IReadOnlyList<DockerStack> stacks)
    {
        var rows = new StackPanel();
        double[] widths = [1.5, 1.2, 0.9, 2.6, 1.2];
        var head = Row(widths, last: false);
        foreach (var (t, i) in new[] { "NAME", "STATE", "RUNNING", "CONTAINERS", "PORTS" }.Select((t, i) => (t, i)))
            Put(head, i, new TextBlock { Text = t, Style = Ui.Style("PdcCaps") });
        if (stacks.Count > 0) rows.Children.Add(head);
        foreach (var s in stacks)
        {
            var g = Row(widths, s == stacks[^1]);
            Put(g, 0, Go(s.Name, () => App.MainWindow?.Navigate("stack", s.Name)));
            var behind = s.Containers.Any(Docker.HasNewer);
            var (said, brush) = StateOf(s, Docker.Busy.GetValueOrDefault("stack:" + s.Name));
            Put(g, 1, State(said, brush));
            Put(g, 2, Text(s.Containers.Count == 0 ? "–" : $"{s.Running} of {s.Containers.Count}"));
            var names = Text(s.Containers.Count == 0 ? "–" : string.Join(", ", s.Containers.Select(c => c.Service.Length > 0 ? c.Service : c.Name)), "PdcTextSecondaryBrush");
            ToolTipService.SetToolTip(names, names.Text);
            Put(g, 3, Marked(names, behind, "Newer versions of its images are available. Open it and press Update."));
            Put(g, 4, Text(string.Join(", ", s.Containers.SelectMany(c => c.Ports).Select(p => p.Public).Distinct()) is { Length: > 0 } p ? p : "–", size: 12, mono: true));
            rows.Children.Add(g);
        }
        if (stacks.Count == 0) rows.Children.Add(Ui.Label("No stacks yet. A stack is one or more containers that belong together, described in one file you can change and keep."));
        _tabHost.Content = Card("Stacks", rows, Ui.Button("Import a stack…", () => DockerMoves.ImportStackAsync(XamlRoot, Docker), tip: "One that was exported from PDC, on this machine or another"));
    }
}
