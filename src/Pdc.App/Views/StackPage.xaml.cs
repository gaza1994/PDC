using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Docker;
using Pdc.Core.Models;
using static Pdc.App.Views.DockerUi;

namespace Pdc.App.Views;

/// <summary>One stack: its containers, its files in the editor, and all its logs together. Also where a new one is made.</summary>
public sealed partial class StackPage : Page
{
    private readonly AppState _state = AppState.Current;
    private DockerService Docker => _state.Docker;
    private string? _name;
    private string _tab = "summary", _shown = "";
    private DockerShell _shell = null!;
    private StackEditor? _editor;
    private LogView? _log;
    private TextBox? _nameBox;
    private bool _opening;
    private readonly Dictionary<string, (TextBlock Cpu, TextBlock Memory)> _cells = [];
    private TextBlock? _total;
    private string _mountsFor = "";
    private IReadOnlyList<(string Who, DockerMount Mount)> _mounts = [];

    public StackPage()
    {
        InitializeComponent();
        SizeChanged += (_, _) => _log?.Fit(ActualHeight);
    }

    private bool IsNew => _name == "";
    private DockerStack? Current => Docker.AllStacks.FirstOrDefault(s => s.Name == _name);

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        Docker.Changed += Update;
        Docker.Figures += Figures;
        Docker.Look();
        Show(e.Parameter as string ?? "");
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        Docker.Changed -= Update;
        Docker.Figures -= Figures;
        Docker.LookAway();
        _log?.Stop();
        _editor?.Settle();
    }

    /// <summary>Switches to another stack without leaving the page. An empty name makes a new one.</summary>
    public void Show(string name, string? tab = null)
    {
        if (tab is not null) _tab = tab;
        if (name != _name || IsNew)
        {
            _editor?.Settle();
            _name = name;
            (_editor, _mounts, _mountsFor) = (null, [], "");
            StopLog();
            _shell = IsNew ? new DockerShell(Body, "New stack", _ => { })
                : new DockerShell(Body, name, t => { _tab = t; _shown = ""; Update(); }, ("summary", "Summary"), ("compose", "Compose"), ("logs", "Logs"));
        }
        // Sent here to change one container.
        if (Docker.OpenAt is { } at)
        {
            Docker.OpenAt = null;
            _pick = at;
            if (Docker.Drafts.TryGetValue(name, out var d) && d.Files.Compose.Services.Any(s => s.Name == at)) { d.Selected = at; _editor = null; }
        }
        _shown = "";
        Update();
    }

    private string? _pick;

    private void Update()
    {
        var s = Current;
        if (!IsNew) _shell.Select(_tab);
        if (DockerShell.Missing(Docker, IsNew || s is not null, $"There's no stack called {_name}") is { } missing)
        {
            StopLog();
            _shown = "";
            _editor?.Settle();
            _editor = null;
            _shell.Tell(null);
            _shell.Say("");
            _shell.Actions("", () => new StackPanel());
            _shell.Host.Content = missing;
            return;
        }
        if (IsNew) { MakeNew(); return; }
        Header(s!);
        if (_tab != "logs") StopLog();
        if (_tab == "compose") { Compose(s!); return; }
        if (_tab == "logs") { Logs(s!); return; }
        var want = string.Join(";", s!.Containers.Select(c => DockerService.Signature(c) + Docker.Busy.GetValueOrDefault(c.Id))) + s.File + _mounts.Count + _mountsFor + Docker.NewerSignature;
        if (want == _shown) return;
        _shown = want;
        _shell.Host.Content = Summary(s);
        Figures();
        var ids = string.Join(",", s.Containers.Select(c => c.Id));
        if (ids != _mountsFor && ids.Length > 0) _ = LoadMountsAsync(s, ids);
    }

    // ---------------------------------------------------------------- top

    private void Header(DockerStack s)
    {
        var busy = Docker.Busy.GetValueOrDefault("stack:" + s.Name);
        var changed = Docker.Drafts.TryGetValue(s.Name, out var d) && d.Changed;
        _shell.Label("compose", changed ? "Compose •" : "Compose");
        _shell.Say(busy is not null ? char.ToUpperInvariant(busy[0]) + busy[1..]
            : (s.Containers.Count == 0 ? "Not deployed" : $"{s.Running} of {s.Containers.Count} container{(s.Containers.Count == 1 ? "" : "s")} running") + (changed ? " · changes not deployed yet" : ""));
        // The buttons outlive a deploy, which gives the stack new containers.
        DockerStack Now() => Current ?? s;
        _shell.Actions($"{s.Running}|{s.Containers.Count}|{busy}|{s.File}", () =>
        {
            var row = Buttons(
                s.Running < s.Containers.Count || s.Containers.Count == 0 ? Ui.Button("Start", () => ActAsync(Now(), "start"), primary: s.Running == 0) : null,
                s.Running > 0 ? Ui.Button("Restart", () => ActAsync(Now(), "restart")) : null,
                s.Running > 0 ? Ui.Button("Stop", () => ActAsync(Now(), "stop")) : null,
                s.File.Length > 0 ? Ui.Button("Update", () => UpdateImagesAsync(Now()), tip: "Fetches newer versions of its images, then restarts only what changed") : null,
                s.File.Length > 0 ? DockerShell.More(("Export…", () => DockerMoves.ExportStackAsync(XamlRoot, Docker, Now())), null, ("Remove…", () => RemoveAsync(Now())))
                    : DockerShell.More(("Remove…", () => RemoveAsync(Now()))));
            foreach (var b in row.Children.OfType<Button>()) b.IsEnabled = busy is null;
            return row;
        });
    }

    private async Task ActAsync(DockerStack s, string action)
    {
        try { await Docker.WithStackAsync(s.Name, action, x => x.ActAsync(s, action)); }
        catch (Exception ex) { _state.Error(s.Name, ex.Message); }
    }

    private async Task UpdateImagesAsync(DockerStack s)
    {
        var before = s.Containers.Select(c => c.Id).ToHashSet();
        try
        {
            await WithOutputAsync(XamlRoot, $"Updating {s.Name}", line => Docker.WithStackAsync(s.Name, "update", x => x.ActAsync(s, "update", line)));
            var after = Docker.AllStacks.FirstOrDefault(x => x.Name == s.Name) is { } fresh ? fresh.Containers.Where(c => !before.Contains(c.Id)).Select(fresh.NameOf).ToList() : [];
            _state.Info(s.Name, after.Count == 0 ? "Everything was already up to date" : $"Updated {string.Join(", ", after)}");
        }
        catch (Exception ex) { _state.Error($"Updating {s.Name}", ex.Message); }
    }

    private async Task RemoveAsync(DockerStack s)
    {
        await LoadMountsAsync(s, string.Join(",", s.Containers.Select(c => c.Id)));
        var volumes = _mounts.Where(m => m.Mount.IsVolume).Select(m => m.Mount.Name).Distinct().ToList();
        var data = new CheckBox { Content = "Also delete its data" + (s.IsOurs ? " and its files" : "") };
        var what = (volumes.Count > 0 ? $"Volumes: {string.Join(", ", volumes)}. " : "") + (s.IsOurs ? $"Folder: {s.Folder}, with everything in it." : "Files outside PDC's own stacks folder are never deleted.");
        var note = Ui.Label("", 12);
        void Explain() => note.Text = data.IsChecked == true ? what + " Volumes marked external, and folders elsewhere, are kept."
            : "Its volumes and folders are kept" + (s.IsOurs ? $", and its compose file stays in {s.Folder} as {s.File}.removed." : ".");
        data.Click += (_, _) => Explain();
        Explain();
        var body = Stacked(12, new TextBlock { Text = "Stops and deletes its " + (s.Containers.Count == 1 ? "container." : $"{s.Containers.Count} containers."), TextWrapping = TextWrapping.Wrap }, data, note);
        var dlg = Dialogs.Create(XamlRoot, $"Remove the stack {s.Name}?", body, "Remove");
        dlg.DefaultButton = ContentDialogButton.Close;
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        var all = data.IsChecked == true;
        if (all && !await Dialogs.ConfirmAsync(XamlRoot, $"Delete {s.Name}'s data for good?", what + "\n\nThis can't be undone, except from a backup of the whole Docker machine.", "Delete it all", destructive: true)) return;
        try
        {
            await WithOutputAsync(XamlRoot, $"Removing {s.Name}", line => Docker.WithStackAsync(s.Name, "remove", x => x.RemoveAsync(s, all, line)));
            Docker.Drafts.Remove(s.Name);
            _state.Info("Docker", $"Removed {s.Name}");
            App.MainWindow?.Navigate("docker");
        }
        catch (Exception ex) { _state.Error($"Removing {s.Name}", ex.Message); }
    }

    // ---------------------------------------------------------------- summary

    private UIElement Summary(DockerStack s)
    {
        _cells.Clear();
        var rows = new StackPanel();
        double[] widths = [1.5, 1.1, 1.9, 0.8, 0.7, 0.9];
        var head = Row(widths, false);
        foreach (var (t, i) in new[] { "NAME", "STATE", "IMAGE", "PORT", "CPU", "MEMORY" }.Select((t, i) => (t, i))) Put(head, i, new TextBlock { Text = t, Style = Ui.Style("PdcCaps") });
        if (s.Containers.Count > 0) rows.Children.Add(head);
        foreach (var c in s.Containers)
        {
            var g = Row(widths, c == s.Containers[^1]);
            var name = Go(s.NameOf(c), () => App.MainWindow?.Navigate("container", c.Name));
            ToolTipService.SetToolTip(name, $"Container {c.Name}");
            Put(g, 0, name);
            var (said, brush) = StateOf(c, Docker.Busy.GetValueOrDefault(c.Id));
            Put(g, 1, State(said, brush));
            var image = Text(c.Image, size: 12, mono: true);
            ToolTipService.SetToolTip(image, c.Image);
            Put(g, 2, Marked(image, Docker.HasNewer(c), "A newer version is available. Update, above, fetches it."));
            Put(g, 3, Ports(Docker, c, 3));
            var cell = (Text("–", size: 12, mono: true), Text("–", size: 12, mono: true));
            Put(g, 4, cell.Item1);
            Put(g, 5, cell.Item2);
            if (c.IsRunning) _cells[c.Id] = cell;
            rows.Children.Add(g);
        }
        if (s.Containers.Count == 0) rows.Children.Add(Ui.Label("It has a file but no containers. Start makes them."));
        _total = Ui.Label("", 12);

        var kept = new StackPanel { Spacing = 10 };
        var sizes = new Dictionary<string, TextBlock>();
        foreach (var g in _mounts.GroupBy(m => (m.Mount.Name, m.Mount.IsVolume)))
        {
            var line = new Grid { ColumnSpacing = 10 };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.Children.Add(Stacked(1, Wrapped(g.Key.Name, mono: !g.Key.IsVolume), Ui.Label((g.Key.IsVolume ? "Volume" : "Folder") + ", used by " + string.Join(", ", g.Select(x => x.Who).Distinct()), 12)));
            var size = Text(g.Key.IsVolume ? "…" : "", "PdcTextSecondaryBrush", 12, mono: true);
            if (g.Key.IsVolume) sizes[g.Key.Name] = size;
            Put(line, 1, size);
            kept.Children.Add(line);
        }
        if (_mounts.Count == 0) kept.Children.Add(Ui.Label(s.Containers.Count > 0 && _mountsFor.Length == 0 ? "Reading…" : "Nothing outside its containers."));
        _ = ContainerPage.FillSizesAsync(Docker, sizes);

        var file = Facts(("File", s.File.Length > 0 ? Wrapped($"{s.Folder}/{s.File}", mono: true) : Ui.Label("PDC can't edit this one: it was made from more than one file, or from files it can't find.")));
        return Columns(2, 1, Card("Containers", rows, _total), Stacked(14, Card("What it keeps", kept), Card("Where it lives", file)));
    }

    private async Task LoadMountsAsync(DockerStack s, string ids)
    {
        if (ids == _mountsFor || Docker.Session is not { } session) return;
        var list = new List<(string, DockerMount)>();
        foreach (var c in s.Containers)
            try { foreach (var m in (await session.Client.DetailsAsync(c.Id)).Mounts.Where(m => m.Kind is "volume" or "bind")) list.Add((c.Service.Length > 0 ? c.Service : c.Name, m)); }
            catch (Exception ex) { Log.Write($"Docker: reading {c.Name} failed: {ex.Message}"); }
        if (_name != s.Name) return;
        (_mounts, _mountsFor) = (list, ids);
        Update();
    }

    private void Figures()
    {
        if (Current is not { } s) return;
        Header(s);
        var f = Docker.Session?.Latest;
        (double Cpu, long Memory) sum = (0, 0);
        foreach (var (id, cell) in _cells)
        {
            var known = f?.Containers.TryGetValue(id, out var x) == true ? x : ((double CpuPercent, long Memory)?)null;
            cell.Cpu.Text = known is { } k ? $"{k.CpuPercent:0.0}%" : "–";
            cell.Memory.Text = known is { } y ? Fmt.Bytes(y.Memory) : "–";
            if (known is { } z) sum = (sum.Cpu + z.CpuPercent, sum.Memory + z.Memory);
        }
        if (_total is not null) _total.Text = sum.Memory > 0 ? $"{sum.Cpu:0.0}% CPU and {Fmt.Bytes(sum.Memory)} together" : "";
    }

    // ---------------------------------------------------------------- compose

    private IReadOnlyDictionary<int, string> Taken(StackDraft d) =>
        Docker.Containers.Where(c => c.IsRunning && c.Name != d.Replaces && (IsNew || c.Stack != _name)).SelectMany(c => c.Ports.Where(p => p.IsTcp).Select(p => (p.Public, c.Name))).DistinctBy(x => x.Public).ToDictionary(x => x.Public, x => x.Name);

    private void Compose(DockerStack s)
    {
        if (_editor is not null)
        {
            _editor.Refresh();
            if (!ReferenceEquals(_shell.Host.Content, _editor.View)) _shell.Host.Content = _editor.View;
            return;
        }
        if (s.File.Length == 0) { _shell.Host.Content = Card("Compose", Ui.Label("PDC can't edit this one: it was made from more than one file, or from files it can't find. Its containers can still be started, stopped and removed.")); return; }
        // Something you were in the middle of comes back as it was.
        if (Docker.Drafts.TryGetValue(s.Name, out var d) && (d.Changed || d.Failure is not null)) { Open(d); return; }
        if (!_opening) _ = OpenAsync(s);
    }

    private async Task OpenAsync(DockerStack s)
    {
        _opening = true;
        _shell.Host.Content = Ui.Ring();
        try
        {
            var src = await Docker.Stacks!.ReadAsync(s);
            if (_name != s.Name) return;
            var d = Docker.Drafts[s.Name] = Load(s.Name, src);
            if (_pick is { } p && d.Files.Compose.Services.Any(x => x.Name == p)) d.Selected = p;
            _pick = null;
            if (_tab == "compose") Open(d);
        }
        catch (Exception ex) { if (_name == s.Name) _shell.Host.Content = Notice("PdcDangerBrush", "Couldn't open its file", ex.Message, Ui.Button("Try again", () => OpenAsync(s))); }
        finally { _opening = false; }
    }

    private static StackDraft Load(string name, StackSource src)
    {
        var text = Ui.Lines(src.Compose);
        ComposeFile file;
        string? broken = null;
        try { file = ComposeFile.Parse(text); }
        catch (ComposeException) { (file, broken) = (ComposeFile.Parse(""), text); }
        var env = new EnvFile(src.Env);
        return new StackDraft { Name = name, Files = new(file, env), Broken = broken, Hash = src.Hash, SavedCompose = broken ?? file.Text, SavedEnv = env.Text };
    }

    private void Open(StackDraft d)
    {
        _editor = new StackEditor(d, () => Taken(d), () => DeployAsync(d));
        _editor.Edited += () => { if (Current is { } s) Header(s); };
        _shell.Host.Content = _editor.View;
    }

    private void MakeNew()
    {
        if (_editor is not null) { _editor.Refresh(); return; }
        if (!Docker.Drafts.TryGetValue("", out var d)) d = Docker.Drafts[""] = StackDraft.New();
        _shell.Say(d.Replaces is null ? "One or more containers that belong together, kept in one file" : $"Takes over from the container {d.Replaces}, with its volumes and folders");
        _shell.Actions("new", () => Buttons(Ui.Button("Start again", async () =>
        {
            if (d.Changed && !await Dialogs.ConfirmAsync(XamlRoot, "Throw this away?", "What you've filled in so far is lost.", "Throw it away", destructive: true)) return;
            Docker.Drafts.Remove("");
            Show("");
        })));
        _editor = new StackEditor(d, () => Taken(d), () => DeployAsync(d));
        _nameBox = new TextBox { Text = d.Name, PlaceholderText = "e.g. media", PlaceholderForeground = Ui.Brush("PdcTextTertiaryBrush"), Width = 280, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(6), IsSpellCheckEnabled = false };
        _nameBox.TextChanged += (_, _) => d.Name = _nameBox.Text.Trim();
        _editor.Edited += () => { if (_nameBox.Text.Trim() != d.Name) _nameBox.Text = d.Name; };
        _shell.Host.Content = Stacked(14, Stacked(5, Ui.Label("What to call the stack", 12), _nameBox), _editor.View);
    }

    /// <param name="setEnvAside">You've said what to do about the .env an earlier stack left behind.</param>
    private async Task DeployAsync(StackDraft d, bool setEnvAside = false)
    {
        _editor?.Settle();
        if (d.Broken is not null) return;
        var fresh = d.Hash is null;
        if (fresh && !DockerStacks.IsName(d.Name)) { _nameBox?.Focus(FocusState.Programmatic); throw new InvalidOperationException("Give the stack a name, with small letters, numbers, - and _."); }
        if (fresh && Docker.AllStacks.Any(x => x.Name == d.Name)) throw new InvalidOperationException($"There's already a stack called {d.Name}.");
        if (d.Replaces is { } old && !setEnvAside && !await Dialogs.ConfirmAsync(XamlRoot, $"Swap {old} for this stack?", $"PDC stops {old}, starts the stack in its place, then deletes the old container. If the stack doesn't start, {old} is put back. Volumes and folders are kept, but anything else it saved inside itself is lost.", "Swap it")) return;

        var s = fresh ? new DockerStack(d.Name, $"{DockerStacks.Root}/{d.Name}", "compose.yaml", []) : Current ?? throw new InvalidOperationException("The stack isn't there any more.");
        var (compose, env) = (d.Files.Compose.Text, d.Files.Env.Text);
        var saved = false;
        d.Failure = null;
        try
        {
            await WithOutputAsync(XamlRoot, $"Deploying {s.Name}", line => Docker.WithStackAsync(s.Name, "deploy", x => x.DeployAsync(s, compose, env, d.Hash, l => { if (l == "Saved.") saved = true; line(l); }, d.Replaces, setEnvAside: setEnvAside)));
            saved = true;
            d.Replaces = null;
            d.Missed = [];
            _state.Info("Docker", $"{s.Name} is deployed");
        }
        catch (StackChangedException)
        {
            var dlg = Dialogs.Create(XamlRoot, "The files changed on the Docker machine", new TextBlock { Text = "Something else changed the compose file or .env since you opened them here. Open that version and lose your changes, or save yours over it?", TextWrapping = TextWrapping.Wrap }, "Open that version");
            dlg.SecondaryButtonText = "Save mine over it";
            dlg.DefaultButton = ContentDialogButton.Close;
            var pick = await dlg.ShowAsync();
            if (pick == ContentDialogResult.None) return;
            var src = await Docker.Stacks!.ReadAsync(s);
            if (pick == ContentDialogResult.Secondary) { d.Hash = src.Hash; await DeployAsync(d); return; }
            Docker.Drafts[s.Name] = Load(s.Name, src);
            _editor = null;
            Update();
            return;
        }
        catch (EnvKeptException)
        {
            var dlg = Dialogs.Create(XamlRoot, "An earlier stack left its .env here", new TextBlock { Text = $"A stack called {s.Name} was removed and its data kept. Its .env was kept too, because it usually has the passwords that data needs, and yours is different. Use the old values where both have one, or only yours? The old file stays on the machine as .env.old.", TextWrapping = TextWrapping.Wrap }, "Use the old values");
            dlg.SecondaryButtonText = "Use mine";
            var pick = await dlg.ShowAsync();
            if (pick == ContentDialogResult.None) return;
            if (pick == ContentDialogResult.Primary)
            {
                d.Files = d.Files with { Env = d.Files.Env.Merge(new EnvFile(await Docker.Stacks!.KeptEnvAsync(s.Name))) };
                _editor = null; // drawn again, with those values in it
            }
            await DeployAsync(d, setEnvAside: true);
            return;
        }
        catch (Exception ex) { d.Failure = ex.Message; }

        // Saved even if it then didn't start: from here on it's a stack with a file like any other.
        if (saved) (d.Hash, d.SavedCompose, d.SavedEnv) = (DockerStacks.Hash(compose, env), compose, env);
        if (fresh && saved)
        {
            Docker.Drafts.Remove("");
            Docker.Drafts[d.Name] = d;
            if (IsNew) App.MainWindow?.Navigate("stack", d.Name, d.Failure is null ? "summary" : "compose");
            return;
        }
        _editor?.Refresh();
        Update();
    }

    // ---------------------------------------------------------------- logs

    private void Logs(DockerStack s)
    {
        if (_log is null)
        {
            var (name, docker) = (s.Name, Docker);
            _log = new LogView(docker, since => DockerStacks.FollowStack(name, 150, since), () => docker.Containers.Any(c => c.Stack == name && c.IsRunning), stack: true, null);
            _log.Fit(ActualHeight);
            _log.Start();
        }
        if (!ReferenceEquals(_shell.Host.Content, _log.View)) _shell.Host.Content = _log.View;
    }

    private void StopLog() { _log?.Stop(); _log = null; }
}
