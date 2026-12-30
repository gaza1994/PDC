using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Docker;
using Pdc.Core.Launchers;
using Pdc.Core.Models;

namespace Pdc.App.Views;

/// <summary>The machine once it's running: overview (resources, stacks, attention) and containers.</summary>
public sealed partial class DockerPage
{
    private string _tab = "overview";
    private string _filter = "all", _search = "";
    private ContentControl _tabHost = new();
    private Button _overviewTab = new(), _containersTab = new();
    private string _shown = "";
    private readonly Dictionary<string, string> _busy = []; // container id → "stopping…"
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
                Ui.Button("Machine shell", () => { Docker.OpenTerminal(Docker.Machine!.Name); return Task.CompletedTask; }, tip: "A terminal on the Docker VM, signed in and ready for docker commands"),
                OpenVm(),
            },
        };
        _overviewTab = new Button { Content = "Overview", Style = Ui.Style("PdcTab") };
        _containersTab = new Button { Content = "Containers", Style = Ui.Style("PdcTab") };
        _overviewTab.Click += (_, _) => { _tab = "overview"; _shown = ""; UpdateMachine(); };
        _containersTab.Click += (_, _) => { _tab = "containers"; _shown = ""; UpdateMachine(); };
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Children = { _overviewTab, _containersTab } };
        Body.Children.Add(new Border { Child = bar, BorderThickness = new Thickness(0, 0, 0, 1), BorderBrush = Ui.Brush("PdcBorderBrush") });
        _tabHost.Content = null;
        _tabHost = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        Body.Children.Add(_tabHost);
        _shown = "";
    }

    private void UpdateMachine()
    {
        var m = Docker.Machine!;
        var all = Docker.Containers;
        _banner.Subtitle = $"{m.Name} (VM {m.VmId}) on {m.Node} · {m.Address} · " + (all.Count == 0 ? "no containers yet" : $"{all.Count(c => c.IsRunning)} of {all.Count} container{(all.Count == 1 ? "" : "s")} running");
        _containersTab.Content = all.Count == 0 ? "Containers" : $"Containers {all.Count}";
        Ui.Highlight(_overviewTab, _tab == "overview");
        Ui.Highlight(_containersTab, _tab == "containers");

        // Redraw only when something other than the figures changed.
        var sig = $"{_tab}|{_filter}|{_search}|{Docker.Room}|{Docker.Week.Count}|{string.Join(";", all.Select(DockerService.Signature))}|{string.Join(",", _busy)}";
        if (sig == _shown) return;
        _shown = sig;
        _cells.Clear();
        if (_tab == "overview") ShowOverview();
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
            _overview = Stacked(16, Card("Resources", _resources, Ui.Label("White line = peak this week", 12)), _below);
        }
        if (!ReferenceEquals(_tabHost.Content, _overview)) _tabHost.Content = _overview;

        var all = Docker.Containers;
        if (all.Count == 0)
        {
            _below.Content = Card("Containers", Stacked(10,
                Ui.Label("Nothing is running here yet. Start something from the machine's shell with docker run or docker compose, and it appears here by itself."),
                new StackPanel { Orientation = Orientation.Horizontal, Children = { Ui.Button("Open the machine's shell", () => { Docker.OpenTerminal(Docker.Machine!.Name); return Task.CompletedTask; }, primary: true) } }));
            return;
        }

        var left = new StackPanel { Spacing = 0 };
        foreach (var s in all.GroupBy(c => c.Stack.Length > 0 ? c.Stack : ""))
        {
            var up = s.Count(c => c.IsRunning);
            var g = Row([2, 1.6, 1.2], last: false);
            Put(g, 0, Ui.Strong(s.Key.Length > 0 ? s.Key : "On their own", 13));
            Put(g, 1, State(up == s.Count() ? "running" : up == 0 ? "stopped" : $"{s.Count() - up} stopped", up == s.Count() ? "PdcRunningBrush" : s.Any(c => c.Failed) ? "PdcDangerBrush" : "PdcLxcBrush"));
            Put(g, 2, Text($"{up} of {s.Count()}", size: 13));
            left.Children.Add(g);
        }

        var needs = new StackPanel { Spacing = 10 };
        foreach (var c in all.Where(c => c.Failed))
            needs.Children.Add(Attention("PdcDangerBrush", c.State == "restarting" ? $"{c.Name} keeps restarting" : $"{c.Name} stopped with an error", "See logs", () => LogsAsync(c)));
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

    private static Grid Attention(string brush, string text, string link, Func<Task> act)
    {
        var g = new Grid { ColumnSpacing = 10 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(new Ellipse { Width = 8, Height = 8, Fill = Ui.Brush(brush), VerticalAlignment = VerticalAlignment.Center });
        var t = new TextBlock { Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        Put(g, 1, t);
        var l = new HyperlinkButton { Content = link, Padding = new Thickness(0), FontSize = 13 };
        l.Click += async (_, _) => await act();
        Put(g, 2, l);
        return g;
    }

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
        if (f is null || Docker.Room is not { } room)
        {
            var problem = Docker.Session?.FiguresProblem ?? (Docker.Room is null ? Docker.RoomProblem : null);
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
                Text(Docker.Week.Count > 0 ? $"Peak this week {v.Peak:0}%" : "Peaks show after a few minutes", "PdcTextSecondaryBrush", 12),
                Text(v.Tight ? "Getting tight" : v.Plenty ? "Plenty" : "Fine", v.Tight ? "PdcLxcBrush" : "PdcRunningBrush", 12));
            Put(_gauges, i, s);
        }
        ShowAdvice(views, room);

        _top.Children.Clear();
        var top = Docker.Containers.Select(c => (c.Name, Memory: f.Containers.TryGetValue(c.Id, out var u) ? u.Memory : 0)).Where(x => x.Memory > 0).OrderByDescending(x => x.Memory).Take(5).ToList();
        if (top.Count == 0) _top.Children.Add(Ui.Label("Nothing is running."));
        foreach (var (name, memory) in top)
        {
            var g = Columns3(1.1, 2, 80);
            Put(g, 0, Text(name));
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
            _ => $"It's {tight.Now:0}% full. Unused images may be taking some of that; \"docker image prune -a\" in the machine's shell removes them." + (tight.Next is null ? "" : " A disk can grow while running, but never shrink."),
        };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center, Children = { choose } };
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
            .Where(c => _search.Length == 0 || $"{c.Name} {c.Image} {c.Stack}".Contains(_search, StringComparison.OrdinalIgnoreCase)).ToList();
        var rows = new StackPanel();
        var head = Row([.. Widths, -1], last: false);
        foreach (var (t, i) in new[] { "NAME", "STACK", "STATE", "IMAGE", "PORT", "CPU", "MEMORY" }.Select((t, i) => (t, i)))
            Put(head, i, new TextBlock { Text = t, Style = Ui.Style("PdcCaps") });
        rows.Children.Add(head);
        foreach (var c in shown) rows.Children.Add(ContainerRow(c, c == shown[^1]));
        if (shown.Count == 0)
            rows.Children.Add(new Border { Padding = new Thickness(0, 12, 0, 0), Child = Ui.Label(Docker.Containers.Count == 0 ? "No containers yet. Start one from the machine's shell and it appears here." : "No containers match.") });
        _list.Content = Card("Containers", rows, Ui.Label("Click a port to open it in your browser", 12));
    }

    private Grid ContainerRow(DockerContainer c, bool last)
    {
        var busy = _busy.GetValueOrDefault(c.Id);
        var g = Row([.. Widths, -1], last);
        var name = Ui.Strong(c.Name, 13);
        name.TextWrapping = TextWrapping.NoWrap;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        name.VerticalAlignment = VerticalAlignment.Center;
        ToolTipService.SetToolTip(name, c.Name);
        Put(g, 0, name);
        Put(g, 1, Text(c.Stack.Length > 0 ? c.Stack : "–", c.Stack.Length > 0 ? "PdcTextBrush" : "PdcTextSecondaryBrush"));
        var state = State(busy ?? (c.State == "exited" ? "stopped" : c.State), busy is not null ? "PdcBusyBrush" : c.IsRunning ? "PdcRunningBrush" : c.Failed ? "PdcDangerBrush" : "PdcStoppedBrush");
        ToolTipService.SetToolTip(state, c.Status);
        Put(g, 2, state);
        var image = Text(c.Image, size: 12, mono: true);
        ToolTipService.SetToolTip(image, c.Image);
        Put(g, 3, image);
        var ports = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        foreach (var p in c.Ports.Take(3))
        {
            if (!p.IsTcp) { ports.Children.Add(Text($"{p.Public}/{p.Protocol}", size: 12, mono: true)); continue; }
            var l = new HyperlinkButton { Content = p.Public.ToString(), Padding = new Thickness(0), FontSize = 12, FontFamily = Mono };
            var url = $"{(p.Private is 443 or 8443 || p.Public is 443 or 8443 ? "https" : "http")}://{Docker.Machine!.Address}:{p.Public}";
            ToolTipService.SetToolTip(l, url);
            l.Click += (_, _) => { try { ConsoleLauncher.Start(ConsoleLauncher.Browser(url)); } catch (Exception ex) { _state.Error("Could not open the browser", ex.Message); } };
            ports.Children.Add(l);
        }
        if (c.Ports.Count == 0) ports.Children.Add(Text("–", "PdcTextSecondaryBrush"));
        if (c.Ports.Count > 3) ports.Children.Add(Text($"+{c.Ports.Count - 3} more", "PdcTextSecondaryBrush", 11));
        Put(g, 4, ports);
        var (cpu, memory) = (Text("–", size: 12, mono: true), Text("–", size: 12, mono: true));
        Put(g, 5, cpu);
        Put(g, 6, memory);
        if (c.IsRunning) _cells[c.Id] = (cpu, memory);

        var acts = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        if (!c.IsRunning) acts.Children.Add(Ui.Button("Start", () => ActAsync(c, "start", "starting…")));
        acts.Children.Add(Ui.Button("Logs", () => LogsAsync(c)));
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
            Item("Restart", () => ActAsync(c, "restart", "restarting…"));
            Item("Stop", () => ActAsync(c, "stop", "stopping…"));
        }
        Item("Follow logs in a terminal", () => { Follow(c); return Task.CompletedTask; });
        menu.Items.Add(new MenuFlyoutSeparator());
        Item("Delete…", () => DeleteAsync(c));
        acts.Children.Add(new Button { Content = new FontIcon { Glyph = "\uE712", FontSize = 13 }, Style = Ui.Style("PdcButton"), Padding = new Thickness(8, 6, 8, 6), Flyout = menu });
        foreach (var b in acts.Children.OfType<Button>()) b.IsEnabled = busy is null;
        Put(g, 7, acts);
        return g;
    }

    private async Task ActAsync(DockerContainer c, string action, string doing)
    {
        if (Docker.Session is not { } s) return;
        _busy[c.Id] = doing;
        UpdateMachine();
        try
        {
            if (action == "delete") await s.Client.RemoveAsync(c.Id);
            else await s.Client.ActAsync(c.Id, action);
        }
        catch (Exception ex) { _state.Error(c.Name, ex.Message); }
        finally { _busy.Remove(c.Id); }
        await Docker.RefreshContainersAsync();
        if (_view == View.Machine) UpdateMachine();
    }

    private async Task DeleteAsync(DockerContainer c)
    {
        var text = (c.IsRunning ? "It's running, and will be stopped first. " : "") + "Anything it stored inside itself is lost. Its volumes and folders are kept."
            + (c.Stack.Length > 0 ? $" It belongs to the stack \"{c.Stack}\", which makes it again next time it's deployed." : "");
        if (await Dialogs.ConfirmAsync(XamlRoot, $"Delete the container {c.Name}?", text, "Delete", destructive: true)) await ActAsync(c, "delete", "deleting…");
    }

    private void Follow(DockerContainer c) => Docker.OpenTerminal($"{c.Name} logs", "pdc-logs", c.Id[..12]);

    private async Task LogsAsync(DockerContainer c)
    {
        if (Docker.Session is not { } s) return;
        string text;
        try { text = await s.Client.LogsAsync(c.Id); }
        catch (Exception ex) { _state.Error($"Logs for {c.Name}", ex.Message); return; }
        var block = new TextBlock { Text = text.Length > 0 ? text : "It hasn't written anything yet.", FontFamily = Mono, FontSize = 12, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.NoWrap, Padding = new Thickness(0, 0, 18, 18) };
        var scroll = new ScrollViewer { Content = block, MaxHeight = 480, MinWidth = 640, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
        scroll.Loaded += (_, _) => scroll.DispatcherQueue.TryEnqueue(() => { scroll.UpdateLayout(); scroll.ChangeView(null, scroll.ScrollableHeight, null, true); });
        var dlg = Dialogs.Create(XamlRoot, $"{c.Name}: latest logs", scroll, "Follow live", "Close");
        dlg.DefaultButton = ContentDialogButton.Close;
        dlg.Resources["ContentDialogMaxWidth"] = 960.0;
        if (await dlg.ShowAsync() == ContentDialogResult.Primary) Follow(c);
    }

    // ---------------------------------------------------------------- rows

    /// <summary>A table row. Widths are shares of the space; -1 fits its contents, at a steady width.</summary>
    private static Grid Row(double[] widths, bool last)
    {
        var g = new Grid { ColumnSpacing = 12, MinHeight = 44, BorderBrush = Ui.Brush("PdcBorderBrush"), BorderThickness = new Thickness(0, 0, 0, last ? 0 : 1) };
        foreach (var w in widths) g.ColumnDefinitions.Add(new ColumnDefinition { Width = w < 0 ? new GridLength(166) : new GridLength(w, GridUnitType.Star) });
        return g;
    }

    private static Grid Columns3(double a, double b, double lastPixels)
    {
        var g = new Grid { ColumnSpacing = 12 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(a, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(b, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(lastPixels) });
        return g;
    }

    private static void Put(Grid g, int column, FrameworkElement e)
    {
        Grid.SetColumn(e, column);
        if (e is TextBlock) e.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(e);
    }

    private static StackPanel State(string text, string brush) => new()
    {
        Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center,
        Children = { new Ellipse { Width = 8, Height = 8, Fill = Ui.Brush(brush), VerticalAlignment = VerticalAlignment.Center }, Text(text, brush) },
    };
}
