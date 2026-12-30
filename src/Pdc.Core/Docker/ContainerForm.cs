using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Pdc.Core.Docker;

/// <summary>
/// What PDC lets you choose about a container that isn't in a stack.
/// Ports: on the machine, then in the container ("53/udp"). Volumes: a volume or folder, then where it
/// goes ("/config:ro"). Network: a network's name, "host", "none", or empty for Docker's default.
/// </summary>
public sealed partial record ContainerForm(string Name, string Image, string Restart,
    IReadOnlyList<(string A, string B)> Ports, IReadOnlyList<(string A, string B)> Volumes, IReadOnlyList<(string A, string B)> Settings, string Network)
{
    /// <summary>Everything else a docker run command asked for. Kept as it is.</summary>
    public ComposeDraft? Rest { get; init; }

    public static ContainerForm Empty { get; } = new("", "", "unless-stopped", [], [], [], "");

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.-]+$")] private static partial Regex NameRule();
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_./:@-]*$")] private static partial Regex ImageRule();
    [GeneratedRegex(@"^(\d+)(?:-(\d+))?(?:/(tcp|udp|sctp))?$")] private static partial Regex InsideRule();
    [GeneratedRegex(@"^(?:(?:[\d.]+|\[[0-9A-Fa-f:]+\]):)?(\d*)(?:-(\d+))?$")] private static partial Regex OutsideRule();

    public static bool IsName(string s) => NameRule().IsMatch(s);
    public static bool IsImage(string s) => ImageRule().IsMatch(s);

    private static bool PortOk(string s) => s.Length == 0 || (int.TryParse(s, out var n) && n is > 0 and < 65536);

    /// <summary>What has to be put right first. taken: ports in use by other containers, and by which.</summary>
    public IReadOnlyList<string> Problems(IReadOnlyDictionary<int, string> taken)
    {
        var l = new List<string>();
        if (Image.Length == 0) l.Add("It needs an image");
        else if (!IsImage(Image)) l.Add("That isn't an image's name");
        if (Name.Length > 0 && !IsName(Name)) l.Add("Its name has two or more letters, numbers, dots, dashes and _, and starts with a letter or number");
        var used = new HashSet<string>();
        foreach (var (a, b) in Ports)
        {
            var (o, i) = (OutsideRule().Match(a), InsideRule().Match(b));
            if (!o.Success || !i.Success || !PortOk(o.Groups[1].Value) || !PortOk(i.Groups[1].Value)) { l.Add($"{(a.Length > 0 ? a + ":" : "")}{b} isn't a port"); continue; }
            var udp = i.Groups[3].Value is { Length: > 0 } p && p != "tcp";
            if (!int.TryParse(o.Groups[1].Value, out var n)) continue;
            if (!used.Add($"{a}/{i.Groups[3].Value.Replace("tcp", "")}")) l.Add($"Port {n} is used twice");
            else if (!udp && taken.TryGetValue(n, out var who)) l.Add($"Port {n} is already used by {who}");
        }
        foreach (var (a, b) in Volumes)
        {
            if (!b.StartsWith('/')) l.Add($"Where {(a.Length > 0 ? a : "the storage")} goes in the container has to start with /");
            if (a.StartsWith('.') || a.StartsWith('~') || (a.Contains('/') && !a.StartsWith('/'))) l.Add($"{a} has to be a full path on the machine, starting with /");
            else if (a.Length > 0 && !a.StartsWith('/') && !IsName(a)) l.Add($"{a} can't be a volume's name");
        }
        foreach (var g in Volumes.GroupBy(v => v.B.Split(':')[0]).Where(g => g.Count() > 1)) l.Add($"{g.Key} is used for storage twice");
        foreach (var (a, b) in Settings)
        {
            if (a.Length == 0 || a.Contains('=') || a.Any(char.IsWhiteSpace)) l.Add($"\"{a}\" can't be a setting's name");
            // "-e NAME" on its own copies it from whoever runs the command.
            else if (b == $"${{{a}}}") l.Add($"{a} needs a value");
        }
        foreach (var g in Settings.GroupBy(s => s.A).Where(g => g.Count() > 1)) l.Add($"{g.Key} is set twice");
        return l;
    }

    // ---------------------------------------------------------------- docker run

    private static string Plain(string s) => s.Replace("$$", "$");

    /// <summary>Fills in the form from a docker run command that DockerRun has read.</summary>
    public static ContainerForm From(ComposeDraft d)
    {
        List<string> L(string k) => d.Keys.FirstOrDefault(x => x.Key == k).Value as List<string> ?? [];
        string One(string k) => d.Keys.FirstOrDefault(x => x.Key == k).Value as string ?? "";
        var rest = new ComposeDraft(d.Name);
        string[] mine = ["image", "container_name", "restart", "ports", "volumes", "environment", "networks", "network_mode"];
        rest.Keys.AddRange(d.Keys.Where(k => !mine.Contains(k.Key)));
        // More than one network doesn't fit the form.
        var nets = L("networks");
        if (nets.Count > 1) foreach (var n in nets.Skip(1)) rest.Add("networks", n);
        return new(Plain(One("container_name")), Plain(One("image")), One("restart"),
            L("ports").Select(p => p.LastIndexOf(':') is >= 0 and var i ? (p[..i], p[(i + 1)..]) : ("", p)).ToList(),
            L("volumes").Select(v => v.IndexOf(':') is >= 0 and var i ? (Plain(v[..i]), Plain(v[(i + 1)..])) : ("", Plain(v))).ToList(),
            (d.Keys.FirstOrDefault(x => x.Key == "environment").Value as List<(string, string)> ?? []).Select(e => (e.Item1, Plain(e.Item2))).ToList(),
            One("network_mode") is { Length: > 0 } m ? m : nets.FirstOrDefault() ?? "") { Rest = rest.Keys.Count > 0 ? rest : null };
    }

    /// <summary>The words that go after "docker create".</summary>
    public IReadOnlyList<string> Args()
    {
        var a = new List<string>();
        void Add(string option, string value) { a.Add(option); a.Add(value); }
        if (Name.Length > 0) Add("--name", Name);
        if (Restart is not ("" or "no")) Add("--restart", Restart);
        if (Network.Length > 0) Add("--network", Network);
        foreach (var (x, y) in Ports) Add("--publish", x.Length > 0 ? $"{x}:{y}" : y);
        foreach (var (x, y) in Volumes) Add("--volume", x.Length > 0 ? $"{x}:{y}" : y);
        foreach (var (x, y) in Settings) Add("--env", $"{x}={y}");
        var command = new List<string>();
        foreach (var (key, value) in Rest?.Keys ?? [])
        {
            if (key == "command") { command.AddRange(((List<string>)value).Select(Plain)); continue; }
            foreach (var (option, v) in DockerRun.Options(key, value)) { a.Add(option); if (v is not null) a.Add(Plain(v)); }
        }
        a.Add(Image);
        a.AddRange(command);
        return a;
    }

    // ---------------------------------------------------------------- a container that's there

    private static List<string> Texts(JsonNode? n) => (n as JsonArray)?.Select(x => x?.GetValue<string>() ?? "").ToList() ?? [];
    private static string Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
    private static bool Yes(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    /// <param name="c">Docker's inspect of the container.</param>
    /// <param name="image">And of its image, when that's still there.</param>
    public static ContainerForm Read(JsonNode c, JsonNode? image)
    {
        var host = c["HostConfig"];
        var own = Texts(image?["Config"]?["Env"]).ToHashSet();
        var ports = new List<(string, string)>();
        foreach (var (inside, list) in host?["PortBindings"] as JsonObject ?? [])
            foreach (var b in list as JsonArray ?? [])
            {
                var (ip, port) = (Str(b?["HostIp"]), Str(b?["HostPort"]));
                if (ip.Contains(':') && !ip.StartsWith('[')) ip = $"[{ip}]";
                ports.Add(((ip is "" or "0.0.0.0" or "[::]" ? "" : ip + ":") + port, inside.EndsWith("/tcp", StringComparison.Ordinal) ? inside[..^4] : inside));
            }
        var mode = Str(host?["NetworkMode"]);
        return new(Str(c["Name"]).TrimStart('/'), Str(c["Config"]?["Image"]), Str(host?["RestartPolicy"]?["Name"]) is "no" or "" ? "" : Str(host?["RestartPolicy"]?["Name"]), ports.Distinct().ToList(),
            Places(c).Select(m => (m.From, m.To + (m.ReadOnly ? ":ro" : ""))).ToList(),
            Texts(c["Config"]?["Env"]).Where(e => !own.Contains(e)).Select(e => e.IndexOf('=') is >= 0 and var i ? (e[..i], e[(i + 1)..]) : (e, "")).ToList(),
            mode is "default" or "bridge" ? "" : mode);
    }

    private static List<(string From, string To, bool ReadOnly)> Places(JsonNode c) =>
        (c["Mounts"] as JsonArray ?? []).Where(m => Str(m?["Type"]) is "volume" or "bind")
            .Select(m => (Str(m!["Type"]) == "volume" ? Str(m["Name"]) : Str(m["Source"]), Str(m["Destination"]), !Yes(m["RW"]))).OrderBy(m => m.Item2, StringComparer.Ordinal).ToList();

    /// <summary>
    /// What to ask Docker for to get this container again, with the form's changes. Whatever the form
    /// doesn't cover stays as it was; what came from the image is left out, so a newer image can bring its own.
    /// </summary>
    public JsonObject Remake(JsonNode c, JsonNode? image)
    {
        var was = Read(c, image);
        var id = Str(c["Id"]);
        var cfg = (JsonObject)c["Config"]!.DeepClone();
        var host = (JsonObject)c["HostConfig"]!.DeepClone();
        var own = image?["Config"];
        static bool Same(JsonNode? a, JsonNode? b) => JsonNode.DeepEquals(a, b);

        cfg["Image"] = Image;
        cfg["Env"] = new JsonArray([.. Settings.Select(s => (JsonNode)$"{s.A}={s.B}")]);
        if (own is not null)
        {
            // Docker only fills in the image's command when neither was given.
            if (Texts(cfg["Entrypoint"]).SequenceEqual(Texts(own["Entrypoint"])))
            {
                cfg.Remove("Entrypoint");
                if (Texts(cfg["Cmd"]).SequenceEqual(Texts(own["Cmd"]))) cfg.Remove("Cmd");
            }
            foreach (var k in new[] { "User", "WorkingDir", "StopSignal", "Healthcheck", "Shell" }) if (Same(cfg[k], own[k])) cfg.Remove(k);
            foreach (var k in new[] { "Labels", "ExposedPorts", "Volumes" })
                if (cfg[k] is JsonObject o && own[k] is JsonObject theirs)
                    foreach (var (name, v) in theirs) if (o.ContainsKey(name) && Same(o[name], v)) o.Remove(name);
        }
        foreach (var k in new[] { "OnBuild", "MacAddress", "NetworkDisabled", "ArgsEscaped" }) cfg.Remove(k);
        var mode = Str(host["NetworkMode"]);
        // Its name on the network is its id, unless one was given. Without a network of its own it can't have one.
        if (id.StartsWith(Str(cfg["Hostname"]), StringComparison.Ordinal) || mode == "host" || mode.StartsWith("container:", StringComparison.Ordinal)) { cfg.Remove("Hostname"); cfg.Remove("Domainname"); }

        // Ports.
        var exposed = cfg["ExposedPorts"] as JsonObject ?? [];
        foreach (var (old, _) in host["PortBindings"] as JsonObject ?? []) exposed.Remove(old);
        var bindings = new JsonObject();
        foreach (var (a, b) in Ports)
        {
            var i = a.LastIndexOf(':');
            var (ip, first) = (i < 0 ? "" : a[..i].Trim('[', ']'), a[(i + 1)..]);
            var (inside, kind) = b.IndexOf('/') is > 0 and var x ? (b[..x], b[x..]) : (b, "/tcp");
            var (inFrom, inTo) = Range(inside);
            var (outFrom, outTo) = first.Length == 0 ? (0, 0) : Range(first);
            if (first.Length > 0 && outTo - outFrom != inTo - inFrom) throw new InvalidOperationException($"{a} and {b} aren't the same number of ports.");
            for (var n = 0; n <= inTo - inFrom; n++)
            {
                var key = $"{inFrom + n}{kind}";
                if (!exposed.ContainsKey(key)) exposed[key] = new JsonObject();
                if (bindings[key] is not JsonArray list) bindings[key] = list = [];
                list.Add(new JsonObject { ["HostIp"] = ip, ["HostPort"] = first.Length == 0 ? "" : (outFrom + n).ToString(CultureInfo.InvariantCulture) });
            }
        }
        cfg["ExposedPorts"] = exposed.DeepClone();
        host["PortBindings"] = bindings;

        // Storage. One that hasn't changed keeps exactly the options it had.
        var oldBinds = Texts(host["Binds"]);
        var oldMounts = (host["Mounts"] as JsonArray ?? []).Select(m => m!.DeepClone()).ToList();
        var binds = new JsonArray();
        var mounts = new JsonArray([.. oldMounts.Where(m => Str(m["Type"]) is not ("volume" or "bind")).Select(m => m.DeepClone())]);
        foreach (var v in Volumes)
        {
            var target = v.B.Split(':')[0];
            if (was.Volumes.Contains(v))
            {
                if (oldMounts.FirstOrDefault(m => Str(m["Target"]) == target && Str(m["Type"]) is "volume" or "bind") is { } m)
                {
                    var keep = (JsonObject)m.DeepClone();
                    keep["Source"] = v.A; // one Docker named keeps its data
                    mounts.Add((JsonNode)keep);
                    continue;
                }
                if (oldBinds.FirstOrDefault(x => x.Split(':') is { Length: > 1 } p && p[0] == v.A && p[1] == target) is { } b) { binds.Add(b); continue; }
            }
            // Without a source it's a new volume that Docker names.
            if (v.A.Length == 0) { if (cfg["Volumes"] is not JsonObject vs) cfg["Volumes"] = vs = []; vs[target] = new JsonObject(); }
            else binds.Add($"{v.A}:{v.B}");
        }
        foreach (var gone in was.Volumes.Select(v => v.B.Split(':')[0]).Except(Volumes.Select(v => v.B.Split(':')[0]))) (cfg["Volumes"] as JsonObject)?.Remove(gone);
        host["Binds"] = binds;
        if (mounts.Count > 0) host["Mounts"] = mounts; else host.Remove("Mounts");

        if (Restart != was.Restart) host["RestartPolicy"] = new JsonObject { ["Name"] = Restart.Length == 0 ? "no" : Restart.Split(':')[0], ["MaximumRetryCount"] = 0 };

        var ends = new JsonObject();
        if (Network != was.Network)
        {
            host["NetworkMode"] = Network.Length == 0 ? "bridge" : Network;
            if (Network is not ("" or "host" or "none")) ends[Network] = new JsonObject();
            else if (Network is "host") host["PortBindings"] = new JsonObject();
        }
        else if (mode is not ("host" or "none") && !mode.StartsWith("container:", StringComparison.Ordinal) && c["NetworkSettings"]?["Networks"] is JsonObject nets && (Network.Length > 0 || nets.Count > 1))
            foreach (var (name, n) in nets)
            {
                var end = new JsonObject();
                foreach (var k in new[] { "IPAMConfig", "Links", "DriverOpts", "GwPriority" }) if (n?[k] is { } v) end[k] = v.DeepClone();
                var also = Texts(n?["Aliases"]).Where(x => !id.StartsWith(x, StringComparison.Ordinal)).ToList();
                if (also.Count > 0) end["Aliases"] = new JsonArray([.. also.Select(x => (JsonNode)x)]);
                ends[name] = end;
            }

        cfg["HostConfig"] = host;
        if (ends.Count > 0) cfg["NetworkingConfig"] = new JsonObject { ["EndpointsConfig"] = ends };
        return cfg;
    }

    private static (int From, int To) Range(string s) => s.Split('-') is { Length: 2 } p ? (int.Parse(p[0], CultureInfo.InvariantCulture), int.Parse(p[1], CultureInfo.InvariantCulture)) : (int.Parse(s, CultureInfo.InvariantCulture), int.Parse(s, CultureInfo.InvariantCulture));
}
