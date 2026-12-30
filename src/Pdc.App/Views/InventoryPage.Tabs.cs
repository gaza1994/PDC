using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Models;

namespace Pdc.App.Views;

/// <summary>The guest detail tabs: Summary (graphs, guest agent) and Options.</summary>
public sealed partial class InventoryPage
{
    private string _tab = "summary";
    private string _range = "hour";
    private int _slowTick;
    private MiniChart? _cpuChart, _memChart, _netChart, _diskChart;
    private GuestOptions? _options;

    private static readonly (string Value, string Label)[] OsTypes =
    [
        ("l26", "Linux 6.x / 5.x / 4.x / 3.x / 2.6"), ("l24", "Linux 2.4"), ("win11", "Windows 11 / Server 2022 / 2025"),
        ("win10", "Windows 10 / Server 2016 / 2019"), ("win8", "Windows 8 / Server 2012"), ("win7", "Windows 7 / Server 2008 R2"),
        ("wvista", "Windows Vista / Server 2008"), ("wxp", "Windows XP / Server 2003"), ("w2k", "Windows 2000"),
        ("solaris", "Solaris"), ("other", "Other"),
    ];

    /// <summary>Called when a different guest is selected (or the same one again after a gap).</summary>
    private void OnGuestSelected(Guest g)
    {
        EnsureCharts();
        SetRangeChips();
        SetTab(_tab);
        _ = LoadChartsAsync(g);
        _ = LoadAgentAsync(g);
        _ = LoadPendingAsync(g);
        TabHardware.Content = g.Type == GuestType.Qemu ? "Hardware" : "Resources";
        if (_tab == "options") _ = BuildOptionsAsync(g);
        if (_tab == "hardware") _ = BuildHardwareAsync(g);
        if (_tab == "backups") _ = BuildGuestBackupsAsync(g);
        TabCloudInit.Visibility = g.Type == GuestType.Qemu ? Visibility.Visible : Visibility.Collapsed;
        if (_tab == "cloudinit" && g.Type != GuestType.Qemu) SetTab("summary");
        if (_tab == "cloudinit") BuildCloudInit(g);
        if (_tab == "firewall") FirewallPanel.Content = FirewallView.Build($"{Pdc.Core.Api.PveClient.GuestPath(g)}/firewall", FirewallLevel.Guest);
        MenuTemplate.IsEnabled = !g.IsTemplate && !g.IsRunning;
        MenuMigrate.Visibility = _state.Nodes.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Every 2 s from the live timer: graphs and agent info every 30 s.</summary>
    private void OnLiveTick(Guest g)
    {
        MenuTemplate.IsEnabled = !g.IsTemplate && !g.IsRunning;
        MenuMigrate.Visibility = _state.Nodes.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (++_slowTick % 15 != 0) return;
        _ = LoadChartsAsync(g);
        _ = LoadAgentAsync(g);
        _ = LoadPendingAsync(g);
    }

    // ---------------------------------------------------------------- tabs

    private void Tab_Click(object sender, RoutedEventArgs e)
    {
        SetTab((string)((Button)sender).Tag);
        if (_tab == "options" && _selected is { } g) _ = BuildOptionsAsync(g);
        if (_tab == "hardware" && _selected is { } h) _ = BuildHardwareAsync(h);
        if (_tab == "backups" && _selected is { } bk) _ = BuildGuestBackupsAsync(bk);
        if (_tab == "cloudinit" && _selected is { } ci) BuildCloudInit(ci);
        if (_tab == "firewall" && _selected is { } fw) FirewallPanel.Content = FirewallView.Build($"{Pdc.Core.Api.PveClient.GuestPath(fw)}/firewall", FirewallLevel.Guest);
    }

    private void SetTab(string tab)
    {
        _tab = tab;
        SummaryPanel.Visibility = tab == "summary" ? Visibility.Visible : Visibility.Collapsed;
        OptionsPanel.Visibility = tab == "options" ? Visibility.Visible : Visibility.Collapsed;
        HardwarePanel.Visibility = tab == "hardware" ? Visibility.Visible : Visibility.Collapsed;
        BackupsPanel.Visibility = tab == "backups" ? Visibility.Visible : Visibility.Collapsed;
        CloudInitPanel.Visibility = tab == "cloudinit" ? Visibility.Visible : Visibility.Collapsed;
        FirewallPanel.Visibility = tab == "firewall" ? Visibility.Visible : Visibility.Collapsed;
        foreach (var chip in new[] { TabSummary, TabHardware, TabCloudInit, TabBackups, TabFirewall, TabOptions }) Highlight(chip, (string)chip.Tag == tab);
    }

    private static void Highlight(Button chip, bool on)
    {
        if (chip.Style == Application.Current.Resources["PdcTab"])
        {
            // Page tabs: accent text over a 2px accent underline.
            chip.Background = GuestRow.Res("PdcClearBrush");
            chip.BorderBrush = on ? GuestRow.Res("PdcAccentBrush") : GuestRow.Res("PdcClearBrush");
            chip.Foreground = on ? GuestRow.Res("PdcTextBrush") : GuestRow.Res("PdcTextSecondaryBrush");
            return;
        }
        chip.Background = on ? GuestRow.Res("PdcAccentSubtleBrush") : GuestRow.Res("PdcClearBrush");
        chip.Foreground = on ? GuestRow.Res("PdcAccentTextBrush") : GuestRow.Res("PdcTextBrush");
    }

    // ---------------------------------------------------------------- graphs

    private void EnsureCharts()
    {
        if (_cpuChart is not null) return;
        _cpuChart = new MiniChart { Title = "CPU" };
        _memChart = new MiniChart { Title = "Memory" };
        _netChart = new MiniChart { Title = "Network  (in / out)" };
        _diskChart = new MiniChart { Title = "Disk I/O  (read / write)" };
        // Two by two now the guest has a whole page.
        var grid = new Grid { ColumnSpacing = 16, RowSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var charts = new[] { _cpuChart, _memChart, _netChart, _diskChart };
        for (var i = 0; i < charts.Length; i++)
        {
            Grid.SetColumn(charts[i], i % 2);
            Grid.SetRow(charts[i], i / 2);
            grid.Children.Add(charts[i]);
        }
        ChartsPanel.Children.Add(grid);
    }

    private void Range_Click(object sender, RoutedEventArgs e)
    {
        _range = (string)((Button)sender).Tag;
        SetRangeChips();
        if (_selected is { } g) _ = LoadChartsAsync(g);
    }

    private void SetRangeChips()
    {
        foreach (var chip in new[] { RangeHour, RangeDay, RangeWeek, RangeMonth }) Highlight(chip, (string)chip.Tag == _range);
    }

    private async Task LoadChartsAsync(Guest g)
    {
        if (_state.Client is not { } client) return;
        IReadOnlyList<RrdPoint> pts;
        try { pts = await client.GetGuestRrdAsync(g, _range); }
        catch (Exception ex)
        {
            if (_selected?.VmId == g.VmId) { ChartsEmpty.Text = $"No history: {ex.Message}"; ChartsEmpty.Visibility = Visibility.Visible; }
            return;
        }
        if (_selected?.VmId != g.VmId || _cpuChart is null) return;
        var any = pts.Any(p => !double.IsNaN(p.Cpu));
        ChartsEmpty.Text = "No history yet. The node records a point every minute while the guest runs.";
        ChartsEmpty.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        foreach (var c in new[] { _cpuChart, _memChart!, _netChart!, _diskChart! }) c.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        if (!any) return;

        static double Last(IEnumerable<double> v) => v.Where(x => !double.IsNaN(x)).DefaultIfEmpty(double.NaN).Last();
        var cpu = pts.Select(p => p.Cpu * 100).ToList();
        var peak = cpu.Where(v => !double.IsNaN(v)).DefaultIfEmpty(0).Max();
        var times = pts.Select(p => p.Time).ToList();
        _cpuChart.Set($"now {Last(cpu):0.#}%  ·  peak {peak:0.#}%", 100, [(cpu, "PdcAccentBrush")]);
        _cpuChart.Hover(times, ("CPU", v => $"{v:0.#}%"));

        var mem = pts.Select(p => p.Mem).ToList();
        var maxMem = pts.Select(p => p.MaxMem).Where(v => !double.IsNaN(v)).DefaultIfEmpty(0).Max();
        _memChart!.Set($"{Fmt.Bytes((long)Last(mem))} of {Fmt.Bytes((long)maxMem)}", maxMem > 0 ? maxMem : null, [(mem, "PdcLxcBrush")]);
        _memChart.Hover(times, ("Used", v => Fmt.Bytes((long)v)));

        var nin = pts.Select(p => p.NetIn).ToList();
        var nout = pts.Select(p => p.NetOut).ToList();
        _netChart!.Set($"{Rate(Last(nin))} in  ·  {Rate(Last(nout))} out", null, [(nin, "PdcRunningBrush"), (nout, "PdcAccentBrush")]);
        _netChart.Hover(times, ("In ", Rate), ("Out", Rate));

        var dr = pts.Select(p => p.DiskRead).ToList();
        var dw = pts.Select(p => p.DiskWrite).ToList();
        _diskChart!.Set($"{Rate(Last(dr))} read  ·  {Rate(Last(dw))} write", null, [(dr, "PdcRunningBrush"), (dw, "PdcAccentBrush")]);
        _diskChart.Hover(times, ("Read ", Rate), ("Write", Rate));
    }

    private static string Rate(double bytesPerSecond) => double.IsNaN(bytesPerSecond) ? "–" : $"{Fmt.Bytes((long)bytesPerSecond)}/s";

    // ---------------------------------------------------------------- guest agent

    private async Task LoadAgentAsync(Guest g)
    {
        if (_state.Client is not { } client || g.Type != GuestType.Qemu || !g.IsRunning)
        {
            AgentPanel.Visibility = Visibility.Collapsed;
            return;
        }
        var info = await client.GetAgentInfoAsync(g);
        if (_selected?.VmId != g.VmId) return;
        AgentPanel.Visibility = Visibility.Visible;
        if (info is null)
        {
            AgentOs.Text = "Not answering";
            AgentDetail.Text = "Install qemu-guest-agent in the VM (virtio-win tools on Windows) and turn the agent on under Options.";
            return;
        }
        AgentOs.Text = info.OsName ?? "Unknown OS";
        var lines = new List<string>();
        if (info.HostName is { } h) lines.Add($"hostname  {h}");
        if (info.KernelRelease is { } k) lines.Add($"kernel    {k}");
        if (info.Ips.Count > 0) lines.Add($"ip        {string.Join(", ", info.Ips)}");
        AgentDetail.Text = string.Join("\n", lines);
    }

    // ---------------------------------------------------------------- pending changes

    private async Task LoadPendingAsync(Guest g)
    {
        if (_state.Client is not { } client) return;
        IReadOnlyList<PendingChange> pending;
        try { pending = await client.GetPendingAsync(g); }
        catch { return; }
        if (_selected?.VmId != g.VmId) return;
        PendingBadge.Visibility = pending.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        PendingText.Text = pending.Count == 1 ? "1 change after reboot" : $"{pending.Count} changes after reboot";
        ToolTipService.SetToolTip(PendingBadge, string.Join("\n", pending.Select(p =>
            p.IsDelete ? $"{p.Key}: removed" : $"{p.Key}: {p.Current ?? "(none)"} → {p.Pending}")));
    }

    // ---------------------------------------------------------------- options

    private async Task BuildOptionsAsync(Guest g)
    {
        if (_state.Client is not { } client) return;
        OptionsPanel.Children.Clear();
        OptionsPanel.Children.Add(new ProgressRing { IsActive = true, Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Left });
        Dictionary<string, string> cfg;
        try { cfg = await client.GetConfigAsync(g); }
        catch (Exception ex)
        {
            OptionsPanel.Children.Clear();
            OptionsPanel.Children.Add(new TextBlock { Text = ex.Message, TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["PdcLabel"] });
            return;
        }
        if (_selected?.VmId != g.VmId) return;
        var o = _options = GuestOptions.FromConfig(g.Type, cfg);
        OptionsPanel.Children.Clear();

        var label = (Style)Application.Current.Resources["PdcLabel"];
        StackPanel Section(string title)
        {
            var sp = new StackPanel { Spacing = 8 };
            sp.Children.Add(new TextBlock { Text = title, Style = (Style)Application.Current.Resources["PdcCaps"] });
            OptionsPanel.Children.Add(sp);
            return sp;
        }
        ToggleSwitch Toggle(Panel into, string header, bool on, string? hint = null)
        {
            var t = new ToggleSwitch { Header = header, IsOn = on, OnContent = "On", OffContent = "Off" };
            into.Children.Add(t);
            if (hint is not null) into.Children.Add(new TextBlock { Text = hint, Style = label, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, -6, 0, 0) });
            return t;
        }
        NumberBox Num(string header, int? value, string placeholder) => new()
        {
            Header = header, Value = value ?? double.NaN, PlaceholderText = placeholder, Minimum = 0,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden, MinWidth = 110,
        };

        // Startup
        var start = Section("STARTUP");
        var onboot = Toggle(start, "Start when the host boots", o.OnBoot);
        var order = Num("Order", o.StartupOrder, "any");
        var up = Num("Wait after start (s)", o.StartupUp, "0");
        var down = Num("Shutdown timeout (s)", o.StartupDown, "default");
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        row.Children.Add(order); row.Children.Add(up); row.Children.Add(down);
        start.Children.Add(row);
        start.Children.Add(new TextBlock { Text = "Lower order starts first and stops last.", Style = label, FontSize = 12 });

        // General
        var general = Section("GENERAL");
        var protection = Toggle(general, "Protection", o.Protection, "Blocks deleting this guest (and its disks) until turned off.");
        var tags = new TextBox { Header = "Tags", Text = string.Join(", ", o.Tags), PlaceholderText = "web, prod" };
        general.Children.Add(tags);
        var notes = new TextBox { Header = "Notes", AcceptsReturn = true, Text = o.Notes, TextWrapping = TextWrapping.Wrap, MinHeight = 90, MaxHeight = 220 };
        ScrollViewer.SetVerticalScrollBarVisibility(notes, ScrollBarVisibility.Auto);
        general.Children.Add(notes);
        general.Children.Add(new TextBlock { Text = "Shown on the guest's Summary in the web UI (Markdown).", Style = label, FontSize = 12 });

        ToggleSwitch? agent = null, nesting = null, keyctl = null, fuse = null;
        ComboBox? osType = null;
        CheckBox[] hotplug = [];
        if (g.Type == GuestType.Qemu)
        {
            var vm = Section("VM");
            agent = Toggle(vm, "QEMU guest agent", o.Agent, "Lets the node read IPs, freeze filesystems for backups and shut down cleanly. The agent must also be installed in the guest. Takes effect after a full stop and start.");
            osType = new ComboBox { Header = "OS type", MinWidth = 280 };
            foreach (var (value, text) in OsTypes) osType.Items.Add(new ComboBoxItem { Content = text, Tag = value });
            osType.SelectedItem = osType.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == o.OsType);
            vm.Children.Add(osType);
            string[] current = o.Hotplug.Length == 0 ? ["network", "disk", "usb"] : o.Hotplug.Split(',');
            if (o.Hotplug == "0") current = [];
            if (o.Hotplug == "1") current = ["network", "disk", "usb"];
            vm.Children.Add(new TextBlock { Text = "Hotplug", Style = label });
            var hp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            hotplug = new[] { "disk", "network", "usb", "memory", "cpu" }.Select(k => new CheckBox { Content = k, Tag = k, IsChecked = current.Contains(k), MinWidth = 90 }).ToArray();
            foreach (var cb in hotplug) hp.Children.Add(cb);
            vm.Children.Add(hp);
        }
        else
        {
            var ct = Section("CONTAINER");
            ct.Children.Add(new TextBlock { Text = o.Unprivileged ? "Unprivileged container" : "Privileged container", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            nesting = Toggle(ct, "Nesting", o.Nesting, "Needed for Docker, systemd features and other containers inside.");
            keyctl = Toggle(ct, "keyctl", o.Keyctl, "Needed for Docker in unprivileged containers.");
            fuse = Toggle(ct, "FUSE", o.Fuse, "Allows FUSE filesystems such as sshfs or rclone mounts.");
            ct.Children.Add(new TextBlock { Text = "Feature changes apply after the container restarts.", Style = label, FontSize = 12 });
        }

        var status = new TextBlock { Style = label, TextWrapping = TextWrapping.Wrap };
        var save = new Button { Style = (Style)Application.Current.Resources["PdcPrimaryButton"], Content = "Save changes" };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(0, 4, 0, 0) };
        actions.Children.Add(save);
        actions.Children.Add(status);
        OptionsPanel.Children.Add(actions);

        save.Click += async (_, _) =>
        {
            static int? N(NumberBox n) => double.IsNaN(n.Value) ? null : (int)n.Value;
            o.OnBoot = onboot.IsOn;
            o.StartupOrder = N(order); o.StartupUp = N(up); o.StartupDown = N(down);
            o.Protection = protection.IsOn;
            o.Tags = tags.Text.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries).ToList();
            o.Notes = Ui.Lines(notes.Text);
            if (agent is not null) o.Agent = agent.IsOn;
            if (osType?.SelectedItem is ComboBoxItem os) o.OsType = (string)os.Tag;
            if (hotplug.Length > 0)
            {
                var on = hotplug.Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToList();
                var def = on.Count == 3 && on.Contains("disk") && on.Contains("network") && on.Contains("usb");
                o.Hotplug = def && o.Hotplug.Length == 0 ? "" : on.Count == 0 ? "0" : string.Join(',', on);
            }
            if (nesting is not null) { o.Nesting = nesting.IsOn; o.Keyctl = keyctl!.IsOn; o.Fuse = fuse!.IsOn; }

            var changes = o.Changes();
            if (changes.Count == 0) { status.Text = "Nothing to save."; return; }
            save.IsEnabled = false;
            status.Text = "Saving…";
            try
            {
                await client.SetConfigAsync(g, changes);
                _state.Info(g.DisplayName, "Options saved");
                await LoadPendingAsync(g);
                await _state.RefreshAsync(); // tags and protection show in the list
                if (_selected?.VmId == g.VmId) await BuildOptionsAsync(g);
            }
            catch (Exception ex)
            {
                status.Text = ex.Message.Contains("digest", StringComparison.OrdinalIgnoreCase)
                    ? "Someone else changed this guest's settings meanwhile. Reloaded: check and save again."
                    : ex.Message;
                save.IsEnabled = true;
                if (ex.Message.Contains("digest", StringComparison.OrdinalIgnoreCase)) await BuildOptionsAsync(g);
            }
        };
    }

    // ---------------------------------------------------------------- template

    private async void Template_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is not { } g) return;
        if (g.IsRunning) { _state.Error("Convert to template", "Stop the guest first."); return; }
        if (!await Dialogs.ConfirmAsync(XamlRoot, $"Convert {g.DisplayName} to a template?",
                "A template can't be started or changed any more; you clone new guests from it instead. This can't be undone (clone it back to a normal guest if needed).",
                "Convert", destructive: true)) return;
        await _state.RunTaskAsync($"Convert {g.DisplayName} to template", c => c.ConvertToTemplateAsync(g));
    }
}
