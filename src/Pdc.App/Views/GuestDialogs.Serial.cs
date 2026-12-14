using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pdc.App.Services;
using Pdc.Core.Api;
using Pdc.Core.Models;

namespace Pdc.App.Views;

public static partial class GuestDialogs
{
    /// <summary>
    /// A guest's text console. Containers go straight to pct console. VMs are checked first: without
    /// a serial port the host only answers "unable to find a serial interface", so instead PDC says
    /// what's missing and offers to add the port (or open the web console).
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

        var name = g.DisplayName;
        if (serial is { IsDelete: false })
        {
            // Added, but the running VM hasn't picked it up yet.
            var waiting = Dialogs.Create(root, "Serial port not active yet",
                Text($"{name} has a serial port waiting to be added. It only appears after the VM is fully shut down and started again (a restart from inside the guest isn't enough)."),
                "Open web console instead", "Close");
            if (await waiting.ShowAsync() == ContentDialogResult.Primary) State.OpenWebConsole(g);
            return;
        }

        var dlg = Dialogs.Create(root, "No serial port", Text(
            $"{name} has no serial port, so there's no serial console to open.\n\n" +
            "Add one now? It takes effect after the VM is fully shut down and started again. " +
            "The guest also has to show a console on it. On most Linux systems that means running " +
            "\"systemctl enable --now serial-getty@ttyS0.service\" once (Run command can do it)."),
            "Add serial port", "Cancel");
        dlg.SecondaryButtonText = "Open web console instead";
        switch (await dlg.ShowAsync())
        {
            case ContentDialogResult.Primary:
                try
                {
                    var changes = new Dictionary<string, string?> { ["serial0"] = "socket" };
                    if (cfg.TryGetValue("digest", out var digest)) changes["digest"] = digest;
                    await client.SetConfigAsync(g, changes);
                    State.Info("Serial port added", g.IsRunning
                        ? $"Shut down and start {name} to use it."
                        : $"It's ready when {name} next starts.");
                }
                catch (PveApiException ex) { State.Error("Couldn't add a serial port", ex.Message); }
                break;
            case ContentDialogResult.Secondary:
                State.OpenWebConsole(g);
                break;
        }

        static TextBlock Text(string s) => new() { Text = s, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, MaxWidth = 520 };
    }
}
