using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using Pdc.App.Services;
using Pdc.Core.Models;

namespace Pdc.App.Views;

public sealed partial class InventoryPage : Page
{
    private readonly AppState _state = AppState.Current;
    private readonly DispatcherTimer _autoRefresh = new() { Interval = TimeSpan.FromSeconds(5) };
    // The selected guest's own live numbers (the cluster-wide list only changes every ~10 s on the node).
    private readonly DispatcherTimer _live = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _liveBusy;
    private bool _wasBusy;
    private string _typeFilter = "all";
    private Guest? _selected;
    // Which guest's page is showing; null shows the list.
    private int? _guestId;
    private bool _selectedIsWindows;
    private bool _selectedSpice; // the selected VM uses a SPICE display and a viewer is installed
    // Rows stay put between refreshes and are patched in place, so the list doesn't re-animate every 15 s.
    private readonly ObservableCollection<Grid> _rows = [];

    public InventoryPage()
    {
        InitializeComponent();
        GuestList.ItemsSource = _rows;
        _autoRefresh.Tick += async (_, _) => await _state.RefreshAsync();
        _live.Tick += async (_, _) => await RefreshSelectedAsync();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        _state.InventoryChanged += OnInventoryChanged;
        _state.TasksChanged += OnInventoryChanged;
        _autoRefresh.Start();
        _live.Start();
        SetChip("all");
        BuildHeaderRow();
        if (e.Parameter is int vmid) ShowGuest(vmid);
        else ShowList();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _state.InventoryChanged -= OnInventoryChanged;
        _state.TasksChanged -= OnInventoryChanged;
        _autoRefresh.Stop();
        _live.Stop();
    }

    private void OnInventoryChanged(object? sender, EventArgs e)
    {
        Render();
        if (sender is AppState && e == EventArgs.Empty && _wasBusy) _ = RefreshSelectedAsync(); // a task ended: look now
    }

    // Live status beats the cluster list, which can lag ~10 s behind (the node broadcasts every 10 s).
    private readonly Dictionary<int, (string Status, DateTime At)> _liveStatus = [];

    private Guest WithLive(Guest g) =>
        _liveStatus.TryGetValue(g.VmId, out var l) && DateTime.UtcNow - l.At < TimeSpan.FromSeconds(15) ? g with { Status = l.Status } : g;

    private async Task RefreshSelectedAsync()
    {
        if (_selected is not { } g || _state.Client is not { } client || _liveBusy) return;
        _liveBusy = true;
        try
        {
            var fresh = await client.GetGuestStatusAsync(g);
            _liveStatus[fresh.VmId] = (fresh.Status, DateTime.UtcNow);
            if (_selected?.VmId != fresh.VmId) return;
            ShowDetail(fresh);
            OnLiveTick(fresh);
            if (fresh.Status != g.Status) Render(); // the row catches up too
        }
        catch { /* the next tick tries again; the list refresh reports real failures */ }
        finally { _liveBusy = false; }
    }

    // ---------------------------------------------------------------- rendering

    /// <summary>Shows the full-width list.</summary>
    public void ShowList()
    {
        _guestId = null;
        ShowDetail(null);
        GuestMode.Visibility = Visibility.Collapsed;
        ListMode.Visibility = Visibility.Visible;
        Render();
    }

    /// <summary>Shows one guest's own page.</summary>
    public void ShowGuest(int vmid)
    {
        if (_guestId != vmid) _selected = null; // a different guest: start fresh
        _guestId = vmid;
        ListMode.Visibility = Visibility.Collapsed;
        GuestMode.Visibility = Visibility.Visible;
        GuestMode.ChangeView(null, 0, null, true);
        Render();
        _ = RefreshSelectedAsync();
    }

    private void Render()
    {
        var guests = _state.Guests;
        var filtered = Filter(guests).ToList();
        SyncRows(filtered);
        CountText.Text = filtered.Count == guests.Count
            ? $"{guests.Count} · {guests.Count(g => g.IsRunning)} running"
            : $"{filtered.Count} of {guests.Count}";
        EmptyText.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (_guestId is not int id) return;
        var g = guests.FirstOrDefault(x => x.VmId == id);
        if (g is null) { if (guests.Count > 0) ShowDetail(null); return; }
        if (_selected is null || _selected.VmId != id) ShowDetail(WithLive(g));
        else if (_state.RunningTaskFor(id) is not null || _wasBusy || g.Lock != _selected.Lock)
            ShowDetail(_selected with { Lock = g.Lock }); // a task started or ended; live numbers come from RefreshSelectedAsync
    }

    private static GuestRow RowOf(Grid row) => (GuestRow)row.Tag;

    /// <summary>Brings the list in line with the guests, moving rows rather than recreating them.</summary>
    private void SyncRows(List<Guest> guests)
    {
        for (var i = 0; i < guests.Count; i++)
        {
            var g = WithLive(guests[i]);
            var at = -1;
            for (var j = i; j < _rows.Count; j++)
                if (RowOf(_rows[j]).Guest.VmId == g.VmId) { at = j; break; }

            var busy = _state.RunningTaskFor(g.VmId)?.Title;
            if (at < 0) _rows.Insert(i, BuildRow(new GuestRow(g, busy)));
            else
            {
                if (at != i) _rows.Move(at, i);
                var row = new GuestRow(g, busy);
                if (row.Signature != RowOf(_rows[i]).Signature) FillRow(_rows[i], row);
                else _rows[i].Tag = row; // keep the latest data for the detail panel
            }
        }
        while (_rows.Count > guests.Count) _rows.RemoveAt(_rows.Count - 1);
    }

    // Column widths shared by the heading row and every guest row: ID, name, type, status, CPU, memory, uptime, tags, action.
    private static readonly GridLength[] Columns =
    [
        new(64), new(1, GridUnitType.Star), new(64), new(150), new(70), new(150), new(90), new(150), new(130),
    ];

    private static Grid ColumnsGrid()
    {
        var grid = new Grid { ColumnSpacing = 12 };
        foreach (var w in Columns) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
        return grid;
    }

    private void BuildHeaderRow()
    {
        HeaderRow.Children.Clear();
        HeaderRow.ColumnDefinitions.Clear();
        HeaderRow.ColumnSpacing = 12;
        foreach (var w in Columns) HeaderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
        string[] names = ["ID", "NAME", "TYPE", "STATUS", "CPU", "MEMORY", "UPTIME", "TAGS", ""];
        for (var i = 0; i < names.Length; i++)
        {
            var t = new TextBlock { Text = names[i], Style = (Style)Application.Current.Resources["PdcCaps"] };
            Grid.SetColumn(t, i);
            HeaderRow.Children.Add(t);
        }
    }

    /// <summary>
    /// One list row, built in code. (An x:Bind DataTemplate here trips an internal error in the
    /// WinAppSDK 2.7 XAML compiler, so the rows are plain elements carrying their GuestRow in Tag.)
    /// </summary>
    private Grid BuildRow(GuestRow r)
    {
        var grid = ColumnsGrid();
        grid.Padding = new Thickness(12, 9, 12, 9);
        grid.BorderBrush = GuestRow.Res("PdcBorderBrush");
        grid.BorderThickness = new Thickness(0, 0, 0, 1);
        FillRow(grid, r);
        return grid;
    }

    private void FillRow(Grid grid, GuestRow r)
    {
        var g = r.Guest;
        grid.Tag = r;
        grid.Children.Clear();
        var mono = (FontFamily)Application.Current.Resources["PdcMonoFont"];
        void Cell(int col, UIElement e) { Grid.SetColumn((FrameworkElement)e, col); grid.Children.Add(e); }
        TextBlock Text(string text, bool isMono = false, Brush? fg = null) => new()
        {
            Text = text, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            FontFamily = isMono ? mono : FontFamily.XamlAutoFontFamily, Foreground = fg ?? GuestRow.Res("PdcTextBrush"),
        };
        var dim = GuestRow.Res("PdcTextSecondaryBrush");

        Cell(0, Text(g.VmId.ToString(), true, dim));
        var name = Text(r.Name);
        name.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        if (g.IsTemplate) name.FontStyle = Windows.UI.Text.FontStyle.Italic;
        Cell(1, name);
        var type = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        type.Children.Add(new FontIcon
        {
            Glyph = g.IsTemplate ? "\uE8A5" : g.Type == GuestType.Lxc ? "\uE7B8" : "\uE7F4", FontSize = 12,
            Foreground = g.Type == GuestType.Lxc ? GuestRow.Res("PdcLxcBrush") : GuestRow.Res("PdcBusyBrush"),
        });
        type.Children.Add(Text(g.Type == GuestType.Lxc ? "LXC" : "VM", false, dim));
        Cell(2, type);

        var status = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center };
        var dot = new Ellipse { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center };
        if (g.IsRunning || r.Busy is not null || g.IsLocked) dot.Fill = r.StatusBrush;
        else { dot.Stroke = r.StatusBrush; dot.StrokeThickness = 1; }
        status.Children.Add(dot);
        status.Children.Add(new TextBlock { Text = r.StatusText, FontSize = 13, Foreground = r.StatusBrush, VerticalAlignment = VerticalAlignment.Center });
        Cell(3, status);

        Cell(4, Text(g.IsRunning ? $"{g.Cpu * 100:0.#}%" : "–", true));
        Cell(5, Text(g.IsRunning ? $"{Fmt.Bytes(g.Mem)} / {Fmt.Bytes(g.MaxMem)}" : "–", true));
        Cell(6, Text(g.IsRunning ? Fmt.Uptime(g.Uptime) : "–", true, dim));

        var tags = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        foreach (var tag in g.Tags.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(2))
            tags.Children.Add(new Border
            {
                Background = GuestRow.Res("PdcAccentSubtleBrush"), CornerRadius = new CornerRadius(9), Padding = new Thickness(7, 1, 7, 2),
                Child = new TextBlock { Text = tag, FontSize = 11, Foreground = GuestRow.Res("PdcAccentTextBrush") },
            });
        Cell(7, tags);

        var (label, enabled) = RowAction(g, r.Busy);
        if (label is not null)
        {
            var b = new Button { Content = label, Style = (Style)Application.Current.Resources["PdcButton"], Padding = new Thickness(10, 3, 10, 4), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right, IsEnabled = enabled };
            b.Click += async (_, _) => await RunRowActionAsync(((GuestRow)grid.Tag).Guest);
            Cell(8, b);
        }
    }

    /// <summary>The row's one button: a shell for containers, the console for VMs, Start when stopped.</summary>
    private static (string? Label, bool Enabled) RowAction(Guest g, string? busy)
    {
        var locked = busy is not null || (g.IsLocked && g.Lock != "suspended");
        if (g.IsTemplate) return ("Clone", true);
        if (g.IsPaused) return ("Resume", !locked);
        if (!g.IsRunning) return ("Start", !locked);
        return (g.Type == GuestType.Lxc ? "Enter shell" : "Console", true);
    }

    private async Task RunRowActionAsync(Guest g)
    {
        if (g.IsTemplate) { await GuestDialogs.CloneAsync(XamlRoot, g); return; }
        if (g.IsPaused) { await Power(g, "resume"); return; }
        if (!g.IsRunning) { await Power(g, "start"); return; }
        if (g.Type == GuestType.Lxc) await _state.EnterContainerAsync(g);
        else await _state.OpenConsoleAsync(g);
    }

    private IEnumerable<Guest> Filter(IEnumerable<Guest> guests)
    {
        var q = SearchBox.Text.Trim();
        var status = StatusFilter.SelectedIndex;
        foreach (var g in guests)
        {
            if (_typeFilter == "qemu" && g.Type != GuestType.Qemu) continue;
            if (_typeFilter == "lxc" && g.Type != GuestType.Lxc) continue;
            if (status == 1 && !g.IsRunning) continue;
            if (status == 2 && (g.IsRunning || g.IsTemplate)) continue;
            if (status == 3 && !g.IsTemplate) continue;
            if (q.Length > 0 &&
                !(g.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                  g.VmId.ToString().Contains(q) ||
                  g.Node.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                  g.Status.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                  g.Tags.Contains(q, StringComparison.OrdinalIgnoreCase)))
                continue;
            yield return g;
        }
    }

    private async void ShowDetail(Guest? g)
    {
        var sameGuest = g is not null && _selected?.VmId == g.VmId;
        _selected = g;
        if (g is not null)
        {
            if (!sameGuest) OnGuestSelected(g);
        }
        NoSelection.Visibility = g is null && _guestId is not null ? Visibility.Visible : Visibility.Collapsed;
        Detail.Visibility = g is null ? Visibility.Collapsed : Visibility.Visible;
        if (g is null) return;

        var isCt = g.Type == GuestType.Lxc;
        KindText.Text = $"{(isCt ? "CT" : "VM")} {g.VmId}";
        NameText.Text = string.IsNullOrWhiteSpace(g.Name) ? $"{g.VmId}" : g.Name;
        CrumbText.Text = NameText.Text;
        HostText.Text = $"on {g.Node}";
        UptimeText.Text = g.IsRunning ? $"up {Fmt.Uptime(g.Uptime)}" : "";
        UptimeText.Visibility = g.IsRunning ? Visibility.Visible : Visibility.Collapsed;

        var running = g.IsRunning;
        var row = new GuestRow(g);
        StatusText.Text = row.StatusText;
        StatusText.Foreground = row.StatusBrush;
        StatusDot.Fill = StatusText.Foreground;
        StatusPill.Background = running ? GuestRow.Res("PdcRunningSubtleBrush") : GuestRow.Res("PdcSurfaceHoverBrush");

        CpuBar.Value = running ? Math.Clamp(g.Cpu * 100, 0, 100) : 0;
        CpuText.Text = running ? $"{g.Cpu * 100:0.#}%  of {g.MaxCpu} vCPU" : $"{g.MaxCpu} vCPU";
        MemBar.Value = running ? Fmt.Percent(g.Mem, g.MaxMem) : 0;
        MemText.Text = running ? $"{Fmt.Bytes(g.Mem)} / {Fmt.Bytes(g.MaxMem)}" : Fmt.Bytes(g.MaxMem);
        DiskBar.Value = Fmt.Percent(g.Disk, g.MaxDisk);
        DiskText.Text = g.Disk > 0 ? $"{Fmt.Bytes(g.Disk)} / {Fmt.Bytes(g.MaxDisk)}" : Fmt.Bytes(g.MaxDisk);

        // Which consoles make sense
        BtnEnter.Visibility = isCt ? Visibility.Visible : Visibility.Collapsed;
        BtnSpice.Visibility = isCt ? Visibility.Collapsed : Visibility.Visible;
        BtnRdp.Visibility = isCt ? Visibility.Collapsed : Visibility.Visible;
        TextConsoleLabel.Text = isCt ? "pct console" : "Serial console";
        MenuSerialSetup.Visibility = isCt ? Visibility.Collapsed : Visibility.Visible;
        MenuSerialOpen.Text = isCt ? "Open console" : "Open serial console";
        foreach (var b in new Control[] { BtnEnter, BtnTextConsole, BtnSsh, BtnRdp, BtnSpice, BtnWeb })
            b.IsEnabled = running;
        var task = _state.RunningTaskFor(g.VmId);
        // A node lock (backup, migrate, snapshot...) blocks power actions; the node refuses them until it ends.
        // "suspended" is the exception: a hibernated VM, which Start resumes.
        var locked = g.IsLocked && g.Lock != "suspended";
        _wasBusy = task is not null || locked;
        var why = task is not null ? $"{task.Title}: {GuestRow.BusyVerb(task.Title)}"
            : locked ? LockExplanation(g)
            : g.IsPaused ? "Paused: the VM is running but its CPUs are stopped. Resume carries on where it left off."
            : null;
        BusyPanel.Visibility = why is null ? Visibility.Collapsed : Visibility.Visible;
        BusyRing.IsActive = task is not null || locked;
        BusyRing.Visibility = BusyRing.IsActive ? Visibility.Visible : Visibility.Collapsed;
        BusyText.Text = why ?? "";
        BusyText.TextWrapping = TextWrapping.Wrap;

        // Paused VMs get Resume in Start's place; Shutdown/Reboot can't reach a paused guest OS.
        var paused = g.IsPaused && !locked;
        var idle = task is null && !locked;
        BtnStart.Content = paused ? "Resume" : "Start";
        BtnStart.Tag = paused ? "resume" : "start";
        BtnStart.IsEnabled = idle && !g.IsTemplate && (!running || paused);
        BtnShutdown.IsEnabled = idle && running && !paused;
        BtnReboot.IsEnabled = idle && running && !paused;
        MenuStop.IsEnabled = running && !locked; // Stop still rescues a hung start or shutdown
        BtnStop.IsEnabled = MenuStop.IsEnabled;
        BtnHostShell.IsEnabled = true;
        if (!sameGuest) FillAbout(g, null);

        if (!sameGuest) { _selectedIsWindows = false; _selectedSpice = false; } // a refresh of the same guest keeps what we know
        UpdatePrimary();

        // Windows VMs get Remote Desktop as their main action.
        if (!sameGuest && _state.Client is { } client)
        {
            try
            {
                var cfg = await client.GetConfigAsync(g);
                if (_selected?.VmId != g.VmId) return;
                _selectedIsWindows = !isCt && cfg.TryGetValue("ostype", out var os) && os.StartsWith("win", StringComparison.OrdinalIgnoreCase);
                _selectedSpice = !isCt && _state.SpiceWorks(cfg.TryGetValue("vga", out var vga) ? vga : null);
                UpdatePrimary();
                FillAbout(g, cfg);
            }
            catch { /* config needs VM.Audit; keep defaults */ }
        }
    }

    /// <summary>The About card: what the guest is, where, and the bits of its config worth seeing at a glance.</summary>
    private void FillAbout(Guest g, IReadOnlyDictionary<string, string>? cfg)
    {
        while (AboutPanel.Children.Count > 1) AboutPanel.Children.RemoveAt(1);
        void Kv(string k, string? v)
        {
            if (string.IsNullOrWhiteSpace(v)) return;
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new TextBlock { Text = k, FontSize = 13, Foreground = GuestRow.Res("PdcTextSecondaryBrush") });
            var val = new TextBlock { Text = v, FontSize = 13, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            Grid.SetColumn(val, 1);
            row.Children.Add(val);
            AboutPanel.Children.Add(row);
        }
        string? C(string key) => cfg is not null && cfg.TryGetValue(key, out var v) ? v : null;
        var isCt = g.Type == GuestType.Lxc;
        Kv("Type", isCt ? (C("unprivileged") == "1" ? "Unprivileged container" : cfg is null ? "Container" : "Privileged container")
                        : g.IsTemplate ? "VM template" : "Virtual machine");
        Kv("OS", isCt ? C("ostype") : OsTypes.FirstOrDefault(o => o.Value == C("ostype")).Label);
        Kv("Host", g.Node);
        Kv("Resources", $"{g.MaxCpu} vCPU · {Fmt.Bytes(g.MaxMem)}" + (g.MaxDisk > 0 ? $" · {Fmt.Bytes(g.MaxDisk)} disk" : ""));
        if (cfg is not null)
            Kv("Start at boot", C("onboot") == "1" ? (C("startup") is { } st ? $"Yes ({st})" : "Yes") : "No");
        Kv("Tags", g.Tags.Replace(";", ", "));
        Kv("Notes", C("description")?.Split('\n').FirstOrDefault()?.Trim());
    }

    private static string LockExplanation(Guest g) => g.Lock switch
    {
        "backup" => "Backup in progress. The node has locked this guest (and may pause it) until the backup finishes. Power controls come back after that.",
        "migrate" => "Migrating to another node. Power controls come back when it lands.",
        _ => $"{char.ToUpper(GuestRow.LockVerb(g.Lock)[0])}{GuestRow.LockVerb(g.Lock)[1..]} The node has locked this guest until that finishes.",
    };

    private void UpdatePrimary()
    {
        if (_selected is not { } g) return;
        PrimaryAction.IsEnabled = !(g.IsLocked && g.Lock != "suspended" && (!g.IsRunning || g.IsPaused));
        PrimaryActionText.Text = g.IsTemplate ? "Clone template"
            : g.IsPaused ? "Resume"
            : !g.IsRunning ? (g.Lock == "suspended" ? "Resume (from hibernation)" : "Start")
            : g.Type == GuestType.Lxc ? "Enter shell  (pct enter)"
            : _selectedIsWindows ? "Remote Desktop"
            : _selectedSpice ? "Open console (SPICE)"
            : "Open console (web)";
        // Don't show the same action twice: the orange button already covers it.
        var running = g.IsRunning && !g.IsPaused && !g.IsTemplate;
        var isCt = g.Type == GuestType.Lxc;
        BtnEnter.Visibility = isCt && !running ? Visibility.Visible : Visibility.Collapsed;
        BtnRdp.Visibility = !isCt && !(running && _selectedIsWindows) ? Visibility.Visible : Visibility.Collapsed;
        // Windows VMs have Remote Desktop as the main button, so its set-up lives in the ⋯ menu.
        MenuRdpSetup.Visibility = !isCt && running && _selectedIsWindows ? Visibility.Visible : Visibility.Collapsed;
        MenuSendFile.Visibility = !isCt && running ? Visibility.Visible : Visibility.Collapsed;
        var mainIsSpice = running && !_selectedIsWindows && _selectedSpice;
        var mainIsWeb = running && !isCt && !_selectedIsWindows && !_selectedSpice;
        BtnSpice.Visibility = !isCt && !mainIsSpice ? Visibility.Visible : Visibility.Collapsed;
        BtnWeb.Visibility = mainIsWeb ? Visibility.Collapsed : Visibility.Visible;
        BtnRun.Visibility = !isCt && running ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------------------------------------------------------------- filters

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => Render();
    private void StatusFilter_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (IsLoaded) Render(); }

    private void Chip_Click(object sender, RoutedEventArgs e)
    {
        SetChip((string)((Button)sender).Tag);
        Render();
    }

    private void SetChip(string key)
    {
        _typeFilter = key;
        foreach (var chip in new[] { ChipAll, ChipVm, ChipLxc })
        {
            var on = (string)chip.Tag == key;
            chip.Background = on ? GuestRow.Res("PdcAccentSubtleBrush") : GuestRow.Res("PdcClearBrush");
            chip.Foreground = on ? GuestRow.Res("PdcAccentBrush") : GuestRow.Res("PdcTextBrush");
        }
    }

    private void GuestList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if ((e.ClickedItem as FrameworkElement)?.Tag is GuestRow r) App.MainWindow?.Navigate("guest", r.Guest.VmId);
    }

    private void BackToList_Click(object sender, RoutedEventArgs e) => App.MainWindow?.Navigate("guests");

    // ---------------------------------------------------------------- actions

    /// <summary>Ctrl+E.</summary>
    public void EnterSelected()
    {
        if (_selected is { Type: GuestType.Lxc } g) _ = _state.EnterContainerAsync(g);
        else _state.Error("Enter container", "Select a running LXC container first.");
    }

    /// <summary>Ctrl+Shift+T.</summary>
    public void HostShellForSelected()
    {
        var node = _selected?.Node ?? _state.Nodes.FirstOrDefault()?.Name;
        if (node is not null) _state.OpenHostShell(node);
    }

    private async void PrimaryAction_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is not { } g) return;
        if (g.IsTemplate) { await GuestDialogs.CloneAsync(XamlRoot, g); return; }
        if (g.IsPaused) { await Power(g, "resume"); return; }
        if (!g.IsRunning) { await Power(g, "start"); return; }
        if (g.Type == GuestType.Lxc) await _state.EnterContainerAsync(g);
        else if (_selectedIsWindows) await _state.RdpToGuestAsync(g);
        else if (_selectedSpice) await _state.OpenSpiceAsync(g);
        else _state.OpenWebConsole(g);
    }

    private void HostShell_Click(object sender, RoutedEventArgs e) => HostShellForSelected();
    private void Enter_Click(object sender, RoutedEventArgs e) => EnterSelected();
    private async void TextConsole_Click(SplitButton sender, SplitButtonClickEventArgs e) { if (_selected is { } g) await GuestDialogs.SerialConsoleAsync(XamlRoot, g); }
    private async void TextConsoleOpen_Click(object sender, RoutedEventArgs e) { if (_selected is { } g) await GuestDialogs.SerialConsoleAsync(XamlRoot, g); }
    private async void SerialSetup_Click(object sender, RoutedEventArgs e) { if (_selected is { } g) await GuestDialogs.SetUpSerialConsoleAsync(XamlRoot, g); }
    private async void SendFile_Click(object sender, RoutedEventArgs e) { if (_selected is { } g) await GuestDialogs.PickAndSendFilesAsync(XamlRoot, g); }

    /// <summary>Files dragged onto a running VM's page can be sent into it.</summary>
    private bool CanReceiveFiles => _selected is { Type: GuestType.Qemu, IsRunning: true, IsPaused: false };

    private void GuestMode_DragOver(object sender, DragEventArgs e)
    {
        if (!CanReceiveFiles || !e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)) return;
        e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
        e.DragUIOverride.Caption = $"Send to {_selected!.DisplayName}";
    }

    private async void GuestMode_Drop(object sender, DragEventArgs e)
    {
        if (!CanReceiveFiles || _selected is not { } g) return;
        if (!e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        var paths = items.Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToList();
        if (paths.Count > 0) await GuestDialogs.SendFilesAsync(XamlRoot, g, paths);
    }

    private async void RdpSetup_Click(object sender, RoutedEventArgs e) { if (_selected is { } g) await GuestDialogs.SetUpRemoteDesktopAsync(XamlRoot, g); }
    private async void RdpOpen_Click(object sender, RoutedEventArgs e) { if (_selected is { } g) await _state.RdpToGuestAsync(g); }
    private async void Ssh_Click(object sender, RoutedEventArgs e) { if (_selected is { } g) await _state.SshToGuestAsync(g); }
    private async void Rdp_Click(SplitButton sender, SplitButtonClickEventArgs e) { if (_selected is { } g) await _state.RdpToGuestAsync(g); }
    private async void Spice_Click(object sender, RoutedEventArgs e) { if (_selected is { } g) await _state.OpenSpiceAsync(g); }
    private async void Run_Click(object sender, RoutedEventArgs e) { if (_selected is { } g) await GuestDialogs.RunCommandAsync(XamlRoot, g); }
    private void Web_Click(object sender, RoutedEventArgs e) { if (_selected is { } g) _state.OpenWebConsole(g); }

    private async void Power_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is { } g) await Power(g, (string)((Button)sender).Tag);
    }

    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is not { } g) return;
        if (await Dialogs.ConfirmAsync(XamlRoot, $"Stop {g.DisplayName}?",
                "This cuts power immediately, like pulling the plug. Unsaved data in the guest may be lost. Use Shutdown for a clean stop.",
                "Stop", destructive: true))
            await Power(g, "stop");
    }

    private Task Power(Guest g, string action) =>
        _state.RunTaskAsync($"{char.ToUpper(action[0])}{action[1..]} {g.DisplayName}", c => c.GuestActionAsync(g, action));

    private async void Snapshots_Click(object sender, RoutedEventArgs e) { if (_selected is { } g) await GuestDialogs.SnapshotsAsync(XamlRoot, g); }
    private async void Resources_Click(object sender, RoutedEventArgs e) { if (_selected is { } g) await GuestDialogs.EditResourcesAsync(XamlRoot, g); }
    private async void Clone_Click(object sender, RoutedEventArgs e) { if (_selected is { } g) await GuestDialogs.CloneAsync(XamlRoot, g); }

    private async void Config_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is not { } g || _state.Client is null) return;
        try
        {
            var cfg = await _state.Client.GetConfigAsync(g);
            await Dialogs.ShowTextAsync(XamlRoot, $"{g.DisplayName} config",
                string.Join("\n", cfg.Where(kv => kv.Key != "digest").OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}: {kv.Value}")));
        }
        catch (Exception ex) { _state.Error("Config", ex.Message); }
    }

    private async void Delete_Click(object sender, RoutedEventArgs e) { if (_selected is { } g) await GuestDialogs.DeleteAsync(XamlRoot, g); }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await _state.RefreshAsync();
}
