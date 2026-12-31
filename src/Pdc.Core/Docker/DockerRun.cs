using System.Text;
using System.Text.RegularExpressions;

namespace Pdc.Core.Docker;

/// <summary>Turns a "docker run" command, as found in any guide, into a container for a stack.</summary>
public static partial class DockerRun
{
    /// <summary>Options with a plain equivalent: a single value, or a list that may repeat.</summary>
    private static readonly Dictionary<string, string> One = new()
    {
        ["--name"] = "container_name", ["--restart"] = "restart", ["-h"] = "hostname", ["--hostname"] = "hostname", ["-u"] = "user", ["--user"] = "user",
        ["-w"] = "working_dir", ["--workdir"] = "working_dir", ["--entrypoint"] = "entrypoint", ["--shm-size"] = "shm_size", ["-m"] = "mem_limit", ["--memory"] = "mem_limit",
        ["--memory-swap"] = "memswap_limit", ["--memory-reservation"] = "mem_reservation", ["--cpus"] = "cpus", ["--cpuset-cpus"] = "cpuset", ["--pid"] = "pid", ["--ipc"] = "ipc", ["--platform"] = "platform",
        ["--runtime"] = "runtime", ["--pull"] = "pull_policy", ["--mac-address"] = "mac_address", ["--stop-signal"] = "stop_signal", ["--userns"] = "userns_mode",
    };
    private static readonly Dictionary<string, string> Many = new()
    {
        ["-p"] = "ports", ["--publish"] = "ports", ["-v"] = "volumes", ["--volume"] = "volumes", ["--env-file"] = "env_file", ["--cap-add"] = "cap_add", ["--cap-drop"] = "cap_drop",
        ["--device"] = "devices", ["--add-host"] = "extra_hosts", ["--dns"] = "dns", ["--dns-search"] = "dns_search", ["--tmpfs"] = "tmpfs", ["--security-opt"] = "security_opt", ["--sysctl"] = "sysctls",
        ["--group-add"] = "group_add", ["--expose"] = "expose",
    };
    private static readonly Dictionary<string, string> Switches = new() { ["--privileged"] = "privileged", ["--init"] = "init", ["--read-only"] = "read_only", ["-t"] = "tty", ["--tty"] = "tty", ["-i"] = "stdin_open", ["--interactive"] = "stdin_open" };
    /// <summary>A stack always runs in the background, so these say nothing.</summary>
    private static readonly HashSet<string> Ignored = ["-d", "--detach"];
    private static readonly HashSet<string> OtherSwitches = ["--rm", "-P", "--publish-all", "--no-healthcheck", "--oom-kill-disable", "--sig-proxy", "-q", "--quiet", "--disable-content-trust"];
    private const string ShortSwitches = "ditPq";

    [GeneratedRegex(@"\$\((?:pwd|PWD)\)|\$\{PWD\}|\$PWD|%cd%")] private static partial Regex Here();

    /// <summary>The other way round: the options that give a key this value. Null for one that takes no value.</summary>
    internal static IEnumerable<(string Option, string? Value)> Options(string key, object value)
    {
        string Long(Dictionary<string, string> d) => d.Where(o => o.Value == key).Select(o => o.Key).OrderByDescending(o => o.StartsWith("--", StringComparison.Ordinal)).First();
        if (value is List<(string A, string B)> pairs) return pairs.Select(p => ("--label", (string?)$"{p.A}={p.B}"));
        if (value is List<string> list) return list.Select(v => (key == "networks" ? "--network" : Long(Many), (string?)v));
        var one = (string)value;
        if (Switches.ContainsValue(key)) return one == "true" ? [(Long(Switches), null)] : [];
        return [(key == "gpus" ? "--gpus" : Long(One), one)];
    }

    /// <returns>The container, and what couldn't be translated.</returns>
    public static (ComposeDraft Draft, IReadOnlyList<string> Missed) Parse(string command)
    {
        var a = Words(command);
        var at = a.FindIndex(x => x is "docker" or "podman");
        if (at >= 0 && at + 1 < a.Count && a[at + 1] == "container") a.RemoveAt(at + 1);
        if (at < 0 || at + 1 >= a.Count || a[at + 1] is not ("run" or "create")) throw new ComposeException("This doesn't look like a docker run command.");
        var missed = new List<string>();
        var keys = new List<(string Key, string A, string? B)>();
        string? image = null, name = null;
        var i = at + 2;
        for (; i < a.Count; i++)
        {
            var w = a[i];
            if (!w.StartsWith('-') || w == "-") { image = w; i++; break; }
            string opt = w, value;
            var given = false;
            value = "";
            if (w.StartsWith("--", StringComparison.Ordinal))
            {
                if (w.IndexOf('=') is > 0 and var e) (opt, value, given) = (w[..e], w[(e + 1)..], true);
            }
            else if (w.Length > 2)
            {
                // -it, -dp 80:80, -p80:80
                var n = 1;
                while (n < w.Length - 1 && ShortSwitches.Contains(w[n])) { Switch("-" + w[n]); n++; }
                opt = "-" + w[n];
                if (n + 1 < w.Length) (value, given) = (w[(n + 1)..].TrimStart('='), true);
            }
            if (Ignored.Contains(opt)) continue;
            if (Switches.ContainsKey(opt)) { if (value is not "false") Switch(opt); continue; }
            if (OtherSwitches.Contains(opt)) { missed.Add(opt); continue; }
            if (!given)
            {
                if (i + 1 >= a.Count) throw new ComposeException($"The command stops after {opt}.");
                value = a[++i];
            }
            switch (opt)
            {
                case "--name": name = value; keys.Add(("container_name", value, null)); break;
                case "-e" or "--env":
                    // Without a value it copies the variable from whoever runs the command.
                    keys.Add(value.IndexOf('=') is > 0 and var q ? ("environment", value[..q], value[(q + 1)..]) : ("environment", value, $"${{{value}}}"));
                    break;
                case "-l" or "--label": keys.Add(value.IndexOf('=') is > 0 and var p ? ("labels", value[..p], value[(p + 1)..]) : ("labels", value, "")); break;
                case "--network" or "--net":
                    if (value is "host" or "none" || value.StartsWith("container:", StringComparison.Ordinal)) keys.Add(("network_mode", value, null));
                    else if (value is not ("bridge" or "default")) keys.Add(("networks", value, null));
                    break;
                case "--mount":
                    if (Mount(value) is { } m) keys.Add((m.Key, m.Value, null)); else missed.Add($"--mount {value}");
                    break;
                case "--gpus" when value == "all": keys.Add(("gpus", "all", null)); break;
                case "-v" or "--volume": keys.Add(("volumes", Folder(value), null)); break;
                default:
                    if (One.TryGetValue(opt, out var one)) keys.Add((one, value, null));
                    else if (Many.TryGetValue(opt, out var many)) keys.Add((many, value, null));
                    else missed.Add($"{opt} {value}");
                    break;
            }
        }
        if (image is null) throw new ComposeException("There's no image in that command.");
        var d = new ComposeDraft(Regex.Replace(name ?? image.Split('@')[0].Split('/')[^1].Split(':')[0], "[^A-Za-z0-9._-]", "-"));
        d.Set("image", image);
        var lists = Many.Values.Append("networks").ToHashSet();
        foreach (var g in keys.GroupBy(k => k.Key).OrderBy(g => g.Key switch { "container_name" => 0, "restart" => 1, "ports" => 2, "volumes" => 3, "environment" => 4, _ => 5 }))
            foreach (var (key, x, y) in g.Key is "environment" or "labels" ? g.GroupBy(k => k.A).Select(k => k.Last()) : lists.Contains(g.Key) ? g.Distinct() : g.TakeLast(1))
            {
                if (y is not null) d.Add(key, x, y);
                else if (lists.Contains(key)) d.Add(key, x);
                else if (key != "restart" || x != "no") d.Set(key, x);
                if (key == "networks") d.ExistingNetworks.Add(x);
            }
        foreach (var x in a.Skip(i)) d.Add("command", x);
        return (d, missed);

        void Switch(string s)
        {
            if (Switches.TryGetValue(s, out var k)) keys.Add((k, "true", null));
            else if (!Ignored.Contains(s)) missed.Add(s);
        }
    }

    private static (string Key, string Value)? Mount(string v)
    {
        // The last one counts when something is there twice, as it does for Docker.
        var o = v.Split(',').Where(x => x.Trim().Length > 0).Select(x => x.Split('=', 2)).GroupBy(x => x[0].Trim()).ToDictionary(g => g.Key, g => g.Last() is [_, var y] ? y : "true");
        string Get(params string[] n) => n.Select(o.GetValueOrDefault).FirstOrDefault(x => x is not null) ?? "";
        var (type, src, dst) = (o.GetValueOrDefault("type", "volume"), Get("source", "src"), Get("target", "destination", "dst"));
        if (dst.Length == 0 || o.Keys.Except(["type", "source", "src", "target", "destination", "dst", "readonly", "ro"]).Any()) return null;
        if (type == "tmpfs") return ("tmpfs", dst);
        if (type is not ("bind" or "volume")) return null;
        return ("volumes", (src.Length > 0 ? Folder(src) + ":" : "") + dst + (Get("readonly", "ro") is "" or "false" ? "" : ":ro"));
    }

    /// <summary>"The folder I'm in" becomes the stack's own folder.</summary>
    private static string Folder(string v) => Here().Replace(v, ".");

    /// <summary>
    /// Splits a command the way a shell would, over several lines and with either shell's line
    /// continuation. Text in single quotes keeps its dollar signs, which compose writes as $$.
    /// </summary>
    internal static List<string> Words(string s)
    {
        s = Regex.Replace(s.ReplaceLineEndings("\n"), @"[ \t]*[\\`^][ \t]*\n", " ");
        var words = new List<string>();
        var w = new StringBuilder();
        bool any = false;
        char quote = '\0';
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (quote == '\'') { if (c == '\'') quote = '\0'; else w.Append(c == '$' ? "$$" : c.ToString()); }
            else if (quote == '"')
            {
                if (c == '"') quote = '\0';
                else if (c == '\\' && i + 1 < s.Length && s[i + 1] is '"' or '\\' or '$' or '`') w.Append(s[++i] == '$' ? "$$" : s[i].ToString());
                else w.Append(c);
            }
            else if (c is '\'' or '"') { quote = c; any = true; }
            else if (c == '\\' && i + 1 < s.Length) { w.Append(s[++i] == '$' ? "$$" : s[i].ToString()); any = true; }
            else if (c == '#' && !any && w.Length == 0 && words.Count > 0) { while (i < s.Length && s[i] != '\n') i++; }
            else if (char.IsWhiteSpace(c))
            {
                if (w.Length > 0 || any) { words.Add(w.ToString()); w.Clear(); any = false; }
            }
            else w.Append(c);
        }
        if (quote != '\0') throw new ComposeException("A quote in that command is never closed.");
        if (w.Length > 0 || any) words.Add(w.ToString());
        return words;
    }
}
