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
    Task<CommandResult> SshAsync(DockerMachine m, string privateKey, string command, string? input, TimeSpan patience, CancellationToken ct);
    /// <summary>Runs a script in an LXC container, through the host's shell.</summary>
    Task<LxcRunResult> RunInLxcAsync(Guest g, string script, TimeSpan patience, CancellationToken ct);
}

/// <summary>The Docker machine, through the same code as PDC's Docker pages.</summary>
public interface IMcpDocker
{
    string Machine { get; }
    IReadOnlyList<DockerContainer> Containers { get; }
    IReadOnlyList<DockerStack> Stacks { get; }
    DockerClient Client { get; }
    DockerStacks Files { get; }
    Task RefreshAsync();
    Task WithContainerAsync(DockerContainer c, string doing, Func<DockerClient, Task> work);
    Task WithStackAsync(string name, string action, Func<DockerStacks, Task> work);
    Task ChangeAsync(Func<DockerClient, DockerJobs, Task> work);
}
