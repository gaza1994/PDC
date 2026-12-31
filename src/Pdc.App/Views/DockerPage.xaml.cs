using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Docker;
using static Pdc.App.Views.DockerUi;

namespace Pdc.App.Views;

/// <summary>
/// Docker. Shows whichever fits: the set-up screen, its progress, or the machine with its containers.
/// Only the parts that changed are redrawn, so nothing flickers or moves under the mouse.
/// </summary>
public sealed partial class DockerPage : Page
{
    private enum View { None, SetUp, Progress, Gone, Other, Stopped, Connecting, Offline, Machine, Own }

    private readonly AppState _state = AppState.Current;
    private DockerService Docker => _state.Docker;
    private readonly DispatcherTimer _slow = new() { Interval = TimeSpan.FromMinutes(5) };
    private View _view;
    /// <summary>Adding another machine: a new one (SetUp) or one you already have (Own).</summary>
    private View? _adding;
    private string? _machine;
    private PageBanner _banner = new();

    public DockerPage()
    {
        InitializeComponent();
        _slow.Tick += async (_, _) => await Docker.RefreshRoomAsync();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        Docker.Changed += Update;
        Docker.Figures += UpdateFigures;
        _state.InventoryChanged += OnInventory;
        _view = View.None;
        _machine = Docker.Machine?.Id;
        if (e.Parameter is string tab) _tab = tab;
        Docker.Look();
        _slow.Start();
        Update();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        Docker.Changed -= Update;
        Docker.Figures -= UpdateFigures;
        _state.InventoryChanged -= OnInventory;
        _slow.Stop();
        Docker.LookAway();
    }

    private void OnInventory(object? sender, EventArgs e) => Update();

    /// <summary>Opens a tab of the machine: overview, stacks, containers, images, volumes or networks.</summary>
    public void ShowTab(string tab)
    {
        if (tab == _tab) return;
        _tab = tab;
        if (_view == View.Machine) Open(tab);
    }

    private View Wanted()
    {
        if (_adding is { } a) return a;
        if (Docker.Machine is not { } m) return View.SetUp;
        if (!m.Ready) return View.Progress;
        if (Docker.Session is not null) return View.Machine;
        if (Docker.Connecting) return View.Connecting;
        if (m.VmId == 0) return View.Offline;
        if (Docker.Vm is not { } vm) return _state.Guests.Count == 0 ? View.Connecting : View.Gone;
        return Docker.MaybeNotOurs ? View.Other : vm.IsRunning ? View.Offline : View.Stopped;
    }

    private void Update()
    {
        if (_state.Client is null || Frame is null) return;
        if (Docker.Machine?.Id != _machine)
        {
            // Another machine: start the page afresh, so nothing of the last one stays behind.
            _machine = Docker.Machine?.Id;
            Frame.Navigate(typeof(DockerPage));
            return;
        }
        var want = Wanted();
        if (want != _view)
        {
            var from = _view;
            _view = want;
            Body.Children.Clear();
            _banner = new PageBanner { Title = "Docker", Glyph = "\uF158", Art = "docker" };
            Body.Children.Add(_banner);
            if (want is View.Gone or View.Other or View.Stopped or View.Offline) _banner.Actions = MachinesMenu();
            switch (want)
            {
                case View.Own: BuildOwn(); break;
                case View.SetUp: BuildSetUp(); break;
                case View.Progress: BuildProgress(); break;
                case View.Machine:
                    BuildMachine();
                    _ = Docker.RefreshRoomAsync();
                    break;
                case View.Connecting:
                    _banner.Subtitle = $"Connecting to {Docker.Machine!.Name}…";
                    Body.Children.Add(Ui.Ring());
                    break;
                case View.Gone:
                    Message($"{Docker.Machine!.Name} ({Docker.Machine.VmId}) isn't on this host any more",
                        "It was deleted or moved somewhere PDC can't see. You can forget it here and set up a new one.",
                        ForgetIt());
                    break;
                case View.Other:
                    Message($"VM {Docker.Machine!.VmId} may not be your Docker machine",
                        $"It's called {Docker.Vm!.DisplayName}, and its notes don't have the line PDC put in {Docker.Machine.Name}'s. If you deleted that VM, Proxmox may have given its number to this one: forget the old one here and set up a new one. If you only changed the notes, carry on.",
                        ForgetIt(), Docker.Vm.IsRunning ? Ui.Button("It's the right one, connect", () => Docker.ConnectAsync())
                            : Ui.Button("It's the right one, start it", () => Ui.Run($"Start {Docker.Vm!.DisplayName}", c => c.GuestActionAsync(Docker.Vm!, "start"))), OpenVm());
                    break;
                case View.Stopped:
                    Message($"{Docker.Machine!.Name} is switched off", "Your containers start again with it.",
                        Ui.Button("Start it", () => Ui.Run($"Start {Docker.Vm!.DisplayName}", c => c.GuestActionAsync(Docker.Vm!, "start")), primary: true));
                    break;
                case View.Offline:
                    Message($"Can't reach {Docker.Machine!.Name}", Docker.ConnectError ?? "It may still be starting.",
                        Ui.Button("Try again", () => Docker.ConnectAsync(), primary: true), Docker.Vm is null ? new Grid() : OpenVm());
                    // Just started, or the connection dropped: give it a moment, then try by itself.
                    if (from != View.Connecting) _ = RetryAsync();
                    break;
            }
            if (want is View.Stopped or View.Offline) _ = Docker.CheckIsOursAsync();
        }
        if (want == View.Progress) UpdateProgress();
        if (want == View.Machine) UpdateMachine();
    }

    private Button ForgetIt() => Ui.Button("Forget it", async () =>
    {
        if (await Dialogs.ConfirmAsync(XamlRoot, "Forget this Docker machine?", "PDC deletes its key, so it can't sign in to that machine again, even if you restore it from a backup.", "Forget it", destructive: true))
            Docker.Forget();
    });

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

    private string Kind => Docker.Vm?.Type == Pdc.Core.Models.GuestType.Lxc ? "CT" : "VM";

    private Button OpenVm()
    {
        var b = Ui.Button($"Open {Kind} {Docker.Machine!.VmId}", () => { App.MainWindow?.OpenGuest(Docker.Machine!.VmId); return Task.CompletedTask; });
        if (Docker.Machine!.VmId == 0) b.Visibility = Visibility.Collapsed;
        return b;
    }
}
