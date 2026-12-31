using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Pdc.Core.Docker;

/// <summary>An account at a place images come from. Its token is only in Windows Credential Manager.</summary>
public sealed record RegistryAccount(string Host, string User)
{
    public string Target => $"PDC:registry:{Host}";
}

/// <summary>An account with its token, for as long as it's needed.</summary>
public sealed record RegistryLogin(string Host, string User, string Token)
{
    /// <summary>What Docker files it under. Docker Hub has a name of its own.</summary>
    public string Server => Host == Registries.Hub ? "https://index.docker.io/v1/" : Host;
}

public static partial class Registries
{
    public const string Hub = "docker.io", GitHub = "ghcr.io";

    [GeneratedRegex(@"^[a-z0-9]([a-z0-9.-]*[a-z0-9])?(:\d{1,5})?$")] private static partial Regex Host();

    /// <summary>An address as typed, without the parts Docker doesn't want. Null when it isn't one.</summary>
    public static string? Clean(string typed)
    {
        var h = Regex.Replace(typed.Trim().ToLowerInvariant(), "^https?://", "").Split('/')[0];
        if (h is "hub.docker.com" or "index.docker.io" or "registry-1.docker.io" or "www.docker.com") h = Hub;
        if (h.LastIndexOf(':') is >= 0 and var at && int.TryParse(h[(at + 1)..], out var port) && port is 0 or > 65535) return null;
        return Host().IsMatch(h) && (h.Contains('.') || h.Contains(':') || h == "localhost") ? h : null;
    }

    /// <summary>Where an image comes from: the part before the first slash, if it looks like an address.</summary>
    public static string Of(string image)
    {
        var first = image.Contains('/') ? image[..image.IndexOf('/')] : "";
        return first.Contains('.') || first.Contains(':') || first == "localhost" ? first is "index.docker.io" or "registry-1.docker.io" ? Hub : first : Hub;
    }

    /// <summary>What the Docker Engine wants in its X-Registry-Auth header.</summary>
    public static string Header(RegistryLogin l) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(Body(l))).Replace('+', '-').Replace('/', '_');

    internal static string Body(RegistryLogin l) => new JsonObject { ["username"] = l.User, ["password"] = l.Token, ["serveraddress"] = l.Server }.ToJsonString();

    /// <summary>Docker's config file with these accounts in it, keeping any the machine has itself.</summary>
    internal static string Config(string existing, IEnumerable<RegistryLogin> logins)
    {
        JsonObject all;
        try { all = JsonNode.Parse(existing) as JsonObject ?? []; }
        catch (JsonException) { all = []; }
        // With a store, Docker looks for every account there and never at the ones below.
        var store = all["credsStore"]?.ToString();
        all.Remove("credsStore");
        if (all["auths"] is not JsonObject auths) all["auths"] = auths = [];
        // The machine's own accounts are still in that store, so it's named for each of them.
        foreach (var had in auths.Where(a => !string.IsNullOrEmpty(store) && string.IsNullOrEmpty((a.Value as JsonObject)?["auth"]?.ToString())).Select(a => a.Key).ToList())
        {
            if (all["credHelpers"] is not JsonObject helpers) all["credHelpers"] = helpers = [];
            if (!helpers.ContainsKey(had)) helpers[had] = store;
        }
        foreach (var l in logins)
        {
            foreach (var n in new[] { l.Host, l.Server }) (all["credHelpers"] as JsonObject)?.Remove(n);
            auths[l.Server] = new JsonObject { ["auth"] = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{l.User}:{l.Token}")) };
        }
        return all.ToJsonString();
    }

    /// <summary>
    /// Like <see cref="DockerStacks.RunScript"/>, with a folder for Docker's settings that's deleted when the
    /// script ends. The shell that deletes it isn't the one that can be cut off by losing the connection.
    /// </summary>
    internal const string RunSignedIn = "sh -c 'd=$(mktemp -d) && cat > $d/s && DOCKER_CONFIG=$d sh $d/s < /dev/null 2>&1; r=$?; rm -rf $d; exit $r'";

    [GeneratedRegex(@"^# pdc-(job (pull|run)|stack (deploy|start|update)) ")] private static partial Regex Downloads();
    [GeneratedRegex("denied|unauthorized|authentication required", RegexOptions.IgnoreCase)] private static partial Regex Refused();

    /// <summary>Runs scripts as before, but ones that may download images are signed in while they run.</summary>
    public static Func<string, string?, TimeSpan, Action<string>?, CancellationToken, Task<CommandResult>> SignedIn(
        Func<string, string?, TimeSpan, Action<string>?, CancellationToken, Task<CommandResult>> run, Func<IReadOnlyList<RegistryLogin>> logins) => async (command, script, patience, onLine, ct) =>
    {
        if (script is null || command != DockerStacks.RunScript || !Downloads().IsMatch(script)) return await run(command, script, patience, onLine, ct);
        var with = logins();
        CommandResult r;
        if (with.Count == 0) r = await run(command, script, patience, onLine, ct);
        else
        {
            var had = await run("cat \"$HOME/.docker/config.json\" 2>/dev/null; true", null, TimeSpan.FromSeconds(20), null, ct);
            var (head, rest) = script.Split('\n', 2) is [var a, var b] ? (a, b) : (script, "");
            r = await run(RunSignedIn, $"""
                {head.TrimEnd('\r')}
                for x in "$HOME"/.docker/*; do [ ! -e "$x" ] || [ "$x" = "$HOME/.docker/config.json" ] || ln -s "$x" "$DOCKER_CONFIG/"; done
                (umask 077; echo {Convert.ToBase64String(Encoding.UTF8.GetBytes(Config(had.Output, with)))} | base64 -d > "$DOCKER_CONFIG/config.json")
                {rest}
                """, patience, onLine, ct);
        }
        if (r.Ok || !Refused().IsMatch(r.Output + r.Error)) return r;
        return r with { Output = r.Output.TrimEnd() + "\nAccess was denied. If that image is private, sign in to where it's kept: Docker, Images, Registries.\n" };
    };
}
