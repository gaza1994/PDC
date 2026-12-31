using System.Globalization;

namespace Pdc.Core.Models;

/// <summary>One point of a guest's or node's history (rrddata). Missing values are NaN.</summary>
public sealed record RrdPoint(DateTime Time, double Cpu, double MaxCpu, double Mem, double MaxMem,
    double NetIn, double NetOut, double DiskRead, double DiskWrite);

/// <summary>
/// The result of running a program through the guest agent. <see cref="Exited"/> is false when PDC
/// stopped waiting (the program may still be running in the guest). Exit code is null if the
/// program was killed by a signal.
/// </summary>
public sealed record AgentExecResult(long Pid, bool Exited, int? ExitCode, string Output, string Error, bool Truncated);

/// <summary>What the QEMU guest agent reports about the guest OS.</summary>
public sealed record AgentInfo(string? OsName, string? KernelRelease, string? HostName, IReadOnlyList<string> Ips);

/// <summary>A config change waiting for the next reboot (from /pending).</summary>
public sealed record PendingChange(string Key, string? Current, string? Pending, bool IsDelete);

/// <summary>
/// The Options tab: settings that aren't hardware. Read from a guest's config, edited in the UI,
/// and turned back into only the changes that differ (plus deletes for cleared values).
/// </summary>
public sealed class GuestOptions
{
    public GuestType Type { get; init; }
    public bool OnBoot { get; set; }
    public int? StartupOrder { get; set; }
    public int? StartupUp { get; set; }
    public int? StartupDown { get; set; }
    public bool Protection { get; set; }
    public string Notes { get; set; } = "";
    public List<string> Tags { get; set; } = [];
    // VM only
    public bool Agent { get; set; }
    public string OsType { get; set; } = "";
    public string Hotplug { get; set; } = "";
    // Container only
    public bool Nesting { get; set; }
    public bool Keyctl { get; set; }
    public bool Fuse { get; set; }
    public bool Unprivileged { get; private set; }
    public string Digest { get; private set; } = "";

    private Dictionary<string, string> _raw = [];

    public static GuestOptions FromConfig(GuestType type, IReadOnlyDictionary<string, string> cfg)
    {
        string? Get(string k) => cfg.TryGetValue(k, out var v) ? v : null;
        var startup = ParseKv(Get("startup"));
        var features = ParseKv(Get("features"));
        return new GuestOptions
        {
            Type = type,
            _raw = cfg.ToDictionary(kv => kv.Key, kv => kv.Value),
            Digest = Get("digest") ?? "",
            OnBoot = Get("onboot") == "1",
            StartupOrder = Int(startup.GetValueOrDefault("order")),
            StartupUp = Int(startup.GetValueOrDefault("up")),
            StartupDown = Int(startup.GetValueOrDefault("down")),
            Protection = Get("protection") == "1",
            Notes = Get("description") ?? "",
            Tags = (Get("tags") ?? "").Split([';', ',', ' '], StringSplitOptions.RemoveEmptyEntries).ToList(),
            Agent = AgentEnabled(Get("agent")),
            OsType = Get("ostype") ?? "",
            Hotplug = Get("hotplug") ?? "",
            Nesting = features.GetValueOrDefault("nesting") == "1",
            Keyctl = features.GetValueOrDefault("keyctl") == "1",
            Fuse = features.GetValueOrDefault("fuse") == "1",
            Unprivileged = Get("unprivileged") == "1",
        };
    }

    /// <summary>The PUT form for what changed: changed keys, plus "delete" for values now empty. Includes the digest.</summary>
    public Dictionary<string, string?> Changes()
    {
        var set = new Dictionary<string, string?>();
        var delete = new List<string>();
        void Put(string key, string? value)
        {
            var old = _raw.GetValueOrDefault(key);
            if (string.IsNullOrEmpty(value))
            {
                if (!string.IsNullOrEmpty(old)) delete.Add(key);
            }
            else if (value != old) set[key] = value;
        }

        Put("onboot", OnBoot ? "1" : (_raw.ContainsKey("onboot") ? "0" : null));
        Put("startup", Kv(("order", StartupOrder), ("up", StartupUp), ("down", StartupDown)));
        Put("protection", Protection ? "1" : (_raw.ContainsKey("protection") ? "0" : null));
        static string Lines(string s) => s.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd();
        var notes = Lines(Notes);
        if (notes != Lines(_raw.GetValueOrDefault("description", ""))) Put("description", notes); // PVE adds a line break at the end
        Put("tags", string.Join(';', Tags.Select(t => t.Trim().ToLowerInvariant()).Where(t => t.Length > 0).Distinct()));
        if (Type == GuestType.Qemu)
        {
            Put("agent", SetAgent(_raw.GetValueOrDefault("agent"), Agent));
            Put("ostype", OsType);
            Put("hotplug", Hotplug);
        }
        else
        {
            var features = ParseKv(_raw.GetValueOrDefault("features"));
            SetFlag(features, "nesting", Nesting);
            SetFlag(features, "keyctl", Keyctl);
            SetFlag(features, "fuse", Fuse);
            Put("features", string.Join(',', features.Select(kv => $"{kv.Key}={kv.Value}")));
        }

        if (set.Count == 0 && delete.Count == 0) return [];
        if (delete.Count > 0) set["delete"] = string.Join(',', delete);
        if (Digest.Length > 0) set["digest"] = Digest;
        return set;
    }

    private static void SetFlag(Dictionary<string, string> kv, string key, bool on)
    {
        if (on) kv[key] = "1";
        else kv.Remove(key);
    }

    private static bool AgentEnabled(string? agent)
    {
        if (string.IsNullOrEmpty(agent)) return false;
        var kv = ParseKv(agent, firstKey: "enabled");
        return kv.GetValueOrDefault("enabled") == "1";
    }

    /// <summary>Flips "enabled" in the agent string, keeping its other options (fstrim, type...).</summary>
    internal static string? SetAgent(string? agent, bool on)
    {
        if (string.IsNullOrEmpty(agent)) return on ? "1" : null;
        var kv = ParseKv(agent, firstKey: "enabled");
        if ((kv.GetValueOrDefault("enabled") == "1") == on) return agent;
        kv["enabled"] = on ? "1" : "0";
        if (kv.Count == 1) return on ? "1" : "0";
        return string.Join(',', kv.Select(p => $"{p.Key}={p.Value}"));
    }

    /// <summary>"order=1,up=30" → dictionary; a bare first value ("1,fstrim=1") goes under firstKey.</summary>
    internal static Dictionary<string, string> ParseKv(string? s, string? firstKey = null)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(s)) return d;
        foreach (var part in s.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var i = part.IndexOf('=');
            if (i > 0) d[part[..i].Trim()] = part[(i + 1)..].Trim();
            else if (firstKey is not null && d.Count == 0) d[firstKey] = part.Trim();
        }
        return d;
    }

    private static string Kv(params (string Key, int? Value)[] parts) =>
        string.Join(',', parts.Where(p => p.Value is not null).Select(p => $"{p.Key}={p.Value!.Value.ToString(CultureInfo.InvariantCulture)}"));

    private static int? Int(string? s) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
}
