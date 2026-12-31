using Pdc.Core.Api;
using Pdc.Core.Docker;
using Pdc.Core.Models;

namespace Pdc.Core.Mcp;

/// <summary>What the tools need from the app around them.</summary>
public interface IMcpWorld
{
    /// <summary>Null when nobody is signed in.</summary>
    PveClient? Client { get; }
    /// <summary>Null when there's no Docker machine connected.</summary>
    IMcpDocker? Docker { get; }
    /// <summary>The name of the Docker machine PDC looks after in this VM, if it does.</summary>
    string? DockerMachineIn(int vmid);
    /// <summary>The user's own public SSH key, if this PC has one.</summary>
    string? SshKey { get; }
    /// <summary>Something changed, so PDC's own pages should look again.</summary>
    Task RefreshAsync();

    Task<(string Private, string Public)> MakeKeyAsync();
    Task<CloudBootOutput> WatchBootAsync(Guest vm, TimeSpan patience, CancellationToken ct);
    /// <summary>Runs a command on a new VM with a key that's only used for that.</summary>
    Task<CommandResult> SshAsync(DockerMachine m, string privateKey, string command, string? input, TimeSpan patience, Action<string>? onLine, CancellationToken ct);
    /// <summary>Runs a script in an LXC container, through the host's shell. live gets what has been printed so far.</summary>
    Task<LxcRunResult> RunInLxcAsync(Guest g, string script, TimeSpan patience, Action<string> live, CancellationToken ct);
}

/// <summary>
/// The same world for as long as one request takes. If the user signs in to another host or switches
/// Docker machine half way, the rest of the request stops instead of carrying on over there.
/// </summary>
internal sealed class SameWorld(IMcpWorld world) : IMcpWorld
{
    private readonly PveClient? _client = world.Client;
    private string? _docker;

    public PveClient? Client => ReferenceEquals(world.Client, _client) ? _client : throw new McpProblem("PDC was signed out, or signed in to another host, so this stopped.");
    public IMcpDocker? Docker
    {
        get
        {
            var d = world.Docker;
            if (d is not null && (_docker ??= d.Id) != d.Id) throw new McpProblem("PDC was switched to another Docker machine, so this stopped.");
            return d;
        }
    }
    public string? DockerMachineIn(int vmid) => world.DockerMachineIn(vmid);
    public string? SshKey => world.SshKey;
    public Task RefreshAsync() => world.RefreshAsync();
    public Task<(string Private, string Public)> MakeKeyAsync() => world.MakeKeyAsync();
    public Task<CloudBootOutput> WatchBootAsync(Guest vm, TimeSpan patience, CancellationToken ct) => world.WatchBootAsync(vm, patience, ct);
    public Task<CommandResult> SshAsync(DockerMachine m, string privateKey, string command, string? input, TimeSpan patience, Action<string>? onLine, CancellationToken ct) => world.SshAsync(m, privateKey, command, input, patience, onLine, ct);
    public Task<LxcRunResult> RunInLxcAsync(Guest g, string script, TimeSpan patience, Action<string> live, CancellationToken ct) => world.RunInLxcAsync(g, script, patience, live, ct);
}

/// <summary>The Docker machine, through the same code as PDC's Docker pages.</summary>
public interface IMcpDocker
{
    /// <summary>Different for every machine, even two with the same name.</summary>
    string Id { get; }
    string Machine { get; }
    /// <summary>Where its published ports are reached. Null when PDC doesn't know.</summary>
    string? Address { get; }
    IReadOnlyList<DockerContainer> Containers { get; }
    IReadOnlyList<DockerStack> Stacks { get; }
    DockerClient Client { get; }
    DockerStacks Files { get; }
    Task RefreshAsync();
    Task WithContainerAsync(DockerContainer c, string doing, Func<DockerClient, Task> work);
    Task WithStackAsync(string name, string action, Func<DockerStacks, Task> work);
    Task ChangeAsync(Func<DockerClient, DockerJobs, Task> work);
}
