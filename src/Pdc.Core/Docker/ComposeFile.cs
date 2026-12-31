using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Pdc.Core.Docker;

/// <summary>Something about a compose file that can't be read or changed, in words worth showing. Line is 0 when it isn't about one.</summary>
public sealed class ComposeException(string message, int line = 0) : Exception(message)
{
    public int Line { get; } = line;
}

/// <summary>
/// One line of a list in the builder: a port, a volume or a setting. Locked: written in a way the
/// builder can show but not change.
/// </summary>
public sealed record ComposeRow(string A, string B, bool Locked = false);

/// <summary>What the builder shows of one container. Start and Length are its place in the text.</summary>
public sealed record ComposeService(string Name, string Image, string Restart,
    IReadOnlyList<ComposeRow> Ports, IReadOnlyList<ComposeRow> Volumes, IReadOnlyList<ComposeRow> Settings,
    IReadOnlyList<string> After, IReadOnlyList<string> Extra, IReadOnlySet<string> Locked, int Start, int Length)
{
    /// <summary>The name its container is given, or empty when Docker makes one up from the stack and the service.</summary>
    public string ContainerName { get; init; } = "";
}

/// <summary>A container to add to a file: keys in order, each a string, a list of strings, or name and value pairs.</summary>
public sealed class ComposeDraft(string name)
{
    public string Name { get; } = name;
    public List<(string Key, object Value)> Keys { get; } = [];
    /// <summary>Volumes and networks that already exist on the machine and must be used as they are.</summary>
    public List<string> ExistingVolumes { get; } = [];
    public List<string> ExistingNetworks { get; } = [];

    public void Set(string key, string value) => Keys.Add((key, value));
    public void Add(string key, string item)
    {
        if (Keys.FirstOrDefault(k => k.Key == key).Value is List<string> l) l.Add(item);
        else Keys.Add((key, new List<string> { item }));
    }
    public void Add(string key, string name, string value)
    {
        if (Keys.FirstOrDefault(k => k.Key == key).Value is List<(string, string)> l) l.Add((name, value));
        else Keys.Add((key, new List<(string, string)> { (name, value) }));
    }
}

/// <summary>
/// A compose file that can be changed one value at a time. Edits are made to the text itself, so
/// comments, order, spacing and options PDC doesn't know stay exactly as they were. After every edit
/// the file is read again, and the edit is refused if anything else came out different.
/// Each edit returns a new file; this one never changes.
/// </summary>
public sealed partial class ComposeFile
{
    private static readonly string[] Order = ["image", "container_name", "restart", "depends_on", "ports", "volumes", "environment"];
    private static readonly HashSet<string> Known = ["image", "container_name", "restart", "depends_on", "ports", "volumes", "environment"];

    public string Text { get; }
    public IReadOnlyList<ComposeService> Services { get; }

    private readonly int[] _starts;
    private readonly Node? _root;
    private readonly Node? _services;

    private ComposeFile(string text)
    {
        Text = text;
        _starts = [0, .. text.Select((c, i) => (c, i)).Where(x => x.c == '\n').Select(x => x.i + 1)];
        _root = Read();
        if (_root is not null && _root.Kind != Kind.Map) throw new ComposeException("A compose file starts with \"services:\".", LineOf(_root.Start) + 1);
        _services = _root?.Get("services");
        if (_services is { Kind: not Kind.Map, IsEmpty: false }) throw new ComposeException("\"services:\" should list containers by name.", LineOf(_services.Start) + 1);
        Services = _services is null ? [] : _services.Pairs.Select(Describe).ToList();
    }

    public static ComposeFile Parse(string text) => new(text.ReplaceLineEndings("\n").TrimStart('\uFEFF'));

    // ---------------------------------------------------------------- reading

    private enum Kind { Scalar, List, Map, Alias }

    /// <summary>A piece of the file with its place in the text. Aliases stay aliases, so an edit can't reach the shared original.</summary>
    private sealed class Node
    {
        public Kind Kind;
        public int Start, End; // for blocks: up to their last visible character
        public string Value = "";
        public ScalarStyle Style;
        public bool Flow, Marked; // Marked: has an anchor or a tag
        public string Anchor = ""; // the name in &name, for others to point at
        public List<Node> Items = [];
        public List<(Node Key, Node Value)> Pairs = [];
        public bool IsEmpty => Kind == Kind.Scalar && Style == ScalarStyle.Plain && Value.Length == 0;
        public bool Fixed => Kind == Kind.Alias || Marked;
        public Node? Get(string key) => Pairs.FirstOrDefault(p => p.Key.Value == key).Value;
    }

    private int LineOf(int pos) { var i = Array.BinarySearch(_starts, pos); return i >= 0 ? i : ~i - 1; }
    private int Pos(Mark m) => (int)m.Line > _starts.Length ? Text.Length : Math.Min(Text.Length, _starts[m.Line - 1] + (int)m.Column - 1);
    private int Column(int pos) => pos - _starts[LineOf(pos)];
    private string LineText(int line) => Text[_starts[line]..(line + 1 < _starts.Length ? _starts[line + 1] - 1 : Text.Length)];

    private Node? Read()
    {
        var p = new Parser(new StringReader(Text));
        try
        {
            Node? root = null;
            var documents = 0;
            while (p.MoveNext())
            {
                if (p.Current is DocumentStart && ++documents > 1) throw new ComposeException("There's more than one document in this file (a line with ---).", (int)p.Current.Start.Line);
                if (p.Current is StreamStart or StreamEnd or DocumentStart or DocumentEnd) continue;
                root = ReadNode(p);
            }
            return root is { IsEmpty: true } ? null : root;
        }
        catch (YamlException ex)
        {
            var why = ex.Message;
            if (why.IndexOf("): ", StringComparison.Ordinal) is > 0 and var cut) why = why[(cut + 3)..];
            throw new ComposeException(why.Trim(), (int)Math.Min(ex.Start.Line, _starts.Length));
        }
        catch (Exception ex) when (ex is not ComposeException)
        {
            // The YAML library trips over some unclosed brackets instead of reporting them.
            throw new ComposeException("Something here isn't finished, perhaps a bracket or a quote that isn't closed.", (int)Math.Min(p.Current?.End.Line ?? 0, _starts.Length));
        }
    }

    private Node ReadNode(IParser p)
    {
        var e = p.Current!;
        var n = new Node { Start = Pos(e.Start), End = Pos(e.End) };
        if (e is NodeEvent ne) (n.Marked, n.Anchor) = (!ne.Anchor.IsEmpty || !ne.Tag.IsEmpty, ne.Anchor.IsEmpty ? "" : ne.Anchor.Value);
        switch (e)
        {
            case AnchorAlias a: n.Kind = Kind.Alias; n.Value = "*" + a.Value; return n;
            case Scalar s:
                n.Kind = Kind.Scalar; n.Value = s.Value; n.Style = s.Style;
                // A text block's end is reported as the start of whatever follows.
                while (n.End > n.Start && char.IsWhiteSpace(Text[n.End - 1])) n.End--;
                return n;
            case SequenceStart s:
                n.Kind = Kind.List; n.Flow = s.Style == SequenceStyle.Flow;
                while (Next(p) is not SequenceEnd) { n.Items.Add(ReadNode(p)); n.End = Math.Max(n.End, n.Items[^1].End); }
                break;
            case MappingStart s:
                n.Kind = Kind.Map; n.Flow = s.Style == MappingStyle.Flow;
                while (Next(p) is not MappingEnd)
                {
                    var key = ReadNode(p);
                    Next(p);
                    var value = ReadNode(p);
                    if (key.Value != "<<" && n.Pairs.Any(x => x.Key.Value == key.Value)) throw new ComposeException($"\"{key.Value}\" is there twice.", LineOf(key.Start) + 1);
                    n.Pairs.Add((key, value));
                    n.End = Math.Max(n.End, Math.Max(key.End, value.IsEmpty ? 0 : value.End));
                }
                break;
        }
        if (n.Flow) n.End = Text.IndexOf(n.Kind == Kind.List ? ']' : '}', Pos(p.Current!.Start)) + 1;
        return n;

        static ParsingEvent Next(IParser p) => p.MoveNext() ? p.Current! : throw new ComposeException("The file ends too early.");
    }

    private ComposeService Describe((Node Key, Node Value) s)
    {
        var (key, v) = s;
        if (v.Kind != Kind.Map && !v.IsEmpty)
            return new(key.Value, "", "", [], [], [], [], [v.Value], new HashSet<string>(Known), key.Start, v.End - key.Start);
        var locked = new HashSet<string>();
        string One(string k)
        {
            var n = v.Get(k);
            if (n is null) return "";
            if (n.Kind != Kind.Scalar || n.Fixed) locked.Add(k);
            return n.Value;
        }
        List<ComposeRow> Many(string k, Func<string, (string, string)> split)
        {
            var n = v.Get(k);
            if (n is null || n.IsEmpty) return [];
            if (n.Fixed || n.Kind == Kind.Scalar) { locked.Add(k); return [new(n.Kind == Kind.Alias ? n.Value : "", "", true)]; }
            if (n.Kind == Kind.Map)
                return n.Pairs.Select(p => new ComposeRow(p.Key.Value, p.Value.Kind == Kind.Scalar ? p.Value.Value : "…", p.Key.Fixed || p.Value.Fixed || p.Value.Kind != Kind.Scalar || p.Value.Style is ScalarStyle.Literal or ScalarStyle.Folded)).ToList();
            return n.Items.Select(i =>
            {
                if (i.Kind == Kind.Map) return new ComposeRow(First(i, "published", "source", "type"), First(i, "target"), true);
                var (a, b) = split(i.Value);
                return new ComposeRow(a, b, i.Fixed || i.Kind != Kind.Scalar);
            }).ToList();
        }
        static string First(Node m, params string[] keys) => keys.Select(m.Get).FirstOrDefault(x => x is not null)?.Value ?? "";
        var after = v.Get("depends_on");
        if (after is { Fixed: true } or { Kind: Kind.Scalar, IsEmpty: false }) locked.Add("depends_on");
        return new(key.Value, One("image"), One("restart"), Many("ports", SplitPort), Many("volumes", SplitVolume), Many("environment", SplitSetting),
            after?.Kind == Kind.List ? after.Items.Select(i => i.Value).ToList() : after?.Pairs.Select(p => p.Key.Value).ToList() ?? [],
            v.Pairs.Select(p => p.Key.Value).Where(k => !Known.Contains(k)).ToList(), locked, key.Start, Math.Max(key.End + 1, v.End) - key.Start) { ContainerName = One("container_name") };
    }

    // ---------------------------------------------------------------- splitting and joining

    /// <summary>The first or last colon that isn't inside ${…} or […].</summary>
    private static int Colon(string s, bool last)
    {
        int depth = 0, at = -1;
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] is '{' or '[') depth++;
            else if (s[i] is '}' or ']') depth--;
            else if (s[i] == ':' && depth == 0) { at = i; if (!last) break; }
        }
        return at;
    }

    private static (string, string) SplitPort(string s) => Colon(s, true) is >= 0 and var i ? (s[..i], s[(i + 1)..]) : ("", s);
    private static (string, string) SplitVolume(string s) => Colon(s, false) is >= 0 and var i ? (s[..i], s[(i + 1)..]) : ("", s);
    private static (string, string) SplitSetting(string s) => s.IndexOf('=') is >= 0 and var i ? (s[..i], s[(i + 1)..]) : (s, "");
    private static string Join(string a, string b) => a.Trim().Length == 0 ? b.Trim() : $"{a.Trim()}:{b.Trim()}";

    [GeneratedRegex(@"^[A-Za-z_./$~][^\s#'""&*!|>%@`,\[\]]*$")] private static partial Regex PlainSafe();
    [GeneratedRegex(@"^(y|n|yes|no|on|off|true|false|null|~)$", RegexOptions.IgnoreCase)] private static partial Regex Special();
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.-]*$")] private static partial Regex VolumeName();
    [GeneratedRegex(@"^[A-Za-z0-9._-]+$")] private static partial Regex ServiceName();

    /// <summary>A value as YAML, without quotes only when it can't be mistaken for anything but text.</summary>
    internal static string Quote(string v, ScalarStyle style = ScalarStyle.Any, bool inFlow = false)
    {
        if (style == ScalarStyle.SingleQuoted && v.All(c => c >= ' ')) return "'" + v.Replace("'", "''") + "'";
        if (style != ScalarStyle.DoubleQuoted && PlainSafe().IsMatch(v) && !Special().IsMatch(v) && !v.EndsWith(':') && !(inFlow && v.Contains('{'))) return v;
        var sb = new System.Text.StringBuilder("\"");
        foreach (var c in v)
            sb.Append(c switch { '"' => "\\\"", '\\' => "\\\\", '\n' => "\\n", '\t' => "\\t", '\r' => "\\r", < ' ' => $"\\x{(int)c:x2}", _ => c.ToString() });
        return sb.Append('"').ToString();
    }

    // ---------------------------------------------------------------- making a change

    private const string ByHand = "is written in a way the builder can't change. Edit it in the YAML.";

    private (Node Key, Node Value) Find(string service)
    {
        if (_services is not null)
            foreach (var p in _services.Pairs) if (p.Key.Value == service) return p;
        throw new ComposeException($"There's no container called {service}.");
    }

    /// <summary>Reads the new text and checks that only what was meant to change did.</summary>
    private ComposeFile Changed(string text, params string[] allowed)
    {
        var f = new ComposeFile(text);
        var (was, now) = (Flat(_root), Flat(f._root));
        var other = was.Except(now).Concat(now.Except(was)).Select(x => x.Key).FirstOrDefault(k => !allowed.Any(a => k == a || k.StartsWith(a + "\0", StringComparison.Ordinal)));
        if (other is not null) throw new ComposeException($"PDC couldn't make that change without disturbing \"{other.Split('\0')[^1]}\". Edit it in the YAML.");
        return f;
    }

    private static string Path(params string[] parts) => string.Join('\0', parts);

    private static Dictionary<string, string> Flat(Node? n)
    {
        var d = new Dictionary<string, string>();
        void Walk(Node x, string at)
        {
            if (x.Kind is Kind.Scalar or Kind.Alias) d[at] = $"{x.Kind}{(x.Style == ScalarStyle.Plain ? "" : "'")}{x.Value}";
            for (var i = 0; i < x.Items.Count; i++) Walk(x.Items[i], $"{at}\0{i}");
            foreach (var (k, v) in x.Pairs) Walk(v, at.Length == 0 ? k.Value : $"{at}\0{k.Value}");
        }
        if (n is not null) Walk(n, "");
        return d;
    }

    private string Splice(int start, int end, string with) => Text[..start] + with + Text[end..];

    private string WithoutLines(int first, int last) =>
        Text[.._starts[first]] + (last + 1 < _starts.Length ? Text[_starts[last + 1]..] : "");

    /// <summary>Puts lines in after the given line, or before the first when it's -1.</summary>
    private string WithLines(int after, IEnumerable<string> lines)
    {
        var block = string.Join('\n', lines);
        if (after < 0) return block + "\n" + Text;
        if (after + 1 < _starts.Length) return Text[.._starts[after + 1]] + block + "\n" + Text[_starts[after + 1]..];
        return Text + "\n" + block + "\n";
    }

    private int LastLine((Node Key, Node Value) p) => LineOf(Math.Max(p.Key.End, p.Value.IsEmpty ? 0 : p.Value.End) is var e && e > 0 ? e - 1 : 0);

    /// <summary>How far one level is indented in this file.</summary>
    private int Unit => _services is { Flow: false, Pairs.Count: > 0 } ? Math.Max(1, Column(_services.Pairs[0].Key.Start)) : 2;

    private string Replace((Node Key, Node Value) at, Node v, string value, bool inFlow, bool quoted = false)
    {
        if (v.Fixed || v.Kind != Kind.Scalar || v.Style is ScalarStyle.Literal or ScalarStyle.Folded) throw new ComposeException($"\"{at.Key.Value}\" {ByHand}");
        if (v.IsEmpty)
        {
            var colon = Text.IndexOf(':', at.Key.End) + 1;
            return Splice(colon, colon, " " + Quote(value, ScalarStyle.Any, inFlow));
        }
        return Splice(v.Start, v.End, Quote(value, quoted && v.Style == ScalarStyle.Plain ? ScalarStyle.DoubleQuoted : v.Style, inFlow));
    }

    /// <summary>Adds a key to a container, in the usual order.</summary>
    private string WithKey((Node Key, Node Value) s, string key, Func<string, IEnumerable<string>> lines)
    {
        var v = s.Value;
        if (v.Flow || v.Fixed || (v.Kind != Kind.Map && !v.IsEmpty)) throw new ComposeException($"{s.Key.Value} {ByHand}");
        if (v.Pairs.Count == 0) return WithLines(LineOf(s.Key.Start), lines(new string(' ', Column(s.Key.Start) + Unit)));
        var pad = new string(' ', Column(v.Pairs[0].Key.Start));
        var before = Order.TakeWhile(k => k != key).ToHashSet();
        var after = v.Pairs.Where(p => before.Contains(p.Key.Value)).Select(p => (int?)LastLine(p)).Max();
        return WithLines(after ?? LineOf(v.Pairs[0].Key.Start) - 1, lines(pad));
    }

    private string WithoutPair(Node map, (Node Key, Node Value) p)
    {
        if (map.Flow) throw new ComposeException($"\"{p.Key.Value}\" {ByHand}");
        return WithoutLines(LineOf(p.Key.Start), LastLine(p));
    }

    // ---------------------------------------------------------------- single values

    /// <summary>Sets image or restart. An empty restart rule removes it.</summary>
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.-]+$")] private static partial Regex ContainerNames();

    /// <summary>Gives a service's container a fixed name. Empty leaves the name to Docker.</summary>
    public ComposeFile SetContainerName(string service, string name)
    {
        if (name.Length > 0 && !name.Contains('$'))
        {
            if (!ContainerNames().IsMatch(name)) throw new ComposeException("A container's name has two or more letters, numbers, dots, dashes and _, and starts with a letter or number.");
            if (Services.FirstOrDefault(s => s.Name != service && s.ContainerName == name) is { } other) throw new ComposeException($"{other.Name} already has that container name.");
        }
        return Set(service, "container_name", name);
    }

    public ComposeFile Set(string service, string key, string value)
    {
        var s = Find(service);
        var at = s.Value.Pairs.FirstOrDefault(p => p.Key.Value == key);
        var path = Path("services", service, key);
        if (at.Value is null)
        {
            if (value.Length == 0) return this;
            return Changed(WithKey(s, key, pad => [$"{pad}{key}: {Quote(value)}"]), path, Path("services", service));
        }
        if (at.Value.Value == value && at.Value.Kind == Kind.Scalar) return this;
        if (value.Length == 0 && key != "image") return Changed(WithoutPair(s.Value, at), path);
        return Changed(Replace(at, at.Value, value, s.Value.Flow), path);
    }

    // ---------------------------------------------------------------- lists

    /// <summary>Changes or adds a port or volume. index -1 adds.</summary>
    public ComposeFile SetPort(string service, int index, string outside, string inside)
    {
        if (!Regex.IsMatch(inside.Trim(), @"^(\d+(-\d+)?|\$\{[^}]+\})(/(tcp|udp|sctp))?$")) throw new ComposeException("A port in the container is a number, such as 80 or 53/udp.");
        if (outside.Trim().Length > 0 && !Regex.IsMatch(outside.Trim(), @"^(.+:)?(\d+(-\d+)?|\$\{[^}]+\})?$")) throw new ComposeException("A port on the network is a number, such as 8080.");
        return SetItem(service, "ports", index, Join(outside, inside), quoted: true);
    }

    public ComposeFile SetVolume(string service, int index, string source, string path)
    {
        if (!path.Trim().StartsWith('/') && !path.Trim().StartsWith('$')) throw new ComposeException("Where the container sees it starts with /, such as /data.");
        return SetItem(service, "volumes", index, Join(source, path), quoted: false).TidyVolumes(this);
    }

    private ComposeFile SetItem(string service, string key, int index, string item, bool quoted)
    {
        var s = Find(service);
        var at = s.Value.Pairs.FirstOrDefault(p => p.Key.Value == key);
        var path = Path("services", service, key);
        string Q(bool flow) => Quote(item, quoted ? ScalarStyle.DoubleQuoted : ScalarStyle.Any, flow);
        if (at.Value is null)
            return Changed(WithKey(s, key, pad => [$"{pad}{key}:", $"{pad}{new string(' ', Unit)}- {Q(false)}"]), path, Path("services", service));
        var list = at.Value;
        if (list.Fixed || (list.Kind != Kind.List && !list.IsEmpty)) throw new ComposeException($"\"{key}\" {ByHand}");
        if (index >= 0)
        {
            if (list.Items[index].Value == item) return this;
            return Changed(Replace(at, list.Items[index], item, list.Flow, quoted), path);
        }
        if (list.IsEmpty) return Changed(WithLines(LineOf(at.Key.Start), [$"{new string(' ', Column(at.Key.Start) + Unit)}- {Q(false)}"]), path);
        if (list.Flow) return Changed(list.Items.Count > 0 ? Splice(list.Items[^1].End, list.Items[^1].End, ", " + Q(true)) : Splice(list.End - 1, list.End - 1, Q(true)), path);
        return Changed(WithLines(LineOf(list.End - 1), [$"{DashPad(list)}- {Q(false)}"]), path);
    }

    private string DashPad(Node list) => new(' ', LineText(LineOf(list.Items[0].Start)).TakeWhile(c => c == ' ').Count());

    /// <summary>Removes one line of a list, and the list with its last one.</summary>
    public ComposeFile Remove(string service, string key, int index)
    {
        var s = Find(service);
        var at = s.Value.Pairs.First(p => p.Key.Value == key);
        var (list, path) = (at.Value, Path("services", service, key));
        if (list.Fixed || list.Kind == Kind.Scalar) throw new ComposeException($"\"{key}\" {ByHand}");
        var count = list.Kind == Kind.List ? list.Items.Count : list.Pairs.Count;
        string text;
        if (count == 1) text = WithoutPair(s.Value, at);
        else
        {
            var parts = list.Kind == Kind.List ? list.Items.Select(i => (i.Start, i.End)).ToList() : list.Pairs.Select(p => (p.Key.Start, End: Math.Max(p.Key.End + 1, p.Value.IsEmpty ? 0 : p.Value.End))).ToList();
            if (list.Flow) text = index > 0 ? Splice(parts[index - 1].End, parts[index].End, "") : Splice(parts[0].Start, parts[1].Start, "");
            else text = WithoutLines(LineOf(parts[index].Start), LineOf(parts[index].End - 1));
        }
        return Changed(text, path).TidyVolumes(this);
    }

    // ---------------------------------------------------------------- settings

    /// <summary>Changes or adds an environment variable, in whichever of the two styles the file uses.</summary>
    public ComposeFile SetSetting(string service, int index, string name, string value)
    {
        name = name.Trim();
        if (!Regex.IsMatch(name, @"^[A-Za-z_][A-Za-z0-9_.-]*$")) throw new ComposeException("A setting's name uses letters, numbers and _.");
        var s = Find(service);
        var at = s.Value.Pairs.FirstOrDefault(p => p.Key.Value == "environment");
        var path = Path("services", service, "environment");
        if (Services.First(x => x.Name == service).Settings.Where((r, i) => i != index && r.A == name).Any()) throw new ComposeException($"{name} is there twice.");
        if (at.Value is null)
            return Changed(WithKey(s, "environment", pad => [$"{pad}environment:", $"{pad}{new string(' ', Unit)}{name}: {Quote(value)}"]), path, Path("services", service));
        var env = at.Value;
        if (env.Kind == Kind.List) return SetItem(service, "environment", index, $"{name}={value}", quoted: false);
        if (env.Fixed || (env.Kind != Kind.Map && !env.IsEmpty)) throw new ComposeException($"\"environment\" {ByHand}");
        if (index >= 0)
        {
            var p = env.Pairs[index];
            var f = this;
            if (p.Value.Value != value || p.Value.IsEmpty && value.Length > 0) f = Changed(Replace(p, p.Value, value, env.Flow), path);
            if (p.Key.Value == name) return f;
            var key = f.Find(service).Value.Get("environment")!.Pairs[index].Key;
            return f.Changed(f.Splice(key.Start, key.End, name), path);
        }
        if (env.IsEmpty) return Changed(WithLines(LineOf(at.Key.Start), [$"{new string(' ', Column(at.Key.Start) + Unit)}{name}: {Quote(value)}"]), path);
        if (env.Flow) return Changed(Splice(env.End - 1, env.End - 1, $"{(env.Pairs.Count > 0 ? ", " : "")}{name}: {Quote(value, ScalarStyle.Any, true)}"), path);
        return Changed(WithLines(LastLine(env.Pairs[^1]), [$"{new string(' ', Column(env.Pairs[0].Key.Start))}{name}: {Quote(value)}"]), path);
    }

    // ---------------------------------------------------------------- start after

    public ComposeFile SetAfter(string service, string other, bool on)
    {
        var s = Find(service);
        var at = s.Value.Pairs.FirstOrDefault(p => p.Key.Value == "depends_on");
        var has = Services.First(x => x.Name == service).After.ToList().IndexOf(other);
        if (on == has >= 0) return this;
        if (!on) return Remove(service, "depends_on", has);
        if (at.Value is not { Kind: Kind.Map } map) return SetItem(service, "depends_on", -1, other, quoted: false);
        if (map.Flow || map.Fixed) throw new ComposeException($"\"depends_on\" {ByHand}");
        var pad = new string(' ', Column(map.Pairs[0].Key.Start));
        return Changed(WithLines(LastLine(map.Pairs[^1]), [$"{pad}{other}:", $"{pad}{new string(' ', Unit)}condition: service_started"]), Path("services", service, "depends_on"));
    }

    // ---------------------------------------------------------------- whole containers

    /// <param name="container">Give its container_name the new name too, if it has one.</param>
    public ComposeFile Rename(string service, string name, bool container = false)
    {
        if (name == service) return this;
        if (!ServiceName().IsMatch(name)) throw new ComposeException("A container's name uses letters, numbers, dots, dashes and _.");
        if (Services.Any(x => x.Name == name)) throw new ComposeException($"There's already a container called {name}.");
        var f = this;
        var key = Find(service).Key;
        if (key.Fixed) throw new ComposeException($"{service} {ByHand}");
        // Everything that mentions it, last first so earlier places stay put.
        var spots = new List<(int Start, int End, string With)> { (key.Start, key.End, Quote(name)) };
        var touched = new List<string> { Path("services", service), Path("services", name) };
        foreach (var (k, v) in _services!.Pairs)
        {
            if (v.Kind != Kind.Map) continue;
            if (container && k.Value == service && v.Get("container_name") is { Fixed: false, Kind: Kind.Scalar, IsEmpty: false } own)
            {
                spots.Add((own.Start, own.End, Quote(name, own.Style)));
                touched.Add(Path("services", service, "container_name"));
                touched.Add(Path("services", name, "container_name"));
            }
            var d = v.Get("depends_on");
            foreach (var n in (d?.Items ?? []).Concat(d?.Pairs.Select(p => p.Key) ?? []).Where(n => n.Value == service && !n.Fixed)) spots.Add((n.Start, n.End, Quote(name)));
            if (v.Get("network_mode") is { Fixed: false } m && m.Value == "service:" + service) spots.Add((m.Start, m.End, Quote("service:" + name, m.Style)));
            touched.Add(Path("services", k.Value, "depends_on"));
            touched.Add(Path("services", k.Value, "network_mode"));
        }
        var text = Text;
        foreach (var x in spots.OrderByDescending(x => x.Start)) text = text[..x.Start] + x.With + text[x.End..];
        return f.Changed(text, [.. touched]);
    }

    public ComposeFile RemoveService(string service)
    {
        var f = this;
        foreach (var x in Services.Where(x => x.Name != service && x.After.Contains(service))) f = f.SetAfter(x.Name, service, false);
        var s = f.Find(service);
        if (f._services!.Flow) throw new ComposeException($"{service} {ByHand}");
        if (f._services.Pairs.Count == 1) throw new ComposeException("A stack needs at least one container.");
        var (first, last) = (f.LineOf(s.Key.Start), f.LastLine(s));
        // Its blank line goes too, unless that would leave none.
        if (last + 1 < f._starts.Length && f.LineText(last + 1).Trim().Length == 0 && (first == 0 || f.LineText(first - 1).Trim().Length == 0 || last + 2 >= f._starts.Length || f._services.Pairs[0].Key == s.Key)) last++;
        return f.Changed(f.WithoutLines(first, last), Path("services", service)).TidyVolumes(this);
    }

    /// <summary>Adds a container at the end of the list.</summary>
    public ComposeFile AddService(ComposeDraft d)
    {
        if (!ServiceName().IsMatch(d.Name)) throw new ComposeException("A container's name uses letters, numbers, dots, dashes and _.");
        if (Services.Any(x => x.Name == d.Name)) throw new ComposeException($"There's already a container called {d.Name}.");
        if (_services is { Fixed: true } or { Flow: true, Pairs.Count: > 0 }) throw new ComposeException($"\"services\" {ByHand}");
        var unit = new string(' ', Unit);
        var lines = new List<string> { $"{unit}{Quote(d.Name)}:" };
        foreach (var (key, value) in d.Keys)
            switch (value)
            {
                case string v: lines.Add($"{unit}{unit}{key}: {(v is "true" or "false" && key is not ("restart" or "command") ? v : Quote(v))}"); break;
                case List<string> l:
                    lines.Add($"{unit}{unit}{key}:");
                    lines.AddRange(l.Select(x => $"{unit}{unit}{unit}- {Quote(x, key == "ports" ? ScalarStyle.DoubleQuoted : ScalarStyle.Any)}"));
                    break;
                case List<(string Name, string Value)> l:
                    lines.Add($"{unit}{unit}{key}:");
                    lines.AddRange(l.Select(x => $"{unit}{unit}{unit}{Quote(x.Name)}: {Quote(x.Value)}"));
                    break;
            }
        string text;
        if (_services is null) text = Text.TrimEnd() + (Text.Trim().Length > 0 ? "\n\n" : "") + "services:\n" + string.Join('\n', lines) + "\n";
        else if (_services.Pairs.Count == 0)
        {
            var key = _root!.Pairs.First(p => p.Key.Value == "services").Key;
            var bare = _services.Flow ? Splice(Text.IndexOf(':', key.End) + 1, _services.End, "") : Text;
            text = new ComposeFile(bare).WithLines(LineOf(key.Start), lines);
        }
        else text = WithLines(LastLine(_services.Pairs[^1]), ["", .. lines]);
        var f = Changed(text, Path("services", d.Name), "services");
        foreach (var n in d.ExistingNetworks) f = f.Declare("networks", n, existing: true);
        foreach (var v in d.ExistingVolumes) f = f.Declare("volumes", v, existing: true);
        return f.TidyVolumes(this);
    }

    // ---------------------------------------------------------------- named volumes

    private IEnumerable<string> NamedVolumes() => Services.SelectMany(s => s.Volumes).Where(r => !r.Locked && VolumeName().IsMatch(r.A)).Select(r => r.A).Distinct();

    private ComposeFile Declare(string section, string name, bool existing)
    {
        var at = _root!.Pairs.FirstOrDefault(p => p.Key.Value == section);
        if (at.Value?.Get(name) is not null) return this;
        var unit = new string(' ', Unit);
        List<string> Lines(string pad) => existing ? [$"{pad}{name}:", $"{pad}{unit}external: true"] : [$"{pad}{name}:"];
        string text;
        if (at.Value is null) text = Text.TrimEnd() + $"\n\n{section}:\n" + string.Join('\n', Lines(unit)) + "\n";
        else if (at.Value.IsEmpty) text = WithLines(LineOf(at.Key.Start), Lines(unit));
        else if (at.Value.Fixed || at.Value.Kind != Kind.Map || at.Value.Flow) throw new ComposeException($"\"{section}\" at the end of the file {ByHand}");
        else text = WithLines(LastLine(at.Value.Pairs[^1]), Lines(new string(' ', Column(at.Value.Pairs[0].Key.Start))));
        return Changed(text, Path(section, name), section);
    }

    /// <summary>
    /// Keeps the list of named volumes in step: adds ones now used, and takes out ones this edit
    /// stopped using, if they had no options or comment of their own.
    /// </summary>
    private ComposeFile TidyVolumes(ComposeFile was)
    {
        var f = this;
        var (before, now) = (was.NamedVolumes().ToHashSet(), NamedVolumes().ToHashSet());
        foreach (var name in now.Except(before)) f = f.Declare("volumes", name, existing: false);
        foreach (var name in before.Except(now))
        {
            var at = f._root!.Pairs.FirstOrDefault(p => p.Key.Value == "volumes");
            if (at.Value is not { Kind: Kind.Map, Flow: false, Fixed: false }) continue;
            var p = at.Value.Pairs.FirstOrDefault(x => x.Key.Value == name);
            if (p.Value is not { IsEmpty: true } || f.LineText(f.LineOf(p.Key.Start)).Contains('#')) continue;
            // Still mentioned somewhere the builder can't read, such as the long form.
            if (f.Services.SelectMany(s => s.Volumes).Any(r => r.Locked)) continue;
            var line = f.LineOf(p.Key.Start);
            if (at.Value.Pairs.Count > 1) { f = f.Changed(f.WithoutLines(line, line), Path("volumes", name)); continue; }
            var first = f.LineOf(at.Key.Start);
            if (line != first + 1) continue; // comments in between: leave it
            if (first > 0 && f.LineText(first - 1).Trim().Length == 0) first--;
            f = f.Changed(f.WithoutLines(first, line), "volumes");
        }
        return f;
    }
}
