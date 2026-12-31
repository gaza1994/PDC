using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Pdc.Core.Api;
using Pdc.Core.Launchers;
using Pdc.Core.Terminal;
using Pdc.Core.Models;
using Pdc.Core.Storage;
using Pdc.App.Views;

namespace Pdc.App.Services;

/// <summary>Everything the pages share: the connection, inventory, tasks and launchers.</summary>
public sealed class AppState
{
    public static AppState Current { get; } = new();

    public ProfileStore Store { get; } = new();
    public AppSettings Settings { get; private set; }
    public ToolLocator Tools { get; private set; }
    public ConsoleLauncher Launcher { get; private set; }

    public PveClient? Client { get; private set; }
    public ServerProfile? Profile => Client?.Profile;

    public IReadOnlyList<Guest> Guests { get; private set; } = [];
    public IReadOnlyList<NodeInfo> Nodes { get; private set; } = [];
    public ObservableCollection<TrackedTask> Tasks { get; } = [];

    /// <summary>Raised on the UI thread after the inventory changes.</summary>
    public event EventHandler? InventoryChanged;
    /// <summary>Raised on the UI thread with (title, message, isError) for the status bar.</summary>
    public event Action<string, string, bool>? Notify;
    /// <summary>Raised on the UI thread when a task starts or ends (for busy indicators).</summary>
    public event EventHandler? TasksChanged;

    /// <summary>The Docker machine for this connection, if one has been set up.</summary>
    public DockerService Docker { get; }

    /// <summary>What AI apps can see and ask for.</summary>
    public McpService Mcp { get; }

    private AppState()
    {
        Docker = new DockerService(this);
        Settings = Store.Load();
        Tools = ToolLocator.Detect(Settings.RemoteViewerPath, Settings.PreferWindowsTerminal);
        Launcher = new ConsoleLauncher(Tools);
        Mcp = new McpService(this);
    }

    public void SaveSettings()
    {
        Store.Save(Settings);
        Tools = ToolLocator.Detect(Settings.RemoteViewerPath, Settings.PreferWindowsTerminal);
        Launcher = new ConsoleLauncher(Tools);
    }

    public void SetClient(PveClient client)
    {
        Mcp.SignedOut();
        Docker.Disconnect();
        Client?.Dispose();
        Client = client;
        Settings.LastProfileId = client.Profile.Id;
        SaveSettings();
    }

    public void Disconnect()
    {
        Mcp.SignedOut();
        Docker.Disconnect();
        Client?.Dispose();
        Client = null;
        Guests = [];
        Nodes = [];
        Tasks.Clear();
    }

    public void Info(string title, string message) => Notify?.Invoke(title, message, false);
    public void Error(string title, string message) => Notify?.Invoke(title, message, true);

    // ---------------------------------------------------------------- inventory

    public async Task RefreshAsync()
    {
        if (Client is null) return;
        try
        {
            var guests = Client.GetGuestsAsync();
            var nodes = Client.GetNodesAsync();
            Guests = await guests;
            Nodes = await nodes;
            InventoryChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Error("Refresh failed", ex.Message);
        }
    }

    /// <summary>The guest's current node, re-read from the cluster because guests migrate.</summary>
    private async Task<Guest> FreshAsync(Guest g)
    {
        if (Client is null) return g;
        try
        {
            var all = await Client.GetGuestsAsync();
            return all.FirstOrDefault(x => x.VmId == g.VmId) ?? g;
        }
        catch { return g; }
    }

    // ---------------------------------------------------------------- tasks

    /// <summary>The running task for a guest, if there is one (from PDC or anywhere else).</summary>
    public TrackedTask? RunningTaskFor(int vmid) =>
        Tasks.FirstOrDefault(t => t.IsRunning && t.GuestId == vmid && !IsConsoleTask(t.Type));

    /// <summary>Console and shell sessions show in history but don't make a guest "busy".</summary>
    public static bool IsConsoleTask(string type) => type is "vncproxy" or "vncshell" or "termproxy" or "spiceproxy" or "spiceshell";

    private bool _syncing;

    /// <summary>
    /// Merges the cluster's task history (what the web UI's Tasks panel shows) into Activity:
    /// tasks started before PDC opened, or from the web UI, and the latest state of running ones.
    /// </summary>
    public async Task SyncTasksAsync()
    {
        if (Client is null || _syncing) return;
        _syncing = true;
        try
        {
            var history = await Client.GetClusterTasksAsync();
            var changed = false;
            foreach (var t in history)
            {
                if (Tasks.FirstOrDefault(x => x.Upid == t.Upid) is { } known)
                {
                    if (known.IsRunning && !t.IsRunning) { known.Apply(t); changed = true; }
                }
                else
                {
                    InsertTask(TrackedTask.FromHistory(t));
                    if (t.IsRunning) changed = true;
                }
            }
            if (changed) TasksChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) { Log.Write($"Task history sync failed: {ex}"); /* history is a nicety; needs Sys.Audit */ }
        finally { _syncing = false; }
    }

    /// <summary>Newest first.</summary>
    private void InsertTask(TrackedTask task)
    {
        var i = 0;
        while (i < Tasks.Count && Tasks[i].Started > task.Started) i++;
        Tasks.Insert(i, task);
    }

    /// <summary>
    /// Starts a PVE task, tracks it in the Activity list, waits for it (without blocking the UI)
    /// and refreshes the inventory when it ends. Returns true if the task succeeded.
    /// </summary>
    public async Task<bool> RunTaskAsync(string title, Func<PveClient, Task<string>> start)
    {
        if (Client is null) return false;
        var client = Client;
        string upid;
        try
        {
            upid = await start(client);
        }
        catch (Exception ex)
        {
            Error(title, ex.Message);
            return false;
        }
        if (string.IsNullOrEmpty(upid))
        {
            // Synchronous API call: already done.
            await RefreshAsync();
            return true;
        }

        var task = Tasks.FirstOrDefault(t => t.Upid == upid);
        if (task is null)
        {
            task = new TrackedTask(title, PveClient.NodeFromUpid(upid), upid, DateTime.Now, client.Username ?? "");
            InsertTask(task);
        }
        TasksChanged?.Invoke(this, EventArgs.Empty); // the guest shows it's busy; no toast needed
        PveTaskStatus s;
        try { s = await client.WaitForTaskAsync(task.Node, upid); }
        catch (Exception ex) { s = new PveTaskStatus("stopped", ex.Message); }

        task.IsRunning = false;
        task.Succeeded = s.Succeeded;
        task.Status = s.Succeeded ? "OK" : s.ExitStatus ?? "failed";
        if (s.Succeeded) Info(title, "Done");
        else Error(title, s.ExitStatus ?? "Failed");
        TasksChanged?.Invoke(this, EventArgs.Empty);
        await RefreshAsync();
        return s.Succeeded;
    }

    // ---------------------------------------------------------------- consoles

    private SshTarget SshFor(string node)
    {
        var ip = Nodes.FirstOrDefault(n => n.Name.Equals(node, StringComparison.OrdinalIgnoreCase))?.Ip;
        return ConsoleLauncher.ResolveSshTarget(Profile!, node, ip);
    }

    private void Launch(string what, LaunchCommand cmd)
    {
        try
        {
            ConsoleLauncher.Start(cmd);
        }
        catch (Exception ex)
        {
            Error($"Could not open {what}", ex.Message);
        }
    }

    /// <summary>
    /// Opens a PVE API terminal (what the web UI's Shell button uses) in a native terminal tab.
    /// Works with the PDC login alone: no SSH keys, nothing to change on the host.
    /// </summary>
    private async Task OpenApiTerminalAsync(string what, string apiPath, string title, string? initialInput = null, int initialInputDelayMs = 0)
    {
        try
        {
            var session = await Client!.CreateTermSessionAsync(apiPath, title, initialInput, initialInputDelayMs: initialInputDelayMs);
            ConsoleLauncher.Start(Launcher.ApiTerminal(TermHandoff.Offer(session), title));
        }
        catch (Exception ex)
        {
            Error($"Could not open {what}", ex.Message);
        }
    }

    /// <summary>API host shell when signed in as root@pam; otherwise SSH (a non-root API shell is only a login prompt).</summary>
    public void OpenHostShell(string node)
    {
        if (Client?.HasRootShell == true)
            _ = OpenApiTerminalAsync("host shell", $"nodes/{node}/termproxy", node);
        else
            Launch("host shell", Launcher.HostShell(SshFor(node), node));
    }

    /// <summary>Opens a root shell on the node and types a command into it (e.g. apt dist-upgrade).</summary>
    public void RunInHostShell(string node, string command, string title)
    {
        if (Client?.HasRootShell == true)
            _ = OpenApiTerminalAsync(title, $"nodes/{node}/termproxy", $"{node}: {title}", $" {command}\r");
        else
        {
            OpenHostShell(node);
            Info(title, $"Run this in the shell: {command}");
        }
    }

    public void SetupSshKey(string node) => Launch("SSH key setup", Launcher.SetupSshKey(SshFor(node), node));

    public async Task EnterContainerAsync(Guest ct)
    {
        if (ct.Type != GuestType.Lxc) return;
        var g = await FreshAsync(ct);
        if (!g.IsRunning) { Error("Enter container", $"CT {g.VmId} is not running."); return; }
        if (Client?.HasRootShell == true)
            // Root host shell on the container's node, then straight into the container.
            // Leaving the container logs out of the host too, which closes the tab. Leading space keeps it
            // out of the host's shell history.
            await OpenApiTerminalAsync("container shell", $"nodes/{g.Node}/termproxy", $"CT {g.VmId} {g.Name}".Trim(), $" clear; pct enter {g.VmId}; exit\r");
        else
            Launch("container shell", Launcher.EnterContainer(SshFor(g.Node), g));
    }

    public async Task OpenTextConsoleAsync(Guest guest)
    {
        var g = await FreshAsync(guest);
        // The guest's own console over the API (pct console / qm terminal equivalent): any user with console rights.
        var title = g.Type == GuestType.Lxc ? $"CT {g.VmId} console" : $"VM {g.VmId} serial";
        // A serial login prompt is printed once, when the guest starts its getty, so a fresh tab is
        // blank until a key is pressed. Press Enter for the user once the port has attached.
        if (g.Type == GuestType.Qemu)
            await OpenApiTerminalAsync("console", $"{Pdc.Core.Api.PveClient.GuestPath(g)}/termproxy", title, "\r", 800);
        else
            await OpenApiTerminalAsync("console", $"{Pdc.Core.Api.PveClient.GuestPath(g)}/termproxy", title);
    }

    public async Task SshToGuestAsync(Guest g)
    {
        var ip = await FirstIpAsync(g);
        if (ip is null) return;
        Launch("SSH", Launcher.GuestSsh(Settings.GuestSshUser, ip, g.Name.Length > 0 ? g.Name : $"{g.VmId}"));
    }

    public async Task RdpToGuestAsync(Guest g)
    {
        var ip = await FirstIpAsync(g);
        if (ip is null) return;
        Launch("Remote Desktop", Launcher.Rdp(ip));
    }

    /// <summary>
    /// True when SPICE will work for this VM: a viewer is installed and the VM's display is SPICE
    /// (qxl). <paramref name="vga"/> is the VM's "vga" setting.
    /// </summary>
    public bool SpiceWorks(string? vga) => Tools.RemoteViewer is not null && vga is not null && vga.StartsWith("qxl", StringComparison.OrdinalIgnoreCase);

    /// <summary>A VM's graphical console: SPICE when it will work, otherwise the web console in the browser.</summary>
    public async Task OpenConsoleAsync(Guest guest)
    {
        if (Client is null) return;
        string? vga = null;
        if (Tools.RemoteViewer is not null)
        {
            try { (await Client.GetConfigAsync(guest)).TryGetValue("vga", out vga); }
            catch { /* can't read the config: fall back to the web console */ }
        }
        if (SpiceWorks(vga)) await OpenSpiceAsync(guest);
        else OpenWebConsole(guest);
    }

    public async Task OpenSpiceAsync(Guest guest)
    {
        if (Client is null) return;
        if (Tools.RemoteViewer is null)
        {
            Error("SPICE viewer missing", "Install it with: winget install RedHat.VirtViewer (or set its path in Settings). Opening the web console instead.");
            OpenWebConsole(guest);
            return;
        }
        try
        {
            var g = await FreshAsync(guest);
            var vv = ConsoleLauncher.WriteVvFile(await Client.GetSpiceConfigAsync(g));
            Launch("SPICE viewer", Launcher.Spice(vv));
        }
        catch (PveApiException ex)
        {
            Error("SPICE unavailable", $"{ex.Message}. The VM may not use a SPICE display (qxl). Opening the web console instead.");
            OpenWebConsole(guest);
        }
    }

    public void OpenWebConsole(Guest g) => Launch("web console", ConsoleLauncher.Browser(ConsoleLauncher.WebConsoleUrl(Profile!, g)));

    private async Task<string?> FirstIpAsync(Guest guest)
    {
        if (Client is null) return null;
        var g = await FreshAsync(guest);
        if (!g.IsRunning) { Error("No address", $"{g.DisplayName} is not running."); return null; }
        var ips = await Client.GetGuestIpv4Async(g);
        if (ips.Count == 0)
        {
            Error("No address", g.Type == GuestType.Qemu
                ? "The QEMU guest agent did not report an IP. Install qemu-guest-agent in the VM and enable the agent option."
                : "The container did not report an IP.");
            return null;
        }
        return ips[0];
    }
}
