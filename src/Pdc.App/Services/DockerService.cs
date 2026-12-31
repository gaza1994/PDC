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
public sealed partial class DockerService(AppState state) : IDockerSetupHost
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

    /// <summary>This host's Docker machines, and the one being shown.</summary>
    public IReadOnlyList<DockerMachine> Machines => state.Settings.DockerMachines.Where(m => m.ProfileId == state.Profile?.Id).ToList();
    public DockerMachine? Machine => Machines is var all ? all.FirstOrDefault(m => m.Current) ?? all.FirstOrDefault() : null;
    public Guest? Vm => Machine is { VmId: > 0 } m ? state.Guests.FirstOrDefault(g => g.VmId == m.VmId) : null;

    // ---------------------------------------------------------------- setup

    public DockerSetup? Setup { get; private set; }
    public bool SettingUp => _setupStop is not null;
    public string? SetupFailure { get; private set; }
    public IReadOnlyList<string> Lines => _lines;

    public void BeginSetup(DockerSetupOptions options)
    {
        if (state.Profile is not { } p || WhyNotSwitch is not null) return;
        Show(new DockerMachine { ProfileId = p.Id, Name = options.Name, Node = options.Node, Setup = options });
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
        Setup.Line += l => _ui.TryEnqueue(() => { _lines.Add(l); if (_lines.Count > 400) _lines.RemoveRange(0, 100); Pdc.App.Views.DockerUi.Safely(() => Changed?.Invoke()); });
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
        // The next one takes its place, if there is one.
        _ = ConnectAsync();
    }

    private void Raise() => (_ui ??= Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread())?.TryEnqueue(() => Pdc.App.Views.DockerUi.Safely(() => Changed?.Invoke()));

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

    /// <param name="quietly">Trying again by itself: the last problem stays on show until this works.</param>
    public async Task ConnectAsync(bool quietly = false)
    {
        if (Machine is not { Ready: true } m || Connecting || Session is not null) return;
        _ui = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        StartKeepingUp();
        Connecting = true;
        if (!quietly) { ConnectError = null; Raise(); }
        DockerSession? s = null;
        try
        {
            s = new DockerSession(m, Ssh(m), FindAddressAsync, () => state.Store.Save(state.Settings));
            await s.ConnectAsync();
            if (Machine != m) { s.Dispose(); return; } // signed out meanwhile
            s.FiguresChanged += () => _ui.TryEnqueue(() => Pdc.App.Views.DockerUi.Safely(() => { if (Session == s) { Remember(s); Figures?.Invoke(); } }));
            Session = s;
            (ConnectError, MaybeNotOurs) = (null, false);
            Stacks = new DockerStacks(Registries.SignedIn(s.Ssh.RunAsync, Logins));
            Jobs = new DockerJobs(Registries.SignedIn(s.Ssh.RunAsync, Logins));
            if (_looking > 0) s.StartWatching();
            await RefreshStackFilesAsync();
            await RefreshContainersAsync();
            await RefreshThingsAsync();
            _ = RefreshRoomAsync();
            _ = CheckImagesAsync(all: false);
        }
        catch (Exception ex)
        {
            s?.Dispose();
            if (Machine == m)
            {
                Session = null;
                if (ConnectError != ex.Message) Log.Write($"Docker connection failed: {ex}");
                ConnectError = ex.Message;
            }
        }
        finally { Connecting = false; Raise(); }
        // Another machine was chosen while this one was connecting.
        if (Machine is { Ready: true } now && now != m) await ConnectAsync();
    }

    /// <summary>
    /// The VM with this machine's number doesn't have PDC's line in its notes. Proxmox gives the number
    /// of a deleted VM to the next one, so it may be something else altogether.
    /// </summary>
    public bool MaybeNotOurs { get; private set; }

    public async Task CheckIsOursAsync()
    {
        if (Machine is not { Added: false, Ready: true } m || Vm is not { } vm || state.Client is not { } c) return;
        try
        {
            var other = (await c.GetConfigAsync(vm)).GetValueOrDefault("description")?.Contains(m.Note, StringComparison.Ordinal) != true;
            if (Machine != m || Session is not null || other == MaybeNotOurs) return;
            MaybeNotOurs = other;
            Raise();
        }
        catch (Exception ex) { Log.Write($"Docker: reading the VM's notes failed: {ex.Message}"); }
    }

    private async Task<string?> FindAddressAsync(CancellationToken ct)
    {
        if (Vm is not { IsRunning: true } vm || state.Client is not { } c) return null;
        try { return DockerJoin.Best(await c.GetGuestIpv4Async(vm, ct)); }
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
        _keepUp?.Stop();
        _keepUp = null;
        (_diskPercent, ImageCheckProblem, MaybeNotOurs) = (0, null, false);
        Session?.Dispose();
        Session = null;
        ConnectError = null;
        Containers = [];
        _files = [];
        Stacks = null;
        Jobs = null;
        Things = null;
        ThingsProblem = null;
        Drafts.Clear();
        Busy.Clear();
        _history.Clear();
        _sizes = null;
        Week = [];
        Room = null;
        _ssh?.Forget();
        _ssh = null;
    }

    // ---------------------------------------------------------------- pages looking at it

    private int _looking;
    private Microsoft.UI.Xaml.DispatcherTimer? _poll;
    private int _ticks;

    /// <summary>A Docker page opened: keep containers and figures fresh while it's there.</summary>
    public void Look()
    {
        _looking++;
        Session?.StartWatching();
        if (_poll is null)
        {
            _poll = new() { Interval = TimeSpan.FromSeconds(3) };
            _poll.Tick += async (_, _) =>
            {
                if (_looking == 0) { _poll.Stop(); Session?.StopWatching(); return; }
                await RefreshContainersAsync();
                if (++_ticks % 7 == 0) { await RefreshStackFilesAsync(); await RefreshThingsAsync(); }
            };
        }
        _poll.Start();
    }

    /// <summary>It closed. Watching stops at the next tick, unless another Docker page opened meanwhile.</summary>
    public void LookAway() => _looking--;

    private readonly Dictionary<string, List<(DateTime At, double Cpu, double Memory)>> _history = [];

    /// <summary>A container's figures while PDC has been looking.</summary>
    public IReadOnlyList<(DateTime At, double Cpu, double Memory)> History(string id) => _history.GetValueOrDefault(id, []);

    private void Remember(DockerSession s)
    {
        if (s.Latest is not { } f) return;
        foreach (var (id, (cpu, memory)) in f.Containers)
        {
            if (!_history.TryGetValue(id, out var h)) _history[id] = h = [];
            h.Add((DateTime.Now, cpu, memory));
            if (h.Count > 700) h.RemoveRange(0, 100);
        }
    }

    // ---------------------------------------------------------------- containers and stacks

    /// <summary>What's being done to something, by container id or "stack:" and its name.</summary>
    public Dictionary<string, string> Busy { get; } = [];
    public DockerStacks? Stacks { get; private set; }
    /// <summary>Stacks being edited, by name ("" for a new one). Kept while you look elsewhere.</summary>
    public Dictionary<string, StackDraft> Drafts { get; } = [];
    /// <summary>The container to select when a stack's editor opens next.</summary>
    public string? OpenAt { get; set; }
    private IReadOnlyList<(string Name, string File)> _files = [];
    private (DateTime At, IReadOnlyDictionary<string, long> Sizes)? _sizes;

    public IReadOnlyList<DockerStack> AllStacks => DockerStacks.Combine(_files, Containers);

    public async Task RefreshStackFilesAsync()
    {
        if (Stacks is not { } s) return;
        try
        {
            var f = await s.FilesAsync();
            if (Stacks != s || f.SequenceEqual(_files)) return;
            _files = f;
            Raise();
        }
        catch (Exception ex) { Log.Write($"Docker: listing stacks failed: {ex.Message}"); }
    }

    // ---------------------------------------------------------------- images, volumes, networks, single containers

    public DockerJobs? Jobs { get; private set; }
    /// <summary>Null until they've been read.</summary>
    public DockerThings? Things { get; private set; }
    public string? ThingsProblem { get; private set; }

    public async Task RefreshThingsAsync()
    {
        if (Session is not { } s) return;
        try
        {
            var t = await s.Client.ThingsAsync();
            if (Session != s) return;
            var same = Things?.Signature == t.Signature && ThingsProblem is null;
            (Things, ThingsProblem) = (t, null);
            if (!same) Raise();
        }
        catch (Exception ex)
        {
            if (Session != s) return;
            Log.Write($"Docker: listing images, volumes and networks failed: {ex.Message}");
            if (ThingsProblem != ex.Message) { ThingsProblem = ex.Message; Raise(); }
        }
    }

    /// <summary>Changes something, then reads everything again. Errors reach the caller.</summary>
    public async Task ChangeAsync(Func<DockerClient, Task> work)
    {
        if (Session is not { } s) throw new InvalidOperationException("Not connected to the Docker machine.");
        try { await work(s.Client); }
        finally
        {
            _sizes = null;
            await RefreshContainersAsync();
            await RefreshThingsAsync();
        }
    }

    /// <summary>Swaps a container that isn't in a stack for one with these settings.</summary>
    /// <returns>Null, or what's left to tidy up by hand.</returns>
    public async Task<string?> ReplaceAsync(DockerContainer c, ContainerForm form, Action<string> say)
    {
        if (Jobs is not { } jobs || !Busy.TryAdd(c.Id, "changing…")) throw new InvalidOperationException($"{c.Name} is busy. Try again in a moment.");
        Raise();
        string? left = null;
        try
        {
            await ChangeAsync(async client =>
            {
                await jobs.PullAsync(form.Image, missing: true, say);
                left = await client.ReplaceAsync(c.Id, form, say);
            });
            return left;
        }
        finally { Busy.Remove(c.Id); Raise(); }
    }

    /// <summary>
    /// Fetches the newest version of an image, then moves whatever uses it over. Returns what happened.
    /// One that can't be moved doesn't stop the others; it's in the error this ends with.
    /// </summary>
    /// <param name="only">Move just this container.</param>
    public async Task<string> UpdateImageAsync(string image, DockerContainer? only, Action<string> say)
    {
        if (Jobs is not { } jobs) throw new InvalidOperationException("Not connected to the Docker machine.");
        var (moved, left, wrong) = (new List<string>(), new List<string>(), new List<string>());
        await ChangeAsync(async client =>
        {
            // Listed first: afterwards Docker only gives an id for a container on the older version.
            var full = DockerImage.Full(image);
            var maybe = Containers.Where(c => only is null ? DockerImage.IsId(c.Image) || DockerImage.Full(c.Image) == full : c.Id == only.Id).ToList();
            await jobs.PullAsync(image, missing: false, say);
            var behind = new List<DockerContainer>();
            foreach (var c in maybe)
                if (DockerImage.Full((await client.FormAsync(c.Id)).Image) == full && await client.IsBehindAsync(c.Id)) behind.Add(c);
            foreach (var c in behind.Where(c => c.Stack.Length == 0))
            {
                if (!Busy.TryAdd(c.Id, "updating…")) { left.Add(c.Name); continue; }
                Raise();
                try
                {
                    say($"Updating {c.Name}");
                    var tidy = await client.ReplaceAsync(c.Id, null, say);
                    moved.Add(c.Name);
                    if (tidy is not null) wrong.Add($"{c.Name}: {tidy}");
                }
                catch (Exception ex) { wrong.Add($"{c.Name} wasn't updated: {ex.Message}"); }
                finally { Busy.Remove(c.Id); Raise(); }
            }
            foreach (var g in behind.Where(c => c.Stack.Length > 0).GroupBy(c => c.Stack))
            {
                // A stopped stack picks it up when it's next started.
                if (AllStacks.FirstOrDefault(s => s.Name == g.Key) is not { } s || s.File.Length == 0 || s.Running == 0 || Busy.ContainsKey("stack:" + g.Key)) { left.Add(g.Key); continue; }
                say($"Updating the stack {g.Key}");
                try { await WithStackAsync(g.Key, "update", x => x.ActAsync(s, "start", say)); moved.Add(g.Key); }
                catch (Exception ex) { wrong.Add($"The stack {g.Key} wasn't updated: {ex.Message}"); }
            }
        });
        var said = moved.Count + left.Count + wrong.Count == 0 ? "It's already the newest."
            : (moved.Count > 0 ? $"Updated {string.Join(", ", moved)}." : "The newer version is here.") + (left.Count > 0 ? $" Not using it yet: {string.Join(", ", left)}." : "");
        return wrong.Count == 0 ? said : throw new InvalidOperationException($"{said}\n{string.Join("\n", wrong)}");
    }

    private (DockerSession For, Task<IReadOnlyDictionary<string, long>> Task)? _sizing;

    /// <summary>Can take minutes on a full machine, so everyone who asks meanwhile waits for the same answer.</summary>
    public async Task<IReadOnlyDictionary<string, long>> VolumeSizesAsync()
    {
        if (_sizes is { } had && DateTime.Now - had.At < TimeSpan.FromMinutes(2)) return had.Sizes;
        if (Session is not { } s) throw new InvalidOperationException("Not connected to the Docker machine.");
        if (_sizing is not { } now || now.For != s || now.Task.IsCompleted) _sizing = now = (s, s.Client.VolumeSizesAsync());
        var r = await now.Task;
        if (Session == s) _sizes = (DateTime.Now, r);
        return r;
    }

    /// <summary>action: start, stop, restart or delete.</summary>
    public async Task ActAsync(DockerContainer c, string action)
    {
        if (Session is not { } s || !Busy.TryAdd(c.Id, Doing(action))) return;
        Raise();
        try
        {
            if (action == "delete") await s.Client.RemoveAsync(c.Id);
            else await s.Client.ActAsync(c.Id, action);
        }
        catch (Exception ex) { state.Error(c.Name, ex.Message); }
        finally { Busy.Remove(c.Id); }
        await RefreshContainersAsync();
        Raise();
    }

    /// <summary>Runs something on a container, marking it busy. Errors reach the caller.</summary>
    public async Task WithContainerAsync(DockerContainer c, string action, Func<DockerClient, Task> work)
    {
        if (Session is not { } s) throw new InvalidOperationException("Not connected to the Docker machine.");
        if (!Busy.TryAdd(c.Id, Doing(action))) throw new InvalidOperationException($"Something else is still being done to {c.Name}, so nothing was changed. Try again when that has finished.");
        Raise();
        try { await work(s.Client); }
        finally
        {
            Busy.Remove(c.Id);
            await RefreshContainersAsync();
            Raise();
        }
    }

    /// <summary>Runs something on a stack, marking it busy. Errors reach the caller.</summary>
    public async Task WithStackAsync(string name, string action, Func<DockerStacks, Task> work)
    {
        if (Stacks is not { } s) throw new InvalidOperationException("Not connected to the Docker machine.");
        // Never skipped quietly: the caller would think it was done.
        if (!Busy.TryAdd("stack:" + name, Doing(action))) throw new InvalidOperationException($"Something else is still being done to {name}, so nothing was changed. Try again when that has finished.");
        Raise();
        try { await work(s); }
        finally
        {
            Busy.Remove("stack:" + name);
            _sizes = null;
            await RefreshStackFilesAsync();
            await RefreshContainersAsync();
            Raise();
        }
    }

    private static string Doing(string action) => action switch
    {
        "start" => "starting…", "stop" => "stopping…", "restart" => "restarting…", "delete" => "deleting…",
        "deploy" => "deploying…", "update" => "updating…", "remove" => "removing…", _ => "working…",
    };

    public string Link(DockerPort p) => $"{(p.Private is 443 or 8443 || p.Public is 443 or 8443 ? "https" : "http")}://{Machine?.Address}:{p.Public}";

    // ---------------------------------------------------------------- terminals

    public void OpenTerminal(string title, params string[] command)
    {
        if (_ssh is null || Machine is not { } m) return;
        try { ConsoleLauncher.Start(state.Launcher.Docker(Ssh(m).TerminalArgs(m.Added && command.Length > 0 ? [$"{DockerScripts.OwnFolder}/{command[0]}", .. command[1..]] : command), title)); }
        catch (Exception ex) { state.Error("Could not open a terminal", ex.Message); }
    }

    // ---------------------------------------------------------------- resources

    /// <summary>Loads the week's figures and what the host has to spare.</summary>
    public async Task RefreshRoomAsync()
    {
        if (Machine is { Added: true } && Session is { } own)
        {
            try
            {
                var r = await own.Ssh.RunAsync(DockerScripts.DiskFull, null, TimeSpan.FromSeconds(20));
                if (Session != own || !int.TryParse(r.Output.Trim(), out var full) || full == _diskPercent) return;
                _diskPercent = full;
                Raise();
            }
            catch (Exception ex) { Log.Write($"Docker: reading the disk failed: {ex.Message}"); }
            return;
        }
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
        // A restart would cut it off, and could leave a stack that was stopped for copying switched off.
        if (restart && Busy.Count > 0) throw new InvalidOperationException("Making it smaller restarts the machine, and something is still running on it, like an export or a deploy. Let that finish first.");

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
            if (Busy.Count > 0) throw new InvalidOperationException("The new size is saved, but something was started on the machine meanwhile, so it wasn't restarted. Restart the VM when that has finished.");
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

/// <summary>A stack being edited: its files as they are now, and as they were on the machine.</summary>
public sealed class StackDraft
{
    public string Name { get; set; } = "";
    public required StackFiles Files { get; set; }
    /// <summary>What's in the YAML box while it can't be read.</summary>
    public string? Broken { get; set; }
    public string? Selected { get; set; }
    /// <summary>From when it was opened; null for a stack that isn't on the machine yet.</summary>
    public string? Hash { get; set; }
    public string SavedCompose { get; set; } = "";
    public string SavedEnv { get; set; } = "";
    /// <summary>A container on its own that this stack takes over from.</summary>
    public string? Replaces { get; set; }
    /// <summary>What a pasted command or a container had that couldn't be carried over.</summary>
    public IReadOnlyList<string> Missed { get; set; } = [];
    public string? Failure { get; set; }
    public bool Changed => Broken is not null || Files.Compose.Text != SavedCompose || Files.Env.Text != SavedEnv;

    public static StackDraft New(string name = "")
    {
        var d = new ComposeDraft("app");
        d.Set("restart", "unless-stopped");
        return new() { Name = name, Files = new(ComposeFile.Parse("").AddService(d), new EnvFile("")), Selected = "app" };
    }

    /// <summary>Adds a container, taking the place of the empty one a new stack starts with.</summary>
    public void Add(ComposeDraft d, IReadOnlyList<string> missed)
    {
        var c = Files.Compose;
        var blank = Hash is null && c.Services is [{ Image: "", Ports.Count: 0, Volumes.Count: 0, Settings.Count: 0 }];
        Files = (blank ? Files with { Compose = ComposeFile.Parse("") } : Files).Add(d);
        (Selected, Missed, Broken) = (d.Name, missed, null);
    }
}
