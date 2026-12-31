using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Pdc.App.Services;
using Pdc.Core.Docker;
using Pdc.Core.Models;
using Windows.System;

namespace Pdc.App.Views;

/// <summary>
/// Ctrl+K. Type part of a guest's name or ID, a host, a page or a command. The best guest match
/// gets its actions listed straight under it (Enter shell, Console, Reboot…), and a preview card on
/// the right. ↑ ↓ to move, Enter to run, Esc to close; a leading "&gt;" shows commands only.
/// </summary>
internal sealed class CommandPalette
{
    private sealed record Entry(string Group, string Glyph, string Title, string Hint, string? Key, Func<Task> Run, Guest? Guest = null);

    private readonly MainWindow _window;
    private readonly AppState _state = AppState.Current;
    private readonly TextBox _box;
    private readonly StackPanel _list = new() { Spacing = 1, Padding = new Thickness(6) };
    private readonly ScrollViewer _scroll;
    private readonly Border _preview;
    private readonly List<(Entry Entry, Border Row)> _rows = [];
    private int _index;

    public FrameworkElement View { get; }

    private static Brush Res(string key) => (Brush)Application.Current.Resources[key];
    private static FontFamily Mono => (FontFamily)Application.Current.Resources["PdcMonoFont"];

    public CommandPalette(MainWindow window)
    {
        _window = window;
        _box = new TextBox
        {
            PlaceholderText = "Search guests, containers, hosts, pages and actions…", FontSize = 16, BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), VerticalAlignment = VerticalAlignment.Center,
        };
        _box.Resources["TextControlBackgroundFocused"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        _box.Resources["TextControlBackgroundPointerOver"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        _box.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(0);
        _box.TextChanged += (_, _) => Fill();
        _box.KeyDown += Box_KeyDown;

        var search = new Grid { ColumnSpacing = 10, Padding = new Thickness(16, 8, 16, 8), BorderBrush = Res("PdcBorderBrush"), BorderThickness = new Thickness(0, 0, 0, 1) };
        search.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        search.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        search.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        search.Children.Add(new FontIcon { Glyph = "\uE721", FontSize = 15, Foreground = Res("PdcTextSecondaryBrush") });
        Grid.SetColumn(_box, 1);
        search.Children.Add(_box);
        var esc = KeyChip("Esc", false);
        Grid.SetColumn(esc, 2);
        search.Children.Add(esc);

        _scroll = new ScrollViewer { Content = _list, MaxHeight = 440, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _preview = new Border { Width = 240, Padding = new Thickness(16), Background = Res("PdcSidebarBrush"), BorderBrush = Res("PdcBorderBrush"), BorderThickness = new Thickness(1, 0, 0, 0) };
        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.Children.Add(_scroll);
        Grid.SetColumn(_preview, 1);
        body.Children.Add(_preview);

        var foot = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 18, Padding = new Thickness(16, 9, 16, 9), BorderBrush = Res("PdcBorderBrush"), BorderThickness = new Thickness(0, 1, 0, 0) };
        foreach (var (k, what) in new[] { ("↑ ↓", "move"), ("Enter", "run"), (">", "commands only"), ("Esc", "close") })
        {
            var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            p.Children.Add(new TextBlock { Text = k, FontFamily = Mono, FontSize = 11, Foreground = Res("PdcTextSecondaryBrush") });
            p.Children.Add(new TextBlock { Text = what, FontSize = 12, Foreground = Res("PdcTextSecondaryBrush") });
            foot.Children.Add(p);
        }

        var root = new StackPanel();
        root.Children.Add(search);
        root.Children.Add(body);
        root.Children.Add(foot);
        View = new Border
        {
            Child = root, Width = 720, MaxWidth = 720, Background = Res("PdcSurfaceBrush"), BorderBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 0x4A, 0x4A, 0x4A)),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12),
            Shadow = new ThemeShadow(), Translation = new System.Numerics.Vector3(0, 0, 48),
        };
    }

    public void Open()
    {
        _box.Text = "";
        Fill();
        // Containers are only checked now and then while no Docker page is open.
        _ = _state.Docker.RefreshContainersAsync();
        _box.Focus(FocusState.Programmatic);
    }

    // ---------------------------------------------------------------- results

    private void Fill()
    {
        var q = _box.Text.Trim();
        var commandsOnly = q.StartsWith('>');
        if (commandsOnly) q = q[1..].Trim();
        var entries = new List<Entry>();

        if (!commandsOnly)
        {
            var guests = MatchGuests(q).ToList();
            if (q.Length > 0 && guests.Count > 0)
            {
                var top = guests[0];
                entries.AddRange(guests.Take(6).Select(GuestEntry));
                entries.AddRange(GuestActions(top));
            }
            else if (q.Length == 0)
                entries.AddRange(_state.Guests.Where(g => g.IsRunning).OrderBy(g => g.VmId).Take(8).Select(g => GuestEntry(g) with { Group = "RUNNING GUESTS" }));

            if (q.Length > 0) entries.AddRange(DockerMatches(q, withActions: guests.Count == 0));

            foreach (var n in _state.Nodes.Where(n => Has(n.Name, q)))
            {
                entries.Add(new Entry("HOSTS", "\uE968", n.Name, "open host page", null, () => Go("host", n.Name)));
                entries.Add(new Entry("HOSTS", "\uE756", $"Host shell on {n.Name}", "root shell", "Ctrl Shift T", () => { _state.OpenHostShell(n.Name); return Task.CompletedTask; }));
            }

            entries.AddRange(Pages().Where(p => Has(p.Title, q) || Has(p.Hint, q)));
        }
        entries.AddRange(Commands().Where(c => Has(c.Title, q) || Has(c.Hint, q)));
        Render(entries);
    }

    private IEnumerable<Guest> MatchGuests(string q)
    {
        if (q.Length == 0) return [];
        return _state.Guests
            .Select(g => (g, score: Score(g, q)))
            .Where(x => x.score > 0)
            .OrderByDescending(x => x.score).ThenBy(x => x.g.VmId)
            .Select(x => x.g);
    }

    private static int Score(Guest g, string q)
    {
        var name = g.Name ?? "";
        if (g.VmId.ToString() == q) return 100;
        if (name.Equals(q, StringComparison.OrdinalIgnoreCase)) return 90;
        if (name.StartsWith(q, StringComparison.OrdinalIgnoreCase)) return 80;
        if (g.VmId.ToString().StartsWith(q)) return 70;
        if (name.Contains(q, StringComparison.OrdinalIgnoreCase)) return 60;
        if (g.Tags.Contains(q, StringComparison.OrdinalIgnoreCase)) return 40;
        return 0;
    }

    private static bool Has(string text, string q) => q.Length == 0 || text.Contains(q, StringComparison.OrdinalIgnoreCase);

    private Entry GuestEntry(Guest g) =>
        new("GUESTS", g.IsRunning ? "●" : "○", Name(g), $"{(g.Type == GuestType.Lxc ? "CT" : "VM")} {g.VmId} · {GuestRowStatus(g)}", null, () => Go("guest", g.VmId), g);

    private static string Name(Guest g) => string.IsNullOrWhiteSpace(g.Name) ? $"{g.VmId}" : g.Name;

    private string GuestRowStatus(Guest g) => new GuestRow(g, _state.RunningTaskFor(g.VmId)?.Title).StatusText;

    private IEnumerable<Entry> GuestActions(Guest g)
    {
        var group = $"ACTIONS FOR {Name(g).ToUpperInvariant()}";
        Entry A(string glyph, string title, string hint, string? key, Func<Task> run) => new(group, glyph, title, hint, key, run, g);
        Task Power(string action) => _state.RunTaskAsync($"{char.ToUpper(action[0])}{action[1..]} {g.DisplayName}", c => c.GuestActionAsync(g, action));

        if (g.IsTemplate)
        {
            yield return A("\uE8C8", "Clone…", "", null, () => GuestDialogs.CloneAsync(_window.PaletteXamlRoot, g));
            yield return A("\uE8A7", "Open page", "", null, () => Go("guest", g.VmId));
            yield break;
        }
        if (!g.IsRunning)
        {
            yield return A("\uE768", "Start", "", null, () => Power("start"));
            yield return A("\uE8A7", "Open page", "", null, () => Go("guest", g.VmId));
            yield return A("\uE74E", "Back up now…", "", null, () => GuestDialogs.BackupNowAsync(_window.PaletteXamlRoot, [g]));
            yield break;
        }
        if (g.IsPaused)
            yield return A("\uE768", "Resume", "", null, () => Power("resume"));
        if (g.Type == GuestType.Lxc)
        {
            yield return A("\uE756", "Enter shell", "pct enter", "Ctrl E", () => _state.EnterContainerAsync(g));
            yield return A("\uE7FB", "Console", "pct console", null, () => _state.OpenTextConsoleAsync(g));
        }
        else
        {
            yield return A("\uE7FB", "Console", "SPICE if set up, otherwise the web console", null, () => _state.OpenConsoleAsync(g));
            yield return A("\uE7F4", "Remote Desktop", "needs the guest agent", null, () => _state.RdpToGuestAsync(g));
            yield return A("\uE7FB", "Serial console", "needs a serial port", null, () => GuestDialogs.SerialConsoleAsync(_window.PaletteXamlRoot, g));
            if (g.IsRunning && !g.IsPaused)
            {
                yield return A("\uE756", "Run command…", "through the guest agent", null, () => GuestDialogs.RunCommandAsync(_window.PaletteXamlRoot, g));
                yield return A("\uE898", "Send file…", "copy files from this PC into the VM", null, () => GuestDialogs.PickAndSendFilesAsync(_window.PaletteXamlRoot, g));
            }
            yield return A("\uE90F", "Set up serial console…", "port, login and restart", null, () => GuestDialogs.SetUpSerialConsoleAsync(_window.PaletteXamlRoot, g));
            if (g.IsRunning && !g.IsPaused)
                yield return A("\uE90F", "Set up Remote Desktop…", "xrdp on Linux, or turn it on in Windows", null, () => GuestDialogs.SetUpRemoteDesktopAsync(_window.PaletteXamlRoot, g));
        }
        yield return A("\uE968", "SSH to guest", "", null, () => _state.SshToGuestAsync(g));
        yield return A("\uE774", "Web console", "in your browser", null, () => { _state.OpenWebConsole(g); return Task.CompletedTask; });
        yield return A("\uE72C", "Reboot", "", null, () => Power("reboot"));
        yield return A("\uE7E8", "Shut down", "", null, () => Power("shutdown"));
        yield return A("\uE74E", "Back up now…", "", null, () => GuestDialogs.BackupNowAsync(_window.PaletteXamlRoot, [g]));
        yield return A("\uE8A7", "Open page", "", null, () => Go("guest", g.VmId));
    }

    // ---------------------------------------------------------------- Docker

    private static int Score(string name, string q) =>
        name.Equals(q, StringComparison.OrdinalIgnoreCase) ? 90 : name.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 80 : name.Contains(q, StringComparison.OrdinalIgnoreCase) ? 60 : 0;

    /// <summary>Stacks and containers. The best one gets its actions, unless a guest already has them.</summary>
    private IEnumerable<Entry> DockerMatches(string q, bool withActions)
    {
        var d = _state.Docker;
        var stacks = d.AllStacks.Select(s => (Score: Score(s.Name, q), Stack: (DockerStack?)s, Container: (DockerContainer?)null));
        var found = stacks.Concat(d.Containers.Select(c => (Score: Math.Max(Score(c.Name, q), Score(c.Service, q)), Stack: (DockerStack?)null, Container: (DockerContainer?)c)))
            .Where(x => x.Score > 0).OrderByDescending(x => x.Score).ThenBy(x => x.Stack is null).ToList();
        foreach (var (_, s, c) in found.Take(6))
            yield return s is not null
                ? new("DOCKER", s.Running > 0 ? "●" : "○", s.Name, $"stack · {s.Running} of {s.Containers.Count} running", null, () => Go("stack", s.Name))
                : new("DOCKER", c!.IsRunning ? "●" : "○", c.Name, $"container{(c.Stack.Length > 0 ? $" in {c.Stack}" : "")} · {(c.Failed ? "failed" : c.IsRunning ? "running" : "stopped")}", null, () => Go("container", c.Name));
        if (!withActions || found.Count == 0) yield break;
        foreach (var e in found[0].Stack is { } best ? StackActions(best) : ContainerActions(found[0].Container!)) yield return e;
    }

    private IEnumerable<Entry> ContainerActions(DockerContainer c)
    {
        var d = _state.Docker;
        Entry A(string glyph, string title, string hint, Func<Task> run) => new($"ACTIONS FOR {c.Name.ToUpperInvariant()}", glyph, title, hint, null, run);
        Task Tab(string tab) { _window.Navigate("container", c.Name, tab); return Task.CompletedTask; }
        if (c.IsRunning)
        {
            if (c.Ports.FirstOrDefault(p => p.IsTcp) is { } web) yield return A("\uE774", $"Open :{web.Public}", "in your browser", () => { DockerUi.OpenLink(d.Link(web)); return Task.CompletedTask; });
            yield return A("\uE756", "Shell", "inside the container", () => { d.OpenTerminal(c.Name, "pdc-shell", c.Id[..12]); return Task.CompletedTask; });
        }
        yield return A("\uE9D9", "Logs", "", () => Tab("logs"));
        if (c.IsRunning)
        {
            yield return A("\uE72C", "Restart", "", () => d.ActAsync(c, "restart"));
            yield return A("\uE71A", "Stop", "", () => d.ActAsync(c, "stop"));
        }
        else yield return A("\uE768", "Start", "", () => d.ActAsync(c, "start"));
        yield return A("\uE8A7", "Open page", "", () => Tab("summary"));
    }

    private IEnumerable<Entry> StackActions(DockerStack s)
    {
        Entry A(string glyph, string title, Func<Task> run) => new($"ACTIONS FOR {s.Name.ToUpperInvariant()}", glyph, title, "", null, run);
        Task Tab(string tab) { _window.Navigate("stack", s.Name, tab); return Task.CompletedTask; }
        Task Act(string action) => _state.Docker.WithStackAsync(s.Name, action, x => x.ActAsync(s, action));
        yield return A("\uE8A7", "Open page", () => Tab("summary"));
        yield return A("\uE70F", "Edit its compose file", () => Tab("compose"));
        yield return A("\uE9D9", "Logs", () => Tab("logs"));
        if (s.Running < s.Containers.Count || s.Containers.Count == 0) yield return A("\uE768", "Start", () => Act("start"));
        if (s.Running > 0)
        {
            yield return A("\uE72C", "Restart", () => Act("restart"));
            yield return A("\uE71A", "Stop", () => Act("stop"));
        }
    }

    private IEnumerable<Entry> Pages()
    {
        Entry P(string glyph, string title, string hint, string key) => new("GO TO", glyph, title, hint, null, () => Go(key, null));
        yield return P("\uE80F", "Home", "overview", "home");
        yield return P("\uE7F4", "Guests", "all VMs and containers", "guests");
        yield return P("\uE968", "Hosts", "nodes", "hosts");
        yield return P("\uF158", "Docker", "containers, and the machine they run on", "docker");
        yield return P("\uE958", "Storage & images", "ISOs, templates, downloads", "images");
        yield return P("\uE74E", "Backups", "backups, restore, jobs", "backups");
        yield return P("\uE9D9", "Activity", "tasks", "activity");
        yield return P("\uE912", "Datacenter settings", "storage, firewall, users, tokens, notifications, SDN, cluster", "datacenter");
        yield return P("\uE99A", "MCP", "what AI apps ask for, and what they may do", "mcp");
        yield return P("\uE713", "App settings", "tools, SSH, connections", "settings");
    }

    private IEnumerable<Entry> Commands()
    {
        var root = _window.PaletteXamlRoot;
        Entry C(string glyph, string title, string hint, string? key, Func<Task> run) => new("COMMANDS", glyph, title, hint, key, run);
        yield return C("\uE7B8", "New container…", "LXC", null, () => GuestDialogs.CreateLxcAsync(root));
        yield return C("\uE7F4", "New virtual machine…", "VM", null, () => GuestDialogs.CreateVmAsync(root));
        yield return C("\uE753", "New VM from cloud image…", "Debian, Ubuntu, Rocky…", null, () => GuestDialogs.CloudImageVmAsync(root));
        yield return C("\uE8C8", "Clone from template…", "", null, () => GuestDialogs.CloneAsync(root, null));
        yield return C("\uE74E", "Back up guests…", "back up now", null, () => GuestDialogs.BackupNowAsync(root, null));
        yield return C("\uE99A", "Ask PDC…", "say what you want in your own words", null, () => Go("ask", null));
        var docker = _state.Docker;
        if (docker.Session is not null)
        {
            yield return C("\uF158", "New stack…", "Docker, from a compose file or a form", null, () => Go("stack", null));
            yield return C("\uF158", "New Docker container…", "on its own", null, () => ContainerDialog.NewAsync(root, docker));
            yield return C("\uE756", $"Shell on {docker.Machine!.Name}", "the Docker machine itself", null, () => { docker.OpenTerminal(docker.Machine!.Name); return Task.CompletedTask; });
        }
        foreach (var m in docker.Machines.Where(m => m != docker.Machine))
            yield return C("\uF158", $"Switch to {m.Name}", "Docker machine", null, async () => { await DockerPage.SwitchToAsync(root, docker, m); await Go("docker", null); });
        yield return C("\uE72C", "Refresh", "reload everything", "F5", () => _state.RefreshAsync());
        yield return C("\uE7E8", "Disconnect", "sign out", null, () => { _state.Disconnect(); _window.ShowLogin(); return Task.CompletedTask; });
    }

    private Task Go(string key, object? arg)
    {
        _window.Navigate(key, arg);
        return Task.CompletedTask;
    }

    // ---------------------------------------------------------------- drawing

    private void Render(List<Entry> entries)
    {
        _list.Children.Clear();
        _rows.Clear();
        string? group = null;
        foreach (var e in entries)
        {
            if (e.Group != group)
            {
                group = e.Group;
                _list.Children.Add(new TextBlock
                {
                    Text = group, FontSize = 11, FontWeight = FontWeights.SemiBold, CharacterSpacing = 60,
                    Foreground = Res("PdcTextTertiaryBrush"), Margin = new Thickness(10, _list.Children.Count == 0 ? 4 : 12, 0, 4),
                });
            }
            var row = BuildRow(e);
            var at = _rows.Count;
            row.Tapped += (_, _) => { _index = at; _ = RunAsync(); };
            row.PointerEntered += (_, _) => Select(at, scroll: false);
            _list.Children.Add(row);
            _rows.Add((e, row));
        }
        if (_rows.Count == 0)
            _list.Children.Add(new TextBlock { Text = "Nothing matches. Try a guest's name or ID, a host, or a page.", Margin = new Thickness(10, 12, 10, 12), Foreground = Res("PdcTextSecondaryBrush") });
        Select(0);
    }

    private static Border BuildRow(Entry e)
    {
        var g = new Grid { ColumnSpacing = 12 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        UIElement icon = e.Glyph is "●" or "○"
            ? StatusDot(e.Glyph == "●")
            : new FontIcon { Glyph = e.Glyph, FontSize = 13, Foreground = Res("PdcTextSecondaryBrush") };
        g.Children.Add(icon);
        var title = new TextBlock { Text = e.Title, FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(title, 1);
        g.Children.Add(title);
        var hint = new TextBlock { Text = e.Hint, FontSize = 12, Foreground = Res("PdcTextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(hint, 2);
        g.Children.Add(hint);
        if (e.Key is not null)
        {
            var k = KeyChip(e.Key, false);
            Grid.SetColumn(k, 3);
            g.Children.Add(k);
        }
        return new Border { Child = g, Padding = new Thickness(10, 8, 10, 8), CornerRadius = new CornerRadius(8), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
    }

    private static Ellipse StatusDot(bool running)
    {
        var dot = new Ellipse { Width = 8, Height = 8, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        if (running) dot.Fill = Res("PdcRunningBrush");
        else { dot.Stroke = Res("PdcStoppedBrush"); dot.StrokeThickness = 1; }
        return dot;
    }

    private static Border KeyChip(string text, bool on) => new()
    {
        BorderBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 0x4A, 0x4A, 0x4A)), BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 1, 6, 1), VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { Text = text, FontFamily = Mono, FontSize = 11, Foreground = Res(on ? "PdcAccentTextBrush" : "PdcTextSecondaryBrush") },
    };

    private void Select(int index, bool scroll = true)
    {
        if (_rows.Count == 0) { ShowPreview(null); return; }
        _index = Math.Clamp(index, 0, _rows.Count - 1);
        for (var i = 0; i < _rows.Count; i++)
            _rows[i].Row.Background = i == _index ? Res("PdcAccentSubtleBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        if (scroll) _rows[_index].Row.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0.5 });
        ShowPreview(_rows[_index].Entry.Guest);
    }

    private void ShowPreview(Guest? g)
    {
        _preview.Visibility = g is null ? Visibility.Collapsed : Visibility.Visible;
        if (g is null) return;
        var p = new StackPanel { Spacing = 10 };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(new TextBlock { Text = Name(g), FontSize = 16, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 140 });
        var row = new GuestRow(g, _state.RunningTaskFor(g.VmId)?.Title);
        head.Children.Add(new TextBlock { Text = row.StatusText, FontSize = 12, Foreground = row.StatusBrush, VerticalAlignment = VerticalAlignment.Center });
        p.Children.Add(head);
        p.Children.Add(new TextBlock
        {
            Text = $"{(g.Type == GuestType.Lxc ? "CT" : "VM")} {g.VmId} on {g.Node}\n{g.MaxCpu} vCPU · {Fmt.Bytes(g.MaxMem)}" + (g.IsRunning ? $"\nup {Fmt.Uptime(g.Uptime)}" : "") + (g.Tags.Length > 0 ? $"\n{g.Tags.Replace(";", ", ")}" : ""),
            FontFamily = Mono, FontSize = 12, LineHeight = 20, Foreground = Res("PdcTextSecondaryBrush"), TextWrapping = TextWrapping.Wrap,
        });
        if (g.IsRunning)
        {
            p.Children.Add(Gauge("CPU", g.Cpu * 100));
            p.Children.Add(Gauge("Memory", Fmt.Percent(g.Mem, g.MaxMem)));
        }
        _preview.Child = p;
    }

    private static StackPanel Gauge(string label, double pct)
    {
        var s = new StackPanel { Spacing = 4 };
        s.Children.Add(new TextBlock { Text = $"{label} {pct:0}%", FontSize = 12, Foreground = Res("PdcTextSecondaryBrush") });
        s.Children.Add(new ProgressBar { Maximum = 100, Value = Math.Clamp(pct, 0, 100) });
        return s;
    }

    private void Box_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Down: Select(_index + 1); e.Handled = true; break;
            case VirtualKey.Up: Select(_index - 1); e.Handled = true; break;
            case VirtualKey.PageDown: Select(_index + 8); e.Handled = true; break;
            case VirtualKey.PageUp: Select(_index - 8); e.Handled = true; break;
            case VirtualKey.Enter: _ = RunAsync(); e.Handled = true; break;
            case VirtualKey.Escape: _window.ClosePalette(); e.Handled = true; break;
        }
    }

    private async Task RunAsync()
    {
        if (_index < 0 || _index >= _rows.Count) return;
        var entry = _rows[_index].Entry;
        _window.ClosePalette();
        try { await entry.Run(); }
        catch (Exception ex) { _state.Error(entry.Title, ex.Message); }
    }
}
