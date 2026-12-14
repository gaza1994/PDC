using Pdc.Core.Models;

namespace Pdc.Core.Api;

public sealed partial class PveClient
{
    /// <summary>Rebuilds the cloud-init drive from the current settings (done automatically at start, too).</summary>
    public async Task RegenerateCloudInitAsync(Guest g, CancellationToken ct = default)
        => await PutAsync($"{GuestPath(g)}/cloudinit", ct: ct);

    /// <summary>What cloud-init will be given. type: user | network | meta.</summary>
    public async Task<string> DumpCloudInitAsync(Guest g, string type, CancellationToken ct = default)
        => await GetTextAsync($"{GuestPath(g)}/cloudinit/dump", new Dictionary<string, string?> { ["type"] = type }, ct);
}
