using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pdc.App.Services;
using Pdc.Core.Api;
using Pdc.Core.Models;

namespace Pdc.App.Views;

public static partial class GuestDialogs
{
    // What the guest has, in KEY=value lines, so the dialog can say exactly what set-up will do.
    private const string RdpCheckScript = """
        for p in apt-get dnf zypper; do command -v $p >/dev/null 2>&1 && { echo PM=$p; break; }; done
        ls /usr/share/xsessions/*.desktop >/dev/null 2>&1 && echo DESKTOP=yes || echo DESKTOP=no
        command -v dnf >/dev/null 2>&1 && [ ! -e /etc/fedora-release ] && ! rpm -q epel-release >/dev/null 2>&1 && echo EPEL=needed
        command -v xrdp >/dev/null 2>&1 && find /usr/lib /usr/lib64 -path '*xrdp*' -name libxup.so 2>/dev/null | grep -q . && echo XRDP=yes || echo XRDP=no
        systemctl is-active xrdp >/dev/null 2>&1 && echo XRDPRUN=yes || echo XRDPRUN=no
        pgrep -a -x 'apt|apt-get|aptitude|dpkg|unattended-upgr|dnf|yum|rpm|zypper|pacman|apk|snap' | sed 's/^/BUSY=/' || true
        """;

    // Install xrdp and its Xorg module (xorgxrdp: without it the session fails with "error loading
    // libxup.so") with whichever package manager the guest has, (re)start it, and open the firewall if one is on.
    private const string RdpInstallScript = """
        set -e
        if command -v apt-get >/dev/null 2>&1; then
          export DEBIAN_FRONTEND=noninteractive
          apt-get update -q
          apt-get install -y -q xrdp xorgxrdp
        elif command -v dnf >/dev/null 2>&1; then
          # Rocky, Alma, RHEL and friends: xrdp lives in EPEL, which is off by default. Fedora has it built in.
          if [ ! -e /etc/fedora-release ] && ! rpm -q epel-release >/dev/null 2>&1; then
            dnf install -y epel-release || dnf install -y "https://dl.fedoraproject.org/pub/epel/epel-release-latest-$(rpm -E %rhel).noarch.rpm"
          fi
          dnf install -y xrdp xorgxrdp || dnf install -y xrdp
        elif command -v zypper >/dev/null 2>&1; then
          zypper --non-interactive install xrdp xorgxrdp || zypper --non-interactive install xrdp
        else
          echo "No supported package manager (apt, dnf or zypper) found." >&2; exit 3
        fi
        # Give each Remote Desktop login its own desktop session. Without this, a user already logged in
        # elsewhere (the web console, an earlier session) shares that session's D-Bus and the desktop
        # (XFCE, GNOME...) quits at once: you log in and are dropped straight back out.
        f=/etc/xrdp/startwm.sh
        if [ -f "$f" ] && ! grep -q 'PDC:' "$f"; then
          sed -i '1a # PDC: a fresh desktop session, even if this user is logged in elsewhere\nunset DBUS_SESSION_BUS_ADDRESS\nunset XDG_RUNTIME_DIR' "$f"
        fi
        systemctl enable xrdp
        systemctl restart xrdp
        if command -v ufw >/dev/null 2>&1 && ufw status 2>/dev/null | grep -q "Status: active"; then ufw allow 3389/tcp; fi
        if command -v firewall-cmd >/dev/null 2>&1 && firewall-cmd --state >/dev/null 2>&1; then firewall-cmd --permanent --add-port=3389/tcp && firewall-cmd --reload; fi
        echo XRDP-READY
        """;

    // Windows: allow Remote Desktop connections and turn on the built-in firewall rules
    // (the group is named by resource id so it works in any language).
    private const string RdpWindowsScript =
        "Set-ItemProperty -Path 'HKLM:\\System\\CurrentControlSet\\Control\\Terminal Server' -Name fDenyTSConnections -Value 0; " +
        "Enable-NetFirewallRule -Group '@FirewallAPI.dll,-28752'; 'RDP-READY'";

    /// <summary>
    /// Makes Remote Desktop work for a running VM through the guest agent. Linux: installs and
    /// starts xrdp (no restart). Windows: turns on Remote Desktop and its firewall rules. Then connects.
    /// </summary>
    public static async Task SetUpRemoteDesktopAsync(XamlRoot root, Guest g)
    {
        if (g.Type != GuestType.Qemu || State.Client is not { } client) return;
        var name = g.DisplayName;
        const string title = "Remote Desktop set-up";
        if (!g.IsRunning || g.IsPaused)
        {
            State.Error(title, $"Start {name} first: set-up runs inside the VM through the guest agent.");
            return;
        }

        // Ask the guest what it has before saying what set-up will do. Through the agent this
        // can take several seconds, so it runs behind a "Checking…" box.
        bool windows;
        AgentExecResult check;
        try
        {
            (var ok, var res) = await Dialogs.WhileCheckingAsync(root, "Set up Remote Desktop", $"Checking {name}…", async ct =>
            {
                var win = false;
                try { win = (await client.GetConfigAsync(g, ct)).TryGetValue("ostype", out var os) && os.StartsWith("win", StringComparison.OrdinalIgnoreCase); }
                catch (PveApiException) { }
                var r = win
                    ? await client.AgentExecAsync(g, ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", "(Get-CimInstance Win32_OperatingSystem).Caption"], TimeSpan.FromSeconds(30), ct)
                    : await client.AgentExecAsync(g, ["sh", "-c", RdpCheckScript], TimeSpan.FromSeconds(20), ct);
                return (win, r);
            });
            if (!ok) return;
            (windows, check) = res;
        }
        catch (PveApiException ex)
        {
            State.Error(title, $"The guest agent in {name} didn't answer ({ex.Message}). Set-up needs it installed and running.");
            return;
        }

        if (windows) await SetUpWindowsRdpAsync(root, g, client, check);
        else await SetUpLinuxRdpAsync(root, g, client, check);
    }

    private static async Task SetUpLinuxRdpAsync(XamlRoot root, Guest g, PveClient client, AgentExecResult check)
    {
        var name = g.DisplayName;
        const string title = "Remote Desktop set-up";

        var checkError = !check.Exited ? "it didn't finish within 20 seconds" : check.Error.Length > 0 ? check.Error : $"exit code {check.ExitCode}, no output";
        var facts = check.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.Split('=', 2)).Where(p => p.Length == 2)
            .GroupBy(p => p[0]).ToDictionary(x => x.Key, x => x.Select(p => p[1]).ToList());
        string? Fact(string k) => facts.TryGetValue(k, out var v) ? v.FirstOrDefault() : null;
        if (Fact("DESKTOP") is null)
        {
            // The check script didn't run to the end, so its answers would be wrong guesses.
            State.Error(title, $"Couldn't check {name} through the guest agent: {Tail(checkError)}");
            return;
        }
        var pm = Fact("PM");
        var hasDesktop = Fact("DESKTOP") == "yes";
        var installed = Fact("XRDP") == "yes";
        var busy = facts.TryGetValue("BUSY", out var b) ? string.Join("\n", b) : null;

        var panel = new StackPanel { Spacing = 12, MaxWidth = 560 };
        panel.Children.Add(Para(installed
            ? $"xrdp, the Remote Desktop server for Linux, is already installed in {name}. Set up will make sure it's running and starts at boot, then connect."
            : $"Set up will install xrdp, the Remote Desktop server for Linux, in {name} using {(pm ?? "its package manager").Replace("apt-get", "apt")}, start it, allow it through the firewall if one is on, then connect."));
        if (Fact("EPEL") == "needed" && !installed)
            panel.Children.Add(Para($"xrdp comes from EPEL (Extra Packages for Enterprise Linux), which isn't turned on in {name} yet, so set-up will add the EPEL repository first."));
        panel.Children.Add(Para($"{name} won't restart. Downloading and installing can take a few minutes. You'll log in with your account inside {name}."));
        panel.Children.Add(Para("If you're logged in to the desktop in the web console as the same user, log out there first: Remote Desktop starts its own session, and the same user in two places can show a black screen."));

        var canRun = true;
        if (!hasDesktop)
            panel.Children.Add(Warn($"{name} doesn't seem to have a desktop installed (no X sessions found). Remote Desktop would connect to a blank or failing session."));
        if (pm is null && !installed)
        {
            panel.Children.Add(Warn("No supported package manager (apt, dnf or zypper) was found, so PDC can't install xrdp here."));
            canRun = false;
        }
        if (busy is not null && !installed)
        {
            panel.Children.Add(Warn($"A package manager is running in {name} right now:\n{busy}\n\nInstalling needs it to finish first. Try again when it's done."));
            canRun = false;
        }

        var dlg = Dialogs.Create(root, "Set up Remote Desktop", panel, installed ? "Turn on and connect" : "Install and connect", "Cancel");
        dlg.IsPrimaryButtonEnabled = canRun;
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            var r = await Dialogs.WhileWorkingAsync(root, "Set up Remote Desktop",
                installed ? $"Starting xrdp in {name}…"
                          : $"Installing xrdp in {name}. This can take a few minutes. You can hide this box: PDC will connect when it's done.",
                client.AgentExecAsync(g, ["sh", "-c", RdpInstallScript], TimeSpan.FromMinutes(15)));
            if (!r.Exited)
            {
                State.Error(title, $"Still installing after 15 minutes; PDC stopped waiting. It may finish on its own: try Remote Desktop later.");
                return;
            }
            if (r.ExitCode != 0 || !r.Output.Contains("XRDP-READY"))
            {
                State.Error(title, $"Set-up failed (exit {r.ExitCode}): {Tail(r.Error.Length > 0 ? r.Error : r.Output)}");
                return;
            }
        }
        catch (PveApiException ex) { State.Error(title, ex.Message); return; }

        State.Info(title, $"Remote Desktop is ready in {name}. Connecting…");
        await State.RdpToGuestAsync(g);
    }

    private static async Task SetUpWindowsRdpAsync(XamlRoot root, Guest g, PveClient client, AgentExecResult check)
    {
        var name = g.DisplayName;
        const string title = "Remote Desktop set-up";
        var edition = check.Output.Trim();

        var panel = new StackPanel { Spacing = 12, MaxWidth = 560 };
        panel.Children.Add(Para($"Set up will turn on Remote Desktop in {name} and its Windows Firewall rules, then connect. {name} won't restart."));
        if (edition is { Length: > 0 }) panel.Children.Add(Para($"Windows edition: {edition}"));
        var home = edition?.Contains("Home", StringComparison.OrdinalIgnoreCase) == true;
        if (home) panel.Children.Add(Warn("Windows Home editions can't accept Remote Desktop connections. Use the web console or SPICE instead."));

        var dlg = Dialogs.Create(root, "Set up Remote Desktop", panel, "Turn on and connect", "Cancel");
        dlg.IsPrimaryButtonEnabled = !home;
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            var r = await Dialogs.WhileWorkingAsync(root, "Set up Remote Desktop", $"Turning on Remote Desktop in {name}…",
                client.AgentExecAsync(g, ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", RdpWindowsScript], TimeSpan.FromMinutes(1)));
            if (!r.Exited || r.ExitCode != 0 || !r.Output.Contains("RDP-READY"))
            {
                State.Error(title, $"Set-up failed{(r.ExitCode is { } c ? $" (exit {c})" : "")}: {Tail(r.Error.Length > 0 ? r.Error : r.Output)}");
                return;
            }
        }
        catch (PveApiException ex) { State.Error(title, ex.Message); return; }

        State.Info(title, $"Remote Desktop is on in {name}. Connecting…");
        await State.RdpToGuestAsync(g);
    }

    /// <summary>The last few lines of command output, for an error toast.</summary>
    private static string Tail(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length == 0 ? "no output" : string.Join(" · ", lines.TakeLast(3));
    }
}
