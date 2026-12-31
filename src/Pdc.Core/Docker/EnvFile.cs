using System.Text.RegularExpressions;

namespace Pdc.Core.Docker;

/// <summary>A stack's .env file, changed one value at a time like <see cref="ComposeFile"/>.</summary>
public sealed partial class EnvFile(string text)
{
    [GeneratedRegex(@"^\s*(?:export\s+)?([A-Za-z_][A-Za-z0-9_]*)\s*=(.*)$")] private static partial Regex Line();

    [GeneratedRegex(@"\A\s*(?:'[^']*'|""(?:[^""\\]|\\.)*"")", RegexOptions.Singleline)] private static partial Regex Quoted();

    public string Text { get; } = text.ReplaceLineEndings("\n");

    /// <summary>One value: the lines it's on, where its name starts in the first of them, and what's after the = sign.</summary>
    private sealed record Entry(int At, int Lines, string Name, int NameAt, string Raw);

    private List<Entry>? _entries;
    private List<Entry> Entries => _entries ??= Read(Text.Split('\n'));

    private static List<Entry> Read(string[] lines)
    {
        var list = new List<Entry>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (Line().Match(lines[i]) is not { Success: true } m) continue;
            var (raw, count) = (m.Groups[2].Value, 1);
            // A value in quotes goes on until they're closed. If they never are, it's just this line.
            if (raw.TrimStart() is ['\'' or '"', ..] && !Quoted().IsMatch(raw) && Quoted().Match(string.Join('\n', lines.Skip(i + 1).Prepend(raw))) is { Success: true } q)
            {
                count += q.Value.Count(c => c == '\n');
                raw = q.Value;
            }
            list.Add(new(i, count, m.Groups[1].Value, m.Groups[1].Index, raw));
            i += count - 1;
        }
        return list;
    }

    /// <summary>The file with some values' lines replaced, or left out where that gives null.</summary>
    private EnvFile With(Func<Entry, bool> which, Func<Entry, string[], string?> now)
    {
        var lines = Text.Split('\n').ToList();
        foreach (var e in Entries.Where(which).Reverse())
        {
            var had = lines.GetRange(e.At, e.Lines).ToArray();
            lines.RemoveRange(e.At, e.Lines);
            if (now(e, had) is { } line) lines.Insert(e.At, line);
        }
        return new(string.Join('\n', lines));
    }

    public string? Get(string name) => Entries.LastOrDefault(e => e.Name == name) is { } e ? Unquote(e.Raw) : null;

    public static bool IsName(string name) => Regex.IsMatch(name, "^[A-Za-z_][A-Za-z0-9_]*$");

    /// <summary>Every value, in the file's order. For a name that's there twice, the one that counts.</summary>
    public IReadOnlyList<(string Name, string Value)> Values =>
        Entries.Select(e => e.Name).Distinct().Select(n => (n, Get(n)!)).ToList();

    public EnvFile Rename(string name, string to) => With(e => e.Name == name, (e, had) => string.Join('\n', had) is var l ? l[..e.NameAt] + to + l[(e.NameAt + name.Length)..] : null);

    /// <summary>Adds another file's values to this one. Names that are in both take the new value.</summary>
    public EnvFile Merge(EnvFile other)
    {
        if (Text.Trim().Length == 0) return new(other.Text.TrimEnd('\n') + "\n");
        var e = this;
        foreach (var (n, v) in other.Values) e = e.Set(n, v);
        return e;
    }

    public EnvFile Set(string name, string value)
    {
        var line = $"{name}={Quote(value)}";
        if (Entries.LastOrDefault(e => e.Name == name) is { } last) return With(e => e == last, (_, _) => line);
        var t = Text.TrimEnd('\n');
        return new((t.Length > 0 ? t + "\n" : "") + line + "\n");
    }

    public EnvFile Remove(string name) => With(e => e.Name == name, (_, _) => null);

    /// <summary>A name for a container's password: its own, unless that already holds another one.</summary>
    public string NameFor(string service, string name, string value)
    {
        bool Free(string n) => Get(n) is not { } has || has == value;
        var plain = Regex.Replace(name, @"\W", "_");
        if (Free(plain)) return plain;
        var longer = Regex.Replace($"{service}_{name}", @"\W", "_").ToUpperInvariant();
        for (var i = 1; ; i++) if ((i == 1 ? longer : $"{longer}_{i}") is var n && Free(n)) return n;
    }

    private static string Unquote(string v)
    {
        v = v.Trim();
        if (v.Length >= 2 && v[0] == '\'' && v.IndexOf('\'', 1) is > 0 and var s) return v[1..s];
        if (v.Length >= 2 && v[0] == '"' && Regex.Match(v, "^\"((?:[^\"\\\\]|\\\\.)*)\"", RegexOptions.Singleline) is { Success: true } q)
            return Regex.Replace(q.Groups[1].Value, @"\\(.)", m => m.Groups[1].Value switch { "n" => "\n", "t" => "\t", var c => c });
        return Regex.Replace(v, @"\s+#.*$", "");
    }

    private static string Quote(string v)
    {
        if (Regex.IsMatch(v, @"^[\w./:@+=,-]*$")) return v;
        // Single quotes keep a password with $ in it as it is.
        if (!v.Contains('\'') && !v.Contains('\n')) return $"'{v}'";
        return "\"" + v.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("$", "\\$").Replace("\n", "\\n") + "\"";
    }
}

/// <summary>
/// A stack's two files as they're being edited. Settings that look like passwords live in .env, and
/// the compose file refers to them by name.
/// </summary>
public sealed partial record StackFiles(ComposeFile Compose, EnvFile Env)
{
    [GeneratedRegex(@"PASS|SECRET|TOKEN|PRIVATE|CREDENTIAL|API_?KEY|(^|_)KEY$", RegexOptions.IgnoreCase)] private static partial Regex Secret();
    [GeneratedRegex(@"^\$(?:\{(\w+)\}|(\w+))$")] private static partial Regex Reference();
    [GeneratedRegex(@"(?<!\$)(?:\$\$)*\$(?:\{(\w+)([^}]*)\}|([A-Za-z_]\w*))")] private static partial Regex AnyReference();

    public static bool IsSecret(string name) => Secret().IsMatch(name);

    /// <summary>The .env name a value stands for, if it's just a reference to one that's there.</summary>
    private string? Refers(string raw) => Reference().Match(raw) is { Success: true } m && (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value) is var n && Env.Get(n) is not null ? n : null;

    /// <summary>What to show for a setting: the password itself rather than its name in .env.</summary>
    public string Shown(ComposeRow r) => Refers(r.B) is { } n ? Env.Get(n)! : r.B;

    public StackFiles SetSetting(string service, int index, string name, string value)
    {
        var was = index >= 0 ? Compose.Services.First(s => s.Name == service).Settings[index].B : "";
        name = name.Trim();
        if (Refers(was) is { } key)
            return new(Compose.SetSetting(service, index, name, was), Env.Set(key, value));
        if (IsSecret(name) && value.Length > 0 && !value.Contains("${"))
        {
            var n = Env.NameFor(service, name, value);
            return new(Compose.SetSetting(service, index, name, $"${{{n}}}"), Env.Set(n, value));
        }
        return this with { Compose = Compose.SetSetting(service, index, name, value) };
    }

    /// <summary>
    /// Values in .env that no container gets. Compose only reads .env to fill in ${NAME} in the
    /// compose file; it doesn't hand the values to the containers by itself.
    /// </summary>
    public IReadOnlyList<string> Unused()
    {
        var text = Regex.Replace(Compose.Text, @"(?m)(^|\s)#.*$", "");
        if (Regex.IsMatch(text, @"env_file:[^\n]*\.env\b|env_file:\s*\n(\s*-[^\n]*\n)*?\s*-[^\n]*\.env\b")) return [];
        var used = Mentions(text);
        return Env.Values.Select(v => v.Name).Where(n => !used.Contains(n) && !n.StartsWith("COMPOSE_", StringComparison.Ordinal) && !n.StartsWith("DOCKER_", StringComparison.Ordinal)).ToList();
    }

    /// <summary>Passes a value from .env to a container, under the same name. Replaces a setting of that name.</summary>
    public StackFiles Give(string service, string name)
    {
        var has = Compose.Services.First(s => s.Name == service).Settings.ToList().FindIndex(r => r.A == name);
        return this with { Compose = Compose.SetSetting(service, has, name, $"${{{name}}}") };
    }

    /// <summary>Removes a setting, and its password from .env when nothing else uses it.</summary>
    public StackFiles RemoveSetting(string service, int index)
    {
        var key = Refers(Compose.Services.First(s => s.Name == service).Settings[index].B);
        var c = Compose.Remove(service, "environment", index);
        return new(c, key is null || Mentions(c.Text).Contains(key) ? Env : Env.Remove(key));
    }

    /// <summary>Adds a container, moving anything that looks like a password into .env.</summary>
    public StackFiles Add(ComposeDraft d)
    {
        var env = Env;
        foreach (var (key, value) in d.Keys)
            if (key == "environment" && value is List<(string Name, string Value)> l)
                for (var i = 0; i < l.Count; i++)
                {
                    if (!IsSecret(l[i].Name) || l[i].Value.Length == 0 || l[i].Value.Contains("${")) continue;
                    var plain = l[i].Value.Replace("$$", "$");
                    var n = env.NameFor(d.Name, l[i].Name, plain);
                    env = env.Set(n, plain);
                    l[i] = (l[i].Name, $"${{{n}}}");
                }
        return new(Compose.AddService(d), env);
    }

    private static HashSet<string> Mentions(string text) => AnyReference().Matches(text).Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[3].Value).ToHashSet();

    /// <summary>Things that would stop it from starting, worst first. taken: ports in use on the machine, and by what.</summary>
    public IReadOnlyList<string> Problems(IReadOnlyDictionary<int, string> taken)
    {
        var list = new List<string>();
        if (Compose.Services.Count == 0) list.Add("There are no containers yet");
        foreach (var s in Compose.Services.Where(s => s.Image.Length == 0 && !s.Extra.Contains("build") && !s.Extra.Contains("extends") && !s.Extra.Contains("<<"))) list.Add($"{s.Name} needs an image");
        var used = new Dictionary<string, string>();
        foreach (var s in Compose.Services)
            foreach (var p in s.Ports)
            {
                var host = p.A.Contains(':') ? p.A[(p.A.LastIndexOf(':') + 1)..] : p.A;
                if (!int.TryParse(host, out var n)) continue;
                // The same number can be used once for each protocol.
                var id = $"{p.A}/{(p.B.EndsWith("/udp", StringComparison.Ordinal) ? "udp" : "tcp")}";
                if (!used.TryAdd(id, s.Name)) list.Add($"Port {n} is used twice");
                else if (taken.TryGetValue(n, out var who) && id.EndsWith("tcp", StringComparison.Ordinal)) list.Add($"Port {n} is already used by {who}");
            }
        foreach (Match m in AnyReference().Matches(Regex.Replace(Compose.Text, @"(?m)(^|\s)#.*$", "")))
        {
            var n = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[3].Value;
            // ${NAME:-something} has a value of its own.
            if (Env.Get(n) is null && !m.Groups[2].Value.Contains('-') && !list.Any(x => x.StartsWith(n + " ", StringComparison.Ordinal))) list.Add($"{n} isn't set in .env");
        }
        return list;
    }
}
