using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Pdc.Core.Mcp;

/// <summary>Text on its way to an AI (secrets out) or from one (tricks made visible).</summary>
public static partial class AiText
{
    public const string Hidden = "(hidden)";

    [GeneratedRegex("""(?i)([\w.-]*(?:password|passwd|passphrase|secret|token|api[_-]?key|private[_-]?key|access[_-]?key|encryption[_-]?key)[\w.-]*["']?\s*[:=]\s*)("[^"\n]*"|'[^'\n]*'|[^\s"',;&(][^\s"',;&]*)""")]
    private static partial Regex Named();
    [GeneratedRegex(@"(://[^/\s:@]*:)([^@\s/]+)(@)")] private static partial Regex InAddress();
    [GeneratedRegex(@"(?i)(\b(?:bearer|basic)\s+)[A-Za-z0-9._~+/=-]{8,}")] private static partial Regex Header();
    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----.*?(?:-----END [A-Z ]*PRIVATE KEY-----|\z)", RegexOptions.Singleline)] private static partial Regex Key();

    [GeneratedRegex(@"\*\*(?=\S)([^*\n]+?)(?<=\S)\*\*|`([^`\n]+)`")] private static partial Regex Marks();

    /// <summary>What Claude wrote, cut into plain, bold and code parts without their marks.</summary>
    public static IEnumerable<(string Text, bool Bold, bool Code)> Parts(string s)
    {
        s = Regex.Replace(s, @"(?m)^( *)[-*] (?=\S)", "$1\u2022 ");
        var at = 0;
        foreach (Match m in Marks().Matches(s))
        {
            if (m.Index > at) yield return (s[at..m.Index], false, false);
            yield return m.Groups[1].Success ? (m.Groups[1].Value, true, false) : (m.Groups[2].Value, false, true);
            at = m.Index + m.Length;
        }
        if (at < s.Length) yield return (s[at..], false, false);
    }

    /// <summary>
    /// Takes out what looks like a secret. It can't know them all, which is why reading logs asks first.
    /// </summary>
    public static string Hide(string s)
    {
        s = Key().Replace(s, Hidden);
        s = Named().Replace(s, m => m.Groups[1].Value + Hidden);
        s = InAddress().Replace(s, "$1" + Hidden + "$3");
        return Header().Replace(s, "$1" + Hidden);
    }

    /// <summary>Shows characters that can't be seen, or that change how the rest reads, as codes.</summary>
    public static string Visible(string s)
    {
        StringBuilder? sb = null;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            var wide = char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]);
            var kind = wide ? CharUnicodeInfo.GetUnicodeCategory(s, i) : CharUnicodeInfo.GetUnicodeCategory(c);
            var odd = c is not ('\n' or '\t') && (kind is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned
                          or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                      || (kind is UnicodeCategory.Surrogate && !wide) || (kind is UnicodeCategory.SpaceSeparator && c != ' ')
                      || c is '\u115F' or '\u1160' or '\u3164' or '\uFFA0' or '\u2800');
            if (odd)
            {
                sb ??= new StringBuilder(s, 0, i, s.Length + 16);
                sb.Append(CultureInfo.InvariantCulture, $"<U+{(wide ? char.ConvertToUtf32(c, s[i + 1]) : c):X4}>");
            }
            else { sb?.Append(c); if (wide) sb?.Append(s[i + 1]); }
            if (wide) i++;
        }
        return sb?.ToString() ?? s;
    }

    /// <summary>The same, on one line and not endless: for names and titles.</summary>
    public static string Line(string s, int max = 120)
    {
        s = Visible(s.ReplaceLineEndings(" ").Replace('\t', ' ')).Trim();
        return s.Length <= max ? s : s[..max].TrimEnd() + "…";
    }

    /// <summary>The end of something long, which is where the news is.</summary>
    public static string Tail(string s, int max)
    {
        s = s.TrimEnd();
        return s.Length <= max ? s : $"(the first {s.Length - max:N0} characters are left out)\n" + s[^max..];
    }

    /// <summary>What changes between two texts, line by line, with a little around each change.</summary>
    public static string Difference(string before, string after)
    {
        var (a, b) = (before.TrimEnd().Split('\n'), after.TrimEnd().Split('\n'));
        if ((long)a.Length * b.Length > 4_000_000) return "";
        var same = new int[a.Length + 1, b.Length + 1];
        for (var i = a.Length - 1; i >= 0; i--)
            for (var j = b.Length - 1; j >= 0; j--)
                same[i, j] = a[i] == b[j] ? same[i + 1, j + 1] + 1 : Math.Max(same[i + 1, j], same[i, j + 1]);
        var lines = new List<(char Mark, string Text)>();
        for (int i = 0, j = 0; i < a.Length || j < b.Length;)
        {
            if (i < a.Length && j < b.Length && a[i] == b[j]) { lines.Add((' ', a[i++])); j++; }
            else if (i < a.Length && (j == b.Length || same[i + 1, j] >= same[i, j + 1])) lines.Add(('-', a[i++]));
            else lines.Add(('+', b[j++]));
        }
        var sb = new StringBuilder();
        var skipped = false;
        for (var i = 0; i < lines.Count; i++)
        {
            var near = Enumerable.Range(Math.Max(0, i - 2), Math.Min(lines.Count, i + 3) - Math.Max(0, i - 2)).Any(k => lines[k].Mark != ' ');
            if (!near) { skipped = true; continue; }
            if (skipped && sb.Length > 0) sb.Append("  …\n");
            skipped = false;
            sb.Append(lines[i].Mark).Append(' ').Append(lines[i].Text).Append('\n');
        }
        return sb.ToString().TrimEnd('\n');
    }
}
