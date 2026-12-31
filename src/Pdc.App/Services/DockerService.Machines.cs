using Microsoft.UI.Xaml;
using Pdc.Core.Docker;
using Pdc.Core.Launchers;
using Pdc.Core.Models;
using Pdc.Core.Storage;

namespace Pdc.App.Services;

/// <summary>Having several Docker machines, adding one you already have, and keeping an eye on it while you're elsewhere.</summary>
public sealed partial class DockerService
{
    // ---------------------------------------------------------------- which one

    /// <summary>Why another machine can't be shown right now, or null. Only one is connected at a time.</summary>
    public string? WhyNotSwitch => SettingUp ? $"{Machine?.Name} is still being set up. Let that finish, or stop it first."
        : Busy.Count > 0 ? "Something is still being changed on this machine. Let that finish first." : null;

    /// <summary>Stacks with changes that switching would throw away.</summary>
    public IReadOnlyList<string> Unsaved => Drafts.Where(d => d.Value.Changed && (d.Key.Length > 0 || d.Value.Name.Length > 0)).Select(d => d.Key.Length > 0 ? d.Key : d.Value.Name).ToList();

    public async Task SwitchAsync(DockerMachine m)
    {
        if (m == Machine) return;
        if (WhyNotSwitch is { } why) throw new InvalidOperationException(why);
        Show(m);
        await ConnectAsync();
    }

    /// <summary>Makes a machine the one being shown, adding it if it's new.</summary>
    private void Show(DockerMachine m)
    {
        Disconnect();
        (Setup, SetupFailure) = (null, null);
        _lines.Clear();
        foreach (var x in Machines) x.Current = false;
        m.Current = true;
        if (!state.Settings.DockerMachines.Contains(m)) state.Settings.DockerMachines.Add(m);
        state.Store.Save(state.Settings);
        Raise();
    }

    // ---------------------------------------------------------------- one you already have

    public Task<(string Private, string Public)> NewKeyAsync() => DockerSsh.MakeKeyAsync(state.Tools.SshKeygen);

    /// <summary>Lets PDC's key in through a VM's guest agent. Returns the VM's SSH identity, or throws with a reason.</summary>
    public async Task<IReadOnlyList<string>> LetInAsync(Guest vm, string publicKey)
    {
        var r = await state.Client!.AgentExecAsync(vm, ["sh", "-c", DockerScripts.LetInScript(publicKey)], TimeSpan.FromSeconds(60));
        return DockerJoin.HostKeys(r.Output) ?? throw new InvalidOperationException(
            !r.Exited ? "The VM took too long to answer." : new CommandResult(r.ExitCode ?? -1, r.Output, r.Error).Last);
    }

    /// <summary>Signs in with a key that's already allowed there, checks Docker works, and only then keeps the machine.</summary>
    /// <param name="hostKeys">Its SSH identity if known. Otherwise the one it shows first is remembered.</param>
    public async Task AddAsync(string name, Guest? guest, (string Host, int Port) at, (string Private, string Public) key, IReadOnlyList<string> hostKeys)
    {
        if (state.Profile is not { } p) return;
        if (WhyNotSwitch is { } why) throw new InvalidOperationException(why);
        var m = new DockerMachine
        {
            ProfileId = p.Id, Name = name, Node = guest?.Node ?? "", VmId = guest?.VmId ?? 0, Address = at.Host, Port = at.Port,
            Added = true, User = "root", Ready = true, PublicKey = key.Public, HostKeys = [.. hostKeys],
        };
        var ssh = new DockerSsh(m, state.Tools.Ssh);
        try
        {
            ssh.Prepare(key.Private);
            var r = await ssh.RunAsync("sh -s", DockerScripts.Check, TimeSpan.FromSeconds(30));
            if (!r.Ok) throw new InvalidOperationException(r.Error.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
                ? "That machine didn't accept PDC's key yet. Run the command on it first, then try again." : r.Last);
            ssh.LearnHostKeys();
        }
        finally { ssh.Forget(); }
        CredentialStore.Save(DockerSsh.KeyTarget(m), m.User, key.Private);
        Show(m);
        await ConnectAsync();
    }

    /// <summary>Stops managing a machine you added. Returns false if its key couldn't be taken off it.</summary>
    public async Task<bool> LeaveAsync()
    {
        if (Machine is not { Added: true } m) return true;
        if (WhyNotSwitch is { } why) throw new InvalidOperationException(why);
        var gone = false;
        if (Session is { } s)
            try { gone = (await s.Ssh.RunAsync("sh -s", DockerScripts.LeaveScript(m.PublicKey), TimeSpan.FromSeconds(20))).Ok; }
            catch (Exception ex) { Log.Write($"Docker: taking the key off failed: {ex.Message}"); }
        Forget();
        return gone;
    }

    // ---------------------------------------------------------------- while you're elsewhere

    private DispatcherTimer? _keepUp;
    private int _beats;
    private int _diskPercent;

    /// <summary>A light check now and then, so Home and the sidebar are right without a Docker page open.</summary>
    private void StartKeepingUp()
    {
        if (_keepUp is not null) return;
        _beats = 0;
        _keepUp = new() { Interval = TimeSpan.FromSeconds(30) };
        _keepUp.Tick += async (_, _) =>
        {
            _beats++;
            if (Session is null)
            {
                // It may just have been restarting.
                if (_beats % 4 == 0 && (Machine is { VmId: 0 } || Vm is { IsRunning: true })) await ConnectAsync(quietly: true);
                return;
            }
            if (_looking == 0) await RefreshContainersAsync();
            if (_beats % 20 == 0) await RefreshRoomAsync();
            if (_beats % 120 == 0) { await RefreshThingsAsync(); await CheckImagesAsync(all: false); }
        };
        _keepUp.Start();
    }

    /// <summary>What it's running out of, in a few words each.</summary>
    public IReadOnlyList<string> Tight
    {
        get
        {
            if (Session is null) return [];
            if (Machine is { Added: true }) return _diskPercent > 85 ? [$"its disk is {_diskPercent}% full"] : [];
            if (Room is not { } room || Week.Count == 0) return [];
            return DockerAdvice.For(Week, Week[^1], room).Where(v => v.Tight).Select(v => v.Kind switch
            {
                Resource.Memory => $"its memory peaked at {v.Peak:0}% this week",
                Resource.Cores => "its processor was flat out for half an hour or more this week",
                _ => $"its disk is {v.Now:0}% full",
            }).ToList();
        }
    }

    // ---------------------------------------------------------------- newer images

    private bool _checking;
    /// <summary>Why the last check stopped early.</summary>
    public string? ImageCheckProblem { get; private set; }

    public bool HasNewer(DockerImage i) => Machine is { } m && ImageUpdates.IsNewer(i, m.ImageChecks);
    public bool HasNewer(DockerContainer c) => Things?.Images.Any(i => i.Id == c.ImageId && HasNewer(i)) == true;
    public IReadOnlyList<DockerImage> Newer => Things?.Images.Where(HasNewer).ToList() ?? [];
    /// <summary>Changes when any of the above would.</summary>
    public string NewerSignature => string.Join(",", Newer.Select(i => i.Reference));

    /// <param name="all">Ask about every image, not just the ones that are due.</param>
    public async Task CheckImagesAsync(bool all)
    {
        if (_checking || Session is not { } s || Things is not { } t || Machine is not { } m) return;
        _checking = true;
        var before = NewerSignature + ImageCheckProblem;
        try
        {
            // Worked on as a copy: settings can be saved at any moment.
            var logins = Logins();
            var checks = new Dictionary<string, ImageCheck>(m.ImageChecks);
            var why = await ImageUpdates.CheckAsync(t.Images, checks, all, DateTimeOffset.Now, r =>
                s.Client.RemoteDigestAsync(r, logins.FirstOrDefault(l => l.Host == Registries.Of(r)) is { } l ? Registries.Header(l) : null));
            if (Session != s) return;
            (m.ImageChecks, ImageCheckProblem) = (checks, why);
            state.Store.Save(state.Settings);
            if (why is not null) Log.Write($"Docker: checking for newer images stopped: {why}");
            if (NewerSignature + why != before) Raise();
        }
        catch (Exception ex) { ImageCheckProblem = ex.Message; Log.Write($"Docker: checking for newer images failed: {ex.Message}"); }
        finally { _checking = false; }
    }
}
