using System.Net;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Api;
using Pdc.Core.Docker;
using Pdc.Core.Models;
using static Pdc.App.Views.DockerUi;

namespace Pdc.App.Views;

/// <summary>The set-up screen (sensible answers already filled in) and the progress screen.</summary>
public sealed partial class DockerPage
{
    private async void BuildSetUp(string? onNode = null)
    {
        _banner.Title = "Set up Docker";
        _banner.Subtitle = "One click makes a small VM with Docker on it. After that, manage your containers from here.";
        _banner.Actions = Buttons(
            Ui.Button("Use a machine I already have…", () => { Add(View.Own); return Task.CompletedTask; }, tip: "A VM, container or other computer that already runs Docker"),
            _adding is null ? null : Ui.Button("Cancel", () => { Add(null); return Task.CompletedTask; }));
        var ring = Ui.Ring();
        Body.Children.Add(ring);
        try
        {
            var form = await SetUpFormAsync(onNode);
            if (_view != View.SetUp || !Body.Children.Contains(ring)) return; // moved on while loading
            Body.Children.Remove(ring);
            Body.Children.Add(form);
        }
        catch (Exception ex)
        {
            if (!Body.Children.Remove(ring)) return;
            Message("Couldn't read what this host has", ex.Message, Ui.Button("Try again", () => { _view = View.None; Update(); return Task.CompletedTask; }, primary: true));
        }
    }

    private async Task<FrameworkElement> SetUpFormAsync(string? onNode)
    {
        var client = _state.Client!;
        var nodes = _state.Nodes.Where(n => n.IsOnline).ToList();
        if (nodes.Count == 0) nodes = (await client.GetNodesAsync()).Where(n => n.IsOnline).ToList();
        var node = nodes.FirstOrDefault(n => n.Name == onNode) ?? nodes.FirstOrDefault() ?? throw new InvalidOperationException("No host is online.");

        // Everything it asks the host, at the same time.
        var storagesT = DockerStorage.LoadAsync(client, node.Name);
        var importsT = client.GetStoragesAsync(node.Name, "import");
        var allT = client.GetStoragesAsync(node.Name);
        var netsT = client.GetRowsAsync($"nodes/{node.Name}/network");
        var jobsT = client.GetBackupJobsAsync();
        var idT = client.GetNextIdAsync();
        await Task.WhenAll(storagesT, importsT, allT, netsT, idT);
        IReadOnlyList<BackupJob> jobs = [];
        try { jobs = await jobsT; } catch (PveApiException) { /* not allowed to see them */ }

        var storages = await storagesT;
        var bridges = (await netsT).Where(n => n.Get("type") is "bridge" or "OVSBridge").OrderBy(n => n.Get("iface") == "vmbr0" ? 0 : 1).ThenBy(n => n.Get("iface")).ToList();
        var imports = await importsT;
        var importTo = imports.OrderByDescending(s => s.Avail).FirstOrDefault();
        var enableImport = importTo is null;
        importTo ??= (await allT).Where(s => s.Type is "dir" or "nfs" or "cifs").OrderBy(s => s.Storage == "local" ? 0 : 1).FirstOrDefault();

        string? cannot = storages.Count == 0 ? "No storage on this host accepts VM disks."
            : bridges.Count == 0 ? "This host has no network bridge for the VM to use."
            : importTo is null ? "No storage can hold the Debian image. It needs a folder, NFS or SMB storage."
            : !_state.Tools.HasSsh ? "Windows' OpenSSH client is missing. Add it in Windows Settings, under Optional features."
            : null;
        var spare = DockerAdvice.SpareMemoryGb(node.MaxMem, _state.Guests.Where(g => g.Node == node.Name && g.IsRunning).Select(g => g.MaxMem));

        // ------------------------------------------------ the machine
        var name = new TextBox { Header = "Name", Text = FreeName(), CornerRadius = new CornerRadius(6) };
        var cores = Number("Cores", Math.Min(2, Math.Max(1, node.MaxCpu)), 1, Math.Max(1, node.MaxCpu));
        var memory = Number("Memory (GB)", 4, 2, Math.Max(2, node.MaxMem >> 30));
        var disk = Number("Disk (GB)", 40, 10, 64000, 10);
        var row = new Grid { ColumnSpacing = 12 };
        foreach (var width in new[] { 2.2, 1, 1, 1 }) row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width, GridUnitType.Star) });
        foreach (var (c, i) in new FrameworkElement[] { name, cores, memory, disk }.Select((c, i) => (c, i))) { Grid.SetColumn(c, i); row.Children.Add(c); }
        var machine = Stacked(12, row, Ui.Label("A good start for 10 to 15 small containers. PDC tells you when it needs more, and one click adds it.", 12));
        if (nodes.Count > 1)
        {
            var nodeBox = new ComboBox { Header = "Host", HorizontalAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(6) };
            foreach (var n in nodes) nodeBox.Items.Add(n.Name);
            nodeBox.SelectedItem = node.Name;
            nodeBox.SelectionChanged += (_, _) =>
            {
                while (Body.Children.Count > 1) Body.Children.RemoveAt(1);
                BuildSetUp(nodeBox.SelectedItem as string);
            };
            machine.Children.Insert(0, nodeBox);
        }
        var tight = Ui.Label("", 12);
        tight.Foreground = Ui.Brush("PdcLxcBrush");
        void CheckRoom()
        {
            var want = double.IsNaN(memory.Value) ? 0 : memory.Value;
            tight.Text = want > spare ? $"If every running guest used all the memory it's allowed, {node.Name} would have {spare} GB left for this. It will still work, but keep an eye on it." : "";
            tight.Visibility = tight.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        memory.ValueChanged += (_, _) => CheckRoom();
        CheckRoom();
        machine.Children.Add(tight);

        // ------------------------------------------------ where its disk goes
        var chosen = storages.FirstOrDefault();
        var places = new StackPanel { Spacing = 8 };
        var cards = new List<(Border Card, RadioButton Radio, StorageChoice S)>();
        foreach (var s in storages)
        {
            var g = new Grid { ColumnSpacing = 14 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
            var best = s == storages[0] && storages.Count > 1 ? " · best choice" : "";
            g.Children.Add(Stacked(1, Ui.Strong(s.Info.Storage, 13), Ui.Label(s.Describe + best, 12)));
            var used = Bar(Fmt.Percent(s.Info.Total - s.Info.Avail, s.Info.Total), "PdcStoppedBrush", height: 5);
            Grid.SetColumn(used, 1);
            g.Children.Add(used);
            var free = Text($"{Fmt.Bytes(s.Info.Avail)} free", size: 12, mono: true);
            free.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(free, 2);
            g.Children.Add(free);
            var radio = new RadioButton { Content = g, GroupName = "docker-disk", HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center };
            var card = new Border { Child = radio, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(12, 5, 14, 5) };
            radio.Checked += (_, _) =>
            {
                chosen = s;
                foreach (var c in cards)
                {
                    c.Card.BorderBrush = Ui.Brush(c.S == s ? "PdcAccentBrush" : "PdcBorderBrush");
                    c.Card.Background = Ui.Brush(c.S == s ? "PdcAccentSubtleBrush" : "PdcBgBrush");
                }
            };
            cards.Add((card, radio, s));
            places.Children.Add(card);
        }
        foreach (var c in cards) { c.Card.BorderBrush = Ui.Brush("PdcBorderBrush"); c.Card.Background = Ui.Brush("PdcBgBrush"); }
        if (cards.Count > 0) cards[0].Radio.IsChecked = true;

        var second = new CheckBox { Content = "Add a second disk for bulky data" };
        var dataStorage = Combo("Goes on", storages.Select(s => (s.Info.Storage, $"{s.Info.Storage} ({s.Describe}, {Fmt.Bytes(s.Info.Avail)} free)")));
        // Bulky things suit another drive than the machine's own: the one with the most room.
        if (storages.Count > 1) dataStorage.SelectedIndex = storages.Select((s, i) => (s, i)).Skip(1).MaxBy(x => x.s.Info.Avail).i;
        var dataSize = Number("Size (GB)", 200, 10, 64000, 50);
        var dataBackup = new CheckBox { Content = "Include it in backups" };
        var dataRow = new Grid { ColumnSpacing = 12 };
        dataRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        dataRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        dataRow.Children.Add(dataStorage);
        Grid.SetColumn(dataSize, 1);
        dataRow.Children.Add(dataSize);
        var dataPanel = Stacked(8, dataRow, dataBackup, Ui.Label("Left out by default, because media usually makes backups huge. Tick it if what you keep there can't be replaced.", 12));
        dataPanel.Margin = new Thickness(28, 0, 0, 0);
        dataPanel.Visibility = Visibility.Collapsed;
        second.Click += (_, _) => dataPanel.Visibility = second.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        places.Children.Add(Tick(second, "For media or downloads. Containers see it at /data."));
        places.Children.Add(dataPanel);

        // ------------------------------------------------ looked after for you
        var boot = new CheckBox { Content = "Start when the host boots", IsChecked = true };
        var care = new StackPanel { Spacing = 10 };
        care.Children.Add(Tick(boot, "Your containers come back by themselves after a power cut."));

        var choices = BackupChoice.For(jobs, (await allT).Where(s => s.Content.Split(',').Contains("backup")).Select(s => s.Storage).ToList(), await idT, node.Name);
        var backup = new CheckBox { Content = "Back it up", IsChecked = choices.Count > 0, IsEnabled = choices.Count > 0 };
        var backupBox = Combo(null, choices.Select(c => (c.Value, c.Label)));
        var backupText = Ui.Label("", 12);
        void ShowBackup()
        {
            var on = backup.IsChecked == true;
            backupBox.Visibility = on && choices.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            backupText.Text = choices.Count == 0 ? "No storage on this host holds backups, so there's nowhere to put them."
                : on ? choices.First(c => c.Value == Picked(backupBox)).Explain
                : "Nothing will back this VM up. You can add it to a job later, on the Backups page.";
        }
        backup.Click += (_, _) => ShowBackup();
        backupBox.SelectionChanged += (_, _) => ShowBackup();
        ShowBackup();
        var backupParts = Stacked(6, backupText, backupBox);
        backupParts.Margin = new Thickness(28, -4, 0, 0);
        care.Children.Add(Stacked(0, backup, backupParts));

        var dhcp = new CheckBox { Content = "Get an address automatically", IsChecked = true };
        var bridgeBox = Combo("Network", bridges.Select(b => (b["iface"], b["iface"] + (b.Get("comments").Trim() is { Length: > 0 } c ? $" ({c})" : ""))));
        var address = new TextBox { Header = "Address", PlaceholderText = "192.168.1.45/24", CornerRadius = new CornerRadius(6) };
        var gateway = new TextBox { Header = "Gateway", CornerRadius = new CornerRadius(6) };
        void FillGateway() => gateway.Text = bridges.FirstOrDefault(b => b["iface"] == Picked(bridgeBox))?.Get("gateway") ?? "";
        FillGateway();
        bridgeBox.SelectionChanged += (_, _) => FillGateway();
        bridgeBox.Visibility = bridges.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        var fixedPanel = Stacked(8, address, gateway);
        fixedPanel.Visibility = Visibility.Collapsed;
        dhcp.Click += (_, _) => fixedPanel.Visibility = dhcp.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
        var netParts = Stacked(8, fixedPanel, bridgeBox);
        netParts.Margin = new Thickness(28, 0, 0, 0);
        care.Children.Add(Stacked(6, Tick(dhcp, "Untick to set a fixed one."), netParts));

        // ------------------------------------------------ what happens next
        var next = new StackPanel { Spacing = 9 };
        var steps = new[]
        {
            "Makes a private key, kept in Windows",
            enableImport && importTo is not null ? $"Lets storage \"{importTo.Storage}\" hold disk images (this setting stays on), then downloads Debian 13" : "Downloads Debian 13, just this once",
            "Creates and starts the VM",
            "Installs Docker and Compose",
            "Runs a quick test, then you're in",
        };
        for (var i = 0; i < steps.Length; i++)
        {
            var g = new Grid { ColumnSpacing = 10 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var n = Text($"{i + 1}", "PdcAccentTextBrush", mono: true);
            n.VerticalAlignment = VerticalAlignment.Top;
            g.Children.Add(n);
            var t = new TextBlock { Text = steps[i], FontSize = 13, TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(t, 1);
            g.Children.Add(t);
            next.Children.Add(g);
        }

        // ------------------------------------------------ go
        var problem = Ui.Label(cannot ?? "", 13);
        problem.Foreground = Ui.Brush("PdcDangerBrush");
        problem.Visibility = cannot is null ? Visibility.Collapsed : Visibility.Visible;
        var go = new Button { Content = "Set up Docker", Style = Ui.Style("PdcPrimaryButton"), HorizontalAlignment = HorizontalAlignment.Left, IsEnabled = cannot is null };
        go.Click += (_, _) =>
        {
            var fixedIp = dhcp.IsChecked != true;
            var wrong = !Regex.IsMatch(name.Text.Trim(), "^[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?$") ? "The name can only have letters, numbers and dashes."
                : double.IsNaN(cores.Value) || double.IsNaN(memory.Value) || double.IsNaN(disk.Value) ? "Fill in cores, memory and disk."
                : disk.Value > (chosen!.Info.Avail >> 30) ? $"{chosen.Info.Storage} only has {Fmt.Bytes(chosen.Info.Avail)} free."
                : second.IsChecked == true && double.IsNaN(dataSize.Value) ? "Fill in the second disk's size."
                : second.IsChecked == true && dataSize.Value + (Picked(dataStorage) == chosen.Info.Storage ? disk.Value : 0) > (storages.First(s => s.Info.Storage == Picked(dataStorage)).Info.Avail >> 30) ? "The second disk doesn't fit on that storage."
                : fixedIp && !IsCidr(address.Text) ? "Write the address with its network size, like 192.168.1.45/24."
                : fixedIp && !IPAddress.TryParse(gateway.Text.Trim(), out _) ? "Fill in the gateway. It's usually your router, like 192.168.1.1."
                : null;
            problem.Text = wrong ?? "";
            problem.Visibility = wrong is null ? Visibility.Collapsed : Visibility.Visible;
            if (wrong is not null) return;
            if (Docker.WhyNotSwitch is { } busy) { problem.Text = busy; problem.Visibility = Visibility.Visible; return; }
            Docker.BeginSetup(new DockerSetupOptions
            {
                Name = name.Text.Trim(), Node = node.Name, Cores = (int)cores.Value, MemoryGb = (int)memory.Value, DiskGb = (int)disk.Value,
                Storage = chosen!.Info.Storage, Bridge = Picked(bridgeBox)!, StartOnBoot = boot.IsChecked == true,
                DataStorage = second.IsChecked == true ? Picked(dataStorage) : null, DataGb = second.IsChecked == true ? (int)dataSize.Value : 0, BackUpData = dataBackup.IsChecked == true,
                StaticAddress = fixedIp ? address.Text.Trim() : null, Gateway = fixedIp ? gateway.Text.Trim() : null,
                ImageStorage = importTo!.Storage, EnableImport = enableImport,
                Backup = backup.IsChecked == true ? Picked(backupBox) ?? "" : "",
            });
        };
        var goRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        goRow.Children.Add(go);
        goRow.Children.Add(Text("Usually takes two or three minutes", "PdcTextSecondaryBrush", 12));

        return Columns(1.45, 1,
            Stacked(16, Card("The machine", machine), Card("Where its disk goes", places)),
            Stacked(16, Card("Looked after for you", care), Card("What happens next", next), problem, goRow));
    }

    private static bool IsCidr(string s) =>
        s.Trim().Split('/') is [var ip, var bits] && IPAddress.TryParse(ip, out var a) && a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
        && ip.Count(c => c == '.') == 3 && int.TryParse(bits, out var b) && b is > 0 and < 32;

    private static NumberBox Number(string header, double value, double min, double max, double step = 1) => new()
    {
        Header = header, Value = value, Minimum = min, Maximum = max, SmallChange = step,
        SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden, CornerRadius = new CornerRadius(6),
    };

    private static ComboBox Combo(string? header, IEnumerable<(string Value, string Label)> items)
    {
        var c = new ComboBox { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(6) };
        foreach (var (v, l) in items) c.Items.Add(new ComboBoxItem { Content = l, Tag = v });
        if (c.Items.Count > 0) c.SelectedIndex = 0;
        return c;
    }

    private static string? Picked(ComboBox c) => (c.SelectedItem as ComboBoxItem)?.Tag as string;

    private static StackPanel Tick(CheckBox box, string explain)
    {
        var t = Ui.Label(explain, 12);
        t.Margin = new Thickness(28, -4, 0, 0);
        return Stacked(0, box, t);
    }

    // ---------------------------------------------------------------- progress

    private StackPanel _steps = new();
    private TextBlock _details = new();
    private ScrollViewer _detailsScroll = new();
    private string _stepsShown = "";
    private int _linesShown;

    private void BuildProgress()
    {
        _stepsShown = "";
        _linesShown = -1;
        _steps = new StackPanel();
        _details = new TextBlock { Style = Ui.Style("PdcMono"), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Padding = new Thickness(0, 0, 14, 0) };
        _detailsScroll = new ScrollViewer { Content = _details, Height = 230 };
        Body.Children.Add(Columns(1.45, 1,
            Card("Progress", _steps),
            Stacked(16,
                Card("Details", new Border { Background = Ui.Brush("PdcBgBrush"), CornerRadius = new CornerRadius(6), Padding = new Thickness(12), Child = _detailsScroll }),
                Card("If something goes wrong", Stacked(8,
                    new TextBlock { Text = "PDC stops at that step and says why. You can try it again from there, or delete the half-built VM and start over.", FontSize = 13, TextWrapping = TextWrapping.Wrap },
                    Ui.Label("Closing PDC is fine too. It offers to carry on next time.", 12))))));
    }

    private void UpdateProgress()
    {
        var m = Docker.Machine!;
        if (_linesShown != Docker.Lines.Count)
        {
            _linesShown = Docker.Lines.Count;
            _details.Text = _linesShown == 0 ? "Nothing to show yet." : string.Join("\n", Docker.Lines.TakeLast(150));
            DispatcherQueue.TryEnqueue(() => { _detailsScroll.UpdateLayout(); _detailsScroll.ChangeView(null, _detailsScroll.ScrollableHeight, null, true); });
        }

        var failed = Docker.SetupFailure;
        var doing = Docker.SettingUp ? Docker.Setup?.Doing ?? "" : "";
        var sig = $"{m.StepsDone}|{Docker.SettingUp}|{failed}|{doing}|{m.VmId}|{m.Address}";
        if (sig == _stepsShown) return;
        _stepsShown = sig;

        var o = m.Setup;
        var at = Math.Min(m.StepsDone, DockerSetup.Steps.Count - 1);
        _banner.Title = Docker.SettingUp ? "Setting up Docker" : "Docker isn't set up yet";
        _banner.Subtitle = Docker.SettingUp ? $"Step {at + 1} of {DockerSetup.Steps.Count}. You can carry on using PDC while this runs."
            : failed is not null ? $"It stopped at step {at + 1} of {DockerSetup.Steps.Count}. Nothing is lost." : "Set-up was interrupted. PDC can carry on where it left off.";
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (Docker.Machines.Count > 1 && !Docker.SettingUp) actions.Children.Add(MachinesMenu());
        if (m.VmId > 0 && m.StepsDone >= 3) actions.Children.Add(OpenVm());
        if (Docker.SettingUp) actions.Children.Add(Ui.Button("Stop set-up", StopAsync));
        else
        {
            actions.Children.Add(Ui.Button(m.VmId > 0 ? "Delete the VM" : "Start over", UndoAsync, danger: m.VmId > 0));
            actions.Children.Add(Ui.Button(failed is null ? "Carry on" : "Try again", () => { Docker.ContinueSetup(); return Task.CompletedTask; }, primary: true));
        }
        _banner.Actions = actions;

        // What each step says once it's done.
        (string Title, string Sub)[] done =
        [
            ("Private key made", "Kept in Windows Credential Manager"),
            ("Debian 13 downloaded", $"Saved on {o.ImageStorage}, so next time is quicker"),
            ($"VM {m.VmId} created and started", $"{o.Cores} core{(o.Cores == 1 ? "" : "s")}, {o.MemoryGb} GB memory, {o.DiskGb} GB on {o.Storage}"),
            ("Address found", m.Address ?? ""),
            ("Docker installed", "Docker Engine, Compose and the guest agent"),
            ("Test container ran", ""),
            ("Backups sorted", m.BackupNote ?? ""),
        ];
        _steps.Children.Clear();
        for (var i = 0; i < DockerSetup.Steps.Count; i++)
        {
            var isDone = i < m.StepsDone;
            var now = i == at && !isDone;
            var bad = now && failed is not null;
            var g = new Grid { ColumnSpacing = 14, Padding = new Thickness(0, 11, 0, 11), BorderBrush = Ui.Brush("PdcBorderBrush"), BorderThickness = new Thickness(0, 0, 0, i < DockerSetup.Steps.Count - 1 ? 1 : 0) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.Children.Add(now && Docker.SettingUp
                ? new ProgressRing { IsActive = true, Width = 18, Height = 18 }
                : new FontIcon { Glyph = isDone ? "\uE930" : bad ? "\uEA39" : "\uEA3A", FontSize = 18, Foreground = Ui.Brush(isDone ? "PdcRunningBrush" : bad ? "PdcDangerBrush" : "PdcStoppedBrush") });
            var text = Stacked(1, Text(isDone ? done[i].Title : DockerSetup.Steps[i], isDone || now ? "PdcTextBrush" : "PdcTextSecondaryBrush", 14));
            var sub = isDone ? done[i].Sub : bad ? failed! : now && Docker.SettingUp ? doing : "";
            if (sub.Length > 0)
            {
                var l = Ui.Label(sub, 12);
                if (bad) { l.Foreground = Ui.Brush("PdcDangerBrush"); l.IsTextSelectionEnabled = true; }
                text.Children.Add(l);
            }
            text.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(text, 1);
            g.Children.Add(text);
            var state = Text(isDone ? "Done" : bad ? "Stopped" : now && Docker.SettingUp ? "Working…" : "Waiting",
                isDone ? "PdcRunningBrush" : bad ? "PdcDangerBrush" : now && Docker.SettingUp ? "PdcAccentTextBrush" : "PdcTextSecondaryBrush", 12);
            Grid.SetColumn(state, 2);
            g.Children.Add(state);
            _steps.Children.Add(g);
        }
    }

    private async Task StopAsync()
    {
        var dlg = Dialogs.Create(XamlRoot, "Stop setting up Docker?",
            new TextBlock { Text = "You can stop here and carry on later, or delete what's been made so far and start over.", TextWrapping = TextWrapping.Wrap },
            "Stop for now", "Keep going");
        dlg.SecondaryButtonText = "Delete the VM";
        dlg.DefaultButton = ContentDialogButton.Close;
        var r = await dlg.ShowAsync();
        if (r == ContentDialogResult.Primary) Docker.StopSetup();
        else if (r == ContentDialogResult.Secondary && Docker.Machine is { Ready: false }) await Dialogs.WhileWorkingAsync(XamlRoot, "Tidying up", "Deleting the half-built VM…", Docker.UndoSetupAsync());
    }

    private async Task UndoAsync()
    {
        var vm = Docker.Machine!.VmId;
        if (vm > 0 && !await Dialogs.ConfirmAsync(XamlRoot, $"Delete VM {vm} and start over?",
                "This removes the half-built Docker VM and its disks. It has none of your data on it yet. The Debian image stays for next time.", "Delete the VM", destructive: true)) return;
        await Dialogs.WhileWorkingAsync(XamlRoot, "Tidying up", vm > 0 ? $"Deleting VM {vm}…" : "Starting over…", Docker.UndoSetupAsync());
    }
}
