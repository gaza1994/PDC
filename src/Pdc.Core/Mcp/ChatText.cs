using System.Text.RegularExpressions;

namespace Pdc.Core.Mcp;

public enum BlockKind { Text, Heading, Item, Code, Table, Line }

/// <summary>A run of text. Link: where it goes, which is always in plain sight.</summary>
public sealed record Span(string Text, bool Bold = false, bool Code = false, string? Link = null);

/// <summary>One part of an answer, from top to bottom.</summary>
/// <param name="Level">A heading's size, 1 to 6, or how far a list item is indented, from 0.</param>
public sealed record Block(BlockKind Kind, IReadOnlyList<Span> Spans, int Level = 0)
{
    /// <summary>A list item's bullet or number.</summary>
    public string Marker { get; init; } = "";
    /// <summary>What a code block holds, word for word.</summary>
    public string Code { get; init; } = "";
    /// <summary>A table's rows, all the same length. The first is its header.</summary>
    public IReadOnlyList<IReadOnlyList<IReadOnlyList<Span>>> Rows { get; init; } = [];
    /// <summary>The table's columns that line up on the right.</summary>
    public IReadOnlyList<bool> Right { get; init; } = [];
}

/// <summary>Reads the Markdown Claude writes. Anything it doesn't know stays as it was typed.</summary>
public static partial class ChatText
{
    private const int MostColumns = 8;

    [GeneratedRegex(@"^ {0,3}(#{1,6}) +(.+?)(?: +#+)? *$")] private static partial Regex Heading();
    [GeneratedRegex(@"^( *)([-*+]|\d{1,4}[.)]) +(\S.*)$")] private static partial Regex Item();
    [GeneratedRegex(@"^( *)(`{3,}|~{3,})([^`]*)$")] private static partial Regex Fence();
    [GeneratedRegex(@"^ {0,3}(?:-{3,}|\*{3,}|_{3,}) *$")] private static partial Regex Rule();
    [GeneratedRegex(@"^ *\|? *:?-+:? *(?:\| *:?-+:? *)*\|? *$")] private static partial Regex Under();
    // Whichever starts first wins, so marks inside code are left alone.
    [GeneratedRegex(@"`(?<code>[^`\n]+)`|\*\*(?=\S)(?<bold>[^*\n]+?)(?<=\S)\*\*|\[(?<name>[^\]\n]+)\]\((?<to>https?://[^\s()<>\p{C}]+)\)|(?<url>https?://[^\s<>""'`|*\\\p{C}]+)")]
    private static partial Regex Marks();

    public static IReadOnlyList<Block> Read(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\t", "    ").Split('\n');
        var all = new List<Block>();
        var para = new List<string>();
        var gap = true;
        void Flush() { if (para.Count > 0) all.Add(new(BlockKind.Text, Inline(string.Join("\n", para)))); para.Clear(); }

        for (var i = 0; i < lines.Length; i++)
        {
            var l = lines[i].TrimEnd();
            if (l.Length == 0) { Flush(); gap = true; continue; }
            if (Fence().Match(l) is { Success: true } f)
            {
                Flush();
                var (indent, mark) = (f.Groups[1].Length, f.Groups[2].Value);
                var code = new List<string>();
                for (i++; i < lines.Length && !(lines[i].Trim() is var end && end.Length >= mark.Length && end.All(c => c == mark[0])); i++)
                    code.Add(lines[i][Math.Min(indent, lines[i].Length - lines[i].TrimStart(' ').Length)..].TrimEnd());
                all.Add(new(BlockKind.Code, []) { Code = string.Join("\n", code).Trim('\n') });
            }
            else if (l.Contains('|') && i + 1 < lines.Length && lines[i + 1].Contains('-') && Under().IsMatch(lines[i + 1])
                     && Cells(l) is var head && Cells(lines[i + 1]) is var under && head.Count == under.Count && head.Count is > 0 and <= MostColumns)
            {
                Flush();
                var rows = new List<IReadOnlyList<IReadOnlyList<Span>>> { head.Select(Inline).ToList() };
                for (i += 2; i < lines.Length && lines[i].Contains('|') && lines[i].Trim().Length > 0; i++)
                {
                    var c = Cells(lines[i]);
                    // Too many cells: the rest belong to the last one, so nothing goes missing.
                    if (c.Count > head.Count) c = [.. c.Take(head.Count - 1), string.Join(" | ", c.Skip(head.Count - 1))];
                    while (c.Count < head.Count) c.Add("");
                    rows.Add(c.Select(Inline).ToList());
                }
                i--;
                all.Add(new(BlockKind.Table, []) { Rows = rows, Right = under.Select(u => u.EndsWith(':') && !u.StartsWith(':')).ToList() });
            }
            else if (Rule().IsMatch(l)) { Flush(); all.Add(new(BlockKind.Line, [])); }
            else if (Heading().Match(l) is { Success: true } h) { Flush(); all.Add(new(BlockKind.Heading, Inline(h.Groups[2].Value), h.Groups[1].Length)); }
            else if (Item().Match(l) is { Success: true } m)
            {
                Flush();
                var mark = m.Groups[2].Value;
                all.Add(new(BlockKind.Item, Inline(m.Groups[3].Value), Math.Min(4, m.Groups[1].Length / 2)) { Marker = char.IsDigit(mark[0]) ? mark : "\u2022" });
            }
            // More of the item above, on a line of its own.
            else if (para.Count == 0 && l.StartsWith("  ") && all is [.., { Kind: BlockKind.Item } last])
                all[^1] = last with { Spans = [.. last.Spans, new("\n"), .. Inline(l.Trim())] };
            else { if (gap) Flush(); para.Add(l); }
            gap = false;
        }
        Flush();
        return all;
    }

    private static List<string> Cells(string row)
    {
        row = row.Trim();
        if (row.StartsWith('|')) row = row[1..];
        if (row.EndsWith('|') && !row.EndsWith("\\|")) row = row[..^1];
        var (cells, cell, code) = (new List<string>(), new System.Text.StringBuilder(), false);
        for (var i = 0; i < row.Length; i++)
        {
            if (row[i] == '\\' && i + 1 < row.Length && row[i + 1] == '|') { cell.Append('|'); i++; continue; }
            if (row[i] == '`') code = !code && row.IndexOf('`', i + 1) > 0;
            if (row[i] == '|' && !code) { cells.Add(cell.ToString().Trim()); cell.Clear(); }
            else cell.Append(row[i]);
        }
        cells.Add(cell.ToString().Trim());
        return cells;
    }

    private static IReadOnlyList<Span> Inline(string s) => Inline(s, false).ToList();

    private static IEnumerable<Span> Inline(string s, bool bold)
    {
        var at = 0;
        foreach (Match m in Marks().Matches(s))
        {
            if (m.Index < at) continue;
            if (m.Index > at) yield return new(s[at..m.Index], bold);
            at = m.Index + m.Length;
            if (m.Groups["code"] is { Success: true } c) yield return new(c.Value, bold, true, Address(c.Value));
            else if (m.Groups["bold"] is { Success: true } b) foreach (var x in Inline(b.Value, true)) yield return x;
            else if (m.Groups["to"] is { Success: true } to)
            {
                // The address always shows, so a name can't hide where a link goes.
                var name = m.Groups["name"].Value;
                if (name != to.Value) yield return new(name + " (", bold);
                yield return new(to.Value, bold, false, Address(to.Value));
                if (name != to.Value) yield return new(")", bold);
            }
            else
            {
                // The full stop after an address isn't part of it.
                var url = m.Value.TrimEnd('.', ',', ';', ':', '!', '?');
                while (url.EndsWith(')') && url.Count(x => x == ')') > url.Count(x => x == '(') || url.EndsWith(']') && !url.Contains('[')) url = url[..^1].TrimEnd('.', ',', ';', ':', '!', '?');
                yield return new(url, bold, false, Address(url));
                at = m.Index + url.Length;
            }
        }
        if (at < s.Length) yield return new(s[at..], bold);
    }

    /// <summary>The address, if it's a plain web one. "http://a@b" goes to b while looking like a, so it isn't.</summary>
    private static string? Address(string s) =>
        (s.StartsWith("http://", StringComparison.Ordinal) || s.StartsWith("https://", StringComparison.Ordinal)) && !s.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
        && Uri.TryCreate(s, UriKind.Absolute, out var u) && u.Host.Length > 0 && u.UserInfo.Length == 0 ? s : null;
}
