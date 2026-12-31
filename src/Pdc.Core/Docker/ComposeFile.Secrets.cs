using YamlDotNet.Core;

namespace Pdc.Core.Docker;

public sealed partial class ComposeFile
{
    /// <summary>
    /// Where the values of settings (environment) are in the text, in order. A quoted value's place
    /// includes its quotes. Values that only point at .env, like ${PASSWORD}, aren't secrets themselves.
    /// </summary>
    internal IReadOnlyList<(int Start, int End)> SettingValues()
    {
        var found = new List<(int, int)>();
        void Take(int start, int end)
        {
            var v = Text[start..end].Trim('"', '\'');
            if (v.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(v, @"^\$(\{\w+\}|\w+)$")) found.Add((start, end));
        }
        // What *name stands for is written somewhere else in the file, where nothing says it's a setting.
        var named = new List<Node>();
        void Names(Node n)
        {
            if (n.Kind != Kind.Alias && n.Anchor.Length > 0) named.Add(n);
            foreach (var (k, v) in n.Pairs) { Names(k); Names(v); }
            foreach (var i in n.Items) Names(i);
        }
        IEnumerable<Node> Real(Node n) => n.Kind == Kind.Alias ? named.Where(x => "*" + x.Anchor == n.Value) : [n];
        void Value(Node n)
        {
            foreach (var r in Real(n).Where(r => r.Kind == Kind.Scalar)) Take(r.Start, r.End);
        }
        var been = new HashSet<Node>();
        void Settings(Node from)
        {
            foreach (var n in Real(from))
            {
                if (!been.Add(n)) continue;
                foreach (var (k, v) in n.Pairs)
                {
                    if (k.Value != "<<") Value(v);
                    // Merged in: one, or a list of them.
                    else foreach (var m in v.Kind == Kind.List ? v.Items : [v]) Settings(m);
                }
                foreach (var i in n.Items.SelectMany(Real).Where(i => i.Kind == Kind.Scalar))
                {
                    var raw = Text[i.Start..i.End];
                    if (raw.IndexOf('=') is not (>= 0 and var eq)) continue;
                    Take(i.Start + eq + 1, i.End - (i.Style is ScalarStyle.SingleQuoted or ScalarStyle.DoubleQuoted ? 1 : 0));
                }
            }
        }
        // Everywhere, so shared pieces (x-common: &common) and build arguments are covered as well.
        void Walk(Node n)
        {
            foreach (var (k, v) in n.Pairs)
            {
                if (k.Value is "environment" or "args") Settings(v);
                else if (k.Value is "content") Value(v);
                Walk(v);
            }
            foreach (var i in n.Items) Walk(i);
        }
        if (_root is not null) Names(_root);
        if (_root is not null) Walk(_root);
        return found.Distinct().OrderBy(f => f.Item1).ToList();
    }
}
