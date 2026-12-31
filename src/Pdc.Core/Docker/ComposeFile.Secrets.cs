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
        void Settings(Node? n)
        {
            if (n is null) return;
            foreach (var (_, v) in n.Pairs) if (v.Kind == Kind.Scalar) Take(v.Start, v.End);
            foreach (var i in n.Items.Where(i => i.Kind == Kind.Scalar))
            {
                var raw = Text[i.Start..i.End];
                if (raw.IndexOf('=') is not (>= 0 and var eq)) continue;
                var quoted = raw.Length > 1 && raw[0] is '"' or '\'' && raw[^1] == raw[0];
                Take(i.Start + eq + 1, i.End - (quoted ? 1 : 0));
            }
        }
        // Everywhere, so shared pieces (x-common: &common) and build arguments are covered as well.
        void Walk(Node n)
        {
            foreach (var (k, v) in n.Pairs)
            {
                if (k.Value is "environment" or "args" && v.Kind is Kind.Map or Kind.List) Settings(v);
                else if (k.Value is "content" && v.Kind == Kind.Scalar) Take(v.Start, v.End);
                Walk(v);
            }
            foreach (var i in n.Items) Walk(i);
        }
        if (_root is not null) Walk(_root);
        return found.Distinct().OrderBy(f => f.Item1).ToList();
    }
}
