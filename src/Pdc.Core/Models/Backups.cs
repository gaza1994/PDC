using System.Globalization;
using System.Text.RegularExpressions;

namespace Pdc.Core.Models;

/// <summary>A backup file on a storage (vzdump archive or PBS snapshot).</summary>
public sealed partial record BackupItem(string VolId, string Storage, int VmId, string Subtype, long CreatedUnix, long Size,
    string Format, string? Notes, bool Protected, string? Verification)
{
    public DateTime Created => DateTimeOffset.FromUnixTimeSeconds(CreatedUnix).LocalDateTime;
    public bool IsVm => Subtype == "qemu";
    public string FileName => VolId[(VolId.LastIndexOf('/') + 1)..] is { Length: > 0 } f ? f : VolId[(VolId.IndexOf(':') + 1)..];

    /// <summary>"qemu" or "lxc" from the file name, when the storage doesn't say.</summary>
    public static string SubtypeFromName(string volId) =>
        NameRx().Match(volId) is { Success: true } m ? m.Groups[1].Value switch { "qemu" => "qemu", "lxc" or "openvz" => "lxc", _ => "" }
        : volId.Contains("backup/vm/") ? "qemu" : volId.Contains("backup/ct/") ? "lxc" : "";

    public static int VmIdFromName(string volId) =>
        NameRx().Match(volId) is { Success: true } m ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)
        : PbsRx().Match(volId) is { Success: true } p ? int.Parse(p.Groups[1].Value, CultureInfo.InvariantCulture) : 0;

    [GeneratedRegex(@"vzdump-(qemu|lxc|openvz)-(\d+)-")] private static partial Regex NameRx();
    [GeneratedRegex(@"backup/(?:vm|ct)/(\d+)/")] private static partial Regex PbsRx();
}

/// <summary>A guest that no backup job covers.</summary>
public sealed record NotBackedUp(int VmId, string Name, string Type);

/// <summary>What pruning would do to one backup: keep, remove, protected or renamed.</summary>
public sealed record PruneMark(string VolId, int VmId, long CreatedUnix, string Mark)
{
    public DateTime Created => DateTimeOffset.FromUnixTimeSeconds(CreatedUnix).LocalDateTime;
}

/// <summary>Retention settings ("keep-last=3,keep-daily=7").</summary>
public static class Retention
{
    public static readonly string[] Keys = ["keep-last", "keep-hourly", "keep-daily", "keep-weekly", "keep-monthly", "keep-yearly"];

    public static Dictionary<string, int> Parse(string? s)
    {
        var d = new Dictionary<string, int>();
        foreach (var part in (s ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var i = part.IndexOf('=');
            if (i > 0 && int.TryParse(part[(i + 1)..], out var n)) d[part[..i].Trim()] = n;
        }
        return d;
    }

    /// <summary>Only the counts above zero, in the standard order; "" means keep everything.</summary>
    public static string Format(IReadOnlyDictionary<string, int> keep) =>
        string.Join(',', Keys.Where(k => keep.GetValueOrDefault(k) > 0).Select(k => $"{k}={keep[k]}"));

    public static string Describe(string? s)
    {
        var d = Parse(s);
        if (d.Count == 0) return "keep all";
        return string.Join(", ", Keys.Where(d.ContainsKey).Select(k => $"{d[k]} {k[5..]}"));
    }
}

/// <summary>A scheduled backup job (cluster/backup). Keeps options PDC doesn't edit.</summary>
public sealed class BackupJob
{
    /// <summary>Keys that belong to the job itself and aren't vzdump options.</summary>
    private static readonly HashSet<string> JobOnly = ["id", "type", "schedule", "enabled", "next-run", "comment", "node", "repeat-missed", "starttime", "dow"];

    public string Id { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string Schedule { get; set; } = "21:00";
    public string Storage { get; set; } = "";
    public string? Node { get; set; }
    public bool All { get; set; }
    public List<int> VmIds { get; set; } = [];
    public List<int> Exclude { get; set; } = [];
    public string Mode { get; set; } = "snapshot";
    public string Compress { get; set; } = "zstd";
    public string PruneBackups { get; set; } = "";
    public string NotesTemplate { get; set; } = "";
    public string Comment { get; set; } = "";
    public DateTime? NextRun { get; private set; }
    public IReadOnlyDictionary<string, string> Raw => _raw;

    private Dictionary<string, string> _raw = [];

    public static BackupJob From(IReadOnlyDictionary<string, string> d)
    {
        string? Get(string k) => d.TryGetValue(k, out var v) ? v : null;
        static List<int> Ids(string? s) => (s ?? "").Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries)
            .Select(x => int.TryParse(x, out var i) ? i : 0).Where(i => i > 0).ToList();
        return new BackupJob
        {
            _raw = d.ToDictionary(kv => kv.Key, kv => kv.Value),
            Id = Get("id") ?? "",
            Enabled = Get("enabled") != "0",
            Schedule = Get("schedule") ?? (Get("starttime") is { } st ? $"{Get("dow") ?? "mon..sun"} {st}" : ""),
            Storage = Get("storage") ?? "",
            Node = Get("node"),
            All = Get("all") == "1",
            VmIds = Ids(Get("vmid")),
            Exclude = Ids(Get("exclude")),
            Mode = Get("mode") ?? "snapshot",
            Compress = Get("compress") ?? "0",
            PruneBackups = Get("prune-backups") ?? "",
            NotesTemplate = Get("notes-template") ?? "",
            Comment = Get("comment") ?? "",
            NextRun = long.TryParse(Get("next-run"), out var nr) && nr > 0 ? DateTimeOffset.FromUnixTimeSeconds(nr).LocalDateTime : null,
        };
    }

    public string Selection => All
        ? Exclude.Count > 0 ? $"All guests except {string.Join(", ", Exclude)}" : "All guests"
        : VmIds.Count > 0 ? string.Join(", ", VmIds) : Raw.TryGetValue("pool", out var pool) ? $"Pool {pool}" : "Nothing selected";

    /// <summary>The form to create this job, or the changes against the job as it was loaded.</summary>
    public Dictionary<string, string?> ToForm(bool isNew)
    {
        var want = new Dictionary<string, string?>
        {
            ["enabled"] = Enabled ? "1" : "0",
            ["schedule"] = Schedule.Trim(),
            ["storage"] = Storage,
            ["node"] = string.IsNullOrEmpty(Node) ? null : Node,
            ["all"] = All ? "1" : null,
            ["vmid"] = All || VmIds.Count == 0 ? null : string.Join(',', VmIds),
            ["exclude"] = All && Exclude.Count > 0 ? string.Join(',', Exclude) : null,
            ["mode"] = Mode,
            ["compress"] = Compress,
            ["prune-backups"] = string.IsNullOrEmpty(PruneBackups) ? null : PruneBackups,
            ["notes-template"] = string.IsNullOrEmpty(NotesTemplate) ? null : NotesTemplate,
            ["comment"] = string.IsNullOrEmpty(Comment) ? null : Comment,
        };
        if (isNew)
        {
            var form = want.Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value);
            if (!string.IsNullOrEmpty(Id)) form["id"] = Id;
            return form;
        }
        var changes = new Dictionary<string, string?>();
        var delete = new List<string>();
        foreach (var (k, v) in want)
        {
            var old = _raw.GetValueOrDefault(k);
            if (v is null) { if (old is not null) delete.Add(k); }
            else if (v != old) changes[k] = v;
        }
        // Moving from a list to "all" (or back) must clear the other key.
        if (delete.Count > 0) changes["delete"] = string.Join(',', delete);
        return changes;
    }

    /// <summary>The vzdump parameters to run this job now on a node.</summary>
    public Dictionary<string, string?> VzdumpParams() =>
        _raw.Where(kv => !JobOnly.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => (string?)kv.Value);
}
