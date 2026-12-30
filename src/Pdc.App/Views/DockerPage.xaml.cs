using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Docker;

namespace Pdc.App.Views;

/// <summary>
/// Docker. Shows whichever fits: the set-up screen, its progress, or the machine with its containers.
/// Only the parts that changed are redrawn, so nothing flickers or moves under the mouse.
/// </summary>
public sealed partial class DockerPage : Page
{
    private enum View { None, SetUp, Progress, Gone, Stopped, Connecting, Offline, Machine }

    private readonly AppState _state = AppState.Current;
    private DockerService Docker => _state.Docker;
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer _slow = new() { Interval = TimeSpan.FromMinutes(5) };
    private View _view;
    private PageBanner _banner = new();

    public DockerPage()
    {
        InitializeComponent();
        _poll.Tick += async (_, _) => await Docker.RefreshContainersAsync();
        _slow.Tick += async (_, _) => await Docker.RefreshRoomAsync();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        Docker.Changed += Update;
        Docker.Figures += UpdateFigures;
        _state.InventoryChanged += OnInventory;
        _view = View.None;
        _poll.Start();
        _slow.Start();
        Update();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        Docker.Changed -= Update;
        Docker.Figures -= UpdateFigures;
        _state.InventoryChanged -= OnInventory;
        _poll.Stop();
        _slow.Stop();
        Docker.Session?.StopWatching();
    }

    private void OnInventory(object? sender, EventArgs e) => Update();

    private View Wanted()
    {
        if (Docker.Machine is not { } m) return View.SetUp;
        if (!m.Ready) return View.Progress;
        if (Docker.Session is not null) return View.Machine;
        if (Docker.Connecting) return View.Connecting;
        if (Docker.Vm is not { } vm) return _state.Guests.Count == 0 ? View.Connecting : View.Gone;
        return vm.IsRunning ? View.Offline : View.Stopped;
    }

    private void Update()
    {
        if (_state.Client is null) return;
        var want = Wanted();
        if (want != _view)
        {
            var from = _view;
            _view = want;
            Body.Children.Clear();
            _banner = new PageBanner { Title = "Docker", Glyph = "\uF158", Art = "docker" };
            Body.Children.Add(_banner);
            switch (want)
            {
                case View.SetUp: BuildSetUp(); break;
                case View.Progress: BuildProgress(); break;
                case View.Machine:
                    BuildMachine();
                    Docker.Session!.StartWatching();
                    _ = Docker.RefreshRoomAsync();
                    break;
                case View.Connecting:
                    _banner.Subtitle = $"Connecting to {Docker.Machine!.Name}…";
                    Body.Children.Add(Ui.Ring());
                    break;
                case View.Gone:
                    Message($"VM {Docker.Machine!.VmId} isn't on this host any more",
                        "It was deleted or moved somewhere PDC can't see. You can forget it here and set up a new one.",
                        Ui.Button("Forget it", async () =>
                        {
                            if (await Dialogs.ConfirmAsync(XamlRoot, "Forget this Docker machine?", "PDC deletes its key, so it can't sign in to that VM again, even if you restore it from a backup.", "Forget it", destructive: true))
                                Docker.Forget();
                        }));
                    break;
                case View.Stopped:
                    Message($"{Docker.Machine!.Name} is switched off", "Your containers start again with it.",
                        Ui.Button("Start it", () => Ui.Run($"Start {Docker.Vm!.DisplayName}", c => c.GuestActionAsync(Docker.Vm!, "start")), primary: true));
                    break;
                case View.Offline:
                    Message($"Can't reach {Docker.Machine!.Name}", Docker.ConnectError ?? "It may still be starting.",
                        Ui.Button("Try again", () => Docker.ConnectAsync(), primary: true), OpenVm());
                    // Just started, or the connection dropped: give it a moment, then try by itself.
                    if (from != View.Connecting) _ = RetryAsync();
                    break;
            }
        }
        if (want == View.Progress) UpdateProgress();
        if (want == View.Machine) UpdateMachine();
    }

    private async Task RetryAsync()
    {
        for (var i = 0; i < 6 && _view is View.Offline or View.Connecting; i++)
        {
            if (i > 0) await Task.Delay(8000);
            if (_view == View.Offline) await Docker.ConnectAsync();
        }
    }

    private void Message(string title, string text, params FrameworkElement[] actions)
    {
        var s = new StackPanel { Spacing = 10 };
        s.Children.Add(Ui.Strong(title, 16));
        s.Children.Add(Ui.Label(text));
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var a in actions) row.Children.Add(a);
        s.Children.Add(row);
        Body.Children.Add(new Border { Style = Ui.Style("PdcCard"), Child = s });
    }

    private Button OpenVm() => Ui.Button($"Open VM {Docker.Machine!.VmId}", () => { App.MainWindow?.OpenGuest(Docker.Machine!.VmId); return Task.CompletedTask; });

    // ---------------------------------------------------------------- building blocks

    private static FontFamily Mono => (FontFamily)Application.Current.Resources["PdcMonoFont"];

    /// <summary>A card with a titled header, as on the guest and home pages.</summary>
    private static Border Card(string title, UIElement body, UIElement? right = null)
    {
        var head = new Grid { Padding = new Thickness(16, 11, 16, 11), BorderBrush = Ui.Brush("PdcBorderBrush"), BorderThickness = new Thickness(0, 0, 0, 1) };
        head.Children.Add(Ui.Strong(title));
        if (right is FrameworkElement r) { r.HorizontalAlignment = HorizontalAlignment.Right; r.VerticalAlignment = VerticalAlignment.Center; head.Children.Add(r); }
        var s = new StackPanel();
        s.Children.Add(head);
        s.Children.Add(new Border { Padding = new Thickness(16, 14, 16, 16), Child = body });
        return new Border { Style = Ui.Style("PdcCard"), Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Top, Child = s };
    }

    private static Grid Columns(double left, double right, UIElement a, UIElement b)
    {
        var g = new Grid { ColumnSpacing = 16 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(left, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(right, GridUnitType.Star) });
        g.Children.Add(a);
        Grid.SetColumn((FrameworkElement)b, 1);
        g.Children.Add(b);
        return g;
    }

    private static StackPanel Stacked(double spacing, params UIElement[] items)
    {
        var s = new StackPanel { Spacing = spacing };
        foreach (var i in items) s.Children.Add(i);
        return s;
    }

    private static TextBlock Text(string text, string brush = "PdcTextBrush", double size = 13, bool mono = false)
    {
        var t = new TextBlock { Text = text, FontSize = size, Foreground = Ui.Brush(brush), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        if (mono) t.FontFamily = Mono;
        return t;
    }

    /// <summary>A thin bar, filled to a percentage, optionally with a mark for the week's peak.</summary>
    private static Grid Bar(double percent, string brush, double? mark = null, double height = 7)
    {
        var g = new Grid { Height = height + 6 };
        g.Children.Add(new Border { Height = height, CornerRadius = new CornerRadius(height / 2), Background = Ui.Brush("PdcTrackBrush") });
        Grid Split(double p)
        {
            var s = new Grid();
            s.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Clamp(p, 0.01, 100), GridUnitType.Star) });
            s.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.01, 100 - p), GridUnitType.Star) });
            g.Children.Add(s);
            return s;
        }
        if (percent > 0) Split(percent).Children.Add(new Border { Height = height, MinWidth = height, CornerRadius = new CornerRadius(height / 2), Background = Ui.Brush(brush) });
        if (mark is { } k) Split(k).Children.Add(new Border { Width = 2, HorizontalAlignment = HorizontalAlignment.Right, Background = Ui.Brush("PdcTextBrush") });
        return g;
    }
}
