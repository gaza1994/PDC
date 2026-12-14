using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Pdc.App.Services;
using Pdc.App.Views;
using Windows.System;

namespace Pdc.App;

public sealed partial class MainWindow : Window
{
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly Dictionary<string, Type> _pages = new()
    {
        ["inventory"] = typeof(InventoryPage),
        ["hosts"] = typeof(HostsPage),
        ["images"] = typeof(ImagesPage),
        ["backups"] = typeof(BackupsPage),
        ["datacenter"] = typeof(DatacenterPage),
        ["activity"] = typeof(ActivityPage),
        ["settings"] = typeof(SettingsPage),
    };

    public MainWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "pdc.ico"));
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1320, 860));
        if (AppWindow.TitleBar is { } tb)
        {
            tb.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
            tb.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        }

        var state = AppState.Current;
        state.Notify += ShowToast;
        state.Tasks.CollectionChanged += (_, _) => UpdateActivityBadge();
        _toastTimer.Tick += (_, _) => { Toast.IsOpen = false; _toastTimer.Stop(); };
        // Task history and progress, from PDC and anywhere else (web UI, other users, backups).
        _taskTimer.Tick += async (_, _) => await AppState.Current.SyncTasksAsync();

        AddHotkeys();
        ShowLogin();
    }

    private readonly DispatcherTimer _taskTimer = new() { Interval = TimeSpan.FromSeconds(3) };

    public void ShowLogin()
    {
        _taskTimer.Stop();
        Sidebar.Visibility = Visibility.Collapsed;
        SidebarColumn.Width = new GridLength(0);
        ContentFrame.Navigate(typeof(LoginPage));
    }

    public void ShowWorkspace()
    {
        Sidebar.Visibility = Visibility.Visible;
        SidebarColumn.Width = new GridLength(230);
        var p = AppState.Current.Profile!;
        SessionText.Text = $"{AppState.Current.Client!.Username} @ {p}";
        Navigate("inventory");
        _ = AppState.Current.SyncTasksAsync();
        _taskTimer.Start();
    }

    /// <summary>Opens the management page for one node (from the Hosts page).</summary>
    public void OpenHost(string node)
    {
        ContentFrame.Navigate(typeof(HostPage), node);
        foreach (var b in new[] { NavInventory, NavHosts, NavImages, NavBackups, NavDatacenter, NavActivity, NavSettings })
        {
            var selected = b == NavHosts;
            b.Background = selected ? (Brush)Application.Current.Resources["PdcAccentSubtleBrush"] : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            b.Foreground = selected ? (Brush)Application.Current.Resources["PdcAccentBrush"] : (Brush)Application.Current.Resources["PdcTextBrush"];
        }
    }

    public void Navigate(string key)
    {
        if (!_pages.TryGetValue(key, out var type)) return;
        if (ContentFrame.CurrentSourcePageType != type) ContentFrame.Navigate(type);
        foreach (var b in new[] { NavInventory, NavHosts, NavImages, NavBackups, NavDatacenter, NavActivity, NavSettings })
        {
            var selected = (string)b.Tag == key;
            b.Background = selected ? (Brush)Application.Current.Resources["PdcAccentSubtleBrush"] : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            b.Foreground = selected ? (Brush)Application.Current.Resources["PdcAccentBrush"] : (Brush)Application.Current.Resources["PdcTextBrush"];
        }
    }

    private void Nav_Click(object sender, RoutedEventArgs e) => Navigate((string)((Button)sender).Tag);

    private void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        AppState.Current.Disconnect();
        ShowLogin();
    }

    private void ShowToast(string title, string message, bool isError)
    {
        Toast.Title = title;
        Toast.Message = message;
        Toast.Severity = isError ? InfoBarSeverity.Error : InfoBarSeverity.Success;
        Toast.IsOpen = true;
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromSeconds(isError ? 10 : 3);
        _toastTimer.Start();
    }

    private void UpdateActivityBadge()
    {
        var running = AppState.Current.Tasks.Count(t => t.IsRunning && !AppState.IsConsoleTask(t.Type));
        foreach (var t in AppState.Current.Tasks) t.PropertyChanged -= TaskChanged;
        foreach (var t in AppState.Current.Tasks) t.PropertyChanged += TaskChanged;
        ActivityBadge.Visibility = running > 0 ? Visibility.Visible : Visibility.Collapsed;
        ActivityBadgeText.Text = running.ToString();
    }

    private void TaskChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TrackedTask.IsRunning)) UpdateActivityBadge();
    }

    // Ctrl+E: enter selected container. Ctrl+Shift+T: host shell for the selected guest's node. F5: refresh.
    private void AddHotkeys()
    {
        void Add(VirtualKey key, VirtualKeyModifiers mods, Action action)
        {
            var acc = new KeyboardAccelerator { Key = key, Modifiers = mods };
            acc.Invoked += (_, a) => { a.Handled = true; action(); };
            Root.KeyboardAccelerators.Add(acc);
        }
        Add(VirtualKey.E, VirtualKeyModifiers.Control, () => (ContentFrame.Content as InventoryPage)?.EnterSelected());
        Add(VirtualKey.T, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, () =>
        {
            if (ContentFrame.Content is InventoryPage inv) inv.HostShellForSelected();
            else if (AppState.Current.Nodes.FirstOrDefault() is { } n) AppState.Current.OpenHostShell(n.Name);
        });
        Add(VirtualKey.F5, VirtualKeyModifiers.None, () => { if (AppState.Current.Client is not null) _ = AppState.Current.RefreshAsync(); });
        Root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
    }
}
