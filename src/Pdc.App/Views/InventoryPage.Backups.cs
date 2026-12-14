using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pdc.Core.Models;

namespace Pdc.App.Views;

/// <summary>The guest's Backups tab: its backups on every backup storage of its node.</summary>
public sealed partial class InventoryPage
{
    private async Task BuildGuestBackupsAsync(Guest g)
    {
        if (_state.Client is not { } client) return;
        BackupsPanel.Children.Clear();
        var head = new Grid();
        head.Children.Add(new TextBlock { Text = "BACKUPS OF THIS GUEST", Style = (Style)Application.Current.Resources["PdcCaps"], VerticalAlignment = VerticalAlignment.Center });
        var now = new Button { Content = "Back up now", Style = (Style)Application.Current.Resources["PdcPrimaryButton"], HorizontalAlignment = HorizontalAlignment.Right };
        now.Click += async (_, _) => await GuestDialogs.BackupNowAsync(XamlRoot, [g], () => Reload());
        head.Children.Add(now);
        BackupsPanel.Children.Add(head);
        var ring = new ProgressRing { IsActive = true, Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Left };
        BackupsPanel.Children.Add(ring);

        var all = new List<BackupItem>();
        var errors = new List<string>();
        try
        {
            foreach (var s in await client.GetStoragesAsync(g.Node, "backup"))
            {
                try { all.AddRange(await client.GetBackupsAsync(g.Node, s.Storage, g.VmId)); }
                catch (Exception ex) { errors.Add($"{s.Storage}: {ex.Message}"); }
            }
        }
        catch (Exception ex) { errors.Add(ex.Message); }
        if (_selected?.VmId != g.VmId || _tab != "backups") return;
        BackupsPanel.Children.Remove(ring);

        foreach (var b in all.Where(b => b.VmId == g.VmId).OrderByDescending(b => b.CreatedUnix))
            BackupsPanel.Children.Add(new Border
            {
                Background = GuestRow.Res("PdcBgBrush"), CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 2, 8, 2),
                Child = GuestDialogs.BackupRow(XamlRoot, g.Node, b, () => Reload(), showGuest: false),
            });
        if (all.Count == 0)
            BackupsPanel.Children.Add(Label("No backups of this guest yet. \"Back up now\" makes one; the Backups page can schedule them."));
        foreach (var e in errors) BackupsPanel.Children.Add(Label(e));

        Task Reload() => _selected?.VmId == g.VmId && _tab == "backups" ? BuildGuestBackupsAsync(g) : Task.CompletedTask;
    }

    private async void BackupNow_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is { } g) await GuestDialogs.BackupNowAsync(XamlRoot, [g]);
    }
}
