using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Pdc.App.Services;
using Pdc.Core.Models;

namespace Pdc.App.Views;

/// <summary>ISO images and container templates: list, delete, download from a URL or the template catalogue, upload.</summary>
public sealed partial class ImagesPage : Page
{
    private readonly AppState _state = AppState.Current;
    private string _content = "iso"; // iso | vztmpl
    private bool _loading;

    public ImagesPage() => InitializeComponent();

    private string? Node => NodeBox.SelectedItem as string;
    private string? Storage => (StorageBox.SelectedItem as ComboBoxItem)?.Tag as string;
    private string Kind => _content == "iso" ? "ISO image" : "container template";

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        SetChip(_content);
        _loading = true;
        NodeBox.Items.Clear();
        foreach (var n in _state.Nodes.Where(n => n.IsOnline)) NodeBox.Items.Add(n.Name);
        NodeBox.SelectedIndex = NodeBox.Items.Count > 0 ? 0 : -1;
        _loading = false;
        await LoadStoragesAsync();
    }

    // ---------------------------------------------------------------- loading

    private async Task LoadStoragesAsync()
    {
        if (_state.Client is not { } client || Node is not { } node) { Show([], "No node is online."); return; }
        var keep = Storage;
        _loading = true;
        StorageBox.Items.Clear();
        try
        {
            foreach (var s in await client.GetStoragesAsync(node, _content))
                StorageBox.Items.Add(new ComboBoxItem { Content = s.Storage, Tag = s.Storage, DataContext = s });
        }
        catch (Exception ex) { _state.Error("Storages", ex.Message); }
        var items = StorageBox.Items.Cast<ComboBoxItem>().ToList();
        StorageBox.SelectedItem = items.FirstOrDefault(i => (string)i.Tag == keep) ?? items.FirstOrDefault();
        _loading = false;
        await LoadFilesAsync();
    }

    private async Task LoadFilesAsync()
    {
        var hasStorage = Storage is not null;
        BtnDownload.IsEnabled = BtnUpload.IsEnabled = BtnCatalogue.IsEnabled = hasStorage;
        BtnCatalogue.Visibility = _content == "vztmpl" ? Visibility.Visible : Visibility.Collapsed;
        SpaceText.Text = (StorageBox.SelectedItem as ComboBoxItem)?.DataContext is StorageInfo si && si.Total > 0
            ? $"{Fmt.Bytes(si.Avail)} free of {Fmt.Bytes(si.Total)}" : "";
        if (_state.Client is not { } client || Node is not { } node || Storage is not { } storage)
        {
            Show([], $"No storage on this node holds {(_content == "iso" ? "ISO images" : "container templates")}. Turn the content type on for a storage under Datacenter → Storage in the web UI.");
            return;
        }
        try
        {
            var files = await client.GetStorageContentAsync(node, storage, _content);
            if (Node == node && Storage == storage)
                Show(files, _content == "iso"
                    ? "No ISO images here yet. Download one from a URL or upload one from this PC."
                    : "No container templates here yet. Get templates opens the catalogue of ready-made ones.");
        }
        catch (Exception ex) { Show([], ex.Message); }
    }

    private void Show(IReadOnlyList<StorageItem> files, string emptyMessage)
    {
        FileList.ItemsSource = files.Select(BuildRow).ToList();
        EmptyText.Text = emptyMessage;
        EmptyText.Visibility = files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private Grid BuildRow(StorageItem f)
    {
        var grid = new Grid { Padding = new Thickness(4, 8, 4, 8), ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.Children.Add(new Border
        {
            Width = 34, Height = 34, CornerRadius = new CornerRadius(7), Background = GuestRow.Res("PdcSurfaceHoverBrush"),
            Child = new FontIcon { Glyph = _content == "iso" ? "" : "", FontSize = 15,
                Foreground = GuestRow.Res(_content == "iso" ? "PdcAccentBrush" : "PdcLxcBrush") },
        });

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
        text.Children.Add(new TextBlock { Text = f.FileName, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        var when = f.CreatedUnix > 0 ? $"  ·  {DateTimeOffset.FromUnixTimeSeconds(f.CreatedUnix).LocalDateTime:dd MMM yyyy}" : "";
        text.Children.Add(new TextBlock { Text = $"{Fmt.Bytes(f.Size)}{when}  ·  {f.VolId}", Style = (Style)Application.Current.Resources["PdcMono"] });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var del = new Button { Style = (Style)Application.Current.Resources["PdcButton"], Tag = f, VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(del, $"Delete {f.FileName}");
        del.Content = new FontIcon { Glyph = "", FontSize = 13, Foreground = GuestRow.Res("PdcDangerBrush") };
        del.Click += Delete_Click;
        Grid.SetColumn(del, 2);
        grid.Children.Add(del);
        return grid;
    }

    // ---------------------------------------------------------------- filters

    private async void Chip_Click(object sender, RoutedEventArgs e)
    {
        SetChip((string)((Button)sender).Tag);
        await LoadStoragesAsync();
    }

    private void SetChip(string key)
    {
        _content = key;
        foreach (var chip in new[] { ChipIso, ChipTmpl })
        {
            var on = (string)chip.Tag == key;
            chip.Background = on ? GuestRow.Res("PdcAccentSubtleBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            chip.Foreground = on ? GuestRow.Res("PdcAccentBrush") : GuestRow.Res("PdcTextBrush");
        }
    }

    private async void NodeBox_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (!_loading) await LoadStoragesAsync(); }
    private async void StorageBox_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (!_loading) await LoadFilesAsync(); }
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadStoragesAsync();

    // ---------------------------------------------------------------- actions

    /// <summary>Runs a node task (tracked in Activity) and reloads the list when it ends.</summary>
    private async Task RunAsync(string title, Func<Pdc.Core.Api.PveClient, Task<string>> start)
    {
        await _state.RunTaskAsync(title, start);
        await LoadFilesAsync();
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not StorageItem f || Node is not { } node || Storage is not { } storage) return;
        if (!await Dialogs.ConfirmAsync(XamlRoot, $"Delete {f.FileName}?",
                $"This removes the {Kind} from {storage} on {node}. Guests already created from it aren't affected" +
                (_content == "iso" ? ", but a VM with it still in its CD drive won't start until you eject it." : "."),
                "Delete", destructive: true)) return;
        await RunAsync($"Delete {f.FileName}", c => c.DeleteVolumeAsync(node, storage, f.VolId));
    }

    private async void DownloadUrl_Click(object sender, RoutedEventArgs e)
    {
        if (_state.Client is not { } client || Node is not { } node || Storage is not { } storage) return;
        var url = new TextBox { Header = "URL", PlaceholderText = _content == "iso" ? "https://…/ubuntu-24.04-live-server-amd64.iso" : "https://…/template.tar.zst" };
        var name = new TextBox { Header = "Save as" };
        var status = new TextBlock { Style = (Style)Application.Current.Resources["PdcMono"], TextWrapping = TextWrapping.Wrap };
        var algo = new ComboBox { Header = "Checksum (optional)", MinWidth = 140, SelectedIndex = 0 };
        foreach (var alg in new[] { "none", "sha256", "sha512", "sha1", "md5", "sha224", "sha384" }) algo.Items.Add(alg);
        algo.SelectedIndex = 0;
        var sum = new TextBox { Header = " ", PlaceholderText = "Paste the published checksum" };
        var sumRow = new Grid { ColumnSpacing = 10 };
        sumRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        sumRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        sumRow.Children.Add(algo);
        Grid.SetColumn(sum, 1);
        sumRow.Children.Add(sum);

        // The node fetches the file itself, so the URL has to be reachable from the node, not this PC.
        url.LostFocus += async (_, _) =>
        {
            var u = url.Text.Trim();
            if (!Uri.TryCreate(u, UriKind.Absolute, out _)) return;
            status.Text = "Checking the URL from the node…";
            try
            {
                var (file, size) = await client.QueryUrlAsync(node, u);
                if (string.IsNullOrWhiteSpace(name.Text) && file is not null) name.Text = file;
                status.Text = size > 0 ? $"{Fmt.Bytes(size)}" : "Size unknown";
            }
            catch (Exception ex) { status.Text = ex.Message; }
        };

        var form = new StackPanel { Spacing = 12, MinWidth = 520 };
        form.Children.Add(new TextBlock { Text = $"{node} downloads the {Kind} straight into {storage}. Nothing passes through this PC.", TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["PdcLabel"] });
        form.Children.Add(url);
        form.Children.Add(name);
        form.Children.Add(status);
        form.Children.Add(sumRow);
        var dlg = Dialogs.Create(XamlRoot, $"Download {Kind}", form, "Download");
        dlg.Resources["ContentDialogMaxWidth"] = 680.0;
        dlg.PrimaryButtonClick += (_, args) =>
        {
            if (!Uri.TryCreate(url.Text.Trim(), UriKind.Absolute, out Uri? _parsed)) { status.Text = "Enter a full URL starting with http:// or https://."; args.Cancel = true; }
            else if (string.IsNullOrWhiteSpace(name.Text)) { status.Text = "Enter a file name."; args.Cancel = true; }
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var file = name.Text.Trim();
        var a = algo.SelectedItem as string;
        await RunAsync($"Download {file}", c => c.DownloadUrlAsync(node, storage, _content, url.Text.Trim(), file,
            a == "none" ? null : sum.Text, a == "none" ? null : a));
    }

    private async void Upload_Click(object sender, RoutedEventArgs e)
    {
        if (_state.Client is not { } client || Node is not { } node || Storage is not { } storage) return;
        var picker = new Windows.Storage.Pickers.FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow!));
        if (_content == "iso") picker.FileTypeFilter.Add(".iso");
        else foreach (var ext in new[] { ".zst", ".gz", ".xz", ".tgz", ".tar" }) picker.FileTypeFilter.Add(ext);
        var picked = await picker.PickSingleFileAsync();
        if (picked is null) return;

        var title = $"Upload {picked.Name}";
        UploadPanel.Visibility = Visibility.Visible;
        UploadText.Text = $"Uploading {picked.Name} to {storage} on {node}…";
        UploadBar.Value = 0;
        BtnUpload.IsEnabled = false;
        var progress = new Progress<double>(p =>
        {
            UploadBar.Value = p * 100;
            UploadText.Text = $"Uploading {picked.Name} to {storage} on {node}: {p:P0}";
        });
        string upid;
        try
        {
            upid = await client.UploadAsync(node, storage, _content, picked.Path, progress);
        }
        catch (Exception ex)
        {
            UploadPanel.Visibility = Visibility.Collapsed;
            BtnUpload.IsEnabled = true;
            _state.Error(title, ex.Message);
            return;
        }
        UploadText.Text = $"Uploaded. {node} is moving {picked.Name} into place…";
        UploadBar.IsIndeterminate = true;
        await RunAsync(title, _ => Task.FromResult(upid));
        UploadBar.IsIndeterminate = false;
        UploadPanel.Visibility = Visibility.Collapsed;
        BtnUpload.IsEnabled = true;
    }

    private async void Catalogue_Click(object sender, RoutedEventArgs e)
    {
        if (_state.Client is not { } client || Node is not { } node || Storage is not { } storage) return;
        IReadOnlyList<ApplianceInfo> all;
        try { all = await client.GetAppliancesAsync(node); }
        catch (Exception ex) { _state.Error("Template catalogue", ex.Message); return; }

        var search = new TextBox { PlaceholderText = "Search: debian, ubuntu, alpine, wordpress…" };
        var list = new ListView { SelectionMode = ListViewSelectionMode.Single, Height = 380 };
        var note = new TextBlock { Style = (Style)Application.Current.Resources["PdcLabel"], TextWrapping = TextWrapping.Wrap,
            Text = all.Count == 0 ? "The catalogue is empty. The node refreshes it daily; you can force it with `pveam update` in a host shell." : "" };
        void Fill()
        {
            var q = search.Text.Trim();
            list.ItemsSource = all.Where(a => q.Length == 0 || a.Template.Contains(q, StringComparison.OrdinalIgnoreCase)
                                                || a.Headline.Contains(q, StringComparison.OrdinalIgnoreCase))
                .Select(a =>
                {
                    var row = new StackPanel { Padding = new Thickness(2, 6, 2, 6), Spacing = 1, Tag = a };
                    row.Children.Add(new TextBlock { Text = a.Headline.Length > 0 ? a.Headline : a.Template, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                    row.Children.Add(new TextBlock { Text = $"{a.Template}  ·  {a.Section}", Style = (Style)Application.Current.Resources["PdcMono"] });
                    return row;
                }).ToList();
        }
        search.TextChanged += (_, _) => Fill();
        Fill();

        var form = new StackPanel { Spacing = 10, MinWidth = 600 };
        form.Children.Add(new TextBlock { Text = $"Ready-made container templates. The one you pick downloads to {storage} on {node}.", TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["PdcLabel"] });
        form.Children.Add(search);
        form.Children.Add(list);
        form.Children.Add(note);
        var dlg = Dialogs.Create(XamlRoot, "Get container templates", form, "Download");
        dlg.Resources["ContentDialogMaxWidth"] = 760.0;
        dlg.IsPrimaryButtonEnabled = false;
        list.SelectionChanged += (_, _) => dlg.IsPrimaryButtonEnabled = list.SelectedItem is not null;
        list.DoubleTapped += (_, _) => { if (list.SelectedItem is not null) { list.Tag = "go"; dlg.Hide(); } };
        var result = await dlg.ShowAsync();
        if ((result != ContentDialogResult.Primary && (string?)list.Tag != "go") || (list.SelectedItem as FrameworkElement)?.Tag is not ApplianceInfo pick) return;
        await RunAsync($"Download {pick.Template}", c => c.DownloadApplianceAsync(node, storage, pick.Template));
    }
}
