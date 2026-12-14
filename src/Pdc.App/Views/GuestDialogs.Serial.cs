using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Api;
using Pdc.Core.Models;

namespace Pdc.App.Views;

public static partial class GuestDialogs
{
    private const string GettyUnit = "serial-getty@ttyS0.service";

    // Package managers whose interruption can leave a system half-upgraded.
    private const string PackageManagerCheck =
        "pgrep -a -x 'apt|apt-get|aptitude|dpkg|unattended-upgr|dnf|yum|rpm|zypper|pacman|apk|snap' || true";

    /// <summary>
    /// A guest's text console. Containers go straight to pct console. VMs are checked first: without
    /// a serial port the host only answers "unable to find a serial interface", so instead PDC says
    /// what's missing and, for Linux VMs, offers to set the whole thing up: add the port, restart,
    /// turn on a login on the port through the guest agent, and open the console.
    /// </summary>
    public static async Task SerialConsoleAsync(XamlRoot root, Guest g)
    {
        if (g.Type == GuestType.Lxc || State.Client is not { } client) { await State.OpenTextConsoleAsync(g); return; }

        Dictionary<string, string> cfg;
        IReadOnlyList<PendingChange> pending;
        try
        {
            cfg = await client.GetConfigAsync(g);
            pending = await client.GetPendingAsync(g);
        }
        catch (PveApiException) { await State.OpenTextConsoleAsync(g); return; } // can't check: let the host answer

        var serial = pending.FirstOrDefault(p => p.Key == "serial0");
        var live = cfg.ContainsKey("serial0") && (serial is null || serial.Current is not null);
        if (live) { await State.OpenTextConsoleAsync(g); return; }

        var windows = cfg.TryGetValue("ostype", out var os) && os.StartsWith("win", StringComparison.OrdinalIgnoreCase);
        var waiting = serial is { IsDelete: false }; // added, but the VM hasn't been restarted since
        if (windows) { await WindowsSerialAsync(root, g, cfg, waiting); return; }

        await SetUpSerialAsync(root, g, cfg, waiting);
    }

    /// <summary>
    /// The ▾ menu's "Set up serial console…": the full set-up when the VM has no working port, or,
    /// when it already has one, just turning on the login inside the guest (no restart).
    /// </summary>
    public static async Task SetUpSerialConsoleAsync(XamlRoot root, Guest g)
    {
        if (g.Type != GuestType.Qemu || State.Client is not { } client) return;
        const string title = "Serial console set-up";
        Dictionary<string, string> cfg;
        IReadOnlyList<PendingChange> pending;
        try
        {
            cfg = await client.GetConfigAsync(g);
            pending = await client.GetPendingAsync(g);
        }
        catch (PveApiException ex) { State.Error(title, ex.Message); return; }

        var serial = pending.FirstOrDefault(p => p.Key == "serial0");
        var live = cfg.ContainsKey("serial0") && (serial is null || serial.Current is not null);
        var windows = cfg.TryGetValue("ostype", out var os) && os.StartsWith("win", StringComparison.OrdinalIgnoreCase);
        var waiting = serial is { IsDelete: false };
        var name = g.DisplayName;

        if (!live)
        {
            if (windows) await WindowsSerialAsync(root, g, cfg, waiting);
            else await SetUpSerialAsync(root, g, cfg, waiting);
            return;
        }
        if (windows)
        {
            await Dialogs.Create(root, "Serial console", Para(
                $"{name} already has a serial port. Windows only uses it for its Emergency Management Services console: " +
                "turn that on inside Windows with \"bcdedit /ems on\" and \"bcdedit /emssettings EMSPORT:1 EMSBAUDRATE:115200\", then restart it."),
                "OK", null).ShowAsync();
            return;
        }
        if (!g.IsRunning || g.IsPaused)
        {
            State.Error(title, $"{name} already has a serial port. Start it, then run set-up again to turn on the login on it.");
            return;
        }

        var dlg = Dialogs.Create(root, "Set up serial console", Para(
            $"{name} already has a working serial port. Set up will turn on a text login on it ({GettyUnit}) through the guest agent, " +
            $"so it's there now and after every boot, then open the console. {name} won't restart."),
            "Set up and open", "Cancel");
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            var (ok, r) = await Dialogs.WhileCheckingAsync(root, "Set up serial console", $"Turning on the login in {name}…",
                ct => client.AgentExecAsync(g, ["sh", "-c", $"systemctl enable --now {GettyUnit}"], TimeSpan.FromSeconds(30), ct));
            if (!ok || r is null) return;
            if (!r.Exited || r.ExitCode != 0)
            {
                State.Error(title, $"Couldn't turn on the login: {Tail(r.Error.Length > 0 ? r.Error : r.Output)}");
                return;
            }
        }
        catch (PveApiException ex)
        {
            State.Error(title, $"The guest agent in {name} didn't answer ({ex.Message}). Run \"systemctl enable --now {GettyUnit}\" in the guest yourself.");
            return;
        }
        await State.OpenTextConsoleAsync(g);
    }

    // ---------------------------------------------------------------- Linux: full set-up

    private static async Task SetUpSerialAsync(XamlRoot root, Guest g, Dictionary<string, string> cfg, bool waiting)
    {
        var name = g.DisplayName;
        var running = g.IsRunning && !g.IsPaused;

        // Is a package manager busy inside the guest? A restart now could leave it half-done.
        string? busy = null;
        if (running && State.Client is { } c)
        {
            try
            {
                var (ok, r) = await Dialogs.WhileCheckingAsync(root, "Set up serial console", $"Checking {name}…",
                    ct => c.AgentExecAsync(g, ["sh", "-c", PackageManagerCheck], TimeSpan.FromSeconds(10), ct));
                if (!ok) return;
                if (r is { Exited: true } && r.Output.Trim().Length > 0) busy = r.Output.Trim();
            }
            catch (PveApiException) { /* no agent: can't tell */ }
        }

        var panel = new StackPanel { Spacing = 12, MaxWidth = 560 };
        panel.Children.Add(Para(waiting
            ? $"{name} has a serial port, but it only appears after a restart, and nothing inside the guest is listening on it yet."
            : $"{name} has no serial port, so there's no serial console to open yet."));
        panel.Children.Add(Para("Set up will:"));
        var steps = new List<string>();
        if (!waiting) steps.Add("Add a serial port to the VM.");
        steps.Add(running ? $"Restart {name}: a clean shut down from inside the guest, then start." : $"Start {name}.");
        steps.Add($"Once it's back, turn on a text login on the port inside the guest ({GettyUnit}), through the guest agent.");
        steps.Add("Open the serial console.");
        panel.Children.Add(Para(string.Join("\n", steps.Select((s, i) => $"{i + 1}.  {s}"))));

        CheckBox? confirm = null;
        if (running)
        {
            panel.Children.Add(Warn($"{name} will restart. Anything unsaved inside it is lost, and whatever it runs stops for a minute or two."));
            if (busy is not null)
                panel.Children.Add(Warn($"A package manager is running in {name} right now:\n{busy}\n\nRestarting during an install or upgrade can leave packages half-installed. Wait for it to finish first."));
            confirm = new CheckBox { Content = $"Restart {name} now" };
            panel.Children.Add(confirm);
        }

        var dlg = Dialogs.Create(root, waiting ? "Finish serial console set-up" : "Set up serial console", panel,
            running ? "Set up and restart" : "Set up and start", "Cancel");
        dlg.SecondaryButtonText = "Open web console instead";
        if (confirm is not null)
        {
            dlg.IsPrimaryButtonEnabled = false;
            confirm.Checked += (_, _) => dlg.IsPrimaryButtonEnabled = true;
            confirm.Unchecked += (_, _) => dlg.IsPrimaryButtonEnabled = false;
            dlg.DefaultButton = ContentDialogButton.Close;
        }

        switch (await dlg.ShowAsync())
        {
            case ContentDialogResult.Primary:
                await Dialogs.WhileWorkingAsync(root, "Set up serial console",
                    $"Setting up the serial console in {g.DisplayName}: " + (running ? "restarting it, " : "starting it, ") +
                    "then turning on the login. This takes a minute or two. You can hide this box: the console opens when it's done.",
                    RunSerialSetUpAsync(g, cfg, waiting, running));
                break;
            case ContentDialogResult.Secondary:
                State.OpenWebConsole(g);
                break;
        }
    }

    /// <summary>The set-up itself, after the user agreed. Reports each step as a toast; the restart shows in Activity.</summary>
    private static async Task RunSerialSetUpAsync(Guest g, Dictionary<string, string> cfg, bool waiting, bool running)
    {
        if (State.Client is not { } client) return;
        var name = g.DisplayName;
        const string title = "Serial console set-up";

        // 1. The port.
        if (!waiting)
        {
            try
            {
                var changes = new Dictionary<string, string?> { ["serial0"] = "socket" };
                if (cfg.TryGetValue("digest", out var digest)) changes["digest"] = digest;
                await client.SetConfigAsync(g, changes);
            }
            catch (PveApiException ex) { State.Error(title, $"Couldn't add a serial port: {ex.Message}"); return; }
        }

        // 2. Restart (applies the pending port) or start.
        State.Info(title, running ? $"Restarting {name}…" : $"Starting {name}…");
        var ok = await State.RunTaskAsync(running ? $"Reboot VM {g.VmId}" : $"Start VM {g.VmId}",
            c => c.GuestActionAsync(g, running ? "reboot" : "start"));
        if (!ok) { State.Error(title, $"{name} didn't {(running ? "restart" : "start")}, so set-up stopped. The serial port is added; restart it yourself, then open Serial console again."); return; }

        // 3. Wait for the guest agent, then turn on the login on ttyS0.
        State.Info(title, $"Waiting for {name} to boot…");
        var fresh = State.Guests.FirstOrDefault(x => x.VmId == g.VmId) ?? g;
        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(3);
        string? lastError = null;
        var enabled = false;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var r = await client.AgentExecAsync(fresh, ["sh", "-c", $"systemctl enable --now {GettyUnit}"], TimeSpan.FromSeconds(30));
                if (r.Exited && r.ExitCode == 0) { enabled = true; break; }
                lastError = (r.Error.Length > 0 ? r.Error : r.Output).Trim();
                break; // the agent answered but the command failed: retrying won't help
            }
            catch (PveApiException ex) { lastError = ex.Message; } // agent not up yet
            await Task.Delay(TimeSpan.FromSeconds(5));
        }
        if (!enabled)
        {
            State.Error(title, $"The serial port is ready, but PDC couldn't turn on the login inside {name}" +
                (lastError is { Length: > 0 } ? $" ({lastError})" : "") +
                $". Run \"systemctl enable --now {GettyUnit}\" in the guest (Run command or SSH), then open Serial console.");
            return;
        }

        // 4. Open it.
        State.Info(title, "Done. Opening the serial console.");
        await State.OpenTextConsoleAsync(fresh);
    }

    // ---------------------------------------------------------------- Windows: port only

    private static async Task WindowsSerialAsync(XamlRoot root, Guest g, Dictionary<string, string> cfg, bool waiting)
    {
        var name = g.DisplayName;
        if (waiting)
        {
            var d = Dialogs.Create(root, "Serial port not active yet",
                Para($"{name} has a serial port waiting to be added. It only appears after the VM is fully shut down and started again (a restart from inside the guest isn't enough)."),
                "Open web console instead", "Close");
            if (await d.ShowAsync() == ContentDialogResult.Primary) State.OpenWebConsole(g);
            return;
        }

        var dlg = Dialogs.Create(root, "No serial port", Para(
            $"{name} has no serial port, so there's no serial console to open.\n\n" +
            "Windows only uses a serial port for its Emergency Management Services console, which has to be turned on inside Windows (bcdedit /ems on). " +
            "Add a port anyway? It takes effect after the VM is fully shut down and started again."),
            "Add serial port", "Cancel");
        dlg.SecondaryButtonText = "Open web console instead";
        switch (await dlg.ShowAsync())
        {
            case ContentDialogResult.Primary:
                try
                {
                    var changes = new Dictionary<string, string?> { ["serial0"] = "socket" };
                    if (cfg.TryGetValue("digest", out var digest)) changes["digest"] = digest;
                    await State.Client!.SetConfigAsync(g, changes);
                    State.Info("Serial port added", g.IsRunning ? $"Shut down and start {name} to use it." : $"It's ready when {name} next starts.");
                }
                catch (PveApiException ex) { State.Error("Couldn't add a serial port", ex.Message); }
                break;
            case ContentDialogResult.Secondary:
                State.OpenWebConsole(g);
                break;
        }
    }

    private static TextBlock Para(string s) => new() { Text = s, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };

    private static Border Warn(string s) => new()
    {
        Background = Ui.Brush("PdcAccentSubtleBrush"),
        BorderBrush = Ui.Brush("PdcDangerBrush"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(10, 8, 10, 8),
        Child = new TextBlock { Text = s, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
    };
}
