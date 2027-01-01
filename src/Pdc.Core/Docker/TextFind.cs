namespace Pdc.Core.Docker;

/// <summary>Finding words in an editor's text: where they are, and which one comes next.</summary>
public static class TextFind
{
    /// <summary>Where each match starts. Capitals don't matter, and matches never overlap.</summary>
    public static IReadOnlyList<int> All(string text, string what)
    {
        var hits = new List<int>();
        if (what.Length == 0) return hits;
        for (var at = text.IndexOf(what, StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf(what, at + what.Length, StringComparison.OrdinalIgnoreCase)) hits.Add(at);
        return hits;
    }

    /// <summary>
    /// Which match to show, going round at the ends; -1 if there are none. A step of 0 takes the one at
    /// the cursor or the first after it, 1 the one after that, and -1 the one before the cursor.
    /// </summary>
    public static int Pick(IReadOnlyList<int> hits, int cursor, int step)
    {
        if (hits.Count == 0) return -1;
        for (var i = 0; i < hits.Count; i++)
            if (step == 0 ? hits[i] >= cursor : hits[i] > cursor) { if (step >= 0) return i; break; }
        if (step >= 0) return 0;
        for (var i = hits.Count - 1; i >= 0; i--) if (hits[i] < cursor) return i;
        return hits.Count - 1;
    }
}
