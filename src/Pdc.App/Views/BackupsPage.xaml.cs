using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Pdc.App.Services;
using Pdc.Core.Models;

namespace Pdc.App.Views;

/// <summary>Backups on a storage (restore, notes, protect, delete, prune) and scheduled backup jobs.</summary>
public sealed partial class BackupsPage : Page
{
    private readonly AppState _state = AppState.Current;
    private string _view = "backups"; // backups | jobs
    private bool _loading;
    private IReadOnlyList<BackupItem> _backups = [];

    public BackupsPage() => InitializeComponent();

    private string? Node => NodeBox.SelectedItem as string;
    private string? Storage => (StorageBox.SelectedItem as ComboBoxItem)?.Tag as string;

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        SetChip(_view);
        _loading = true;
        NodeBox.Items.Clear();
        foreach (var n in _state.Nodes.Where(n => n.IsOnline)) NodeBox.Items.Add(n.Name);
        NodeBox.SelectedIndex = NodeBox.Items.Count > 0 ? 0 : -1;
        _loading = false;
        _ = LoadNotBackedUpAsync();
        await ReloadAsync();
    }

    private async Task ReloadAsync()
    {
        if (_view == "jobs") await LoadJobsAsync();
        else await LoadStoragesAsync();
    }

    // ---------------------------------------------------------------- not backed up

    private async Task LoadNotBackedUpAsync()
    {
        if (_state.Client is not { } client) return;
        try
        {
            var list = await client.GetNotBackedUpAsync();
            NotBackedUpPanel.Visibility = list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            var names = string.Join(", ", list.Take(6).Select(n => $"{n.VmId} {n.Name}")) + (list.Count > 6 ? $" and {list.Count - 6} more" : "");
            NotBackedUpText.Text = list.Count == 1
                ? $"1 guest isn't covered by any backup job: {names}."
                : $"{list.Count} guests aren't covered by any backup job: {names}.";
        }
        catch { NotBackedUpPanel.Visibility = Visibility.Collapsed; }
    }

    // ---------------------------------------------------------------- backups

    private async Task LoadStoragesAsync()
    {
        if (_state.Client is not { } client || Node is not { } node) { ShowBackups([], "No node is online."); return; }
        var keep = Storage;
        _loading = true;
        StorageBox.Items.Clear();
        try
        {
            foreach (var s in await client.GetStoragesAsync(node, "backup"))
                StorageBox.Items.Add(new ComboBoxItem { Content = s.Storage, Tag = s.Storage, DataContext = s });
        }
        catch (Exception ex) { _state.Error("Storages", ex.Message); }
        var items = StorageBox.Items.Cast<ComboBoxItem>().ToList();
        StorageBox.SelectedItem = items.FirstOrDefault(i => (string)i.Tag == keep) ?? items.FirstOrDefault();
        _loading = false;
        await LoadBackupsAsync();
    }

    private async Task LoadBackupsAsync()
    {
        SpaceText.Text = (StorageBox.SelectedItem as ComboBoxItem)?.DataContext is StorageInfo si && si.Total > 0
            ? $"{Fmt.Bytes(si.Avail)} free of {Fmt.Bytes(si.Total)}" : "";
        BtnPrune.IsEnabled = Storage is not null;
        if (_state.Client is not { } client || Node is not { } node || Storage is not { } storage)
        {
            ShowBackups([], "No storage on this node holds backups. Turn on the \"VZDump backup file\" content type for a storage, or add a backup server.");
            return;
        }
        Loading.IsActive = true;
        try
        {
            var list = await client.GetBackupsAsync(node, storage);
            if (Node == node && Storage == storage)
            {
                _backups = list;
                ShowBackups(Filtered(), "No backups here yet. Press \"Back up now\", or create a job to back up on a schedule.");
            }
        }
        catch (Exception ex) { ShowBackups([], ex.Message); }
        finally { Loading.IsActive = false; }
    }

    private List<BackupItem> Filtered()
    {
        var q = SearchBox.Text.Trim();
        if (q.Length == 0) return _backups.ToList();
        return _backups.Where(b =>
            b.VmId.ToString().Contains(q, StringComparison.OrdinalIgnoreCase) ||
            (_state.Guests.FirstOrDefault(g => g.VmId == b.VmId)?.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
            (b.Notes?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();
    }

    private void ShowBackups(IReadOnlyList<BackupItem> list, string emptyMessage)
    {
        var node = Node ?? "";
        ItemList.ItemsSource = list.Select(b => GuestDialogs.BackupRow(XamlRoot, node, b, LoadBackupsAsync, showGuest: true)).ToList();
        EmptyText.Text = SearchBox.Text.Trim().Length > 0 && _backups.Count > 0 ? "No backups match the filter." : emptyMessage;
        EmptyText.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------------------------------------------------------------- jobs

    private async Task LoadJobsAsync()
    {
        if (_state.Client is not { } client) return;
        Loading.IsActive = true;
        try
        {
            var jobs = await client.GetBackupJobsAsync();
            if (_view != "jobs") return;
            ItemList.ItemsSource = jobs.Select(JobRow).ToList();
            EmptyText.Text = "No backup jobs yet. A job backs up guests on a schedule and removes old backups for you.";
            EmptyText.Visibility = jobs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            ItemList.ItemsSource = null;
            EmptyText.Text = ex.Message;
            EmptyText.Visibility = Visibility.Visible;
        }
        finally { Loading.IsActive = false; }
    }

    private Grid JobRow(BackupJob job)
    {
        var grid = new Grid { Padding = new Thickness(4, 8, 4, 8), ColumnSpacing = 12, Opacity = job.Enabled ? 1 : 0.6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new Border
        {
            Width = 34, Height = 34, CornerRadius = new CornerRadius(7), Background = GuestRow.Res("PdcSurfaceHoverBrush"),
            Child = new FontIcon { Glyph = "", FontSize = 15, Foreground = GuestRow.Res("PdcAccentBrush") },
        });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
        var title = $"{job.Schedule}  →  {job.Storage}" + (job.Enabled ? "" : "  (disabled)");
        text.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        var next = job.Enabled && job.NextRun is { } nr ? $"  ·  next {nr:ddd dd MMM HH:mm}" : "";
        text.Children.Add(new TextBlock
        {
            Text = $"{job.Selection}  ·  {job.Mode}  ·  {Retention.Describe(job.PruneBackups)}{next}",
            Style = (Style)Application.Current.Resources["PdcMono"], TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (job.Comment.Length > 0)
            text.Children.Add(new TextBlock { Text = job.Comment, Style = (Style)Application.Current.Resources["PdcLabel"], FontSize = 12 });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        void Act(string label, Func<Task> act, bool danger = false)
        {
            var b = new Button { Content = label, Style = (Style)Application.Current.Resources["PdcButton"], Padding = new Thickness(10, 4, 10, 4) };
            if (danger) b.Foreground = GuestRow.Res("PdcDangerBrush");
            b.Click += async (_, _) => { b.IsEnabled = false; try { await act(); } finally { b.IsEnabled = true; } };
            actions.Children.Add(b);
        }
        Act("Run now", () => GuestDialogs.RunJobNowAsync(job));
        Act("Edit", async () => { if (await GuestDialogs.EditJobAsync(XamlRoot, job)) { await LoadJobsAsync(); await LoadNotBackedUpAsync(); } });
        Act("Delete", async () =>
        {
            if (!await Dialogs.ConfirmAsync(XamlRoot, "Delete backup job?", $"{job.Schedule} → {job.Storage}: {job.Selection}\n\nExisting backups are kept.", "Delete", destructive: true)) return;
            try { await _state.Client!.DeleteBackupJobAsync(job.Id); _state.Info("Backup job", "Deleted"); }
            catch (Exception ex) { _state.Error("Backup job", ex.Message); }
            await LoadJobsAsync();
            await LoadNotBackedUpAsync();
        }, danger: true);
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);
        return grid;
    }

    // ---------------------------------------------------------------- filters and buttons

    private async void Chip_Click(object sender, RoutedEventArgs e)
    {
        SetChip((string)((Button)sender).Tag);
        await ReloadAsync();
    }

    private void SetChip(string key)
    {
        _view = key;
        foreach (var chip in new[] { ChipBackups, ChipJobs })
        {
            var on = (string)chip.Tag == key;
            chip.Background = on ? GuestRow.Res("PdcAccentSubtleBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            chip.Foreground = on ? GuestRow.Res("PdcAccentBrush") : GuestRow.Res("PdcTextBrush");
        }
        StorageFilters.Visibility = key == "backups" ? Visibility.Visible : Visibility.Collapsed;
        BtnPrune.Visibility = key == "backups" ? Visibility.Visible : Visibility.Collapsed;
        ItemList.ItemsSource = null;
        EmptyText.Visibility = Visibility.Collapsed;
    }

    private async void NodeBox_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (!_loading) await LoadStoragesAsync(); }
    private async void StorageBox_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (!_loading) await LoadBackupsAsync(); }
    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) { if (_view == "backups") ShowBackups(Filtered(), "No backups here yet."); }
    private async void Refresh_Click(object sender, RoutedEventArgs e) { _ = LoadNotBackedUpAsync(); await ReloadAsync(); }

    private async void BackupNow_Click(object sender, RoutedEventArgs e)
        => await GuestDialogs.BackupNowAsync(XamlRoot, null, async () => { if (_view == "backups") await LoadBackupsAsync(); });

    private async void NewJob_Click(object sender, RoutedEventArgs e)
    {
        if (!await GuestDialogs.EditJobAsync(XamlRoot, null)) return;
        SetChip("jobs");
        await LoadJobsAsync();
        await LoadNotBackedUpAsync();
    }

    private async void Prune_Click(object sender, RoutedEventArgs e)
    {
        if (Node is not { } node || Storage is not { } storage) return;
        if (await GuestDialogs.PruneDialogAsync(XamlRoot, node, storage, _backups)) await LoadBackupsAsync();
    }
}
