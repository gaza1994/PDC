using System.Text;
using System.Text.RegularExpressions;
using Pdc.Core.Docker;

namespace Pdc.Core.Mcp;

/// <summary>
/// A compose file an AI can read and change without seeing its secrets: each is numbered, and the
/// numbers are swapped back when the changed file is deployed.
/// </summary>
public sealed partial record HiddenCompose(string Text, IReadOnlyList<string> Values)
{
    [GeneratedRegex(@"\(hidden-(\d+)\)")] private static partial Regex Mark();

    public static HiddenCompose From(string compose)
    {
        compose = compose.ReplaceLineEndings("\n").TrimStart('\uFEFF');
        IReadOnlyList<(int Start, int End)> places;
        // One that can't be read can't have its settings found, so none of it is passed on.
        try { places = ComposeFile.Parse(compose).SettingValues(); }
        catch (ComposeException ex) { throw new McpProblem($"The compose file on the machine can't be read, so PDC can't take its secrets out: {ex.Message} The user can fix it in PDC."); }
        var (sb, values, at) = (new StringBuilder(), new List<string>(), 0);
        foreach (var (start, end) in places)
        {
            if (start < at) continue;
            sb.Append(Rest(compose[at..start], values));
            values.Add(compose[start..end]);
            sb.Append($"(hidden-{values.Count})");
            at = end;
        }
        sb.Append(Rest(compose[at..], values));
        return new(sb.ToString(), values);
    }

    /// <summary>Secrets outside settings, like a password in a command or an address.</summary>
    private static string Rest(string s, List<string> values)
    {
        const string plain = AiText.Hidden;
        var hidden = AiText.Hide(s);
        if (hidden == s) return s;
        // Hide only swaps pieces for "(hidden)", so what's between them says what each one was.
        var parts = hidden.Split(plain);
        var (sb, at) = (new StringBuilder(parts[0]), parts[0].Length);
        for (var i = 1; i < parts.Length; i++)
        {
            var next = i == parts.Length - 1 ? s.Length - parts[i].Length : s.IndexOf(parts[i], at, StringComparison.Ordinal);
            values.Add(s[at..next]);
            sb.Append($"(hidden-{values.Count})").Append(parts[i]);
            at = next + parts[i].Length;
        }
        return sb.ToString();
    }

    public static bool HasMarks(string compose) => Mark().IsMatch(compose) || compose.Contains(AiText.Hidden, StringComparison.Ordinal);

    /// <summary>Puts the values back.</summary>
    public string Restore(string changed)
    {
        if (changed.Contains(AiText.Hidden, StringComparison.Ordinal)) throw new McpProblem("The compose file has \"(hidden)\" in it. Use the numbered ones from get_stack, like (hidden-1), or a real value.");
        return Mark().Replace(changed, m => int.TryParse(m.Groups[1].Value, out var n) && n >= 1 && n <= Values.Count ? Values[n - 1]
            : throw new McpProblem($"There's no {m.Value} in this stack. Read it again with get_stack."));
    }
}
