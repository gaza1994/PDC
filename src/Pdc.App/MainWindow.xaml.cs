using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Input;
using Pdc.App.Services;
using Pdc.App.Views;
using Windows.System;

namespace Pdc.App;

public sealed partial class MainWindow : Window
{
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer _taskTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly Dictionary<string, Type> _pages = new()
    {
        ["home"] = typeof(HomePage),
        ["hosts"] = typeof(HostsPage),
        ["docker"] = typeof(DockerPage),
        ["images"] = typeof(ImagesPage),
        ["backups"] = typeof(BackupsPage),
        ["datacenter"] = typeof(DatacenterPage),
        ["activity"] = typeof(ActivityPage),
        ["mcp"] = typeof(McpPage),
        ["ask"] = typeof(AskPage),
        ["settings"] = typeof(SettingsPage),
    };

    private const int MinWidth = 960, MinHeight = 600;

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => SetMinimumSize();

    private void SetMinimumSize()
    {
        if (AppWindow.Presenter is not OverlappedPresenter p || Root.XamlRoot is not { } xr) return;
        var scale = xr.RasterizationScale;
        p.PreferredMinimumWidth = (int)(MinWidth * scale);
        p.PreferredMinimumHeight = (int)(MinHeight * scale);
    }

    private string _passthroughKey = "";

    private void Update_Click(object sender, RoutedEventArgs e) => Updates.RestartToUpdate();

    /// <summary>Tells Windows which parts of the title bar are controls rather than drag area.</summary>
    private void UpdateTitleBarPassthrough()
    {
        if (TopBar.XamlRoot is not { } root) return;
        var scale = root.RasterizationScale;
        var rects = new List<Windows.Graphics.RectInt32>();
        foreach (FrameworkElement e in new FrameworkElement[] { SearchButton, UpdateButton, TopActions })
        {
            if (e.Visibility != Visibility.Visible || e.ActualWidth <= 0) continue;
            var b = e.TransformToVisual(null).TransformBounds(new Windows.Foundation.Rect(0, 0, e.ActualWidth, e.ActualHeight));
            rects.Add(new Windows.Graphics.RectInt32((int)Math.Round(b.X * scale), (int)Math.Round(b.Y * scale),
                (int)Math.Round(b.Width * scale), (int)Math.Round(b.Height * scale)));
        }
        // LayoutUpdated fires often: only tell Windows when something actually moved.
        var key = string.Join(";", rects.Select(r => $"{r.X},{r.Y},{r.Width},{r.Height}"));
        if (key == _passthroughKey) return;
        _passthroughKey = key;
        if (AppWindow is not { } window) return; // closing: layout still runs once more
        InputNonClientPointerSource.GetForWindowId(window.Id).SetRegionRects(NonClientRegionKind.Passthrough, rects.ToArray());
    }

    public MainWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        // The whole top bar drags the window; the search box and buttons are cut out of it
        // as pass-through regions so they still take clicks.
        SetTitleBar(TopBar);
        TopBar.LayoutUpdated += (_, _) => UpdateTitleBarPassthrough();
        Updates.ReadyChanged += () => UpdateButton.Visibility = Updates.Ready is null ? Visibility.Collapsed : Visibility.Visible;
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "pdc.ico"));
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1400, 900));
        // Don't let the window shrink past the point where the sidebar and a page still fit.
        // The minimum is in screen pixels, so it's scaled for the display once the content knows it.
        Root.Loaded += (_, _) =>
        {
            SetMinimumSize();
            Root.XamlRoot.Changed -= OnXamlRootChanged;
            Root.XamlRoot.Changed += OnXamlRootChanged;
        };
        if (AppWindow.TitleBar is { } tb)
        {
            tb.PreferredHeightOption = TitleBarHeightOption.Tall;
            tb.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
            tb.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        }

        var state = AppState.Current;
        state.Notify += ShowToast;
        state.Tasks.CollectionChanged += (_, _) => UpdateActivity();
        state.InventoryChanged += (_, _) => { if (Sidebar.Visibility == Visibility.Visible) RebuildNav(); };
        _toastTimer.Tick += (_, _) => { Toast.IsOpen = false; _toastTimer.Stop(); };
        // Task history and progress, from PDC and anywhere else (web UI, other users, backups).
        _taskTimer.Tick += async (_, _) => await AppState.Current.SyncTasksAsync();

        state.Docker.Changed += () => { if (Sidebar.Visibility == Visibility.Visible) RebuildNav(); };
        state.Mcp.Host.Changed += () => { if (Sidebar.Visibility == Visibility.Visible) RebuildNav(); };
        state.Mcp.Start(this);
        Closed += (_, _) => { state.Mcp.Stop(); state.Docker.Disconnect(); };

        AddHotkeys();
        ShowLogin();
    }

    public void ShowLogin()
    {
        _taskTimer.Stop();
        ClosePalette();
        Sidebar.Visibility = Visibility.Collapsed;
        SidebarColumn.Width = new GridLength(0);
        SearchButton.Visibility = Visibility.Collapsed;
        TopActions.Visibility = Visibility.Collapsed;
        SessionText.Text = "PVE Desktop Client";
        ContentFrame.Navigate(typeof(LoginPage));
    }

    public void ShowWorkspace()
    {
        Sidebar.Visibility = Visibility.Visible;
        SidebarColumn.Width = new GridLength(230);
        SearchButton.Visibility = Visibility.Visible;
        TopActions.Visibility = Visibility.Visible;
        var p = AppState.Current.Profile!;
        SessionText.Text = $"{p.Name} · {AppState.Current.Client!.Username}";
        _navSignature = "";
        Navigate("home");
        _ = AppState.Current.SyncTasksAsync();
        _ = AppState.Current.Docker.ConnectAsync();
        _taskTimer.Start();
    }

    /// <summary>Opens the page for one node.</summary>
    public void OpenHost(string node, string? tab = null) => Navigate("host", node, tab);

    /// <summary>Opens the page for one guest.</summary>
    public void OpenGuest(int vmid) => Navigate("guest", vmid);

    /// <summary>
    /// Goes to a place in the app: home, guests, guest (vmid), hosts, host (node), docker, container (name), stack (name, or none for a new one), images, backups,
    /// activity, datacenter or settings. The sidebar follows: Guests opens out on a guest's page,
    /// Hosts on a host's page. For a host, <paramref name="tab"/> picks the tab to open on (e.g. "updates").
    /// </summary>
    public void Navigate(string key, object? arg = null, string? tab = null)
    {
        if (key == "inventory") key = "guests";
        switch (key)
        {
            case "guests":
                if (ContentFrame.Content is InventoryPage list) list.ShowList();
                else ContentFrame.Navigate(typeof(InventoryPage));
                break;
            case "guest" when arg is int vmid:
                if (ContentFrame.Content is InventoryPage inv) inv.ShowGuest(vmid);
                else ContentFrame.Navigate(typeof(InventoryPage), vmid);
                break;
            case "host" when arg is string node:
                if (!(ContentFrame.Content is HostPage hp && hp.Node == node)) ContentFrame.Navigate(typeof(HostPage), node);
                if (tab is not null && ContentFrame.Content is HostPage page) page.ShowTab(tab);
                break;
            case "container" when arg is string c:
                if (ContentFrame.Content is not ContainerPage) ContentFrame.Navigate(typeof(ContainerPage), c);
                (ContentFrame.Content as ContainerPage)?.Show(c, tab);
                break;
            case "stack":
                // Without a name: a new one.
                if (ContentFrame.Content is not StackPage) ContentFrame.Navigate(typeof(StackPage), arg);
                (ContentFrame.Content as StackPage)?.Show(arg as string ?? "", tab ?? (_navKey == "stack" ? null : "summary"));
                break;
            case "docker" when tab is not null:
                if (ContentFrame.Content is DockerPage dp) dp.ShowTab(tab);
                else ContentFrame.Navigate(typeof(DockerPage), tab);
                break;
            default:
                if (!_pages.TryGetValue(key, out var type)) return;
                if (ContentFrame.CurrentSourcePageType != type) ContentFrame.Navigate(type);
                break;
        }
        _navKey = key;
        _navArg = arg;
        RebuildNav();
    }

    private void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        AppState.Current.Disconnect();
        ShowLogin();
    }

    private void Activity_Click(object sender, RoutedEventArgs e) => Navigate("activity");
    private void Search_Click(object sender, RoutedEventArgs e) => OpenPalette();

    private XamlRoot Xr => Root.XamlRoot;
    private async void NewLxc_Click(object sender, RoutedEventArgs e) => await GuestDialogs.CreateLxcAsync(Xr);
    private async void NewVm_Click(object sender, RoutedEventArgs e) => await GuestDialogs.CreateVmAsync(Xr);
    private async void NewCloudVm_Click(object sender, RoutedEventArgs e) => await GuestDialogs.CloudImageVmAsync(Xr);
    private async void NewClone_Click(object sender, RoutedEventArgs e) => await GuestDialogs.CloneAsync(Xr, null);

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

    private void UpdateActivity()
    {
        var running = AppState.Current.Tasks.Count(t => t.IsRunning && !AppState.IsConsoleTask(t.Type));
        foreach (var t in AppState.Current.Tasks) t.PropertyChanged -= TaskChanged;
        foreach (var t in AppState.Current.Tasks) t.PropertyChanged += TaskChanged;
        ActivityButtonText.Text = running > 0 ? $"Activity · {running} running" : "Activity";
        if (Sidebar.Visibility == Visibility.Visible) RebuildNav();
    }

    private void TaskChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TrackedTask.IsRunning)) UpdateActivity();
    }

    // Ctrl+K: command palette. Ctrl+E: enter the open container. Ctrl+Shift+T: host shell. F5: refresh.
    private void AddHotkeys()
    {
        void Add(VirtualKey key, VirtualKeyModifiers mods, Action action)
        {
            var acc = new KeyboardAccelerator { Key = key, Modifiers = mods };
            acc.Invoked += (_, a) => { a.Handled = true; action(); };
            Root.KeyboardAccelerators.Add(acc);
        }
        Add(VirtualKey.K, VirtualKeyModifiers.Control, () => { if (AppState.Current.Client is not null) OpenPalette(); });
        Add(VirtualKey.E, VirtualKeyModifiers.Control, () => (ContentFrame.Content as InventoryPage)?.EnterSelected());
        Add(VirtualKey.T, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, () =>
        {
            if (ContentFrame.Content is InventoryPage inv) inv.HostShellForSelected();
            else if (ContentFrame.Content is HostPage hp) AppState.Current.OpenHostShell(hp.Node);
            else if (AppState.Current.Nodes.FirstOrDefault() is { } n) AppState.Current.OpenHostShell(n.Name);
        });
        Add(VirtualKey.F5, VirtualKeyModifiers.None, () => { if (AppState.Current.Client is not null) _ = AppState.Current.RefreshAsync(); });
        Root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
    }
}
