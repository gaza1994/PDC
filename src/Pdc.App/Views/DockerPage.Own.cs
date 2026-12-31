using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Docker;
using Pdc.Core.Models;
using static Pdc.App.Views.DockerUi;

namespace Pdc.App.Views;

/// <summary>Several Docker machines: the menu that switches between them, and adding one you already have.</summary>
public sealed partial class DockerPage
{
    private void Add(View? how) { _adding = how; Update(); }

    /// <summary>"docker", or "docker2" and so on when that's taken.</summary>
    private string FreeName()
    {
        var taken = _state.Guests.Select(g => g.Name).Concat(Docker.Machines.Select(m => m.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return taken.Contains("docker") ? Enumerable.Range(2, 99).Select(i => $"docker{i}").First(n => !taken.Contains(n)) : "docker";
    }

    private Button MachinesMenu()
    {
        var menu = new MenuFlyout();
        void Item(string text, Func<Task> act)
        {
            var i = new MenuFlyoutItem { Text = text };
            i.Click += async (_, _) => { try { await act(); } catch (Exception ex) { _state.Error(text.TrimEnd('…'), ex.Message); } };
            menu.Items.Add(i);
        }
        foreach (var m in Docker.Machines)
        {
            var i = new RadioMenuFlyoutItem { Text = m.Name + (m.Ready ? "" : " (not set up yet)"), IsChecked = m == Docker.Machine, GroupName = "docker-machines" };
            i.Click += async (_, _) => { try { await SwitchToAsync(XamlRoot, Docker, m); } catch (Exception ex) { _state.Error(m.Name, ex.Message); } };
            menu.Items.Add(i);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        Item("Set up another…", () => { Add(View.SetUp); return Task.CompletedTask; });
        Item("Add one I already have…", () => { Add(View.Own); return Task.CompletedTask; });
        if (Docker.Machine is { Added: true })
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            Item("Remove it from PDC…", LeaveAsync);
        }
        var b = new Button { Content = "Machines ▾", Style = Ui.Style("PdcButton"), Flyout = menu };
        ToolTipService.SetToolTip(b, "Switch to another Docker machine, or add one");
        return b;
    }

    /// <summary>Also used by Ctrl+K.</summary>
    internal static async Task SwitchToAsync(XamlRoot root, DockerService docker, DockerMachine m)
    {
        if (m == docker.Machine) return;
        if (docker.WhyNotSwitch is { } why) throw new InvalidOperationException(why);
        if (docker.Unsaved.Count > 0 && !await Dialogs.ConfirmAsync(root, $"Switch to {m.Name}?", $"Changes you haven't deployed are lost: {string.Join(", ", docker.Unsaved)}.", "Switch", destructive: true)) return;
        await docker.SwitchAsync(m);
    }

    private async Task LeaveAsync()
    {
        var m = Docker.Machine!;
        if (!await Dialogs.ConfirmAsync(XamlRoot, $"Remove {m.Name} from PDC?", "Its containers, stacks and data stay as they are. PDC takes its key off the machine and stops showing it here.", "Remove it")) return;
        if (await Docker.LeaveAsync()) _state.Info("Docker", $"{m.Name} is no longer in PDC.");
        else _state.Error($"{m.Name} is no longer in PDC", "PDC couldn't reach it to take its key off. The key can't be used any more, but you can delete the line ending in \"PDC\" from /root/.ssh/authorized_keys on it.");
    }

    // ---------------------------------------------------------------- one you already have

    private async void BuildOwn()
    {
        _banner.Title = "Add a Docker machine you already have";
        _banner.Subtitle = "A VM, a container or another computer with Docker on it. PDC signs in to it and leaves everything else alone.";
        _banner.Actions = Buttons(
            Docker.Machine is null ? Ui.Button("Set up a new one instead", () => { Add(null); return Task.CompletedTask; }) : Ui.Button("Cancel", () => { Add(null); return Task.CompletedTask; }));
        var ring = Ui.Ring();
        Body.Children.Add(ring);
        try
        {
            if (!_state.Tools.HasSsh) throw new InvalidOperationException("Windows' OpenSSH client is missing. Add it in Windows Settings, under Optional features.");
            var key = await Docker.NewKeyAsync();
            if (_view != View.Own || !Body.Children.Contains(ring)) return;
            Body.Children.Remove(ring);
            Body.Children.Add(OwnForm(key));
        }
        catch (Exception ex)
        {
            if (Body.Children.Remove(ring)) Message("PDC can't add a machine yet", ex.Message);
        }
    }

    private FrameworkElement OwnForm((string Private, string Public) key)
    {
        var have = Docker.Machines.Select(m => m.VmId).ToHashSet();
        var guests = _state.Guests.Where(g => g.IsRunning && !have.Contains(g.VmId)).OrderBy(g => g.VmId).ToList();
        string Label(Guest g) => $"{(string.IsNullOrWhiteSpace(g.Name) ? g.VmId.ToString() : g.Name)}  ({(g.Type == GuestType.Lxc ? "CT" : "VM")} {g.VmId})";
        var which = Combo("Machine", [("", "Choose…"), .. guests.Select(g => (g.VmId.ToString(), Label(g))), ("other", "Another computer")]);
        var address = new TextBox { Header = "Address", PlaceholderText = "192.168.1.20", CornerRadius = new CornerRadius(6), IsEnabled = false };
        var name = new TextBox { Header = "Name in PDC", CornerRadius = new CornerRadius(6), IsEnabled = false };
        var row = new Grid { ColumnSpacing = 12 };
        foreach (var w in new[] { 1.6, 1.2, 1.2 }) row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w, GridUnitType.Star) });
        Put(row, 0, which); Put(row, 1, address); Put(row, 2, name);
        foreach (var e in new FrameworkElement[] { which, address, name }) e.VerticalAlignment = VerticalAlignment.Bottom;

        var command = new TextBox
        {
            Text = DockerScripts.LetInCommand(key.Public), IsReadOnly = true, TextWrapping = TextWrapping.Wrap, FontFamily = Mono, FontSize = 12,
            MaxHeight = 120, CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 6, 18, 6),
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(command, "Command");
        var why = Ui.Label("", 13);
        var openShell = Ui.Button("Open a shell in it", async () => { if (Chosen() is { } g) await _state.EnterContainerAsync(g); });
        var byHand = Card("Let PDC in", Stacked(10, why, command, Buttons(
            Ui.Button("Copy", () =>
            {
                var d = new Windows.ApplicationModel.DataTransfer.DataPackage();
                d.SetText(command.Text);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(d);
                _state.Info("Docker", "Copied. Paste it into a shell on that machine.");
                return Task.CompletedTask;
            }), openShell)));
        byHand.Visibility = Visibility.Collapsed;

        var problem = Ui.Label("", 13);
        problem.Foreground = Ui.Brush("PdcDangerBrush");
        problem.IsTextSelectionEnabled = true;
        problem.Visibility = Visibility.Collapsed;
        void Say(string? text) { problem.Text = text ?? ""; problem.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible; }

        Guest? Chosen() => guests.FirstOrDefault(g => g.VmId.ToString() == Picked(which));
        // The agent's way was tried and didn't work: from then on, the command.
        var hand = false;
        var go = Ui.Button("Add this machine", () => Task.CompletedTask, primary: true);
        go.IsEnabled = false;

        void Show()
        {
            var g = Chosen();
            var some = Picked(which) is { Length: > 0 };
            address.IsEnabled = name.IsEnabled = go.IsEnabled = some;
            var byCommand = some && (hand || g?.Type != GuestType.Qemu);
            byHand.Visibility = byCommand ? Visibility.Visible : Visibility.Collapsed;
            openShell.Visibility = g?.Type == GuestType.Lxc ? Visibility.Visible : Visibility.Collapsed;
            why.Text = hand ? "PDC couldn't do this through the guest agent, so run this on the VM yourself, once. It checks Docker works there, then adds PDC's key for root."
                : "Run this on it once, as root or with sudo. It checks Docker works there, then adds PDC's key for root.";
            go.Content = byCommand ? "I've run it, add this machine" : "Add this machine";
        }
        which.SelectionChanged += async (_, _) =>
        {
            hand = false;
            Say(null);
            Show();
            var g = Chosen();
            (address.Text, name.Text) = ("", g is null ? "" : string.IsNullOrWhiteSpace(g.Name) ? $"docker-{g.VmId}" : g.Name);
            if (g is null) return;
            try { if (DockerJoin.Best(await _state.Client!.GetGuestIpv4Async(g)) is { } ip && Chosen() == g && address.Text.Length == 0) address.Text = ip; }
            catch (Exception ex) { Log.Write($"Docker: no address for {g.VmId}: {ex.Message}"); }
        };

        go.Click += async (_, _) =>
        {
            Say(null);
            var g = Chosen();
            if (DockerJoin.Address(address.Text) is not { } at) { Say("Fill in its address, like 192.168.1.20. Add :2222 if its SSH server uses another port."); return; }
            var called = name.Text.Trim();
            if (called.Length is 0 or > 40) { Say("Give it a name of up to 40 characters."); return; }
            if (Docker.Unsaved.Count > 0 && !await Dialogs.ConfirmAsync(XamlRoot, $"Switch to {called}?", $"PDC shows one Docker machine at a time. Changes you haven't deployed are lost: {string.Join(", ", Docker.Unsaved)}.", "Add it", destructive: true)) return;
            go.IsEnabled = which.IsEnabled = false;
            try
            {
                await Dialogs.WhileWorkingAsync(XamlRoot, $"Adding {called}", "Letting PDC in, then checking Docker answers…", AddAsync(g, at, called));
                return; // the page starts afresh with the new machine
            }
            catch (Exception ex) { Say(ex.Message); }
            which.IsEnabled = true;
            Show();
        };
        async Task AddAsync(Guest? g, (string, int) at, string called)
        {
            IReadOnlyList<string> identity = [];
            if (g?.Type == GuestType.Qemu && !hand)
                try { identity = await Docker.LetInAsync(g, key.Public); }
                catch (Pdc.Core.Api.PveApiException ex) { hand = true; throw new InvalidOperationException($"The VM's guest agent didn't do it: {ex.Message}"); }
            await Docker.AddAsync(called, g, at, key, identity);
        }

        var about = Stacked(9);
        foreach (var t in new[]
                 {
                     "PDC makes a private key just for this machine and keeps it in Windows Credential Manager.",
                     "It signs in as root. Anyone who can use Docker on a machine can already do anything root can.",
                     "On the machine it adds one line to root's allowed keys, and a small .pdc folder in root's home. No services, and no settings changed.",
                     "New stacks go in /opt/stacks. Ones already running show up too.",
                     "You can remove it from PDC later, which takes the key off again.",
                 }) about.Children.Add(new TextBlock { Text = t, FontSize = 13, TextWrapping = TextWrapping.Wrap });
        return Columns(1.45, 1, Stacked(16, Card("Which machine", row), byHand, problem, Buttons(go)), Card("What PDC does", about));
    }
}
