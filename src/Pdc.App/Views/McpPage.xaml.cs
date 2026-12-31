using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Mcp;
using Windows.ApplicationModel.DataTransfer;

namespace Pdc.App.Views;

public sealed partial class McpPage : Page
{
    private static McpHost Host => AppState.Current.Mcp.Host;

    private readonly PageBanner _banner = new() { Title = "MCP", Glyph = "\uE99A", Art = "mcp" };
    private readonly ToggleSwitch _switch = new() { OnContent = "On", OffContent = "Off", MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _filters = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly StackPanel _strangers = new() { Spacing = 12, Visibility = Visibility.Collapsed };
    private readonly StackPanel _waiting = new() { Spacing = 12 };
    private readonly StackPanel _feed = new() { Spacing = 6 };
    private readonly StackPanel _apps = new() { Spacing = 8 };
    private readonly Dictionary<int, RequestCard> _cards = [];
    private readonly HashSet<int> _open = [];
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(20) };
    private string _show = "All", _feedSignature = "", _appSignature = "", _strangerSignature = "";
    private int _most = 40;
    private bool _setting;

    public McpPage()
    {
        InitializeComponent();
        Build();
        Loaded += (_, _) => { Host.Changed += Refresh; _timer.Start(); Refresh(); };
        Unloaded += (_, _) => { Host.Changed -= Refresh; _timer.Stop(); };
        _timer.Tick += (_, _) => Refresh();
    }

    private void Refresh() => DockerUi.Safely(Update);

    private void Build()
    {
        AutoName(_switch, "Let AI apps use PDC");
        _switch.Toggled += async (_, _) => { if (!_setting) await FlipAsync(); };
        var acts = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        acts.Children.Add(Ui.Button("Ask PDC", () => { App.MainWindow!.Navigate("ask"); return Task.CompletedTask; }, tip: "Chat with Claude here, with your own API key"));
        acts.Children.Add(_switch);
        _banner.Actions = acts;
        Body.Children.Add(_banner);

        var cols = new Grid { ColumnSpacing = 16, RowSpacing = 16 };
        cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(310) });
        cols.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        cols.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var left = new StackPanel { Spacing = 16 };
        foreach (var f in new[] { "All", "Waiting", "Changes", "Looked at" })
        {
            var chip = new Button { Content = f, Style = Ui.Style("PdcChip"), Tag = f };
            chip.Click += (_, _) => { _show = f; _most = 40; _feedSignature = ""; Refresh(); };
            _filters.Children.Add(chip);
        }
        left.Children.Add(_filters);
        left.Children.Add(_strangers);
        left.Children.Add(_waiting);
        left.Children.Add(_feed);
        cols.Children.Add(left);

        var right = new StackPanel { Spacing = 16 };
        right.Children.Add(Card("Connected apps", _apps));
        right.Children.Add(Card("What AI may do", Permissions()));
        right.Children.Add(Card("Good to know", Facts()));
        cols.Children.Add(right);
        Grid.SetColumn(right, 1);
        // Side by side when there's room, underneath when there isn't.
        cols.SizeChanged += (_, e) =>
        {
            var narrow = e.NewSize.Width < 820;
            Grid.SetColumn(right, narrow ? 0 : 1);
            Grid.SetRow(right, narrow ? 1 : 0);
            Grid.SetColumnSpan(left, narrow ? 2 : 1);
            Grid.SetColumnSpan(right, narrow ? 2 : 1);
        };
        Body.Children.Add(cols);
    }

    private static void AutoName(FrameworkElement e, string name) => Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(e, name);

    private static Border Card(string title, FrameworkElement body)
    {
        var p = new StackPanel { Spacing = 10 };
        p.Children.Add(Ui.Strong(title));
        p.Children.Add(body);
        return new Border { Style = Ui.Style("PdcCard"), Padding = new Thickness(16, 14, 16, 14), Child = p };
    }

    private static FrameworkElement Facts()
    {
        var p = new StackPanel { Spacing = 8 };
        foreach (var f in new[]
        {
            "What an AI looks at goes to the company that runs it: guest names, addresses, and logs if you allow them.",
            "PDC takes out the passwords and keys it recognises first.",
            "There are no tools for passwords, users, the firewall, host shells, deleting backups or PDC's own settings.",
            "It only works while PDC is open and signed in. Everything here is kept for 90 days.",
        }) p.Children.Add(Ui.Label(f, 12));
        return p;
    }

    private FrameworkElement Permissions()
    {
        var p = new StackPanel { Spacing = 8 };
        foreach (var (g, name) in new[] { (ToolGroup.Look, "Look at things"), (ToolGroup.Logs, "Read logs"), (ToolGroup.Create, "Create and start"), (ToolGroup.Change, "Change, stop, restart"), (ToolGroup.Delete, "Delete or roll back"), (ToolGroup.Run, "Run commands") })
        {
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
            row.Children.Add(new TextBlock { Text = name, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
            var choices = McpPermissions.Choices(g);
            var box = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = choices.Select(c => c switch { Allow.Yes => "Allowed", Allow.Ask => "Ask me", _ => "Off" }).ToList() };
            box.SelectedIndex = Math.Max(0, choices.ToList().IndexOf(Host.Settings.May.For(g)));
            AutoName(box, name);
            box.SelectionChanged += (_, _) => { if (box.SelectedIndex >= 0) Host.SetPermission(g, choices[box.SelectedIndex]); };
            Grid.SetColumn(box, 1);
            row.Children.Add(box);
            p.Children.Add(row);
        }
        p.Children.Add(Ui.Label("Deleting and running commands always ask. A job follows its strictest step.", 12));
        return p;
    }

    private async Task FlipAsync()
    {
        var on = _switch.IsOn;
        if (on && !Host.Settings.Told)
        {
            var ok = await Dialogs.ConfirmAsync(XamlRoot, "Let AI apps use PDC?",
                "An AI app you connect can look at your guests, storage and Docker, and ask for changes. Nothing is changed until you approve it here.\n\n" +
                "What it looks at is sent to the company that runs that AI, such as guest names, addresses and settings. PDC takes out the passwords and keys it recognises, but it can't know them all.\n\n" +
                "Each new app has to be let in by you first, and you can turn this off at any time.", "Turn on");
            if (!ok) { Refresh(); return; }
            Host.Settings.Told = true;
        }
        if (on)
        {
            try { await Task.Run(McpService.PlaceBridge); }
            catch (Exception ex) { AppState.Current.Error("MCP", ex.Message); Refresh(); return; }
        }
        Host.TurnOn(on);
        Refresh();
    }

    // ---------------------------------------------------------------- keeping up

    private void Update()
    {
        var on = Host.Settings.On;
        if (_switch.IsOn != on) { _setting = true; _switch.IsOn = on; _setting = false; }
        _banner.Subtitle = on ? "AI apps you've let in can look around, and ask. Nothing changes until you approve it here." : "Let an AI app look around and ask for things. You approve every change here.";
        foreach (Button b in _filters.Children) Ui.Highlight(b, (string)b.Tag == _show);
        Strangers();
        Waiting();
        Feed();
        Apps();
    }

    private void Strangers()
    {
        var sig = string.Join("|", Host.Strangers.Select(s => s.Key));
        if (sig == _strangerSignature) return;
        _strangerSignature = sig;
        _strangers.Children.Clear();
        _strangers.Visibility = Host.Strangers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var a in Host.Strangers.ToList())
        {
            var p = new StackPanel { Spacing = 10 };
            p.Children.Add(Ui.Strong($"“{a.Name}” wants to use PDC", 15));
            p.Children.Add(Ui.Label(a.Program.Length > 0 ? $"It was started by {a.Program}. Let it in only if you've just connected it." : "PDC can't tell which program started it. Let it in only if you've just connected it."));
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(Ui.Button("Let it in", () => { Host.Answer(a, true); return Task.CompletedTask; }, primary: true));
            row.Children.Add(Ui.Button("Don't", () => { Host.Answer(a, false); return Task.CompletedTask; }, tip: "PDC won't ask about it again until you turn MCP off and on, or restart PDC."));
            p.Children.Add(row);
            _strangers.Children.Add(new Border { Style = Ui.Style("PdcCard"), BorderBrush = Ui.Brush("PdcAccentBrush"), Padding = new Thickness(16, 14, 16, 14), Child = p });
        }
    }

    /// <summary>Cards stay where they are while others come and go, so a click never lands on a different one.</summary>
    private void Waiting()
    {
        // Ones that were just approved stay until they're finished.
        var now = _show is "All" or "Waiting" ? Host.Entries.Where(e => e.State is EntryState.Waiting or EntryState.Running).OrderBy(e => e.Id).ToList() : [];
        foreach (var id in _cards.Keys.Where(id => now.All(e => e.Id != id)).ToList()) { _waiting.Children.Remove(_cards[id].View); _cards.Remove(id); RequestCard.Moved = Environment.TickCount64; }
        foreach (var e in now)
        {
            if (_cards.TryGetValue(e.Id, out var c)) c.Update();
            else { c = _cards[e.Id] = new RequestCard(e); _waiting.Children.Add(c.View); }
        }
        _waiting.Visibility = now.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Feed()
    {
        var past = Host.Entries.Where(e => e.IsOver && _show switch { "All" => true, "Changes" => e.State != EntryState.Looked, "Looked at" => e.State == EntryState.Looked, _ => false }).Take(_most + 1).ToList();
        var sig = $"{_show}|{_most}|{Host.Settings.On}|{_cards.Count}|{string.Join(",", past.Select(e => $"{e.Id}:{e.State}"))}|{string.Join(",", _open)}";
        if (sig == _feedSignature) return;
        _feedSignature = sig;
        _feed.Children.Clear();
        if (past.Count == 0)
        {
            if (_cards.Count > 0 || Host.Strangers.Count > 0) return;
            _feed.Children.Add(Ui.Label(_show == "Waiting" ? "Nothing is waiting for you."
                : Host.Settings.On ? "Nothing yet. Connect an app on the right, then ask it something like \"what's running on my server?\""
                : "MCP is off, so no AI app can see or do anything. Turn it on above, then connect an app."));
            return;
        }
        DateTime? day = null;
        for (var i = 0; i < past.Count && i < _most;)
        {
            var e = past[i];
            var at = e.At.LocalDateTime;
            if (day != at.Date)
            {
                day = at.Date;
                _feed.Children.Add(Ui.Caps(at.Date == DateTime.Today ? "Earlier today" : at.Date == DateTime.Today.AddDays(-1) ? "Yesterday" : at.ToString("d MMMM")));
            }
            // Several looks in a row are one line.
            var n = 1;
            if (e.State == EntryState.Looked)
                while (i + n < past.Count && past[i + n] is var o && o.State == EntryState.Looked && o.App == e.App && e.At - o.At < TimeSpan.FromMinutes(10) && o.At.LocalDateTime.Date == at.Date) n++;
            _feed.Children.Add(e.State == EntryState.Looked ? Looked(past.Skip(i).Take(n).ToList()) : Past(e));
            i += n;
        }
        if (past.Count > _most) _feed.Children.Add(Ui.Button("Show more", () => { _most += 80; Refresh(); return Task.CompletedTask; }));
    }

    private static Grid Line(DateTime at, Border tag, string title, string sub, string state, string brush)
    {
        var g = new Grid { ColumnSpacing = 12 };
        foreach (var w in new[] { new GridLength(40), new GridLength(72), new GridLength(1, GridUnitType.Star), GridLength.Auto }) g.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
        var time = Ui.Label(at.ToString("HH:mm"), 12);
        time.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(time);
        tag.HorizontalAlignment = HorizontalAlignment.Left;
        Grid.SetColumn(tag, 1);
        g.Children.Add(tag);
        var text = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        text.Children.Add(Ui.Label(sub, 12));
        Grid.SetColumn(text, 2);
        g.Children.Add(text);
        var st = new TextBlock { Text = state, FontSize = 12, Foreground = Ui.Brush(brush), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(st, 3);
        g.Children.Add(st);
        return g;
    }

    private static Border Looked(List<McpEntry> l)
    {
        var titles = l.Select(e => e.Title).Distinct().Reverse().ToList();
        var shown = string.Join(", ", titles.Take(6)) + (titles.Count > 6 ? $" and {titles.Count - 6} more" : "");
        return new Border { Background = Ui.Brush("PdcSurfaceBrush"), CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 9, 14, 9), Child = Line(l[0].At.LocalDateTime, RequestCard.Tag(StepKind.Look, "Look"), shown, l[0].App, "Allowed", "PdcTextSecondaryBrush") };
    }

    private FrameworkElement Past(McpEntry e)
    {
        var (state, brush) = RequestCard.Ending(e);
        var sub = e.State switch
        {
            EntryState.Rejected => e.Outcome.Length > 0 ? $"{e.App} · “{AiText.Line(e.Outcome)}”" : e.App,
            EntryState.Failed => $"{e.App} · {AiText.Line(e.Outcome)}",
            EntryState.Done => $"{e.App} · {(e.WithoutAsking ? "allowed without asking" : "you approved it")}",
            _ => $"{e.App} · {e.Outcome}",
        };
        var open = _open.Contains(e.Id);
        var head = Line(e.At.LocalDateTime, RequestCard.Tag(e.Kind, e.Steps.Count > 1 ? "Job" : null), RequestCard.TitleOf(e), sub, state, brush);
        // Only the first line opens and closes it. The rest has buttons and text of its own to click on.
        var b = new Button
        {
            Content = head, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Style = Ui.Style("PdcButton"),
            Background = Ui.Brush("PdcSurfaceBrush"), BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 9, 14, 9),
        };
        AutoName(b, $"{RequestCard.TitleOf(e)}, {state}");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(b, open ? "Open" : "Closed");
        ToolTipService.SetToolTip(b, open ? "Hide the details" : "Show exactly what was asked");
        b.Click += (_, _) => { if (!_open.Remove(e.Id)) _open.Add(e.Id); Refresh(); };
        var all = new StackPanel();
        all.Children.Add(b);
        if (open)
        {
            var body = new StackPanel { Spacing = 12, Padding = new Thickness(14, 3, 14, 12) };
            all.Children.Add(body);
            body.Children.Add(RequestCard.Steps(e));
            if (e.Why.Length > 0) body.Children.Add(RequestCard.WhyBox(e));
            if (e.Outcome.Length > 0) body.Children.Add(new TextBlock { Text = e.Outcome, FontSize = 13, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
            var links = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            foreach (var id in e.Steps.Where(s => s.VmId is not null).Select(s => s.VmId!.Value).Distinct())
                if (AppState.Current.Guests.FirstOrDefault(g => g.VmId == id) is { } g) links.Children.Add(Ui.Button($"Open {g.Name}", () => { App.MainWindow!.OpenGuest(id); return Task.CompletedTask; }));
            if (e.Tasks.Count > 0) links.Children.Add(Ui.Button("See Activity", () => { App.MainWindow!.Navigate("activity"); return Task.CompletedTask; }));
            if (links.Children.Count > 0) body.Children.Add(links);
        }
        return new Border { Background = Ui.Brush("PdcSurfaceBrush"), CornerRadius = new CornerRadius(8), Child = all };
    }

    private void Apps()
    {
        static string Used(McpApp a) => a.LastUsed is not { } t ? "Not used yet" : (DateTimeOffset.UtcNow - t) switch
        {
            { TotalMinutes: < 2 } => "Used just now", { TotalMinutes: < 60 } x => $"Used {x.TotalMinutes:0} minutes ago", { TotalHours: < 24 } x => $"Used {x.TotalHours:0} hour{(x.TotalHours < 1.5 ? "" : "s")} ago", _ => $"Used {t.LocalDateTime:d MMM}",
        };
        var all = Host.Settings.Apps;
        var sig = $"{Host.Settings.On}|{string.Join("|", all.Select(a => $"{a.Key}:{Used(a)}:{a.Connections > 0}"))}";
        if (sig == _appSignature) return;
        _appSignature = sig;
        _apps.Children.Clear();
        if (all.Count == 0) _apps.Children.Add(Ui.Label("None yet.", 12));
        foreach (var a in all.ToList())
        {
            var g = new Grid { ColumnSpacing = 8 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.Children.Add(new Ellipse { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center, Fill = Ui.Brush(Host.Settings.On && a.Connections > 0 ? "PdcRunningBrush" : "PdcStoppedBrush") });
            var t = new StackPanel();
            t.Children.Add(new TextBlock { Text = a.Name, FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            t.Children.Add(Ui.Label(Host.Settings.On ? Used(a) : "Not connected while MCP is off", 12));
            if (a.Program.Length > 0) ToolTipService.SetToolTip(t, a.Program);
            Grid.SetColumn(t, 1);
            g.Children.Add(t);
            var off = Ui.Button("Disconnect", () => { Host.Disconnect(a); return Task.CompletedTask; }, tip: "Its waiting requests are refused. If it comes back, PDC asks you again.");
            Grid.SetColumn(off, 2);
            g.Children.Add(off);
            _apps.Children.Add(g);
        }
        _apps.Children.Add(Ui.Button("Connect an app…", ConnectAsync, primary: all.Count == 0));
    }

    // ---------------------------------------------------------------- connecting an app

    private async Task ConnectAsync()
    {
        string exe;
        try { exe = await Task.Run(McpService.PlaceBridge); }
        catch (Exception ex) { AppState.Current.Error("MCP", ex.Message); return; }
        // Only needed when PDC itself was started with another data folder.
        var folder = Environment.GetEnvironmentVariable("PDC_DATA_DIR");
        var server = new System.Text.Json.Nodes.JsonObject { ["command"] = exe };
        if (!string.IsNullOrEmpty(folder)) server["env"] = new System.Text.Json.Nodes.JsonObject { ["PDC_DATA_DIR"] = folder };
        var json = new System.Text.Json.Nodes.JsonObject { ["mcpServers"] = new System.Text.Json.Nodes.JsonObject { ["pdc"] = server } }
            .ToJsonString(new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        var command = $"claude mcp add pdc --scope user{(string.IsNullOrEmpty(folder) ? "" : $" --env \"PDC_DATA_DIR={folder}\"")} -- \"{exe}\"";

        var p = new StackPanel { Spacing = 14, Width = 460 };
        void Part(string title, string about, string text)
        {
            var s = new StackPanel { Spacing = 6 };
            s.Children.Add(Ui.Strong(title));
            s.Children.Add(Ui.Label(about, 12));
            s.Children.Add(new Border { Background = Ui.Brush("PdcBgBrush"), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 10, 12, 10), Child = Ui.Mono(text) });
            var copy = new Button { Content = "Copy", Style = Ui.Style("PdcButton") };
            copy.Click += (_, _) => { var d = new DataPackage(); d.SetText(text); Clipboard.SetContent(d); copy.Content = "Copied"; };
            s.Children.Add(copy);
            p.Children.Add(s);
        }
        Part("Claude Desktop, and most other apps", "In Claude Desktop: Settings, Developer, Edit Config. Add this to the file (if it already has \"mcpServers\", add just the \"pdc\" part inside it), then quit Claude completely and open it again.", json);
        Part("Claude Code", "Run this in a terminal.", command);
        p.Children.Add(Ui.Label("Then ask it something. PDC will want to know whether to let it in, and the badge beside MCP shows when.", 12));
        var dlg = Dialogs.Create(XamlRoot, "Connect an AI app", new ScrollViewer { Content = p, MaxHeight = 560, Padding = new Thickness(0, 0, 16, 0) }, "Done", null);
        await dlg.ShowAsync();
        if (!Host.Settings.On) AppState.Current.Info("MCP is still off", "Turn it on at the top of the page, or the app can't reach PDC.");
    }
}
