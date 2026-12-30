using Pdc.Core.Api;
using Pdc.Core.Docker;
using Pdc.Core.Launchers;
using Pdc.Core.Models;
using Pdc.Core.Storage;

namespace Pdc.App.Services;

/// <summary>
/// The Docker machine belonging to the current connection: setting it up, staying connected to it and
/// giving it more resources. Lives outside the page, so setup carries on while you look elsewhere.
/// </summary>
public sealed class DockerService(AppState state) : IDockerSetupHost
{
    private readonly List<string> _lines = [];
    private DockerSsh? _ssh;
    private CancellationTokenSource? _setupStop;
    private Microsoft.UI.Dispatching.DispatcherQueue? _ui;
    private int _refreshing;

    /// <summary>Something to redraw: setup moved on, containers changed, or the connection did. On the UI thread.</summary>
    public event Action? Changed;
    /// <summary>New CPU and memory figures. On the UI thread.</summary>
    public event Action? Figures;

    public DockerMachine? Machine => state.Settings.DockerMachines.FirstOrDefault(m => m.ProfileId == state.Profile?.Id);
    public Guest? Vm => Machine is { VmId: > 0 } m ? state.Guests.FirstOrDefault(g => g.VmId == m.VmId) : null;

    // ---------------------------------------------------------------- setup

    public DockerSetup? Setup { get; private set; }
    public bool SettingUp => _setupStop is not null;
    public string? SetupFailure { get; private set; }
    public IReadOnlyList<string> Lines => _lines;

    public void BeginSetup(DockerSetupOptions options)
    {
        if (Machine is not null || state.Profile is not { } p) return;
        state.Settings.DockerMachines.Add(new DockerMachine { ProfileId = p.Id, Name = options.Name, Node = options.Node, Setup = options });
        _lines.Clear();
        ContinueSetup();
    }

    /// <summary>Runs setup from the step it's on.</summary>
    public async void ContinueSetup()
    {
        if (SettingUp || Machine is not { Ready: false } m || state.Client is not { } client) return;
        _ui = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        var stop = _setupStop = new CancellationTokenSource();
        SetupFailure = null;
        Setup = new DockerSetup(client, m, this);
        Setup.Changed += Raise;
        Setup.Line += l => _ui.TryEnqueue(() => { _lines.Add(l); if (_lines.Count > 400) _lines.RemoveRange(0, 100); Changed?.Invoke(); });
        Raise();
        try
        {
            await Setup.RunAsync(stop.Token);
            state.Info("Docker", $"{m.Name} is ready");
            await state.RefreshAsync();
        }
        catch (OperationCanceledException) { /* stopped by the user */ }
        catch (Exception ex)
        {
            Log.Write($"Docker setup stopped at step {m.StepsDone + 1}: {ex}");
            SetupFailure = ex.Message;
            state.Error("Docker setup stopped", ex.Message);
        }
        finally
        {
            stop.Dispose();
            if (_setupStop == stop) _setupStop = null;
            Raise();
        }
        if (m.Ready) await ConnectAsync();
    }

    public void StopSetup() => _setupStop?.Cancel();

    /// <summary>Deletes the half-built VM and forgets the machine, ready to start over.</summary>
    public async Task UndoSetupAsync()
    {
        if (Machine is not { } m || state.Client is not { } client) return;
        StopSetup();
        while (SettingUp) await Task.Delay(100);
        var setup = new DockerSetup(client, m, this);
        if (m.PendingTask is { } upid)
        {
            // PVE won't delete a VM it's still creating.
            try { await client.WaitForTaskAsync(PveClient.NodeFromUpid(upid), upid); } catch (PveApiException) { }
            m.PendingTask = null;
        }
        await setup.DeleteVmAsync();
        Forget();
        await state.RefreshAsync();
    }

    /// <summary>Forgets the machine and its key. The VM, if there is one, is left alone.</summary>
    public void Forget()
    {
        if (Machine is not { } m) return;
        Disconnect();
        CredentialStore.Delete(DockerSsh.KeyTarget(m));
        state.Settings.DockerMachines.Remove(m);
        state.Store.Save(state.Settings);
        SetupFailure = null;
        Setup = null;
        Raise();
    }

    private void Raise() => (_ui ??= Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread())?.TryEnqueue(() => Changed?.Invoke());

    async Task<string> IDockerSetupHost.MakeKeyAsync(DockerMachine m)
    {
        var (priv, pub) = await DockerSsh.MakeKeyAsync(state.Tools.SshKeygen);
        CredentialStore.Save(DockerSsh.KeyTarget(m), DockerMachine.UserName, priv);
        return pub;
    }

    void IDockerSetupHost.Save(DockerMachine m) => state.Store.Save(state.Settings);

    Task<CloudBootOutput> IDockerSetupHost.WatchBootAsync(Guest vm, TimeSpan patience, CancellationToken ct) =>
        BootWatcher.WatchAsync(state.Client!, vm, patience, ct);

    async Task<CommandResult> IDockerSetupHost.RunAsync(DockerMachine m, string command, string? input, TimeSpan patience, Action<string>? onLine, CancellationToken ct)
    {
        var ssh = Ssh(m);
        var r = await ssh.RunAsync(command, input, patience, onLine, ct);
        if (r.Ok && ssh.LearnHostKeys()) state.Store.Save(state.Settings);
        return r;
    }

    private DockerSsh Ssh(DockerMachine m)
    {
        var key = CredentialStore.Read(DockerSsh.KeyTarget(m))
            ?? throw new InvalidOperationException($"The key for {m.Name} is missing from Windows Credential Manager, so PDC can't sign in to it.");
        _ssh ??= new DockerSsh(m, state.Tools.Ssh);
        _ssh.Prepare(key);
        return _ssh;
    }

    // ---------------------------------------------------------------- connection

    public DockerSession? Session { get; private set; }
    public bool Connecting { get; private set; }
    public string? ConnectError { get; private set; }
    public IReadOnlyList<DockerContainer> Containers { get; private set; } = [];
    public IReadOnlyList<DockerUsage> Week { get; private set; } = [];
    public DockerRoom? Room { get; private set; }
    public string? RoomProblem { get; private set; }

    public async Task ConnectAsync()
    {
        if (Machine is not { Ready: true } m || Connecting || Session is not null) return;
        _ui = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        Connecting = true;
        ConnectError = null;
        Raise();
        DockerSession? s = null;
        try
        {
            s = new DockerSession(m, Ssh(m), FindAddressAsync, () => state.Store.Save(state.Settings));
            await s.ConnectAsync();
            if (Machine != m) { s.Dispose(); return; } // signed out meanwhile
            s.FiguresChanged += () => _ui.TryEnqueue(() => Figures?.Invoke());
            Session = s;
            await RefreshContainersAsync();
        }
        catch (Exception ex)
        {
            s?.Dispose();
            Session = null;
            ConnectError = ex.Message;
            Log.Write($"Docker connection failed: {ex}");
        }
        finally { Connecting = false; Raise(); }
    }

    private async Task<string?> FindAddressAsync(CancellationToken ct)
    {
        if (Vm is not { IsRunning: true } vm || state.Client is not { } c) return null;
        try
        {
            // Docker's own networks (172.17.0.1 and so on) are listed too, always after the real one.
            return (await c.GetGuestIpv4Async(vm, ct)).FirstOrDefault(ip => !ip.StartsWith("127.", StringComparison.Ordinal) && !ip.StartsWith("169.254.", StringComparison.Ordinal));
        }
        catch { return null; }
    }

    public async Task RefreshContainersAsync()
    {
        if (Session is not { } s || Interlocked.Exchange(ref _refreshing, 1) == 1) return;
        try
        {
            var list = await s.Client.ContainersAsync();
            if (Session != s) return;
            var same = list.Count == Containers.Count && list.Zip(Containers).All(p => Signature(p.First) == Signature(p.Second));
            Containers = list;
            if (!same) Raise();
        }
        catch (Exception ex) when (Session == s)
        {
            // The machine went away. The page offers to connect again.
            Log.Write($"Docker: lost the connection: {ex.Message}");
            s.Dispose();
            Session = null;
            ConnectError = ex.Message;
            Raise();
        }
        catch (Exception) { /* signed out meanwhile */ }
        finally { _refreshing = 0; }
    }

    public static string Signature(DockerContainer c) => $"{c.Id}|{c.Name}|{c.Image}|{c.State}|{c.Failed}|{c.Stack}|{string.Join(",", c.Ports)}";

    /// <summary>Disconnects and removes the key file. Progress and settings stay.</summary>
    public void Disconnect()
    {
        StopSetup();
        Session?.Dispose();
        Session = null;
        ConnectError = null;
        Containers = [];
        Week = [];
        Room = null;
        _ssh?.Forget();
        _ssh = null;
    }

    // ---------------------------------------------------------------- terminals

    public void OpenTerminal(string title, params string[] command)
    {
        if (_ssh is null || Machine is not { } m) return;
        try { ConsoleLauncher.Start(state.Launcher.Docker(Ssh(m).TerminalArgs(command), title)); }
        catch (Exception ex) { state.Error("Could not open a terminal", ex.Message); }
    }

    // ---------------------------------------------------------------- resources

    /// <summary>Loads the week's figures and what the host has to spare.</summary>
    public async Task RefreshRoomAsync()
    {
        if (Session is not { } s || Vm is not { } vm || state.Client is not { } c) return;
        try
        {
            var week = await s.WeekAsync();
            var cfg = await c.GetConfigAsync(vm);
            var node = state.Nodes.FirstOrDefault(n => n.Name == vm.Node);
            var disk = cfg.GetValueOrDefault("scsi0", "");
            var storage = (await c.GetStoragesAsync(vm.Node, "images")).FirstOrDefault(x => x.Storage == disk.Split(':')[0]);
            if (Session != s) return;
            RoomProblem = null;
            Week = week;
            Room = new DockerRoom(
                MemoryGb: (int)Math.Round(Number(cfg.GetValueOrDefault("memory"), 4096) / 1024.0),
                Cores: Number(cfg.GetValueOrDefault("vcpus"), Number(cfg.GetValueOrDefault("cores"), 1)),
                DiskGb: (int)Math.Round(DockerSetup.SizeGb(disk) ?? 0),
                SpareMemoryGb: node is null ? 0 : DockerAdvice.SpareMemoryGb(node.MaxMem, state.Guests.Where(g => g.Node == vm.Node && g.IsRunning).Select(g => g.MaxMem)),
                HostCores: Number(cfg.GetValueOrDefault("cores"), node?.MaxCpu ?? 1),
                SpareDiskGb: (int)((storage?.Avail ?? 0) >> 30));
            Raise();
        }
        catch (Exception ex)
        {
            RoomProblem = "Couldn't read what the machine has: " + ex.Message;
            Log.Write($"Docker: reading resources failed: {ex.Message}");
            Figures?.Invoke();
        }
    }

    private static int Number(string? s, int fallback) => int.TryParse(s?.Split(',')[0].Replace("current=", ""), out var n) && n > 0 ? n : fallback;

    /// <summary>
    /// Changes what the machine has. Growing happens live; going down needs a restart, which this does.
    /// Returns a line saying how it went.
    /// </summary>
    public async Task<string> ResizeAsync(int memoryGb, int cores, int diskGb)
    {
        if (Session is not { } s || Vm is not { } vm || Room is not { } had || state.Client is not { } c) throw new InvalidOperationException("Not connected to the Docker machine.");
        var done = new List<string>();
        var restart = memoryGb < had.MemoryGb || cores < had.Cores;

        if (diskGb > had.DiskGb)
        {
            await c.ResizeDiskAsync(vm, "scsi0", $"{diskGb}G");
            var r = await s.Ssh.RunAsync("sudo pdc-grow-disk", null, TimeSpan.FromMinutes(2));
            if (!r.Ok) throw new InvalidOperationException($"The disk is now {diskGb} GB, but Debian couldn't use the new space yet: {r.Last}");
            done.Add($"{diskGb} GB disk");
        }

        foreach (var (key, value, changed, label) in new[]
                 {
                     ("memory", (memoryGb * 1024).ToString(), memoryGb != had.MemoryGb, $"{memoryGb} GB memory"),
                     ("vcpus", cores.ToString(), cores != had.Cores, $"{cores} core{(cores == 1 ? "" : "s")}"),
                 })
        {
            if (!changed) continue;
            try { await c.SetConfigAsync(vm, new Dictionary<string, string?> { [key] = value }); }
            // PVE saves the change and then complains it can't take memory away live. A restart sorts that.
            catch (PveApiException)
            {
                if (!restart || !await IsPendingAsync(c, vm, key)) throw;
            }
            done.Add(label);
        }

        if (restart)
        {
            if (!await state.RunTaskAsync($"Restart {vm.DisplayName}", x => x.GuestActionAsync(vm, "reboot")))
                throw new InvalidOperationException("The new size is saved, but the restart didn't work. Restart the VM to use it.");
            Session?.Dispose();
            Session = null;
            for (var i = 0; i < 20 && Session is null; i++) { await Task.Delay(3000); await ConnectAsync(); }
            if (Session is null) throw new InvalidOperationException($"The new size is saved and the VM restarted, but PDC can't reach it yet: {ConnectError}");
        }
        else if (memoryGb != had.MemoryGb || cores != had.Cores)
        {
            // Check it really arrived, switching it on by hand if Debian hasn't.
            for (var i = 0; ; i++)
            {
                await Task.Delay(1500);
                var r = await s.Ssh.RunAsync("nproc; awk '/^MemTotal/{print $2}' /proc/meminfo", null, TimeSpan.FromSeconds(20));
                var p = r.Output.Split('\n');
                if (r.Ok && p.Length >= 2 && int.TryParse(p[0], out var n) && long.TryParse(p[1], out var kb)
                    && n >= cores && kb > memoryGb * 1048576L * 0.88) break;
                if (i == 3) await s.Ssh.RunAsync(DockerScripts.RunAsRoot, DockerScripts.OnlineEverything, TimeSpan.FromSeconds(30));
                if (i == 9) { await FinishAsync(); return $"Saved: {string.Join(", ", done)}. Not all of it has arrived yet, so restart the VM when it suits you."; }
            }
        }
        await FinishAsync();
        return $"{Machine?.Name} now has {string.Join(", ", done)}";

        async Task FinishAsync() { await state.RefreshAsync(); await RefreshRoomAsync(); }
    }

    private static async Task<bool> IsPendingAsync(PveClient c, Guest vm, string key) => (await c.GetPendingAsync(vm)).Any(p => p.Key == key);
}
