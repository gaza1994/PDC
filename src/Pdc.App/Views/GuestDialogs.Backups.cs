using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Models;

namespace Pdc.App.Views;

/// <summary>Backup dialogs and the backup row, shared by the Backups page and a guest's Backups tab.</summary>
public static partial class GuestDialogs
{
    private static readonly (string Value, string Label, string Hint)[] Modes =
    [
        ("snapshot", "Snapshot", "No downtime. VMs are backed up while running; containers need snapshot-capable storage (otherwise suspend is used)."),
        ("suspend", "Suspend", "Pauses the guest briefly. Mostly useful for containers on storage without snapshots."),
        ("stop", "Stop", "Shuts the guest down for the backup and starts it again afterwards. The most consistent, with downtime."),
    ];

    private static readonly (string Value, string Label)[] Compressions =
        [("zstd", "ZSTD (fast, good)"), ("gzip", "GZIP"), ("lzo", "LZO (fastest)"), ("0", "None")];

    private static ComboBox ValueCombo(string header, IEnumerable<(string Value, string Label)> items, string selected)
    {
        var box = Combo(header);
        foreach (var (v, l) in items) box.Items.Add(new ComboBoxItem { Content = l, Tag = v });
        box.SelectedItem = box.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == selected) ?? box.Items.FirstOrDefault();
        return box;
    }

    private static string Value(ComboBox box, string fallback) => (box.SelectedItem as ComboBoxItem)?.Tag as string ?? fallback;

    private static string GuestLabel(int vmid) =>
        State.Guests.FirstOrDefault(g => g.VmId == vmid) is { } g ? $"{vmid}  {g.Name}" : $"{vmid}";

    /// <summary>A scrolling list of guests with checkboxes.</summary>
    private static (FrameworkElement View, Func<List<int>> Selected) GuestPicker(IEnumerable<int> ticked, string header)
    {
        var set = ticked.ToHashSet();
        var boxes = State.Guests.Where(g => !g.IsTemplate).OrderBy(g => g.VmId)
            .Select(g => new CheckBox { Content = $"{g.VmId}  {g.Name}  ({(g.Type == GuestType.Qemu ? "VM" : "CT")}, {g.Node})", Tag = g.VmId, IsChecked = set.Contains(g.VmId) })
            .ToList();
        var list = new StackPanel();
        foreach (var b in boxes) list.Children.Add(b);
        var all = new HyperlinkButton { Content = "Select all / none", Padding = new Thickness(0) };
        all.Click += (_, _) =>
        {
            var on = boxes.Any(b => b.IsChecked != true);
            foreach (var b in boxes) b.IsChecked = on;
        };
        var panel = new StackPanel { Spacing = 4 };
        var head = new Grid();
        head.Children.Add(new TextBlock { Text = header, Style = (Style)Application.Current.Resources["PdcLabel"] });
        all.HorizontalAlignment = HorizontalAlignment.Right;
        head.Children.Add(all);
        panel.Children.Add(head);
        panel.Children.Add(new Border
        {
            BorderBrush = GuestRow.Res("PdcBorderBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 4, 10, 4),
            Child = new ScrollViewer { Content = list, MaxHeight = 200 },
        });
        return (panel, () => boxes.Where(b => b.IsChecked == true).Select(b => (int)b.Tag).ToList());
    }

    private static async Task<List<string>> BackupStoragesAsync(string node)
    {
        try { return (await State.Client!.GetStoragesAsync(node, "backup")).Select(s => s.Storage).ToList(); }
        catch (Exception ex) { State.Error("Backup storages", ex.Message); return []; }
    }

    // ---------------------------------------------------------------- back up now

    public static async Task BackupNowAsync(XamlRoot root, IReadOnlyList<Guest>? preselect, Func<Task>? onDone = null)
    {
        var node = preselect?.FirstOrDefault()?.Node ?? State.Nodes.FirstOrDefault(n => n.IsOnline)?.Name;
        if (node is null) { State.Error("Back up", "No node is online."); return; }
        var (picker, selected) = GuestPicker(preselect?.Select(g => g.VmId) ?? [], "Guests");
        var storage = Combo("Storage");
        Fill(storage, await BackupStoragesAsync(node));
        var mode = ValueCombo("Mode", Modes.Select(m => (m.Value, m.Label)), "snapshot");
        var modeHint = Hint(Modes[0].Hint);
        mode.SelectionChanged += (_, _) => modeHint.Text = Modes.First(m => m.Value == Value(mode, "snapshot")).Hint;
        var compress = ValueCombo("Compression", Compressions, "zstd");
        var notes = new TextBox { Header = "Notes", Text = "{{guestname}}" };
        var protect = Check("Protect (survives pruning; can't be deleted until unprotected)", false);
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(picker);
        form.Children.Add(Row(storage, mode, compress));
        form.Children.Add(modeHint);
        form.Children.Add(notes);
        form.Children.Add(Hint("{{guestname}}, {{vmid}}, {{node}} and {{cluster}} are filled in for each guest."));
        form.Children.Add(protect);
        if (storage.Items.Count == 0) form.Children.Add(Hint("No storage on this node holds backups. Turn on the \"VZDump backup file\" content type for a storage, or add a backup server."));
        if (!await ShowFormAsync(root, "Back up now", form, "Back up")) return;

        var ids = selected();
        if (ids.Count == 0 || storage.SelectedItem is not string st) { State.Error("Back up", "Pick at least one guest and a storage."); return; }
        foreach (var group in State.Guests.Where(g => ids.Contains(g.VmId)).GroupBy(g => g.Node))
        {
            var names = string.Join(", ", group.Select(g => g.DisplayName));
            var m = Value(mode, "snapshot");
            var c = Value(compress, "zstd");
            var n = notes.Text;
            var p = protect.IsChecked == true;
            _ = Run();
            async Task Run()
            {
                await State.RunTaskAsync($"Back up {names}", cl => cl.BackupNowAsync(group.Key, group.Select(g => g.VmId), st, m, c, n, p));
                if (onDone is not null) await onDone();
            }
        }
    }

    // ---------------------------------------------------------------- restore

    public static async Task RestoreAsync(XamlRoot root, string node, BackupItem b, Func<Task>? onDone = null)
    {
        if (State.Client is not { } client) return;
        var exists = State.Guests.Any(g => g.VmId == b.VmId);
        int nextId;
        try { nextId = exists ? await client.GetNextIdAsync() : b.VmId; }
        catch { nextId = b.VmId; }

        var id = Num("Restore as ID", nextId, 100, 999_999_999);
        var warn = new Border
        {
            Background = GuestRow.Res("PdcAccentSubtleBrush"), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 9, 12, 9),
            Child = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = GuestRow.Res("PdcDangerBrush") },
        };
        var confirm = Check("", false);
        var storage = Combo("Disk storage");
        storage.Items.Add("(as in the backup)");
        try { foreach (var s in await client.GetStoragesAsync(node, b.IsVm ? "images" : "rootdir")) storage.Items.Add(s.Storage); }
        catch (Exception ex) { State.Error("Storages", ex.Message); }
        storage.SelectedIndex = 0;
        var unique = Check("New MAC addresses (avoids clashes if the original still runs)", exists);
        var start = Check("Start after restoring", false);
        var unpriv = ValueCombo("Container type", [("", "As in the backup"), ("1", "Unprivileged"), ("0", "Privileged")], "");

        void Sync()
        {
            var target = State.Guests.FirstOrDefault(g => g.VmId == I(id));
            warn.Visibility = confirm.Visibility = target is null ? Visibility.Collapsed : Visibility.Visible;
            if (target is null) return;
            ((TextBlock)warn.Child).Text = target.IsRunning
                ? $"{target.DisplayName} already uses ID {target.VmId} and is running. Stop it first to overwrite it, or pick another ID."
                : $"{target.DisplayName} already uses ID {target.VmId}. Restoring replaces its config and disks with the backup's.";
            confirm.Content = $"Yes, overwrite {target.DisplayName}";
            confirm.IsEnabled = !target.IsRunning;
        }
        id.ValueChanged += (_, _) => Sync();
        confirm.IsChecked = false;
        Sync();

        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(new TextBlock { Text = $"{b.FileName}\n{b.Created:dd MMM yyyy HH:mm}  ·  {Fmt.Bytes(b.Size)}  ·  from {GuestLabel(b.VmId)}", Style = (Style)Application.Current.Resources["PdcMono"], TextWrapping = TextWrapping.Wrap });
        form.Children.Add(Row(id, storage));
        form.Children.Add(warn);
        form.Children.Add(confirm);
        if (!b.IsVm) form.Children.Add(unpriv);
        form.Children.Add(unique);
        form.Children.Add(start);
        if (!await ShowFormAsync(root, "Restore backup", form, "Restore")) return;

        var vmid = I(id);
        var target = State.Guests.FirstOrDefault(g => g.VmId == vmid);
        if (target is not null && (target.IsRunning || confirm.IsChecked != true))
        {
            State.Error("Restore", target.IsRunning ? $"{target.DisplayName} is running." : $"Tick \"overwrite\" to replace {target.DisplayName}, or pick a free ID.");
            return;
        }
        var st = storage.SelectedIndex > 0 ? storage.SelectedItem as string : null;
        bool? up = Value(unpriv, "") switch { "1" => true, "0" => false, _ => null };
        await State.RunTaskAsync($"Restore {b.FileName} as {vmid}",
            c => c.RestoreAsync(node, b, vmid, st, unique.IsChecked == true, target is not null, start.IsChecked == true, b.IsVm ? null : up));
        if (onDone is not null) await onDone();
    }

    // ---------------------------------------------------------------- single backup actions

    public static async Task ShowBackupConfigAsync(XamlRoot root, string node, BackupItem b)
    {
        try { await Dialogs.ShowTextAsync(root, $"Config in {b.FileName}", await State.Client!.ExtractBackupConfigAsync(node, b.VolId)); }
        catch (Exception ex) { State.Error("Backup config", ex.Message); }
    }

    public static async Task<bool> BackupNotesAsync(XamlRoot root, string node, BackupItem b)
    {
        var box = new TextBox { AcceptsReturn = true, Text = b.Notes ?? "", TextWrapping = TextWrapping.Wrap, MinHeight = 80, PlaceholderText = "What's in this backup" };
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(box);
        if (!await ShowFormAsync(root, $"Notes: {b.FileName}", form, "Save")) return false;
        try
        {
            await State.Client!.SetBackupAttributesAsync(node, b.Storage, b.VolId, Ui.Lines(box.Text).Trim(), null);
            return true;
        }
        catch (Exception ex) { State.Error("Notes", ex.Message); return false; }
    }

    public static async Task<bool> ToggleProtectAsync(string node, BackupItem b)
    {
        try
        {
            await State.Client!.SetBackupAttributesAsync(node, b.Storage, b.VolId, null, !b.Protected);
            State.Info(b.FileName, b.Protected ? "Unprotected" : "Protected");
            return true;
        }
        catch (Exception ex) { State.Error("Protect", ex.Message); return false; }
    }

    public static async Task<bool> DeleteBackupAsync(XamlRoot root, string node, BackupItem b)
    {
        if (b.Protected) { State.Error("Delete", "This backup is protected. Unprotect it first."); return false; }
        if (!await Dialogs.ConfirmAsync(root, "Delete backup?", $"{b.FileName}\n{b.Created:dd MMM yyyy HH:mm}, {Fmt.Bytes(b.Size)}\n\nThis can't be undone.", "Delete", destructive: true)) return false;
        return await State.RunTaskAsync($"Delete backup {b.FileName}", c => c.DeleteVolumeAsync(node, b.Storage, b.VolId));
    }

    /// <summary>One backup in a list: what it is, plus Restore, Config, Notes, Protect and Delete.</summary>
    public static FrameworkElement BackupRow(XamlRoot root, string node, BackupItem b, Func<Task> reload, bool showGuest)
    {
        var grid = new Grid { Padding = new Thickness(4, 8, 4, 8), ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new Border
        {
            Width = 34, Height = 34, CornerRadius = new CornerRadius(7), Background = GuestRow.Res("PdcSurfaceHoverBrush"),
            Child = new FontIcon { Glyph = b.IsVm ? "" : "", FontSize = 15, Foreground = GuestRow.Res(b.IsVm ? "PdcAccentBrush" : "PdcLxcBrush") },
        });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        title.Children.Add(new TextBlock
        {
            Text = showGuest ? $"{GuestLabel(b.VmId)}  ·  {b.Created:ddd dd MMM yyyy HH:mm}" : $"{b.Created:ddd dd MMM yyyy HH:mm}",
            FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        });
        if (b.Protected) title.Children.Add(new FontIcon { Glyph = "", FontSize = 12, Foreground = GuestRow.Res("PdcAccentBrush") });
        text.Children.Add(title);
        var verify = b.Verification switch { "ok" => "  ·  verified", "failed" => "  ·  VERIFY FAILED", _ => "" };
        text.Children.Add(new TextBlock { Text = $"{Fmt.Bytes(b.Size)}  ·  {b.Storage}  ·  {b.FileName}{verify}", Style = (Style)Application.Current.Resources["PdcMono"], TextTrimming = TextTrimming.CharacterEllipsis });
        if (!string.IsNullOrWhiteSpace(b.Notes))
            text.Children.Add(new TextBlock { Text = b.Notes, Style = (Style)Application.Current.Resources["PdcLabel"], FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        Button Act(string label, Func<Task> act, bool danger = false)
        {
            var btn = new Button { Content = label, Style = (Style)Application.Current.Resources["PdcButton"], Padding = new Thickness(10, 4, 10, 4) };
            if (danger) btn.Foreground = GuestRow.Res("PdcDangerBrush");
            btn.Click += async (_, _) =>
            {
                btn.IsEnabled = false;
                try { await act(); }
                finally { btn.IsEnabled = true; }
            };
            actions.Children.Add(btn);
            return btn;
        }
        Act("Restore", () => RestoreAsync(root, node, b, reload));
        Act("Config", () => ShowBackupConfigAsync(root, node, b));
        Act("Notes", async () => { if (await BackupNotesAsync(root, node, b)) await reload(); });
        Act(b.Protected ? "Unprotect" : "Protect", async () => { if (await ToggleProtectAsync(node, b)) await reload(); });
        var del = Act("Delete", async () => { if (await DeleteBackupAsync(root, node, b)) await reload(); }, danger: true);
        del.IsEnabled = !b.Protected;
        if (b.Protected) ToolTipService.SetToolTip(del, "Protected: unprotect it first");
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);
        return grid;
    }

    // ---------------------------------------------------------------- jobs

    private static readonly string[] SchedulePresets = ["21:00", "daily", "sun 01:00", "mon..fri 22:00", "sat 02:00", "weekly", "*-*-1 03:00"];

    private static (FrameworkElement View, Func<string> Value) RetentionEditor(string? current, string hint)
    {
        var keep = Retention.Parse(current);
        var boxes = Retention.Keys.Select(k =>
        {
            var n = Num(k[5..] switch { "last" => "Last", var s => char.ToUpperInvariant(s[0]) + s[1..] }, keep.TryGetValue(k, out var v) ? v : double.NaN, 0, 10000);
            n.PlaceholderText = "–";
            return (Key: k, Box: n);
        }).ToList();
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = "Keep", Style = (Style)Application.Current.Resources["PdcLabel"] });
        panel.Children.Add(Row(boxes.Take(3).Select(b => (FrameworkElement)b.Box).ToArray()));
        panel.Children.Add(Row(boxes.Skip(3).Select(b => (FrameworkElement)b.Box).ToArray()));
        panel.Children.Add(Hint(hint));
        return (panel, () => Retention.Format(boxes.Where(b => !double.IsNaN(b.Box.Value) && b.Box.Value > 0).ToDictionary(b => b.Key, b => (int)b.Box.Value)));
    }

    public static async Task<bool> EditJobAsync(XamlRoot root, BackupJob? existing)
    {
        if (State.Client is not { } client) return false;
        var job = existing ?? new BackupJob { NotesTemplate = "{{guestname}}" };
        var node = State.Nodes.FirstOrDefault(n => n.IsOnline)?.Name;
        if (node is null) { State.Error("Backup job", "No node is online."); return false; }

        var enabled = new ToggleSwitch { Header = "Enabled", IsOn = job.Enabled };
        var schedule = new ComboBox { Header = "Schedule", IsEditable = true, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var p in SchedulePresets) schedule.Items.Add(p);
        schedule.Text = job.Schedule;
        var storage = Combo("Storage");
        Fill(storage, await BackupStoragesAsync(node), job.Storage);
        var selection = new RadioButtons { Header = "Back up", MaxColumns = 2 };
        selection.Items.Add("All guests");
        selection.Items.Add("Selected guests");
        selection.SelectedIndex = job.All || (existing is null) ? 0 : 1;
        var (picker, picked) = GuestPicker(job.All ? job.Exclude : job.VmIds, job.All || existing is null ? "Except these" : "These guests");
        selection.SelectionChanged += (_, _) =>
            ((TextBlock)((Grid)((StackPanel)picker).Children[0]).Children[0]).Text = selection.SelectedIndex == 0 ? "Except these" : "These guests";
        var mode = ValueCombo("Mode", Modes.Select(m => (m.Value, m.Label)), job.Mode);
        var compress = ValueCombo("Compression", Compressions, job.Compress);
        var (retention, retentionValue) = RetentionEditor(job.PruneBackups, "Blank uses the storage's own retention settings. Old backups beyond these counts are deleted after each run; protected ones are kept.");
        var notes = new TextBox { Header = "Notes", Text = job.NotesTemplate };
        var comment = new TextBox { Header = "Job description", Text = job.Comment };

        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(Row(schedule, storage));
        form.Children.Add(Hint("Calendar format, e.g. \"21:00\" (every day), \"sun 01:00\", \"mon..fri 22:30\", \"*-*-1 03:00\" (1st of each month)."));
        form.Children.Add(selection);
        form.Children.Add(picker);
        form.Children.Add(Row(mode, compress));
        form.Children.Add(retention);
        form.Children.Add(notes);
        form.Children.Add(comment);
        form.Children.Add(enabled);
        if (!await ShowFormAsync(root, existing is null ? "New backup job" : "Edit backup job", form, existing is null ? "Create" : "Save")) return false;

        job.Enabled = enabled.IsOn;
        job.Schedule = (schedule.Text ?? "").Trim();
        job.Storage = storage.SelectedItem as string ?? "";
        job.All = selection.SelectedIndex == 0;
        var ids = picked();
        job.VmIds = job.All ? [] : ids;
        job.Exclude = job.All ? ids : [];
        job.Mode = Value(mode, "snapshot");
        job.Compress = Value(compress, "zstd");
        job.PruneBackups = retentionValue();
        job.NotesTemplate = notes.Text.Trim();
        job.Comment = comment.Text.Trim();
        if (job.Schedule.Length == 0 || job.Storage.Length == 0 || (!job.All && job.VmIds.Count == 0))
        {
            State.Error("Backup job", "Set a schedule, a storage and at least one guest.");
            return false;
        }
        try
        {
            if (existing is null) await client.CreateBackupJobAsync(job);
            else await client.UpdateBackupJobAsync(job);
            State.Info("Backup job", existing is null ? "Created" : "Saved");
            return true;
        }
        catch (Exception ex) { State.Error("Backup job", ex.Message); return false; }
    }

    /// <summary>Runs a job's settings now, once per node that holds guests it covers.</summary>
    public static async Task RunJobNowAsync(BackupJob job, Func<Task>? onDone = null)
    {
        var nodes = State.Nodes.Where(n => n.IsOnline && (job.Node is null || n.Name == job.Node)).Select(n => n.Name).ToList();
        var started = 0;
        foreach (var node in nodes)
        {
            IEnumerable<int>? only = null;
            if (!job.All && !job.Raw.ContainsKey("pool"))
            {
                var local = job.VmIds.Where(id => State.Guests.Any(g => g.VmId == id && g.Node == node)).ToList();
                if (local.Count == 0) continue;
                only = local;
            }
            started++;
            var n = node;
            _ = Run();
            async Task Run()
            {
                await State.RunTaskAsync($"Backup job {job.Schedule} on {n}", c => c.RunBackupJobAsync(job, n, only));
                if (onDone is not null) await onDone();
            }
        }
        if (started == 0) State.Error("Run now", "None of this job's guests are on an online node.");
    }

    // ---------------------------------------------------------------- prune

    public static async Task<bool> PruneDialogAsync(XamlRoot root, string node, string storage, IReadOnlyList<BackupItem> backups)
    {
        if (State.Client is not { } client) return false;
        var guest = Combo("Guest");
        guest.Items.Add(new ComboBoxItem { Content = "All guests", Tag = 0 });
        foreach (var id in backups.Select(b => b.VmId).Distinct().OrderBy(i => i))
            guest.Items.Add(new ComboBoxItem { Content = GuestLabel(id), Tag = id });
        guest.SelectedIndex = 0;
        var (retention, value) = RetentionEditor("keep-last=3", "Nothing is deleted until you press Prune. Protected backups are always kept.");
        var result = new TextBlock { Style = (Style)Application.Current.Resources["PdcMono"], TextWrapping = TextWrapping.Wrap };
        var preview = new Button { Content = "Preview", Style = (Style)Application.Current.Resources["PdcButton"] };
        preview.Click += async (_, _) =>
        {
            if (value() is not { Length: > 0 } keep) { result.Text = "Set at least one count."; return; }
            var id = (int)((ComboBoxItem)guest.SelectedItem).Tag;
            try
            {
                var types = id == 0 ? new[] { "qemu", "lxc" } : [backups.First(b => b.VmId == id).IsVm ? "qemu" : "lxc"];
                var marks = new List<PruneMark>();
                foreach (var t in types) marks.AddRange(await client.PreviewPruneAsync(node, storage, keep, id == 0 ? null : id, t));
                var remove = marks.Where(m => m.Mark == "remove").ToList();
                result.Text = $"{marks.Count(m => m.Mark == "keep")} kept, {marks.Count(m => m.Mark == "protected")} protected, {remove.Count} to delete"
                    + (remove.Count > 0 ? ":\n" + string.Join("\n", remove.Select(m => $"  {GuestLabel(m.VmId)}  {m.Created:dd MMM yyyy HH:mm}")) : "");
            }
            catch (Exception ex) { result.Text = ex.Message; }
        };
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(guest);
        form.Children.Add(retention);
        form.Children.Add(preview);
        form.Children.Add(new ScrollViewer { Content = result, MaxHeight = 200 });
        if (!await ShowFormAsync(root, $"Prune backups on {storage}", form, "Prune")) return false;
        if (value() is not { Length: > 0 } k) { State.Error("Prune", "Set at least one count."); return false; }
        var vmid = (int)((ComboBoxItem)guest.SelectedItem).Tag;
        var ok = true;
        foreach (var t in vmid == 0 ? new[] { "qemu", "lxc" } : [backups.First(b => b.VmId == vmid).IsVm ? "qemu" : "lxc"])
            ok &= await State.RunTaskAsync($"Prune {storage} ({t})", c => c.PruneAsync(node, storage, k, vmid == 0 ? null : vmid, t));
        return ok;
    }
}
