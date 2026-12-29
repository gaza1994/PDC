using System.Text.Json;
using Pdc.Core.Api;
using Pdc.Core.Models;

namespace Pdc.Core.Docker;

public enum DiskKind { Nvme, Ssd, Unknown, HardDisk }

/// <summary>A place the Docker VM's disk could go.</summary>
public sealed record StorageChoice(StorageInfo Info, DiskKind Kind, bool Snapshots)
{
    public string Describe => (Kind switch
    {
        DiskKind.Nvme => "NVMe SSD",
        DiskKind.Ssd => "SATA SSD",
        DiskKind.HardDisk => "Hard disk, slower",
        _ => Info.Type is "nfs" or "cifs" or "iscsi" or "pbs" ? "Network storage" : "Disk type not known",
    }) + (Snapshots ? "" : ", no snapshots");
}

/// <summary>Works out what kind of disk is behind each storage, going by what PVE reports and never by names.</summary>
public static class DockerStorage
{
    public static IReadOnlyList<StorageChoice> Rank(IEnumerable<StorageChoice> all) =>
        all.OrderBy(c => c.Kind).ThenByDescending(c => c.Snapshots).ThenByDescending(c => c.Info.Avail).ToList();

    /// <summary>Plain LVM can't take snapshots, and nor can raw iSCSI.</summary>
    public static bool CanSnapshot(string type) => type is not ("lvm" or "iscsi" or "iscsidirect");

    public static async Task<IReadOnlyList<StorageChoice>> LoadAsync(PveClient client, string node, CancellationToken ct = default)
    {
        var storages = await client.GetStoragesAsync(node, "images", ct);
        List<Dictionary<string, string>> disks = [];
        Dictionary<string, List<string>> groups = [];
        // Reading the disks needs Sys.Audit. Without it everything is just "not known".
        try { disks = [.. await client.GetRowsAsync($"nodes/{node}/disks/list", ct: ct)]; } catch (PveApiException) { }
        try { groups = VolumeGroups(await client.GetAsync($"nodes/{node}/disks/lvm", ct: ct)); } catch (PveApiException) { }

        var list = new List<StorageChoice>();
        foreach (var s in storages)
        {
            var kind = DiskKind.Unknown;
            if (disks.Count > 0)
                try
                {
                    var cfg = await client.GetObjectAsync($"storage/{PveClient.Seg(s.Storage)}", ct: ct);
                    var devices = s.Type switch
                    {
                        "lvm" or "lvmthin" => groups.GetValueOrDefault(cfg.GetValueOrDefault("vgname", "")) ?? [],
                        "zfspool" => Names(await client.GetAsync($"nodes/{node}/disks/zfs/{PveClient.Seg(cfg.GetValueOrDefault("pool", "").Split('/')[0])}", ct: ct)),
                        // PVE's own folder is on the system disk, which its installer calls "pve".
                        "dir" when cfg.GetValueOrDefault("path", "") == "/var/lib/vz" => groups.GetValueOrDefault("pve") ?? [],
                        _ => [],
                    };
                    kind = KindOf(devices, disks);
                }
                catch (PveApiException) { /* not known */ }
            list.Add(new StorageChoice(s, kind, CanSnapshot(s.Type)));
        }
        return Rank(list);
    }

    /// <summary>The slowest kind among the disks a storage uses, or unknown if none can be matched.</summary>
    public static DiskKind KindOf(IEnumerable<string> devices, IReadOnlyList<Dictionary<string, string>> disks)
    {
        var kinds = new List<DiskKind>();
        foreach (var dev in devices)
        {
            var disk = disks.FirstOrDefault(d => On(dev, d.GetValueOrDefault("devpath")) || On(dev, d.GetValueOrDefault("by_id_link")));
            if (disk is null) continue;
            kinds.Add(disk.GetValueOrDefault("type") switch
            {
                "nvme" => DiskKind.Nvme,
                "ssd" => disk.GetValueOrDefault("devpath", "").StartsWith("/dev/nvme", StringComparison.Ordinal) ? DiskKind.Nvme : DiskKind.Ssd,
                "hdd" => DiskKind.HardDisk,
                _ => DiskKind.Unknown,
            });
        }
        return kinds.Count == 0 ? DiskKind.Unknown : kinds.Max();

        // "/dev/sda3" is on "/dev/sda", but "/dev/sdab" isn't; ZFS names devices without their folder.
        static bool On(string dev, string? disk)
        {
            if (string.IsNullOrEmpty(disk)) return false;
            if (!dev.StartsWith('/')) disk = disk[(disk.LastIndexOf('/') + 1)..];
            if (!dev.StartsWith(disk, StringComparison.Ordinal)) return false;
            var rest = dev[disk.Length..];
            if (rest.StartsWith("-part", StringComparison.Ordinal)) rest = rest[5..];
            else if (rest.Length > 1 && rest[0] == 'p' && char.IsDigit(disk[^1])) rest = rest[1..];
            else if (rest.Length > 0 && char.IsDigit(disk[^1])) return false; // nvme0n1 against nvme0n12
            return rest.All(char.IsDigit);
        }
    }

    internal static Dictionary<string, List<string>> VolumeGroups(JsonElement tree)
    {
        var d = new Dictionary<string, List<string>>();
        foreach (var vg in Children(tree))
            if (vg.TryGetProperty("name", out var n) && n.GetString() is { } name)
                d[name] = Children(vg).SelectMany(Names).ToList();
        return d;
    }

    private static IEnumerable<JsonElement> Children(JsonElement e) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty("children", out var c) && c.ValueKind == JsonValueKind.Array ? c.EnumerateArray() : [];

    private static List<string> Names(JsonElement e)
    {
        var list = new List<string>();
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("name", out var n) && n.GetString() is { Length: > 0 } name) list.Add(name);
        foreach (var c in Children(e)) list.AddRange(Names(c));
        return list;
    }
}

/// <summary>Which backup job a new VM should join.</summary>
public sealed record BackupChoice(string Value, string Label, string Explain)
{
    public static IReadOnlyList<BackupChoice> For(IReadOnlyList<BackupJob> jobs, IReadOnlyList<string> backupStorages, int vmid, string node)
    {
        var list = new List<BackupChoice>();
        // A job for another node can't back this VM up, and a pool job covers only its pool.
        foreach (var j in jobs.Where(j => j.Enabled && (string.IsNullOrEmpty(j.Node) || j.Node == node) && !j.Raw.ContainsKey("pool"))
                     .OrderByDescending(j => j.All ? int.MaxValue : j.VmIds.Count))
        {
            var when = $"{j.Schedule} to {j.Storage}";
            if (!j.All) list.Add(new($"job:{j.Id}", $"Existing job, {when}", $"Adds this VM to your job that runs {when}."));
            else if (!j.Exclude.Contains(vmid)) list.Add(new($"job:{j.Id}", $"Existing job, {when}", $"Your job that runs {when} covers every guest, so this one is included."));
        }
        foreach (var s in backupStorages)
            list.Add(new($"new:{s}", $"New nightly job to {s}", $"Makes a job for this VM: every night at 02:00 to {s}, keeping 7 days and 4 weeks."));
        return list;
    }

    /// <summary>Does what was chosen. Returns a line saying which job covers the VM.</summary>
    public static async Task<string> ApplyAsync(PveClient client, string choice, int vmid, CancellationToken ct = default)
    {
        if (choice.StartsWith("new:", StringComparison.Ordinal))
        {
            var mine = (await client.GetBackupJobsAsync(ct)).FirstOrDefault(j => j.Comment == NewComment && j.VmIds.Contains(vmid));
            if (mine is null)
                await client.CreateBackupJobAsync(new BackupJob
                {
                    Schedule = "02:00", Storage = choice[4..], VmIds = [vmid], PruneBackups = "keep-daily=7,keep-weekly=4",
                    NotesTemplate = "{{guestname}}", Comment = NewComment,
                }, ct);
            var made = (await client.GetBackupJobsAsync(ct)).FirstOrDefault(j => j.Comment == NewComment && j.VmIds.Contains(vmid));
            return "Every night at 02:00 to " + choice[4..] + Next(made);
        }
        if (choice.StartsWith("job:", StringComparison.Ordinal))
        {
            var job = (await client.GetBackupJobsAsync(ct)).FirstOrDefault(j => j.Id == choice[4..])
                ?? throw new InvalidOperationException("That backup job no longer exists. Add the VM to a job on the Backups page.");
            if (job.All && job.Exclude.Contains(vmid))
                throw new InvalidOperationException($"Your backup job covers every guest except a few, and {vmid} is one of them. Change that on the Backups page.");
            if (!job.All && !job.VmIds.Contains(vmid))
            {
                job.VmIds.Add(vmid);
                await client.UpdateBackupJobAsync(job, ct);
            }
            return $"{job.Schedule} to {job.Storage}{Next(job)}";
        }
        return "Not backed up";
    }

    private const string NewComment = "Docker machine (made by PDC)";
    private static string Next(BackupJob? j) => j?.NextRun is { } n ? $", next {n:ddd d MMM HH:mm}" : "";
}
