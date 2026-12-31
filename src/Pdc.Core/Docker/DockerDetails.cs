using System.Globalization;
using System.Text.Json;

namespace Pdc.Core.Docker;

/// <summary>Somewhere a container keeps files. Name: the volume, or the folder on the machine.</summary>
public sealed record DockerMount(string Kind, string Name, string Source, string Target, bool ReadOnly)
{
    public bool IsVolume => Kind == "volume";
}

public sealed record DockerNetwork(string Name, string Address);

/// <summary>One container in full, from Docker's inspect.</summary>
public sealed record DockerDetails(string Id, string Name, string Image, DateTimeOffset Created, DateTimeOffset? Started, DateTimeOffset? Finished,
    int ExitCode, bool OutOfMemory, string Error, string Restart, string Health,
    IReadOnlyList<DockerNetwork> Networks, IReadOnlyList<DockerMount> Mounts, IReadOnlyList<(string Name, string Value)> Settings)
{
    /// <summary>The same container written as part of a stack, and anything that couldn't be carried over.</summary>
    public ComposeDraft Draft { get; private init; } = new("");
    public IReadOnlyList<string> NotCarried { get; private init; } = [];

    private static JsonElement? At(JsonElement? e, params string[] path)
    {
        foreach (var p in path)
            e = e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(p, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;
        return e;
    }
    private static string Str(JsonElement? e, params string[] path) => At(e, path) is { ValueKind: JsonValueKind.String } v ? v.GetString()! : "";
    private static long Int(JsonElement? e, params string[] path) => At(e, path) is { ValueKind: JsonValueKind.Number } v ? v.GetInt64() : 0;
    private static bool Yes(JsonElement? e, params string[] path) => At(e, path)?.ValueKind == JsonValueKind.True;
    private static List<string> List(JsonElement? e, params string[] path) => At(e, path) is { ValueKind: JsonValueKind.Array } v ? v.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : [];

    private static DateTimeOffset? Time(string s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) && t.Year > 1 ? t : null;

    private static (string, string) Pair(string s) => s.IndexOf('=') is >= 0 and var i ? (s[..i], s[(i + 1)..]) : (s, "");

    public static DockerDetails Parse(JsonElement c, JsonElement? image)
    {
        var name = Str(c, "Name").TrimStart('/');
        var own = List(image, "Config", "Env").ToHashSet();
        var env = List(c, "Config", "Env").Where(x => !own.Contains(x)).Select(Pair).ToList();
        var mounts = At(c, "Mounts") is { ValueKind: JsonValueKind.Array } ms
            ? ms.EnumerateArray().Select(m => new DockerMount(Str(m, "Type"), Str(m, "Type") == "volume" ? Str(m, "Name") : Str(m, "Source"), Str(m, "Source"), Str(m, "Destination"), !Yes(m, "RW"))).OrderBy(m => m.Target, StringComparer.Ordinal).ToList() : [];
        var nets = At(c, "NetworkSettings", "Networks") is { ValueKind: JsonValueKind.Object } ns
            ? ns.EnumerateObject().Select(n => new DockerNetwork(n.Name, Str(n.Value, "IPAddress"))).ToList() : [];
        var restart = Str(c, "HostConfig", "RestartPolicy", "Name");
        var retries = Int(c, "HostConfig", "RestartPolicy", "MaximumRetryCount");
        var health = Str(c, "State", "Health", "Status");
        var (draft, missed) = ToDraft(c, image, name, env, mounts, nets, restart, retries);
        return new(Str(c, "Id"), name, Str(c, "Config", "Image"), Time(Str(c, "Created")) ?? default, Time(Str(c, "State", "StartedAt")), Time(Str(c, "State", "FinishedAt")),
            (int)Int(c, "State", "ExitCode"), Yes(c, "State", "OOMKilled"), Str(c, "State", "Error"), restart is "" ? "no" : restart, health is "" ? "none" : health, nets, mounts, env)
            { Draft = draft, NotCarried = missed };
    }

    private static (ComposeDraft, List<string>) ToDraft(JsonElement c, JsonElement? image, string name, List<(string, string)> env, List<DockerMount> mounts, List<DockerNetwork> nets, string restart, long retries)
    {
        // Compose reads $ as the start of a variable; two of them mean the character.
        static string Lit(string s) => s.Replace("$", "$$");
        var host = At(c, "HostConfig");
        var d = new ComposeDraft(System.Text.RegularExpressions.Regex.Replace(name, "[^A-Za-z0-9._-]", "-"));
        var missed = new List<string>();
        d.Set("image", Str(c, "Config", "Image"));
        d.Set("container_name", name);
        if (restart is not ("" or "no")) d.Set("restart", restart + (restart == "on-failure" && retries > 0 ? $":{retries}" : ""));
        if (At(host, "PortBindings") is { ValueKind: JsonValueKind.Object } pb)
            foreach (var p in pb.EnumerateObject())
                foreach (var b in p.Value.ValueKind == JsonValueKind.Array ? p.Value.EnumerateArray().ToList() : [])
                {
                    var inside = p.Name.EndsWith("/tcp", StringComparison.Ordinal) ? p.Name[..^4] : p.Name;
                    var (ip, port) = (Str(b, "HostIp"), Str(b, "HostPort"));
                    if (ip.Contains(':')) ip = $"[{ip}]";
                    d.Add("ports", $"{(ip is "" or "0.0.0.0" or "[::]" ? "" : ip + ":")}{(port.Length > 0 ? port + ":" : "")}{inside}");
                }
        foreach (var m in mounts)
        {
            if (m.Kind is not ("volume" or "bind")) { missed.Add($"the {m.Kind} mount at {m.Target}"); continue; }
            d.Add("volumes", $"{Lit(m.Name)}:{Lit(m.Target)}{(m.ReadOnly ? ":ro" : "")}");
            // The data is already in it, so the stack must use this one and not make its own.
            if (m.IsVolume && !d.ExistingVolumes.Contains(m.Name)) d.ExistingVolumes.Add(m.Name);
        }
        foreach (var (k, v) in env) d.Add("environment", k, Lit(v));

        void Each(string key, List<string> now, List<string>? was = null) { if (!now.SequenceEqual(was ?? [])) foreach (var x in now) d.Add(key, Lit(x)); }
        Each("entrypoint", List(c, "Config", "Entrypoint"), List(image, "Config", "Entrypoint"));
        Each("command", List(c, "Config", "Cmd"), List(image, "Config", "Cmd"));
        void One(string key, string path) { if (Str(c, "Config", path) is { Length: > 0 } v && v != Str(image, "Config", path)) d.Set(key, Lit(v)); }
        One("user", "User");
        One("working_dir", "WorkingDir");
        if (Str(c, "Config", "Hostname") is { Length: > 0 } h && !Str(c, "Id").StartsWith(h, StringComparison.Ordinal)) d.Set("hostname", h);
        if (Yes(c, "Config", "Tty")) d.Set("tty", "true");
        if (Yes(c, "Config", "OpenStdin")) d.Set("stdin_open", "true");
        if (Yes(host, "Privileged")) d.Set("privileged", "true");
        if (Yes(host, "ReadonlyRootfs")) d.Set("read_only", "true");
        if (Yes(host, "Init")) d.Set("init", "true");
        Each("cap_add", List(host, "CapAdd"));
        Each("cap_drop", List(host, "CapDrop"));
        Each("extra_hosts", List(host, "ExtraHosts"));
        Each("dns", List(host, "Dns"));
        Each("group_add", List(host, "GroupAdd"));
        Each("security_opt", List(host, "SecurityOpt").Where(x => !x.StartsWith("label=", StringComparison.Ordinal)).ToList());
        if (At(host, "Devices") is { ValueKind: JsonValueKind.Array } devs)
            foreach (var x in devs.EnumerateArray()) d.Add("devices", $"{Str(x, "PathOnHost")}:{Str(x, "PathInContainer")}{(Str(x, "CgroupPermissions") is "" or "rwm" ? "" : ":" + Str(x, "CgroupPermissions"))}");
        if (Int(host, "Memory") is > 0 and var mem) d.Set("mem_limit", mem.ToString(CultureInfo.InvariantCulture));
        if (Int(host, "NanoCpus") is > 0 and var cpus) d.Set("cpus", (cpus / 1e9).ToString(CultureInfo.InvariantCulture));
        if (Int(host, "ShmSize") is > 0 and not 67108864 and var shm) d.Set("shm_size", shm.ToString(CultureInfo.InvariantCulture));
        if (Str(host, "PidMode") is "host") d.Set("pid", "host");

        var own = At(image, "Config", "Labels");
        if (At(c, "Config", "Labels") is { ValueKind: JsonValueKind.Object } labels)
            foreach (var l in labels.EnumerateObject().Where(l => Str(own, l.Name) != l.Value.GetString() && !l.Name.StartsWith("com.docker.compose.", StringComparison.Ordinal))) d.Add("labels", l.Name, Lit(l.Value.GetString() ?? ""));

        var mode = Str(host, "NetworkMode");
        if (mode is "host" or "none") d.Set("network_mode", mode);
        else if (mode.StartsWith("container:", StringComparison.Ordinal)) missed.Add("sharing another container's network");
        else foreach (var n in nets.Where(n => n.Name != "bridge")) { d.Add("networks", n.Name); d.ExistingNetworks.Add(n.Name); }

        bool Any(string key) => At(host, key) is { } v && (v.ValueKind == JsonValueKind.Array && v.GetArrayLength() > 0 || v.ValueKind == JsonValueKind.Object && v.EnumerateObject().Any());
        if (Any("DeviceRequests")) missed.Add("graphics card access (--gpus)");
        if (Yes(host, "AutoRemove")) missed.Add("deleting itself when it stops (--rm), so PDC couldn't put it back if the stack didn't start");
        if (Any("Ulimits")) missed.Add("limits (--ulimit)");
        if (Any("Sysctls")) missed.Add("kernel settings (--sysctl)");
        if (Any("Tmpfs")) missed.Add("temporary folders (--tmpfs)");
        if (Any("VolumesFrom")) missed.Add("volumes from another container");
        if (At(host, "LogConfig", "Config") is { ValueKind: JsonValueKind.Object } lc && lc.EnumerateObject().Any()) missed.Add("log settings");
        if (At(c, "Config", "Healthcheck") is { } hc && hc.GetRawText() != At(image, "Config", "Healthcheck")?.GetRawText()) missed.Add("its own health check");
        return (d, missed);
    }
}
