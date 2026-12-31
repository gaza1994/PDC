using Pdc.Core.Docker;
using Pdc.Core.Storage;

namespace Pdc.App.Services;

/// <summary>Moving stacks and images in and out as files, and the accounts used for private images.</summary>
public sealed partial class DockerService
{
    /// <summary>Whose marks are in <see cref="Busy"/>, as signing out clears them and another copy may have begun since.</summary>
    private object? _copying;

    /// <summary>One copy at a time, and no switching machines during it.</summary>
    /// <param name="stack">A stack that's part of it, so nothing else is done to it meanwhile.</param>
    public async Task CopyAsync(string? stack, Func<DockerSession, IDockerCopy, Task> work)
    {
        if (Session is not { } s) throw new InvalidOperationException("Not connected to the Docker machine.");
        if (!Busy.TryAdd("copy", "copying…")) throw new InvalidOperationException("Another export or import is still running.");
        var key = "stack:" + stack;
        if (stack is not null && !Busy.TryAdd(key, "copying…")) { Busy.Remove("copy"); throw new InvalidOperationException($"{stack} is busy. Try again in a moment."); }
        var mine = _copying = new object();
        Raise();
        try { await work(s, new DockerCopy(s.Ssh)); }
        finally
        {
            // Also when the connection dropped, which gives the machine a new session.
            if (_copying == mine)
            {
                Busy.Remove("copy");
                if (stack is not null) Busy.Remove(key);
                _sizes = null;
                await RefreshStackFilesAsync();
                await RefreshContainersAsync();
                await RefreshThingsAsync();
                Raise();
            }
        }
    }

    public Task<PackPlan> PlanExportAsync(DockerStack s, IReadOnlyDictionary<string, long> sizes) =>
        StackPack.PlanAsync(Session!.Ssh.RunAsync, s, Things?.Images ?? [], sizes);

    /// <summary>The machine's kind of processor, as Docker calls it.</summary>
    public async Task<string> ArchitectureAsync()
    {
        var r = await Session!.Ssh.RunAsync("docker version --format '{{.Server.Arch}}'", null, TimeSpan.FromSeconds(20));
        return r.Ok ? r.Output.Trim() : "";
    }

    // ---------------------------------------------------------------- accounts

    public IReadOnlyList<RegistryAccount> Accounts => state.Settings.Registries;

    private IReadOnlyList<RegistryLogin> Logins() =>
        state.Settings.Registries.Select(a => (a, Token: CredentialStore.Read(a.Target))).Where(x => !string.IsNullOrEmpty(x.Token)).Select(x => new RegistryLogin(x.a.Host, x.a.User, x.Token!)).ToList();

    /// <summary>Tries the account first, and only keeps one that works.</summary>
    public async Task SignInAsync(string host, string user, string token)
    {
        if (Session is not { } s) throw new InvalidOperationException("Not connected to the Docker machine.");
        await s.Client.TryLoginAsync(new(host, user, token));
        var a = new RegistryAccount(host, user);
        CredentialStore.Save(a.Target, user, token);
        state.Settings.Registries.RemoveAll(x => x.Host == host);
        state.Settings.Registries.Add(a);
        // Images it wouldn't tell us about before can be asked about now.
        foreach (var m in state.Settings.DockerMachines)
            m.ImageChecks = m.ImageChecks.Where(c => Registries.Of(c.Key) != host || c.Value.Digest.Length > 0).ToDictionary(c => c.Key, c => c.Value);
        state.Store.Save(state.Settings);
        _ = CheckImagesAsync(all: false);
    }

    public void SignOut(RegistryAccount a)
    {
        CredentialStore.Delete(a.Target);
        state.Settings.Registries.Remove(a);
        state.Store.Save(state.Settings);
    }
}
