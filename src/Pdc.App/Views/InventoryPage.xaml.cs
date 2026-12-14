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
    private bool _selectedIsWindows;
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
        ProfileCrumb.Text = _state.Profile?.ToString() ?? "";
        SetChip("all");
        Render();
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

    private void Render()
    {
        var guests = _state.Guests;
        var nodes = _state.Nodes;
        var vms = guests.Where(g => g.Type == GuestType.Qemu && !g.IsTemplate).ToList();
        var cts = guests.Where(g => g.Type == GuestType.Lxc && !g.IsTemplate).ToList();

        HostsCount.Text = nodes.Count.ToString();
        HostsSub.Text = $"{nodes.Count(n => n.IsOnline)} online";
        FillBar(HostsBar, nodes.Select(n => n.IsOnline), "PdcRunningBrush");
        VmCount.Text = vms.Count.ToString();
        VmSub.Text = $"{vms.Count(g => g.IsRunning)} running";
        FillBar(VmBar, vms.Select(g => g.IsRunning), "PdcAccentBrush");
        LxcCount.Text = cts.Count.ToString();
        LxcSub.Text = $"{cts.Count(g => g.IsRunning)} running";
        FillBar(LxcBar, cts.Select(g => g.IsRunning), "PdcLxcBrush");

        var filtered = Filter(guests).ToList();
        var keep = _selected?.VmId;
        SyncRows(filtered);
        CountText.Text = $"{filtered.Count} / {guests.Count}";
        EmptyText.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (keep is not null && _rows.FirstOrDefault(i => RowOf(i).Guest.VmId == keep) is { } item)
        {
            if (!ReferenceEquals(GuestList.SelectedItem, item)) GuestList.SelectedItem = item;
            else if (_selected is { } sel && (RowOf(item).Busy is not null || _wasBusy))
                ShowDetail(sel); // a task started or ended; the live numbers come from RefreshSelectedAsync
        }
        else
            ShowDetail(null);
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

    /// <summary>
    /// One list row, built in code. (An x:Bind DataTemplate here trips an internal error in the
    /// WinAppSDK 2.7 XAML compiler, so the rows are plain elements carrying their GuestRow in Tag.)
    /// </summary>
    private static Grid BuildRow(GuestRow r)
    {
        var grid = new Grid { Padding = new Thickness(2, 8, 2, 8), ColumnSpacing = 12 };
        FillRow(grid, r);
        return grid;
    }

    private static void FillRow(Grid grid, GuestRow r)
    {
        grid.Tag = r;
        grid.Children.Clear();
        grid.ColumnDefinitions.Clear();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var tile = new Border
        {
            Width = 34, Height = 34, CornerRadius = new CornerRadius(7),
            Background = GuestRow.Res("PdcSurfaceHoverBrush"),
            Child = new FontIcon { Glyph = r.Glyph, FontSize = 15, Foreground = r.IconBrush },
        };
        grid.Children.Add(tile);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
        text.Children.Add(new TextBlock { Text = r.Name, FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        text.Children.Add(new TextBlock { Text = r.Subtitle, Style = (Style)Application.Current.Resources["PdcMono"] });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var status = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        status.Children.Add(new Ellipse { Width = 6, Height = 6, Fill = r.StatusBrush, VerticalAlignment = VerticalAlignment.Center });
        status.Children.Add(new TextBlock { Text = r.StatusText, FontSize = 12, Foreground = r.StatusBrush });
        Grid.SetColumn(status, 2);
        grid.Children.Add(status);
    }

    /// <summary>A segmented bar: one segment per item (lit when on), or a proportional bar for large counts.</summary>
    private static void FillBar(Grid bar, IEnumerable<bool> items, string onBrush)
    {
        var list = items.ToList();
        bar.Children.Clear();
        bar.ColumnDefinitions.Clear();
        var on = (Brush)Application.Current.Resources[onBrush];
        var off = (Brush)Application.Current.Resources["PdcTrackBrush"];
        if (list.Count == 0)
        {
            bar.Children.Add(new Rectangle { Fill = off, RadiusX = 2, RadiusY = 2 });
            return;
        }
        if (list.Count <= 16)
        {
            var ordered = list.OrderByDescending(x => x).ToList();
            for (var i = 0; i < ordered.Count; i++)
            {
                bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var r = new Rectangle { Fill = ordered[i] ? on : off, RadiusX = 2, RadiusY = 2 };
                Grid.SetColumn(r, i);
                bar.Children.Add(r);
            }
        }
        else
        {
            var lit = list.Count(x => x);
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(lit, 0.0001), GridUnitType.Star) });
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(list.Count - lit, 0.0001), GridUnitType.Star) });
            var a = new Rectangle { Fill = on, RadiusX = 2, RadiusY = 2 };
            var b = new Rectangle { Fill = off, RadiusX = 2, RadiusY = 2 };
            Grid.SetColumn(b, 1);
            bar.Children.Add(a);
            bar.Children.Add(b);
        }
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
        NoSelection.Visibility = g is null ? Visibility.Visible : Visibility.Collapsed;
        Detail.Visibility = g is null ? Visibility.Collapsed : Visibility.Visible;
        if (g is null) return;

        var isCt = g.Type == GuestType.Lxc;
        KindText.Text = $"{(isCt ? "LXC" : "VM")} / {g.VmId}";
        NameText.Text = string.IsNullOrWhiteSpace(g.Name) ? $"{g.VmId}" : g.Name;
        HostText.Text = $"Host  ·  {g.Node}" + (g.Tags.Length > 0 ? $"   ·   {g.Tags.Replace(";", ", ")}" : "");
        UptimeText.Text = g.IsRunning ? $"Up {Fmt.Uptime(g.Uptime)}" : "";
        UptimeText.Visibility = g.IsRunning ? Visibility.Visible : Visibility.Collapsed;

        var running = g.IsRunning;
        var row = new GuestRow(g);
        StatusText.Text = row.StatusText;
        StatusText.Foreground = row.StatusBrush;
        StatusDot.Fill = StatusText.Foreground;
        StatusPill.Background = running ? GuestRow.Res("PdcRunningSubtleBrush") : GuestRow.Res("PdcSurfaceHoverBrush");

        CpuBar.Value = running ? Math.Clamp(g.Cpu * 100, 0, 100) : 0;
        CpuText.Text = running ? $"{g.Cpu * 100:0.#}% of {g.MaxCpu} vCPU" : $"{g.MaxCpu} vCPU";
        MemBar.Value = running ? Fmt.Percent(g.Mem, g.MaxMem) : 0;
        MemText.Text = running ? $"{Fmt.Bytes(g.Mem)} / {Fmt.Bytes(g.MaxMem)}" : Fmt.Bytes(g.MaxMem);
        DiskBar.Value = Fmt.Percent(g.Disk, g.MaxDisk);
        DiskText.Text = g.Disk > 0 ? $"{Fmt.Bytes(g.Disk)} / {Fmt.Bytes(g.MaxDisk)}" : Fmt.Bytes(g.MaxDisk);

        // Which consoles make sense
        BtnEnter.Visibility = isCt ? Visibility.Visible : Visibility.Collapsed;
        BtnSpice.Visibility = isCt ? Visibility.Collapsed : Visibility.Visible;
        BtnRdp.Visibility = isCt ? Visibility.Collapsed : Visibility.Visible;
        TextConsoleLabel.Text = isCt ? "pct console" : "Serial console";
        foreach (var b in new[] { BtnEnter, BtnTextConsole, BtnSsh, BtnRdp, BtnSpice, BtnWeb })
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

        if (!sameGuest) _selectedIsWindows = false; // a refresh of the same guest keeps what we know
        UpdatePrimary();

        // Windows VMs get Remote Desktop as their main action.
        if (!isCt && !sameGuest && _state.Client is { } client)
        {
            try
            {
                var cfg = await client.GetConfigAsync(g);
                if (_selected?.VmId != g.VmId) return;
                _selectedIsWindows = cfg.TryGetValue("ostype", out var os) && os.StartsWith("win", StringComparison.OrdinalIgnoreCase);
                UpdatePrimary();
            }
            catch { /* config needs VM.Audit; keep defaults */ }
        }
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
            : g.Type == GuestType.Lxc ? "Enter container  (pct enter)"
            : _selectedIsWindows ? "Remote Desktop"
            : "Open console (SPICE)";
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
            chip.Background = on ? GuestRow.Res("PdcAccentSubtleBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            chip.Foreground = on ? GuestRow.Res("PdcAccentBrush") : GuestRow.Res("PdcTextBrush");
        }
    }

    private void GuestList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ShowDetail(((GuestList.SelectedItem as FrameworkElement)?.Tag as GuestRow)?.Guest);

    private void GuestList_DoubleTapped(object sender, Microsoft.UI.Xaml.Input.DoubleTappedRoutedEventArgs e) =>
        PrimaryAction_Click(sender, e);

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
        else await _state.OpenSpiceAsync(g);
    }

    private void HostShell_Click(object sender, RoutedEventArgs e) => HostShellForSelected();
    private void Enter_Click(object sender, RoutedEventArgs e) => EnterSelected();
    private async void TextConsole_Click(object sender, RoutedEventArgs e) { if (_selected is { } g) await _state.OpenTextConsoleAsync(g); }
    private async void Ssh_Click(object sender, RoutedEventArgs e) { if (_selected is { } g) await _state.SshToGuestAsync(g); }
    private async void Rdp_Click(object sender, RoutedEventArgs e) { if (_selected is { } g) await _state.RdpToGuestAsync(g); }
    private async void Spice_Click(object sender, RoutedEventArgs e) { if (_selected is { } g) await _state.OpenSpiceAsync(g); }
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

    private async void NewLxc_Click(object sender, RoutedEventArgs e) => await GuestDialogs.CreateLxcAsync(XamlRoot);
    private async void NewVm_Click(object sender, RoutedEventArgs e) => await GuestDialogs.CreateVmAsync(XamlRoot);
    private async void NewClone_Click(object sender, RoutedEventArgs e) => await GuestDialogs.CloneAsync(XamlRoot, null);
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await _state.RefreshAsync();
}
