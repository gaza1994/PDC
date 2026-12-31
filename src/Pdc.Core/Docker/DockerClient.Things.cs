using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pdc.Core.Docker;

/// <summary>Images, volumes and networks, and swapping a container for a changed one.</summary>
public sealed partial class DockerClient
{
    private static readonly TimeSpan Long = TimeSpan.FromMinutes(5);

    public async Task<DockerThings> ThingsAsync(CancellationToken ct = default)
    {
        var (i, v, n) = (SendAsync(HttpMethod.Get, "images/json", ct), SendAsync(HttpMethod.Get, "volumes", ct), SendAsync(HttpMethod.Get, "networks", ct));
        await Task.WhenAll(i, v, n);
        using var images = JsonDocument.Parse(await i);
        using var volumes = JsonDocument.Parse(await v);
        using var nets = JsonDocument.Parse(await n);
        static string S(JsonElement e, string k) => e.TryGetProperty(k, out var x) && x.ValueKind == JsonValueKind.String ? x.GetString()! : "";
        static string Label(JsonElement e, string k) => e.TryGetProperty("Labels", out var l) && l.ValueKind == JsonValueKind.Object ? S(l, k) : "";
        static string Subnet(JsonElement e) => e.TryGetProperty("IPAM", out var ip) && ip.TryGetProperty("Config", out var c) && c.ValueKind == JsonValueKind.Array ? c.EnumerateArray().Select(x => S(x, "Subnet")).FirstOrDefault(x => x.Length > 0 && !x.Contains(':')) ?? "" : "";
        var vols = volumes.RootElement.TryGetProperty("Volumes", out var vs) && vs.ValueKind == JsonValueKind.Array ? vs.EnumerateArray().ToList() : [];
        return new(DockerImage.Parse(images.RootElement),
            vols.Select(e => new DockerVolume(S(e, "Name"), S(e, "Driver"), DateTimeOffset.TryParse(S(e, "CreatedAt"), out var t) ? t : null, Label(e, "com.docker.compose.project"),
                (e.TryGetProperty("Labels", out var l) && l.ValueKind == JsonValueKind.Object && l.TryGetProperty("com.docker.volume.anonymous", out _)) || (S(e, "Name") is { Length: 64 } name && name.All(char.IsAsciiHexDigit))))
                .OrderBy(x => x.Unnamed).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList(),
            nets.RootElement.EnumerateArray().Select(e => new DockerNet(S(e, "Id"), S(e, "Name"), S(e, "Driver"), Subnet(e), e.TryGetProperty("Internal", out var x) && x.ValueKind == JsonValueKind.True, Label(e, "com.docker.compose.project")))
                .OrderBy(x => x.BuiltIn).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <summary>Tries an account. Throws with the registry's reason.</summary>
    public Task TryLoginAsync(RegistryLogin login, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, "auth", ct, System.Text.Json.Nodes.JsonNode.Parse(Registries.Body(login)), TimeSpan.FromSeconds(30));

    /// <summary>What an image's name means in its registry right now. Docker asks; nothing is downloaded.</summary>
    public async Task<string> RemoteDigestAsync(string reference, string? auth = null, CancellationToken ct = default)
    {
        using var d = JsonDocument.Parse(await SendAsync(HttpMethod.Get, $"distribution/{reference}/json", ct, patience: TimeSpan.FromSeconds(30), auth: auth));
        return d.RootElement.GetProperty("Descriptor").GetProperty("digest").GetString() ?? "";
    }

    /// <summary>Deletes an image, or only its name when it has others. Docker refuses when a container uses it.</summary>
    public Task RemoveImageAsync(string key, CancellationToken ct = default) => SendAsync(HttpMethod.Delete, $"images/{key}", ct, patience: Long);

    /// <summary>Deletes every image no container uses, running or not. Returns the space that freed.</summary>
    public async Task<long> PruneImagesAsync(CancellationToken ct = default)
    {
        using var d = JsonDocument.Parse(await SendAsync(HttpMethod.Post, "images/prune?filters=" + Uri.EscapeDataString("""{"dangling":["false"]}"""), ct, patience: Long));
        return d.RootElement.TryGetProperty("SpaceReclaimed", out var s) ? s.GetInt64() : 0;
    }

    public Task CreateVolumeAsync(string name, CancellationToken ct = default) => SendAsync(HttpMethod.Post, "volumes/create", ct, new JsonObject { ["Name"] = name });
    /// <summary>Deletes a volume and its data. Docker refuses when a container uses it.</summary>
    public Task RemoveVolumeAsync(string name, CancellationToken ct = default) => SendAsync(HttpMethod.Delete, $"volumes/{Uri.EscapeDataString(name)}", ct, patience: Long);

    /// <param name="subnet">Its addresses, such as 172.30.0.0/24, or empty for Docker to choose.</param>
    /// <param name="inside">Containers on it reach each other but nothing else.</param>
    public Task CreateNetworkAsync(string name, string subnet, bool inside, CancellationToken ct = default)
    {
        var o = new JsonObject { ["Name"] = name, ["Driver"] = "bridge", ["Internal"] = inside };
        if (subnet.Length > 0) o["IPAM"] = new JsonObject { ["Config"] = new JsonArray(new JsonObject { ["Subnet"] = subnet }) };
        return SendAsync(HttpMethod.Post, "networks/create", ct, o);
    }

    public Task RemoveNetworkAsync(string id, CancellationToken ct = default) => SendAsync(HttpMethod.Delete, $"networks/{id}", ct);

    // ---------------------------------------------------------------- changing a container

    private async Task<(JsonNode Container, JsonNode? Image)> InspectAsync(string id, CancellationToken ct)
    {
        var c = JsonNode.Parse(await SendAsync(HttpMethod.Get, $"containers/{id}/json", ct))!;
        JsonNode? image = null;
        try { image = JsonNode.Parse(await SendAsync(HttpMethod.Get, $"images/{c["Image"]!.GetValue<string>()}/json", ct)); }
        catch (InvalidOperationException) { /* deleted since */ }
        return (c, image);
    }

    public async Task<ContainerForm> FormAsync(string id, CancellationToken ct = default)
    {
        var (c, image) = await InspectAsync(id, ct);
        return ContainerForm.Read(c, image);
    }

    /// <summary>Whether its image's name now means a different, newer image than the one it was made from.</summary>
    public async Task<bool> IsBehindAsync(string id, CancellationToken ct = default)
    {
        var c = JsonNode.Parse(await SendAsync(HttpMethod.Get, $"containers/{id}/json", ct))!;
        var now = JsonNode.Parse(await SendAsync(HttpMethod.Get, $"images/{c["Config"]!["Image"]!.GetValue<string>()}/json", ct))!;
        return now["Id"]!.GetValue<string>() != c["Image"]!.GetValue<string>();
    }

    /// <summary>
    /// Swaps a container for one with these settings; its image must be on the machine already. The old
    /// one is only deleted once the new one has started, and is started again if that fails.
    /// </summary>
    /// <param name="form">Null keeps everything, for a newer version of its image.</param>
    /// <returns>Null, or what's left to tidy up by hand although the change itself worked.</returns>
    public async Task<string?> ReplaceAsync(string id, ContainerForm? form, Action<string>? onLine = null, TimeSpan? watch = null, CancellationToken ct = default)
    {
        var (c, image) = await InspectAsync(id, ct);
        form ??= ContainerForm.Read(c, image);
        var name = c["Name"]!.GetValue<string>().TrimStart('/');
        if (c["HostConfig"]?["AutoRemove"]?.GetValue<bool>() == true) throw new InvalidOperationException($"{name} was started with --rm, so it deletes itself when it stops. PDC couldn't put it back if the change didn't work.");
        var target = form.Name.Length > 0 ? form.Name : name;
        if (target != name && (await ContainersAsync(ct)).Any(x => x.Name == target)) throw new InvalidOperationException($"There's already a container called {target}.");
        var tag = Guid.NewGuid().ToString("n")[..6];

        onLine?.Invoke("Making the new container");
        var made = JsonNode.Parse(await SendAsync(HttpMethod.Post, $"containers/create?name={Uri.EscapeDataString($"{name}-new-{tag}")}", ct, form.Remake(c, image)))!["Id"]!.GetValue<string>();
        var ran = c["State"]?["Running"]?.GetValue<bool>() == true;
        var struggling = c["State"]?["Restarting"]?.GetValue<bool>() == true;
        // From here it runs to the end, whatever happens on this side.
        try
        {
            if (ran)
            {
                onLine?.Invoke("Stopping the old one");
                await SendAsync(HttpMethod.Post, $"containers/{id}/stop", default, patience: Long);
                onLine?.Invoke("Starting the new one");
                await SendAsync(HttpMethod.Post, $"containers/{made}/start", default, patience: Long);
                // One that didn't work before may need more than one go to get right.
                if (!struggling) await StaysUpAsync(made, watch ?? TimeSpan.FromSeconds(4));
            }
        }
        catch (Exception ex)
        {
            onLine?.Invoke("That didn't work. Putting the old one back");
            try
            {
                await SendAsync(HttpMethod.Delete, $"containers/{made}?force=1", default);
                if (ran) await SendAsync(HttpMethod.Post, $"containers/{id}/start", default, patience: Long);
            }
            catch (Exception worse) { throw new InvalidOperationException($"{ex.Message}\nPutting {name} back failed too: {worse.Message}"); }
            throw new InvalidOperationException($"{ex.Message}\n{name} is back as it was.");
        }
        onLine?.Invoke("Removing the old one");
        // The new one is in place by now, so nothing below undoes that. It's tried again, and then explained.
        var pause = (watch ?? TimeSpan.FromSeconds(4)) / 2;
        var (oldName, newName) = (name, $"{name}-new-{tag}");
        try
        {
            await AgainAsync(() => RenameAsync(id, $"{name}-old-{tag}"), pause);
            oldName = $"{name}-old-{tag}";
            await AgainAsync(() => RenameAsync(made, target), pause);
            newName = target;
            await AgainAsync(() => DeleteAsync(id), pause);
            return null;
        }
        catch (Exception ex)
        {
            return $"The change worked, but PDC couldn't finish tidying up: {ex.Message}\nThe new container is called {newName}. The old one, called {oldName}, is still there{(ran ? ", stopped" : "")}. Delete the old one"
                + (newName == target ? "." : $", then use Change… on the new one to call it {target}.");
        }
    }

    private static async Task AgainAsync(Func<Task> step, TimeSpan pause)
    {
        for (var i = 1; ; i++)
            try { await step(); return; }
            // Docker said no, and would again. Anything else is the connection.
            catch (Exception ex) when (ex is not InvalidOperationException && i < 3) { await Task.Delay(pause); }
    }

    /// <summary>Fine if it already has that name: the answer to an earlier try may have been lost.</summary>
    private async Task RenameAsync(string id, string to)
    {
        try { await SendAsync(HttpMethod.Post, $"containers/{id}/rename?name={Uri.EscapeDataString(to)}", default); }
        catch (InvalidOperationException) when (to.Length > 0)
        {
            if (JsonNode.Parse(await SendAsync(HttpMethod.Get, $"containers/{id}/json", default))?["Name"]?.GetValue<string>().TrimStart('/') != to) throw;
        }
    }

    private async Task DeleteAsync(string id)
    {
        try { await SendAsync(HttpMethod.Delete, $"containers/{id}?force=1", default); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("no such container", StringComparison.OrdinalIgnoreCase)) { /* an earlier try did it */ }
    }

    private async Task StaysUpAsync(string id, TimeSpan watch)
    {
        await Task.Delay(watch);
        var s = JsonNode.Parse(await SendAsync(HttpMethod.Get, $"containers/{id}/json", default))!["State"]!;
        var code = s["ExitCode"]?.GetValue<int>() ?? 0;
        if (s["Restarting"]?.GetValue<bool>() != true && (s["Running"]?.GetValue<bool>() == true || code == 0)) return;
        var words = "";
        try { words = string.Join("\n", (await LogsAsync(id, 5)).Split('\n').TakeLast(5)); } catch { /* the code will have to do */ }
        throw new InvalidOperationException($"With those changes it stopped straight away (exit code {code}).{(words.Length > 0 ? " It said:\n" + words : "")}");
    }
}
