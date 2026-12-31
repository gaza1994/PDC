using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Docker;
using Pdc.Core.Models;
using static Pdc.App.Views.DockerUi;

namespace Pdc.App.Views;

/// <summary>One container: summary, live log, storage and settings.</summary>
public sealed partial class ContainerPage : Page
{
    private readonly AppState _state = AppState.Current;
    private DockerService Docker => _state.Docker;
    private string _name = "", _tab = "summary", _shown = "", _loaded = "";
    private DockerShell _shell = null!;
    private DockerDetails? _details;
    private string? _problem;
    private LogView? _log;
    private MiniChart? _cpu, _memory;
    private StackPanel? _latest;
    private int _ticks;
    private readonly HashSet<string> _revealed = [];

    public ContainerPage()
    {
        InitializeComponent();
        SizeChanged += (_, _) => _log?.Fit(ActualHeight);
    }

    private DockerContainer? Current => Docker.Containers.FirstOrDefault(c => c.Name == _name);

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        Docker.Changed += Update;
        Docker.Figures += Figures;
        Docker.Look();
        Show((string)e.Parameter);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        Docker.Changed -= Update;
        Docker.Figures -= Figures;
        Docker.LookAway();
        _log?.Stop();
    }

    /// <summary>Switches to another container without leaving the page, on the same tab unless told otherwise.</summary>
    public void Show(string name, string? tab = null)
    {
        if (tab is not null) _tab = tab;
        if (name != _name)
        {
            _name = name;
            _details = null;
            _loaded = "";
            _revealed.Clear();
            _shell = new DockerShell(Body, name, t => { _tab = t; Update(); }, ("summary", "Summary"), ("logs", "Logs"), ("storage", "Storage"), ("settings", "Settings"));
        }
        _shown = "";
        Update();
    }

    private void Update()
    {
        var c = Current;
        _shell.Select(_tab);
        if (DockerShell.Missing(Docker, c is not null, $"There's no container called {_name}") is { } missing)
        {
            StopLog();
            _shown = "";
            _shell.Tell(null);
            _shell.Say("");
            _shell.Actions("", () => new StackPanel());
            _shell.Host.Content = missing;
            return;
        }
        var sig = DockerService.Signature(c!);
        if (sig != _loaded) { _loaded = sig; _ = LoadAsync(c!); }
        Header(c!);
        var want = $"{_tab}|{sig}|{(_details is null ? _problem ?? "…" : _details.Id + _details.Started + _details.Health)}|{string.Join(",", _revealed)}";
        if (want == _shown) return;
        _shown = want;
        if (_tab != "logs") StopLog();
        if (_tab == "logs") { Logs(c!); return; }
        _cpu = _memory = null;
        _latest = null;
        if (_details is null) { _shell.Host.Content = _problem is null ? Ui.Ring() : Ui.Label(_problem); return; }
        _shell.Host.Content = _tab switch { "storage" => Storage(c!, _details), "settings" => Settings(c!, _details), _ => Summary(c!, _details) };
        Figures();
    }

    private async Task LoadAsync(DockerContainer c)
    {
        try
        {
            var d = await Docker.Session!.Client.DetailsAsync(c.Id);
            if (Current?.Id != c.Id) return;
            (_details, _problem) = (d, null);
        }
        catch (Exception ex) { _problem = ex.Message; _loaded = ""; if (_name != c.Name) return; }
        Update();
    }

    // ---------------------------------------------------------------- top

    private void Header(DockerContainer c)
    {
        var busy = Docker.Busy.GetValueOrDefault(c.Id);
        _shell.Say($"{(busy is null ? c.Status : char.ToUpperInvariant(busy[0]) + busy[1..])} · {c.Image}");
        _shell.Actions($"{c.Id}|{c.State}|{busy}|{c.Stack}|{string.Join(",", c.Ports)}", () =>
        {
            var web = c.IsRunning ? c.Ports.FirstOrDefault(p => p.IsTcp) : null;
            var row = Buttons(
                web is null ? null : Ui.Button($"Open :{web.Public}", () => { OpenLink(Docker.Link(web)); return Task.CompletedTask; }, primary: true, tip: Docker.Link(web)),
                c.IsRunning ? Ui.Button("Shell", () => { Docker.OpenTerminal(c.Name, "pdc-shell", c.Id[..12]); return Task.CompletedTask; }, tip: "A shell inside the container, in your terminal") : null,
                c.IsRunning ? Ui.Button("Restart", () => Docker.ActAsync(c, "restart")) : null,
                c.IsRunning ? Ui.Button("Stop", () => Docker.ActAsync(c, "stop")) : Ui.Button("Start", () => Docker.ActAsync(c, "start"), primary: true),
                c.Stack.Length > 0 ? null : Ui.Button("Change…", () => ChangeAsync(c), tip: "Its image, ports, storage, settings, network and restarts"),
                c.Stack.Length > 0
                    ? DockerShell.More(("Change it in its stack", () => { ToStack(c); return Task.CompletedTask; }), null, ("Delete…", () => DeleteAsync(XamlRoot, Docker, c)))
                    : DockerShell.More(("Update to the newest image…", () => UpdateAsync(c)), ("Turn into a stack…", () => MakeStackAsync(c)), null, ("Delete…", () => DeleteAsync(XamlRoot, Docker, c))));
            foreach (var b in row.Children.OfType<Button>()) b.IsEnabled = busy is null;
            return row;
        });
        var newer = Docker.HasNewer(c);
        _shell.Tell($"{c.Id}|{c.Failed}|{c.State}|{busy}|{newer}|{_tab == "logs"}|{(_details is { } x ? Why(x) : "")}", () => busy is not null || !(c.Failed || newer) ? null
            : !c.Failed ? Notice("PdcBorderBrush", "A newer version of its image is available", c.Stack.Length > 0 ? $"Updating restarts whatever changed in the stack \"{c.Stack}\". Volumes and folders are kept." : null,
                c.Stack.Length > 0 ? Ui.Button("Open its stack", () => { App.MainWindow?.Navigate("stack", c.Stack); return Task.CompletedTask; }) : Ui.Button("Update…", () => UpdateAsync(c)))
            : Notice("PdcDangerBrush",
            c.State == "restarting" ? $"{c.Name} keeps stopping and restarting" : $"{c.Name} stopped with an error",
            _details is { } d ? Why(d) : null,
            _tab == "logs" ? new StackPanel() : Ui.Button("See its log", () => { _tab = "logs"; Update(); return Task.CompletedTask; })));
    }

    private static string Why(DockerDetails d) =>
        d.OutOfMemory ? $"It ran out of memory (exit code {d.ExitCode})."
        : d.Error.Length > 0 ? d.Error
        : $"Exit code {d.ExitCode}" + d.ExitCode switch { 126 => ": its command couldn't be run", 127 => ": its command wasn't found", 139 => ": it crashed", _ => "" }
          + (d.Finished is { } f ? $", {f.LocalDateTime:ddd d MMM HH:mm}." : ".");

    private static void ToStack(DockerContainer c)
    {
        AppState.Current.Docker.OpenAt = c.Service;
        App.MainWindow?.Navigate("stack", c.Stack, "compose");
    }

    private async Task ChangeAsync(DockerContainer c)
    {
        if (await ContainerDialog.ChangeAsync(XamlRoot, Docker, c) is { } name && name != c.Name) App.MainWindow?.Navigate("container", name);
    }

    private async Task UpdateAsync(DockerContainer c)
    {
        if (_details is not { } d) return;
        if (!await Dialogs.ConfirmAsync(XamlRoot, $"Update {c.Name}?", $"This fetches the newest {d.Image}. If there is one, {c.Name} restarts on it with the same settings, volumes and folders. Anything else it saved inside itself is lost.", "Update")) return;
        var said = "";
        await WithOutputAsync(XamlRoot, $"Updating {c.Name}", async say => said = await Docker.UpdateImageAsync(d.Image, c, say));
        _state.Info(c.Name, said);
    }

    private async Task MakeStackAsync(DockerContainer c)
    {
        if (_details is not { } d) return;
        if (Docker.Drafts.TryGetValue("", out var old) && old.Changed && old.Replaces != c.Name
            && !await Dialogs.ConfirmAsync(XamlRoot, "Replace the new stack you were making?", "You have a new stack that isn't deployed yet. Making one from this container throws it away.", "Replace it", destructive: true)) return;
        var draft = StackDraft.New(System.Text.RegularExpressions.Regex.Replace(c.Name.ToLowerInvariant(), "[^a-z0-9_-]", "-").TrimStart('-', '_'));
        draft.Add(d.Draft, d.NotCarried);
        draft.Replaces = c.Name;
        Docker.Drafts[""] = draft;
        App.MainWindow?.Navigate("stack");
    }

    // ---------------------------------------------------------------- summary

    private UIElement Summary(DockerContainer c, DockerDetails d)
    {
        UIElement use;
        if (c.IsRunning)
        {
            (_cpu, _memory) = (new MiniChart { Title = "CPU" }, new MiniChart { Title = "Memory" });
            use = Columns(1, 1, _cpu, _memory);
        }
        else use = Ui.Label("It isn't running.");
        _latest = new StackPanel { Spacing = 3 };
        _latest.Children.Add(Ui.Ring());
        _ = LatestAsync(c);
        var all = Go("Whole log", () => { _tab = "logs"; Update(); }, 12);

        var nets = new StackPanel();
        foreach (var n in d.Networks) nets.Children.Add(Wrapped(n.Address.Length > 0 ? $"{n.Name} ({n.Address})" : n.Name));
        if (d.Networks.Count == 0) nets.Children.Add(Text("–"));
        var facts = Facts(
            ("Ports", Ports(Docker, c, 12)),
            ("Stack", c.Stack.Length > 0 ? Go(c.Stack, () => App.MainWindow?.Navigate("stack", c.Stack)) : Text("On its own")),
            ("Service", Text(c.Service.Length > 0 ? c.Service : "–")),
            ("Container name", Wrapped(c.Name, mono: true)),
            ("Restarts", Text(d.Restart switch { "always" => "Always", "unless-stopped" => "Unless you stop it", "on-failure" => "After an error", _ => "Never" })),
            ("Health", d.Health switch { "healthy" => State("Healthy", "PdcRunningBrush"), "unhealthy" => State("Unhealthy", "PdcDangerBrush"), "starting" => State("Checking…", "PdcBusyBrush"), _ => Text("No check") }),
            ("Networks", nets),
            ("Image", Wrapped(d.Image, mono: true)),
            ("Created", Text(d.Created.LocalDateTime.ToString("d MMM yyyy, HH:mm"))),
            ("ID", Wrapped(d.Id[..Math.Min(12, d.Id.Length)], mono: true)));
        return Columns(1.7, 1, Stacked(14, Card("Use, while you've been looking", use), Card("Latest from its log", _latest, all)), Card("Details", facts));
    }

    private async Task LatestAsync(DockerContainer c)
    {
        if (Docker.Session is not { } s || _latest is not { } box) return;
        string text;
        try { text = await s.Client.LogsAsync(c.Id, 8); }
        catch (Exception ex) { text = ex.Message; }
        if (box != _latest) return;
        box.Children.Clear();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(8)) box.Children.Add(Text(line, "PdcTextSecondaryBrush", 12, mono: true));
        if (box.Children.Count == 0) box.Children.Add(Ui.Label("It hasn't written anything yet."));
    }

    private void Figures()
    {
        if (Current is not { } c) return;
        Header(c);
        if (_latest is not null && ++_ticks % 3 == 0 && c.IsRunning) _ = LatestAsync(c);
        if (_cpu is null || _memory is null) return;
        var h = Docker.History(c.Id);
        var times = h.Select(x => x.At).ToList();
        _cpu.Hover(times, ("CPU", v => $"{v:0.0}%"));
        _memory.Hover(times, ("Memory", v => Fmt.Bytes((long)v)));
        _cpu.Set(h.Count > 0 ? $"{h[^1].Cpu:0.0}%" : "–", null, [(h.Select(x => x.Cpu).ToList(), "PdcAccentBrush")]);
        _memory.Set(h.Count > 0 ? Fmt.Bytes((long)h[^1].Memory) : "–", null, [(h.Select(x => x.Memory).ToList(), "PdcBusyBrush")]);
    }

    // ---------------------------------------------------------------- logs

    private void Logs(DockerContainer c)
    {
        if (_log is null || !Equals(_log.View.Tag, c.Name))
        {
            StopLog();
            var name = c.Name;
            var docker = Docker;
            DockerContainer? Now() => docker.Containers.FirstOrDefault(x => x.Name == name);
            _log = new LogView(docker, since => DockerStacks.FollowContainer(Now()?.Id ?? name, 400, since), () => Now()?.IsRunning == true, stack: false,
                () => docker.OpenTerminal($"{name} logs", "pdc-logs", name));
            _log.View.Tag = name;
            _log.Fit(ActualHeight);
            _log.Start();
        }
        if (!ReferenceEquals(_shell.Host.Content, _log.View)) _shell.Host.Content = _log.View;
    }

    private void StopLog() { _log?.Stop(); _log = null; }

    // ---------------------------------------------------------------- storage

    private UIElement Storage(DockerContainer c, DockerDetails d)
    {
        if (d.Mounts.Count == 0)
            return Card("Storage", Ui.Label("It keeps nothing outside itself, so anything it saved is lost when it's deleted, updated or changed."));
        var rows = new StackPanel();
        double[] widths = [1.4, 0.7, 2.4, 0.7, 0.8];
        var head = Row(widths, false);
        foreach (var (t, i) in new[] { "IN THE CONTAINER", "KIND", "ON THE DOCKER MACHINE", "SIZE", "ACCESS" }.Select((t, i) => (t, i))) Put(head, i, new TextBlock { Text = t, Style = Ui.Style("PdcCaps") });
        rows.Children.Add(head);
        var sizes = new Dictionary<string, TextBlock>();
        foreach (var m in d.Mounts)
        {
            var g = Row(widths, m == d.Mounts[^1]);
            Put(g, 0, Wrapped(m.Target, mono: true));
            Put(g, 1, Text(m.Kind switch { "volume" => "Volume", "bind" => "Folder", _ => m.Kind }));
            var where = Stacked(1);
            if (m.IsVolume) where.Children.Add(Text(m.Name));
            where.Children.Add(Wrapped(m.Source, mono: true));
            where.VerticalAlignment = VerticalAlignment.Center;
            where.Margin = new Thickness(0, 6, 0, 6);
            Put(g, 2, where);
            var size = Text(m.IsVolume ? "…" : "–", "PdcTextSecondaryBrush");
            if (m.IsVolume) sizes[m.Name] = size;
            Put(g, 3, size);
            Put(g, 4, Text(m.ReadOnly ? "Read only" : "Read, write"));
            rows.Children.Add(g);
        }
        _ = FillSizesAsync(Docker, sizes);
        return Card("Storage", rows, Ui.Label("Kept when the container is deleted or changed", 12));
    }

    internal static async Task FillSizesAsync(DockerService docker, IReadOnlyDictionary<string, TextBlock> cells)
    {
        if (cells.Count == 0) return;
        try
        {
            var known = await docker.VolumeSizesAsync();
            foreach (var (name, t) in cells) t.Text = known.TryGetValue(name, out var b) ? Fmt.Bytes(b) : "–";
        }
        catch (Exception ex) { foreach (var t in cells.Values) { t.Text = "?"; ToolTipService.SetToolTip(t, ex.Message); } }
    }

    // ---------------------------------------------------------------- settings

    private UIElement Settings(DockerContainer c, DockerDetails d)
    {
        var rows = new StackPanel();
        foreach (var (name, value) in d.Settings)
        {
            var g = new Grid { ColumnSpacing = 12, MinHeight = 42, BorderBrush = Ui.Brush("PdcBorderBrush"), BorderThickness = new Thickness(0, 0, 0, name == d.Settings[^1].Name ? 0 : 1) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.6, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Put(g, 0, Wrapped(name, mono: true));
            // Addresses such as postgres://me:password@db hold passwords too.
            var secret = StackFiles.IsSecret(name) || System.Text.RegularExpressions.Regex.IsMatch(value, "://[^/@:]*:[^/@]+@");
            var hidden = secret && !_revealed.Contains(name);
            Put(g, 1, hidden ? Text("••••••••", "PdcTextSecondaryBrush") : Wrapped(value.Length > 0 ? value : "(empty)", mono: true));
            if (secret) Put(g, 2, Ui.Button(hidden ? "Show" : "Hide", () => { if (!_revealed.Add(name)) _revealed.Remove(name); Update(); return Task.CompletedTask; }));
            rows.Children.Add(g);
        }
        if (d.Settings.Count == 0) rows.Children.Add(Ui.Label("Nothing was set. It uses what its image comes with."));
        var change = c.Stack.Length > 0
            ? Notice("PdcBorderBrush", $"It belongs to the stack \"{c.Stack}\"", "Change its settings, ports, storage or image in the stack, so the file always matches what's running.", Ui.Button("Change it in the stack", () => { ToStack(c); return Task.CompletedTask; }))
            : Notice("PdcBorderBrush", "Want to change something?", "Change it here, or turn it into a stack to keep its settings in a file. Either way PDC swaps it for a new one. Volumes and folders are kept; anything else it saved inside itself is lost.", Ui.Button("Turn into a stack…", () => MakeStackAsync(c)), Ui.Button("Change…", () => ChangeAsync(c), primary: true));
        return Stacked(14, change, Card("Settings (environment variables)", rows, Ui.Label("Only the ones that aren't the image's own", 12)));
    }
}
