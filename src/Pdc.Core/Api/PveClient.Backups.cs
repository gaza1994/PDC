using System.Text.Json;
using Pdc.Core.Models;

namespace Pdc.Core.Api;

public sealed partial class PveClient
{
    /// <summary>Backups on a storage, newest first; optionally for one guest.</summary>
    public async Task<IReadOnlyList<BackupItem>> GetBackupsAsync(string node, string storage, int? vmid = null, CancellationToken ct = default)
    {
        var q = new Dictionary<string, string?> { ["content"] = "backup" };
        if (vmid is { } id) q["vmid"] = id.ToString();
        var data = await GetAsync($"nodes/{node}/storage/{storage}/content", q, ct);
        return data.EnumerateArray().Select(e =>
        {
            var volid = Str(e, "volid") ?? "";
            var vm = Int(e, "vmid");
            return new BackupItem(volid, storage, vm > 0 ? vm : BackupItem.VmIdFromName(volid),
                Str(e, "subtype") ?? BackupItem.SubtypeFromName(volid), Long(e, "ctime"), Long(e, "size"), Str(e, "format") ?? "",
                Str(e, "notes"), Int(e, "protected") == 1,
                e.TryGetProperty("verification", out var v) ? Str(v, "state") : null);
        }).OrderByDescending(b => b.CreatedUnix).ToList();
    }

    /// <summary>Starts a backup of some guests on one node. mode: snapshot | suspend | stop; compress: zstd | gzip | lzo | 0.</summary>
    public async Task<string> BackupNowAsync(string node, IEnumerable<int> vmids, string storage, string mode = "snapshot", string compress = "zstd",
        string? notesTemplate = null, bool protect = false, CancellationToken ct = default)
    {
        var form = new Dictionary<string, string?>
        {
            ["vmid"] = string.Join(',', vmids), ["storage"] = storage, ["mode"] = mode, ["compress"] = compress,
        };
        if (!string.IsNullOrWhiteSpace(notesTemplate)) form["notes-template"] = notesTemplate;
        if (protect) form["protected"] = "1";
        return Upid(await PostAsync($"nodes/{node}/vzdump", form, ct));
    }

    /// <summary>Runs a backup job's settings now on one node.</summary>
    public async Task<string> RunBackupJobAsync(BackupJob job, string node, IEnumerable<int>? onlyThese = null, CancellationToken ct = default)
    {
        var form = job.VzdumpParams();
        if (onlyThese is not null)
        {
            form.Remove("all");
            form.Remove("exclude");
            form.Remove("pool");
            form["vmid"] = string.Join(',', onlyThese);
        }
        return Upid(await PostAsync($"nodes/{node}/vzdump", form, ct));
    }

    /// <summary>
    /// Restores a backup as guest vmid. overwrite replaces an existing (stopped) guest with that ID;
    /// unique gives the network cards new MAC addresses.
    /// </summary>
    public async Task<string> RestoreAsync(string node, BackupItem backup, int vmid, string? storage, bool unique, bool overwrite, bool start,
        bool? unprivileged = null, CancellationToken ct = default)
    {
        var form = new Dictionary<string, string?> { ["vmid"] = vmid.ToString() };
        if (!string.IsNullOrEmpty(storage)) form["storage"] = storage;
        if (unique) form["unique"] = "1";
        if (overwrite) form["force"] = "1";
        if (start) form["start"] = "1";
        if (backup.IsVm)
        {
            form["archive"] = backup.VolId;
            return Upid(await PostAsync($"nodes/{node}/qemu", form, ct));
        }
        form["ostemplate"] = backup.VolId;
        form["restore"] = "1";
        if (unprivileged is { } u) form["unprivileged"] = u ? "1" : "0";
        return Upid(await PostAsync($"nodes/{node}/lxc", form, ct));
    }

    /// <summary>The guest config stored inside a backup.</summary>
    public async Task<string> ExtractBackupConfigAsync(string node, string volId, CancellationToken ct = default)
    {
        var data = await GetAsync($"nodes/{node}/vzdump/extractconfig", new Dictionary<string, string?> { ["volume"] = volId }, ct);
        return data.ValueKind == JsonValueKind.String ? data.GetString() ?? "" : data.ToString();
    }

    /// <summary>Sets a backup's notes and protection (protected backups survive pruning and can't be deleted).</summary>
    public async Task SetBackupAttributesAsync(string node, string storage, string volId, string? notes, bool? protect, CancellationToken ct = default)
    {
        var form = new Dictionary<string, string?>();
        if (notes is not null) form["notes"] = notes;
        if (protect is { } p) form["protected"] = p ? "1" : "0";
        await PutAsync($"nodes/{node}/storage/{storage}/content/{Uri.EscapeDataString(volId)}", form, ct);
    }

    // ---------------------------------------------------------------- jobs

    public async Task<IReadOnlyList<BackupJob>> GetBackupJobsAsync(CancellationToken ct = default)
    {
        var data = await GetAsync("cluster/backup", ct: ct);
        return data.EnumerateArray().Select(e => BackupJob.From(e.EnumerateObject()
                .ToDictionary(p => p.Name, p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : p.Value.ToString())))
            .OrderBy(j => j.Schedule).ToList();
    }

    public async Task CreateBackupJobAsync(BackupJob job, CancellationToken ct = default)
        => await PostAsync("cluster/backup", job.ToForm(isNew: true), ct);

    public async Task UpdateBackupJobAsync(BackupJob job, CancellationToken ct = default)
    {
        var changes = job.ToForm(isNew: false);
        if (changes.Count > 0) await PutAsync($"cluster/backup/{Uri.EscapeDataString(job.Id)}", changes, ct);
    }

    public async Task DeleteBackupJobAsync(string id, CancellationToken ct = default)
        => await DeleteAsync($"cluster/backup/{Uri.EscapeDataString(id)}", ct: ct);

    /// <summary>Guests that no enabled backup job covers.</summary>
    public async Task<IReadOnlyList<NotBackedUp>> GetNotBackedUpAsync(CancellationToken ct = default)
    {
        var data = await GetAsync("cluster/backup-info/not-backed-up", ct: ct);
        return data.EnumerateArray().Select(e => new NotBackedUp(Int(e, "vmid"), Str(e, "name") ?? "", Str(e, "type") ?? "")).OrderBy(n => n.VmId).ToList();
    }

    // ---------------------------------------------------------------- pruning

    /// <summary>What pruning with these retention settings would keep or remove (a dry run).</summary>
    public async Task<IReadOnlyList<PruneMark>> PreviewPruneAsync(string node, string storage, string pruneBackups, int? vmid = null, string? type = null, CancellationToken ct = default)
    {
        var q = PruneQuery(pruneBackups, vmid, type);
        var data = await GetAsync($"nodes/{node}/storage/{storage}/prunebackups", q, ct);
        return data.EnumerateArray().Select(e => new PruneMark(Str(e, "volid") ?? "", Int(e, "vmid"), Long(e, "ctime"), Str(e, "mark") ?? ""))
            .OrderByDescending(m => m.CreatedUnix).ToList();
    }

    /// <summary>Deletes the backups the retention settings don't keep. Returns a UPID.</summary>
    public async Task<string> PruneAsync(string node, string storage, string pruneBackups, int? vmid = null, string? type = null, CancellationToken ct = default)
        => Upid(await DeleteAsync($"nodes/{node}/storage/{storage}/prunebackups", PruneQuery(pruneBackups, vmid, type), ct));

    private static Dictionary<string, string?> PruneQuery(string pruneBackups, int? vmid, string? type)
    {
        var q = new Dictionary<string, string?> { ["prune-backups"] = pruneBackups };
        if (vmid is { } v) q["vmid"] = v.ToString();
        if (!string.IsNullOrEmpty(type)) q["type"] = type;
        return q;
    }
}
