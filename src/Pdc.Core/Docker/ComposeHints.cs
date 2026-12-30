using System.Text.RegularExpressions;

namespace Pdc.Core.Docker;

/// <summary>Something that could be typed next. Text replaces what's been typed of it so far.</summary>
public sealed record ComposeHint(string Text, string Note);

/// <summary>
/// Suggestions while typing a compose file. Works from the lines above the cursor and their indentation,
/// not from a parsed file, because a file is usually broken while it's being typed.
/// </summary>
public static partial class ComposeHints
{
    private static readonly ComposeHint[] Top =
    [
        new("services:", "the containers"), new("volumes:", "storage Docker looks after"), new("networks:", "networks between containers"),
        new("name:", "the stack's name"), new("secrets:", "files with passwords"), new("configs:", "files with settings"),
    ];

    private static readonly ComposeHint[] Service =
    [
        new("image: ", "what it runs"), new("container_name: ", "a fixed name"), new("restart: ", "when to start it again"), new("ports:", "outside:inside"),
        new("volumes:", "what it keeps"), new("environment:", "its settings"), new("env_file: ", "settings from a file"), new("depends_on:", "start it after"),
        new("networks:", "networks it joins"), new("network_mode: ", "host, none, …"), new("command: ", "instead of the image's own"), new("entrypoint: ", "instead of the image's own"),
        new("healthcheck:", "how to tell it's well"), new("devices:", "hardware, such as /dev/dri"), new("labels:", "notes for other tools"), new("user: ", "1000:1000"),
        new("hostname: ", "its name to itself"), new("working_dir: ", "folder it starts in"), new("privileged: ", "full access to the machine"), new("cap_add:", "extra permissions"),
        new("cap_drop:", "permissions to take away"), new("security_opt:", ""), new("extra_hosts:", "name:address"), new("dns:", "DNS servers"), new("sysctls:", "kernel settings"),
        new("tmpfs:", "folders kept in memory"), new("shm_size: ", "shared memory, such as 128mb"), new("mem_limit: ", "such as 512m"), new("cpus: ", "such as 1.5"),
        new("logging:", "where logs go"), new("deploy:", "limits and GPUs"), new("build: ", "make the image from a folder"), new("pull_policy: ", "when to fetch the image"),
        new("profiles:", "only start it when asked"), new("stop_grace_period: ", "such as 30s"), new("init: ", "tidies up child processes"), new("tty: ", ""), new("stdin_open: ", ""),
        new("read_only: ", "can't change its own files"), new("expose:", "ports for other containers only"), new("group_add:", ""), new("ulimits:", ""), new("runtime: ", ""), new("platform: ", "such as linux/amd64"),
    ];

    private static readonly Dictionary<string, ComposeHint[]> Inside = new()
    {
        ["healthcheck"] = [new("test: ", "command that fails when it's ill"), new("interval: ", "such as 30s"), new("timeout: ", "such as 5s"), new("retries: ", "such as 3"), new("start_period: ", "time to get going"), new("disable: ", "")],
        ["logging"] = [new("driver: ", "json-file, local, …"), new("options:", "")],
        ["build"] = [new("context: ", "the folder"), new("dockerfile: ", ""), new("args:", ""), new("target: ", "")],
        ["deploy"] = [new("resources:", "limits and reservations"), new("replicas: ", "how many")],
        ["resources"] = [new("limits:", ""), new("reservations:", "")],
        ["limits"] = [new("cpus: ", "such as \"1.5\""), new("memory: ", "such as 512M")],
        ["reservations"] = [new("cpus: ", ""), new("memory: ", ""), new("devices:", "GPUs")],
    };

    private static readonly ComposeHint[] YesNo = [new("true", ""), new("false", "")];
    private static readonly Dictionary<string, ComposeHint[]> Values = new()
    {
        ["restart"] = [new("unless-stopped", "until you stop it"), new("always", "even after you stop it, at the next boot"), new("on-failure", "after an error"), new("\"no\"", "never")],
        ["network_mode"] = [new("host", "the machine's own network"), new("bridge", "Docker's default network"), new("none", "no network")],
        ["pull_policy"] = [new("missing", "only if it isn't there"), new("always", "at every deploy"), new("never", ""), new("build", "")],
        ["condition"] = [new("service_started", ""), new("service_healthy", "wait for its health check"), new("service_completed_successfully", "wait for it to finish")],
        ["env_file"] = [new(".env", "every value in .env")],
        ["privileged"] = YesNo, ["read_only"] = YesNo, ["tty"] = YesNo, ["stdin_open"] = YesNo, ["init"] = YesNo, ["external"] = YesNo, ["disable"] = YesNo, ["internal"] = YesNo,
    };

    [GeneratedRegex(@"\$\{?(\w*)$")] private static partial Regex Reference();
    [GeneratedRegex(@"^(\s*)(-\s+)?([\w.-]*)$")] private static partial Regex Word();
    [GeneratedRegex(@"^\s*(?:-\s+)?([\w.-]+):\s+(\S*)$")] private static partial Regex Value();
    [GeneratedRegex(@"^(\s*)(?:-\s+)?([\w.-]+):(\s|$)")] private static partial Regex Key();

    /// <param name="text">The file, with any kind of line ending that's one character.</param>
    /// <param name="at">Where the cursor is.</param>
    /// <param name="env">Names in .env.</param>
    /// <param name="images">Images already on the machine.</param>
    /// <param name="asked">Asked for, so there's no need to have typed anything.</param>
    /// <returns>Where the word being typed starts, and what it could become.</returns>
    public static (int Start, IReadOnlyList<ComposeHint> Hints) For(string text, int at, IEnumerable<string> env, IEnumerable<string> images, bool asked = false)
    {
        text = text.Replace('\r', '\n');
        at = Math.Clamp(at, 0, text.Length);
        var from = at == 0 ? 0 : text.LastIndexOf('\n', at - 1) + 1;
        var line = text[from..at];
        // Only at the end of a word, and never in a comment.
        if ((at < text.Length && !char.IsWhiteSpace(text[at]) && text[at] != '}') || Regex.IsMatch(line, @"(^|\s)#")) return (at, []);

        if (Reference().Match(line) is { Success: true } r)
            return Pick(from + r.Index, r.Groups[1].Value, env.Select(n => new ComposeHint($"${{{n}}}", "from .env")), n => n[2..], true);

        var lines = text.Split('\n');
        var row = text.AsSpan(0, from).Count('\n');
        if (Value().Match(line) is { Success: true } v)
        {
            var (key, typed) = (v.Groups[1].Value, v.Groups[2].Value);
            var path = Path(lines, row, Indent(line));
            IEnumerable<ComposeHint> known = key == "image" ? images.Distinct().Select(i => new ComposeHint(i, "already on the machine")) : Values.GetValueOrDefault(key) ?? [];
            if (key == "network_mode") known = known.Concat(Names(lines, "services").Where(s => s != path.ElementAtOrDefault(1)).Select(s => new ComposeHint($"service:{s}", "share its network")));
            return Pick(from + v.Groups[2].Index, typed, known, n => n, true);
        }

        if (Word().Match(line) is not { Success: true } w) return (at, []);
        {
            var (item, typed) = (w.Groups[2].Success, w.Groups[3].Value);
            var path = Path(lines, row, w.Groups[1].Length, item);
            var here = path.Count == 0 ? "" : path[^1];
            var there = Siblings(lines, row, w.Groups[1].Length);
            IEnumerable<ComposeHint> known = [];
            if (item)
            {
                if (path is ["services", _, "depends_on"]) known = Names(lines, "services").Where(s => s != path[1]).Select(s => new ComposeHint(s, "service"));
                else if (path is ["services", _, "volumes"]) known = Names(lines, "volumes").Select(s => new ComposeHint(s + ":/", "volume"));
                else if (path is ["services", _, "networks"]) known = Names(lines, "networks").Select(s => new ComposeHint(s, "network"));
                else if (path is ["services", _, "environment"]) known = env.Select(n => new ComposeHint($"{n}=${{{n}}}", "from .env"));
                else if (path is ["services", _, "env_file"]) known = Values["env_file"];
                return Pick(from + w.Groups[3].Index, typed, known, n => n, true);
            }
            if (path.Count == 0) known = Top;
            else if (path is ["services", _]) known = Service;
            else if (path is ["services", _, "environment"]) known = env.Select(n => new ComposeHint($"{n}: ${{{n}}}", "from .env"));
            else if (path is ["services", _, "depends_on"]) known = Names(lines, "services").Where(s => s != path[1]).Select(s => new ComposeHint(s + ":", "service"));
            else if (path is ["services", _, "depends_on", _]) known = [new("condition: ", "what to wait for")];
            else if (path is ["volumes", _]) known = [new("external: ", "it's already there"), new("name: ", "its real name"), new("driver: ", "local"), new("driver_opts:", "such as an NFS share")];
            else if (path is ["networks", _]) known = [new("external: ", "it's already there"), new("name: ", "its real name"), new("driver: ", "bridge, macvlan, …"), new("internal: ", "no way out")];
            else if (path.Count > 2 && path[0] == "services") known = Inside.GetValueOrDefault(here) ?? [];
            return Pick(from + w.Groups[3].Index, typed, known.Where(k => !there.Contains(k.Text.Split(':')[0])), n => n, asked);
        }

        static (int, IReadOnlyList<ComposeHint>) Pick(int start, string typed, IEnumerable<ComposeHint> known, Func<string, string> word, bool always)
        {
            if (typed.Length == 0 && !always) return (start, []);
            var all = known.ToList();
            var hits = all.Where(k => word(k.Text).StartsWith(typed, StringComparison.OrdinalIgnoreCase))
                .Concat(all.Where(k => typed.Length > 1 && word(k.Text).IndexOf(typed, StringComparison.OrdinalIgnoreCase) > 0)).ToList();
            // Already typed in full.
            return hits is [var only] && word(only.Text).TrimEnd('}') == typed ? (start, []) : (start, hits);
        }
    }

    private static int Indent(string line) => line.Length - line.TrimStart(' ').Length;
    private static bool Blank(string line) => line.TrimStart() is "" or ['#', ..];

    /// <summary>The keys a line sits under, outermost first.</summary>
    private static List<string> Path(string[] lines, int row, int indent, bool item = false)
    {
        var path = new List<string>();
        // A list may be written at the same depth as its key.
        var limit = item ? indent + 1 : indent;
        for (var i = row - 1; i >= 0 && limit > 0; i--)
        {
            if (Blank(lines[i]) || Indent(lines[i]) >= limit) continue;
            if (item && lines[i].TrimStart().StartsWith('-')) continue;
            item = false;
            if (Key().Match(lines[i]) is not { Success: true } k) continue;
            path.Insert(0, k.Groups[2].Value);
            limit = Indent(lines[i]);
        }
        return path;
    }

    /// <summary>Keys already used next to a line.</summary>
    private static HashSet<string> Siblings(string[] lines, int row, int indent)
    {
        var keys = new HashSet<string>();
        foreach (var step in new[] { -1, 1 })
            for (var i = row + step; i >= 0 && i < lines.Length; i += step)
            {
                if (Blank(lines[i])) continue;
                var d = Indent(lines[i]);
                if (d < indent) break;
                if (d == indent && Key().Match(lines[i]) is { Success: true } k) keys.Add(k.Groups[2].Value);
            }
        return keys;
    }

    /// <summary>The names under a top-level key.</summary>
    private static List<string> Names(string[] lines, string under)
    {
        var names = new List<string>();
        var (inside, depth) = (false, 0);
        foreach (var l in lines)
        {
            if (Blank(l)) continue;
            var d = Indent(l);
            if (d == 0) { inside = l.StartsWith(under + ":", StringComparison.Ordinal); depth = 0; continue; }
            if (!inside) continue;
            if (depth == 0) depth = d;
            if (d == depth && Key().Match(l) is { Success: true } k) names.Add(k.Groups[2].Value);
        }
        return names;
    }
}
