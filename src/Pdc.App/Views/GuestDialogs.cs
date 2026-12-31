using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Models;

namespace Pdc.App.Views;

/// <summary>Create / clone / snapshot / resources / delete dialogs, built in code.</summary>
public static partial class GuestDialogs
{
    private static AppState State => AppState.Current;

    // ---------------------------------------------------------------- small form helpers

    private static ComboBox Combo(string header) => new() { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch };

    private static NumberBox Num(string header, double value, double min, double max) => new()
    {
        Header = header, Value = value, Minimum = min, Maximum = max,
        SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden,
    };

    private static Grid Row(params FrameworkElement[] items)
    {
        var g = new Grid { ColumnSpacing = 10 };
        for (var i = 0; i < items.Length; i++)
        {
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(items[i], i);
            g.Children.Add(items[i]);
        }
        return g;
    }

    private static TextBlock ErrorLine() => new()
    {
        Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["PdcDangerBrush"],
        TextWrapping = TextWrapping.Wrap,
        Visibility = Visibility.Collapsed,
    };

    private static ContentDialog FormDialog(XamlRoot root, string title, Panel form, string primary)
    {
        var dlg = Dialogs.Create(root, title, new ScrollViewer { Content = form, MaxHeight = 620, Padding = new Thickness(0, 0, 14, 0) }, primary);
        dlg.Resources["ContentDialogMaxWidth"] = 720.0;
        form.MinWidth = 560;
        return dlg;
    }

    private static int I(NumberBox n) => double.IsNaN(n.Value) ? 0 : (int)n.Value;

    internal static string? DefaultSshKey()
    {
        var ssh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        foreach (var name in new[] { "id_ed25519.pub", "id_ecdsa.pub", "id_rsa.pub" })
        {
            var f = Path.Combine(ssh, name);
            if (File.Exists(f)) return File.ReadAllText(f).Trim();
        }
        return null;
    }

    private static void FillNodes(ComboBox box, string? preferred = null)
    {
        box.Items.Clear();
        foreach (var n in State.Nodes.Where(n => n.IsOnline)) box.Items.Add(n.Name);
        box.SelectedItem = preferred is not null && box.Items.Contains(preferred) ? preferred : box.Items.FirstOrDefault();
    }

    private static void Fill(ComboBox box, IEnumerable<string> items, string? preferred = null)
    {
        var keep = preferred ?? box.SelectedItem as string;
        box.Items.Clear();
        foreach (var i in items) box.Items.Add(i);
        box.SelectedItem = keep is not null && box.Items.Contains(keep) ? keep : box.Items.FirstOrDefault();
    }

    private static async Task<List<string>> ContentAcrossStorages(string node, string content)
    {
        var client = State.Client!;
        var result = new List<string>();
        foreach (var s in await client.GetStoragesAsync(node, content))
        {
            try { result.AddRange((await client.GetStorageContentAsync(node, s.Storage, content)).Select(i => i.VolId)); }
            catch { /* storage offline */ }
        }
        return result;
    }

    // ---------------------------------------------------------------- create LXC

    public static async Task CreateLxcAsync(XamlRoot root)
    {
        if (State.Client is not { } client) return;
        var node = Combo("Node");
        var id = Num("CT ID", 100, 100, 999_999_999);
        var hostname = new TextBox { Header = "Hostname", PlaceholderText = "dns-01" };
        var template = Combo("Template");
        var storage = Combo("Root disk storage");
        var disk = Num("Disk (GiB)", 8, 1, 65536);
        var cores = Num("Cores", 1, 1, 512);
        var memory = Num("Memory (MiB)", 512, 16, 4_194_304);
        var swap = Num("Swap (MiB)", 512, 0, 4_194_304);
        var bridge = Combo("Bridge");
        var ip = new TextBox { Header = "IPv4", Text = "dhcp", PlaceholderText = "dhcp or 192.168.1.50/24" };
        var gw = new TextBox { Header = "Gateway", PlaceholderText = "192.168.1.1 (static only)" };
        var password = new PasswordBox { Header = "Root password" };
        var keys = new TextBox { Header = "SSH public key(s)", AcceptsReturn = true, Text = DefaultSshKey() ?? "", TextWrapping = TextWrapping.Wrap, MinHeight = 64 };
        var unpriv = new CheckBox { Content = "Unprivileged container", IsChecked = true };
        var nesting = new CheckBox { Content = "Nesting (needed for systemd and Docker)", IsChecked = true };
        var start = new CheckBox { Content = "Start after creating", IsChecked = true };
        var error = ErrorLine();

        var form = new StackPanel { Spacing = 12 };
        foreach (var e in new FrameworkElement[]
                 {
                     Row(node, id), hostname, template, Row(storage, disk), Row(cores, memory, swap),
                     Row(bridge, ip, gw), password, keys, unpriv, nesting, start, error,
                 })
            form.Children.Add(e);

        async Task LoadForNode()
        {
            if (node.SelectedItem is not string n) return;
            try
            {
                Fill(template, await ContentAcrossStorages(n, "vztmpl"));
                Fill(storage, (await client.GetStoragesAsync(n, "rootdir")).Select(s => s.Storage), "local-lvm");
                Fill(bridge, await client.GetBridgesAsync(n), "vmbr0");
                if (template.Items.Count == 0)
                    ShowError(error, "No container templates on this node. Download one in the web UI: Node → local → CT Templates → Templates.");
            }
            catch (Exception ex) { ShowError(error, ex.Message); }
        }

        node.SelectionChanged += async (_, _) => await LoadForNode();
        FillNodes(node);
        try { id.Value = await client.GetNextIdAsync(); } catch { }

        var dlg = FormDialog(root, "New container", form, "Create");
        dlg.PrimaryButtonClick += (_, args) =>
        {
            var problem = string.IsNullOrWhiteSpace(hostname.Text) || !Regex.IsMatch(hostname.Text.Trim(), "^[a-zA-Z0-9][a-zA-Z0-9.-]*$") ? "Enter a valid hostname."
                : template.SelectedItem is null ? "Choose a template."
                : storage.SelectedItem is null ? "Choose a storage."
                : string.IsNullOrEmpty(password.Password) && string.IsNullOrWhiteSpace(keys.Text) ? "Set a root password or an SSH key."
                : null;
            if (problem is not null) { args.Cancel = true; ShowError(error, problem); }
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var spec = new LxcSpec
        {
            VmId = I(id), Hostname = hostname.Text.Trim(), Template = (string)template.SelectedItem!,
            RootStorage = (string)storage.SelectedItem!, DiskGb = I(disk), Cores = I(cores), MemoryMb = I(memory), SwapMb = I(swap),
            Bridge = bridge.SelectedItem as string ?? "vmbr0", Ipv4 = ip.Text.Trim(), Gateway = gw.Text.Trim(),
            Password = password.Password, SshPublicKeys = Ui.Lines(keys.Text),
            Unprivileged = unpriv.IsChecked == true, Nesting = nesting.IsChecked == true, StartAfterCreate = start.IsChecked == true,
        };
        var targetNode = (string)node.SelectedItem!;
        await State.RunTaskAsync($"Create CT {spec.VmId} ({spec.Hostname})", c => c.CreateLxcAsync(targetNode, spec.ToParameters()));
    }

    // ---------------------------------------------------------------- create VM

    public static async Task CreateVmAsync(XamlRoot root)
    {
        if (State.Client is not { } client) return;
        const string none = "(none)";
        var node = Combo("Node");
        var id = Num("VM ID", 100, 100, 999_999_999);
        var name = new TextBox { Header = "Name", PlaceholderText = "ubuntu-01" };
        var os = new RadioButtons { Header = "Guest OS", MaxColumns = 3, ItemsSource = new[] { "Linux", "Windows", "Other" }, SelectedIndex = 0 };
        var iso = Combo("Install ISO");
        var virtio = Combo("VirtIO drivers ISO (Windows)");
        var storage = Combo("Disk storage");
        var disk = Num("Disk (GiB)", 32, 1, 65536);
        var cores = Num("Cores", 2, 1, 512);
        var sockets = Num("Sockets", 1, 1, 16);
        var memory = Num("Memory (MiB)", 2048, 64, 4_194_304);
        var bridge = Combo("Bridge");
        var agent = new CheckBox { Content = "QEMU guest agent (needed for SSH/RDP by IP)", IsChecked = true };
        var start = new CheckBox { Content = "Start after creating", IsChecked = false };
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["PdcLabel"] };
        var error = ErrorLine();

        var form = new StackPanel { Spacing = 12 };
        foreach (var e in new FrameworkElement[]
                 {
                     Row(node, id), name, os, iso, virtio, Row(storage, disk), Row(cores, sockets, memory), bridge, agent, start, hint, error,
                 })
            form.Children.Add(e);

        void OsChanged()
        {
            var win = os.SelectedIndex == 1;
            virtio.Visibility = win ? Visibility.Visible : Visibility.Collapsed;
            hint.Text = win
                ? "Windows preset: q35, UEFI with Secure Boot keys, TPM 2.0, SATA disk and a SPICE display. Add the VirtIO ISO to install drivers and the guest agent."
                : os.SelectedIndex == 0
                    ? "Linux preset: VirtIO SCSI disk with discard and a serial port, so the serial console works."
                    : "";
            if (win && I(memory) < 4096) memory.Value = 4096;
            if (win && I(disk) < 64) disk.Value = 64;
        }
        os.SelectionChanged += (_, _) => OsChanged();

        async Task LoadForNode()
        {
            if (node.SelectedItem is not string n) return;
            try
            {
                var isos = await ContentAcrossStorages(n, "iso");
                Fill(iso, isos.Prepend(none));
                Fill(virtio, isos.Prepend(none), isos.FirstOrDefault(i => i.Contains("virtio", StringComparison.OrdinalIgnoreCase)));
                Fill(storage, (await client.GetStoragesAsync(n, "images")).Select(s => s.Storage), "local-lvm");
                Fill(bridge, await client.GetBridgesAsync(n), "vmbr0");
            }
            catch (Exception ex) { ShowError(error, ex.Message); }
        }

        node.SelectionChanged += async (_, _) => await LoadForNode();
        FillNodes(node);
        OsChanged();
        try { id.Value = await client.GetNextIdAsync(); } catch { }

        var dlg = FormDialog(root, "New virtual machine", form, "Create");
        dlg.PrimaryButtonClick += (_, args) =>
        {
            var problem = string.IsNullOrWhiteSpace(name.Text) || !Regex.IsMatch(name.Text.Trim(), "^[a-zA-Z0-9][a-zA-Z0-9.-]*$") ? "Enter a valid name (letters, digits, dots and dashes)."
                : storage.SelectedItem is null ? "Choose a storage."
                : null;
            if (problem is not null) { args.Cancel = true; ShowError(error, problem); }
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        string? Pick(ComboBox b) => b.SelectedItem is string s && s != none ? s : null;
        var spec = new VmSpec
        {
            VmId = I(id), Name = name.Text.Trim(), Os = (VmOsKind)os.SelectedIndex,
            Iso = Pick(iso), VirtioIso = os.SelectedIndex == 1 ? Pick(virtio) : null,
            DiskStorage = (string)storage.SelectedItem!, DiskGb = I(disk), Cores = I(cores), Sockets = I(sockets), MemoryMb = I(memory),
            Bridge = bridge.SelectedItem as string ?? "vmbr0", QemuAgent = agent.IsChecked == true, StartAfterCreate = start.IsChecked == true,
        };
        var targetNode = (string)node.SelectedItem!;
        await State.RunTaskAsync($"Create VM {spec.VmId} ({spec.Name})", c => c.CreateQemuAsync(targetNode, spec.ToParameters()));
    }

    // ---------------------------------------------------------------- clone

    public static async Task CloneAsync(XamlRoot root, Guest? source)
    {
        if (State.Client is not { } client) return;
        var candidates = source is not null ? [source] : State.Guests.Where(g => g.IsTemplate).ToList();
        if (candidates.Count == 0)
        {
            State.Error("Clone", "There are no templates. Right-click a stopped guest in the web UI and choose Convert to template, or clone a guest from its More menu.");
            return;
        }

        var src = Combo("Source");
        foreach (var g in candidates) src.Items.Add(new GuestRow(g).Name + $"  ({(g.Type == GuestType.Lxc ? "CT" : "VM")} {g.VmId})");
        src.SelectedIndex = 0;
        src.IsEnabled = source is null;
        var id = Num("New ID", 100, 100, 999_999_999);
        var name = new TextBox { Header = "Name / hostname" };
        var target = Combo("Target node");
        var full = new CheckBox { Content = "Full clone (independent copy). Linked clones are faster but need the template to stay.", IsChecked = true };
        var storage = Combo("Target storage (full clone)");
        var start = new CheckBox { Content = "Start after cloning", IsChecked = true };
        var error = ErrorLine();

        Guest Selected() => candidates[Math.Max(src.SelectedIndex, 0)];

        async Task LoadStorage()
        {
            if (target.SelectedItem is not string n) return;
            try
            {
                var content = Selected().Type == GuestType.Lxc ? "rootdir" : "images";
                Fill(storage, (await client.GetStoragesAsync(n, content)).Select(s => s.Storage), "local-lvm");
            }
            catch (Exception ex) { ShowError(error, ex.Message); }
        }

        void SourceChanged()
        {
            var g = Selected();
            full.IsChecked = !g.IsTemplate || full.IsChecked == true;
            full.IsEnabled = g.IsTemplate; // linked clones only from templates
            FillNodes(target, g.Node);
        }

        src.SelectionChanged += (_, _) => SourceChanged();
        target.SelectionChanged += async (_, _) => await LoadStorage();
        full.Checked += (_, _) => storage.IsEnabled = true;
        full.Unchecked += (_, _) => storage.IsEnabled = false;
        SourceChanged();
        try { id.Value = await client.GetNextIdAsync(); } catch { }

        var form = new StackPanel { Spacing = 12 };
        foreach (var e in new FrameworkElement[] { src, Row(id, name), target, full, storage, start, error }) form.Children.Add(e);

        var dlg = FormDialog(root, "Clone", form, "Clone");
        dlg.PrimaryButtonClick += (_, args) =>
        {
            if (string.IsNullOrWhiteSpace(name.Text) || !Regex.IsMatch(name.Text.Trim(), "^[a-zA-Z0-9][a-zA-Z0-9.-]*$"))
            {
                args.Cancel = true;
                ShowError(error, "Enter a valid name.");
            }
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var from = Selected();
        var newId = I(id);
        var targetNode = target.SelectedItem as string;
        var ok = await State.RunTaskAsync($"Clone {from.VmId} → {newId} ({name.Text.Trim()})",
            c => c.CloneAsync(from, newId, name.Text.Trim(), full.IsChecked == true,
                targetNode == from.Node ? null : targetNode, storage.SelectedItem as string));
        if (ok && start.IsChecked == true)
        {
            var clone = new Guest { Type = from.Type, VmId = newId, Node = targetNode ?? from.Node, Name = name.Text.Trim() };
            await State.RunTaskAsync($"Start {clone.DisplayName}", c => c.GuestActionAsync(clone, "start"));
        }
    }

    // ---------------------------------------------------------------- snapshots

    private sealed record SnapRow(Snapshot Snap)
    {
        public override string ToString()
        {
            var when = Snap.SnapTime is { } t ? DateTimeOffset.FromUnixTimeSeconds(t).LocalDateTime.ToString("yyyy-MM-dd HH:mm") : "";
            var desc = string.IsNullOrWhiteSpace(Snap.Description) ? "" : $"  —  {Snap.Description.Trim().ReplaceLineEndings(" ")}";
            return $"{Snap.Name}   {when}{desc}";
        }
    }

    public static async Task SnapshotsAsync(XamlRoot root, Guest g)
    {
        if (State.Client is not { } client) return;
        var list = new ListView { MinHeight = 200, MaxHeight = 360, SelectionMode = ListViewSelectionMode.Single };
        var take = new Button { Content = "Take snapshot…", Style = (Style)Application.Current.Resources["PdcButton"] };
        var rollback = new Button { Content = "Roll back", Style = (Style)Application.Current.Resources["PdcButton"], IsEnabled = false };
        var delete = new Button { Content = "Delete", Style = (Style)Application.Current.Resources["PdcButton"], IsEnabled = false };
        var status = new TextBlock { Style = (Style)Application.Current.Resources["PdcLabel"] };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(take); buttons.Children.Add(rollback); buttons.Children.Add(delete);
        var panel = new StackPanel { Spacing = 12, MinWidth = 560 };
        panel.Children.Add(buttons); panel.Children.Add(list); panel.Children.Add(status);

        async Task Reload()
        {
            status.Text = "Loading…";
            try
            {
                var snaps = await client.GetSnapshotsAsync(g);
                list.ItemsSource = snaps.OrderByDescending(s => s.SnapTime ?? 0).Select(s => new SnapRow(s)).ToList();
                status.Text = snaps.Count == 0 ? "No snapshots yet." : $"{snaps.Count} snapshot(s)";
            }
            catch (Exception ex) { status.Text = ex.Message; }
        }

        void SetBusy(bool busy) { take.IsEnabled = !busy; rollback.IsEnabled = delete.IsEnabled = !busy && list.SelectedItem is not null; }

        list.SelectionChanged += (_, _) => SetBusy(false);
        take.Click += async (_, _) =>
        {
            var nameBox = new TextBox { Header = "Name", PlaceholderText = "before-upgrade" };
            var descBox = new TextBox { Header = "Description (optional)" };
            var ram = new CheckBox { Content = "Include RAM (VM only, slower)", Visibility = g.Type == GuestType.Qemu ? Visibility.Visible : Visibility.Collapsed };
            var f = new StackPanel { Spacing = 10 };
            f.Children.Add(nameBox); f.Children.Add(descBox); f.Children.Add(ram);
            // Nested dialogs are not allowed: swap content temporarily.
            var prevContent = panel.Children.ToList();
            panel.Children.Clear();
            panel.Children.Add(f);
            var ok = new Button { Content = "Take snapshot", Style = (Style)Application.Current.Resources["PdcPrimaryButton"] };
            var cancel = new Button { Content = "Back", Style = (Style)Application.Current.Resources["PdcButton"] };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(ok); row.Children.Add(cancel);
            panel.Children.Add(row);
            void Restore() { panel.Children.Clear(); foreach (var c in prevContent) panel.Children.Add(c); }
            cancel.Click += (_, _) => Restore();
            ok.Click += async (_, _) =>
            {
                var snapName = nameBox.Text.Trim();
                if (!Regex.IsMatch(snapName, "^[a-zA-Z][a-zA-Z0-9_-]*$")) { nameBox.Header = "Name (start with a letter; letters, digits, - and _)"; return; }
                Restore();
                SetBusy(true);
                status.Text = "Taking snapshot…";
                await State.RunTaskAsync($"Snapshot {g.DisplayName}: {snapName}", c => c.CreateSnapshotAsync(g, snapName, descBox.Text, ram.IsChecked == true));
                await Reload();
                SetBusy(false);
            };
        };
        rollback.Click += async (_, _) =>
        {
            if (list.SelectedItem is not SnapRow s) return;
            SetBusy(true);
            status.Text = $"Rolling back to {s.Snap.Name}… (the current state since that snapshot is lost)";
            await State.RunTaskAsync($"Roll back {g.DisplayName} to {s.Snap.Name}", c => c.RollbackSnapshotAsync(g, s.Snap.Name));
            await Reload();
            SetBusy(false);
        };
        delete.Click += async (_, _) =>
        {
            if (list.SelectedItem is not SnapRow s) return;
            SetBusy(true);
            status.Text = $"Deleting {s.Snap.Name}…";
            await State.RunTaskAsync($"Delete snapshot {s.Snap.Name} of {g.DisplayName}", c => c.DeleteSnapshotAsync(g, s.Snap.Name));
            await Reload();
            SetBusy(false);
        };

        var dlg = Dialogs.Create(root, $"Snapshots: {g.DisplayName}", panel, "Close", null);
        dlg.Resources["ContentDialogMaxWidth"] = 760.0;
        _ = Reload();
        await dlg.ShowAsync();
    }

    // ---------------------------------------------------------------- resources

    [GeneratedRegex(@"^(scsi|virtio|sata|ide)\d+$|^rootfs$|^mp\d+$")]
    private static partial Regex DiskKey();

    public static async Task EditResourcesAsync(XamlRoot root, Guest g)
    {
        if (State.Client is not { } client) return;
        Dictionary<string, string> cfg;
        try { cfg = await client.GetConfigAsync(g); }
        catch (Exception ex) { State.Error("Edit resources", ex.Message); return; }

        int Cfg(string key, int fallback) => cfg.TryGetValue(key, out var v) && int.TryParse(v, out var i) ? i : fallback;
        var cores = Num("Cores", Cfg("cores", 1), 1, 512);
        var sockets = Num("Sockets", Cfg("sockets", 1), 1, 16);
        var memory = Num("Memory (MiB)", Cfg("memory", 512), 16, 4_194_304);
        var swap = Num("Swap (MiB)", Cfg("swap", 512), 0, 4_194_304);
        var disks = cfg.Where(kv => DiskKey().IsMatch(kv.Key) && !kv.Value.Contains("media=cdrom")).Select(kv => kv.Key).OrderBy(k => k).ToList();
        var diskBox = Combo("Grow disk");
        foreach (var d in disks) diskBox.Items.Add(d);
        diskBox.SelectedIndex = disks.Count > 0 ? 0 : -1;
        var grow = Num("Add (GiB)", 0, 0, 65536);
        var diskInfo = new TextBlock { Style = (Style)Application.Current.Resources["PdcMono"], TextWrapping = TextWrapping.Wrap };
        diskBox.SelectionChanged += (_, _) => diskInfo.Text = diskBox.SelectedItem is string k && cfg.TryGetValue(k, out var v) ? v : "";
        diskInfo.Text = disks.Count > 0 ? cfg[disks[0]] : "No resizable disks.";
        var note = new TextBlock
        {
            Style = (Style)Application.Current.Resources["PdcLabel"], TextWrapping = TextWrapping.Wrap,
            Text = g.IsRunning ? "Some changes (CPU sockets, memory without hotplug) apply at the next restart. Disks can only grow." : "Disks can only grow.",
        };

        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(g.Type == GuestType.Qemu ? Row(cores, sockets, memory) : Row(cores, memory, swap));
        form.Children.Add(Row(diskBox, grow));
        form.Children.Add(diskInfo);
        form.Children.Add(note);

        var dlg = FormDialog(root, $"Resources: {g.DisplayName}", form, "Apply");
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var changes = new Dictionary<string, string?>();
        void Changed(string key, NumberBox box, int old) { if (I(box) != old) changes[key] = I(box).ToString(); }
        Changed("cores", cores, Cfg("cores", 1));
        Changed("memory", memory, Cfg("memory", 512));
        if (g.Type == GuestType.Qemu) Changed("sockets", sockets, Cfg("sockets", 1));
        else Changed("swap", swap, Cfg("swap", 512));

        try
        {
            if (changes.Count > 0)
            {
                await client.SetConfigAsync(g, changes);
                State.Info("Resources", $"Updated {string.Join(", ", changes.Keys)} for {g.DisplayName}.");
            }
            if (I(grow) > 0 && diskBox.SelectedItem is string disk)
            {
                await client.ResizeDiskAsync(g, disk, $"+{I(grow)}G");
                State.Info("Disk", $"{disk} grown by {I(grow)} GiB. Extend the partition and filesystem inside the guest.");
            }
            await State.RefreshAsync();
        }
        catch (Exception ex) { State.Error("Edit resources", ex.Message); }
    }

    // ---------------------------------------------------------------- delete

    public static async Task DeleteAsync(XamlRoot root, Guest g)
    {
        if (g.IsRunning)
        {
            State.Error("Delete", $"{g.DisplayName} is running. Shut it down first.");
            return;
        }
        var confirm = new TextBox { Header = $"Type {g.VmId} to confirm", PlaceholderText = g.VmId.ToString() };
        var panel = new StackPanel { Spacing = 12, MinWidth = 420 };
        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = $"This permanently deletes {(g.Type == GuestType.Lxc ? "container" : "VM")} {g.DisplayName} on {g.Node}, " +
                   "including its disks, and removes it from backup jobs, replication and HA. This cannot be undone.",
        });
        panel.Children.Add(confirm);
        var dlg = Dialogs.Create(root, $"Delete {g.DisplayName}?", panel, "Delete permanently");
        dlg.DefaultButton = ContentDialogButton.Close;
        dlg.IsPrimaryButtonEnabled = false;
        confirm.TextChanged += (_, _) => dlg.IsPrimaryButtonEnabled = confirm.Text.Trim() == g.VmId.ToString();
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        await State.RunTaskAsync($"Delete {g.DisplayName}", c => c.DeleteGuestAsync(g));
    }

    private static void ShowError(TextBlock error, string message)
    {
        error.Text = message;
        error.Visibility = Visibility.Visible;
    }
}
