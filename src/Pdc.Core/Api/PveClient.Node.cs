using System.Text.Json;
using Pdc.Core.Models;

namespace Pdc.Core.Api;

public sealed partial class PveClient
{
    /// <summary>Reboots or shuts down the node. command: reboot | shutdown.</summary>
    public async Task NodePowerAsync(string node, string command, CancellationToken ct = default)
        => await PostAsync($"nodes/{node}/status", new Dictionary<string, string?> { ["command"] = command }, ct);

    /// <summary>Starts (honouring start-at-boot order), stops or suspends every guest on the node. action: startall | stopall | suspendall.</summary>
    public async Task<string> BulkGuestsAsync(string node, string action, IEnumerable<int>? vms = null, CancellationToken ct = default)
    {
        var form = new Dictionary<string, string?>();
        if (vms is not null) form["vms"] = string.Join(',', vms);
        if (action == "startall") form["force"] = "1"; // also guests without start-at-boot
        return Upid(await PostAsync($"nodes/{node}/{action}", form, ct));
    }

    public async Task<NodeSummary> GetNodeSummaryAsync(string node, CancellationToken ct = default)
    {
        var e = await GetAsync($"nodes/{node}/status", ct: ct);
        JsonElement O(string name) => e.TryGetProperty(name, out var v) ? v : default;
        var cpu = O("cpuinfo");
        var load = O("loadavg");
        var loadText = load.ValueKind == JsonValueKind.Array ? string.Join("  ", load.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() : x.ToString())) : "";
        var boot = O("boot-info");
        var bootMode = Str(boot, "mode") switch { "efi" => Str(boot, "secureboot") == "1" || Int(boot, "secureboot") == 1 ? "UEFI, Secure Boot" : "UEFI", "legacy-bios" => "Legacy BIOS", var m => m ?? "" };
        return new NodeSummary(Str(e, "pveversion") ?? "", Str(O("current-kernel"), "release") ?? Str(e, "kversion") ?? "",
            Str(cpu, "model") ?? "", Int(cpu, "cpus"), Int(cpu, "sockets"), loadText, Long(e, "uptime"),
            Long(O("memory"), "used"), Long(O("memory"), "total"), Long(O("swap"), "used"), Long(O("swap"), "total"),
            Long(O("rootfs"), "used"), Long(O("rootfs"), "total"), bootMode,
            e.TryGetProperty("cpu", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetDouble() : 0,
            e.TryGetProperty("wait", out var w) && w.ValueKind == JsonValueKind.Number ? w.GetDouble() : 0);
    }

    // ---------------------------------------------------------------- updates

    /// <summary>Refreshes the package lists (apt update). Returns a UPID.</summary>
    public async Task<string> RefreshPackagesAsync(string node, CancellationToken ct = default)
        => Upid(await PostAsync($"nodes/{node}/apt/update", ct: ct));

    public async Task<IReadOnlyList<PackageUpdate>> GetUpdatesAsync(string node, CancellationToken ct = default)
    {
        var data = await GetAsync($"nodes/{node}/apt/update", ct: ct);
        return data.EnumerateArray().Select(e => new PackageUpdate(Str(e, "Package") ?? "", Str(e, "Title") ?? "", Str(e, "OldVersion") ?? "",
            Str(e, "Version") ?? "", Str(e, "Priority") ?? "", Str(e, "Section") ?? "")).OrderBy(p => p.Package).ToList();
    }

    public async Task<string> GetChangelogAsync(string node, string package, CancellationToken ct = default)
        => await GetTextAsync($"nodes/{node}/apt/changelog", new Dictionary<string, string?> { ["name"] = package }, ct);

    public async Task<AptRepositories> GetRepositoriesAsync(string node, CancellationToken ct = default)
    {
        var e = await GetAsync($"nodes/{node}/apt/repositories", ct: ct);
        static string Join(JsonElement x, string name) => x.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? string.Join(' ', v.EnumerateArray().Select(i => i.GetString())) : Str(x, name) ?? "";
        var files = e.TryGetProperty("files", out var f) ? f.EnumerateArray().Select(file => new AptRepoFile(Str(file, "path") ?? "",
            file.TryGetProperty("repositories", out var reps) ? reps.EnumerateArray().Select((r, i) => new AptRepository(i,
                Join(r, "Types"), Join(r, "URIs"), Join(r, "Suites"), Join(r, "Components"),
                Int(r, "Enabled") == 1 || (r.TryGetProperty("Enabled", out var en) && en.ValueKind == JsonValueKind.True), Str(r, "Comment"))).ToList() : [])).ToList() : [];
        var std = e.TryGetProperty("standard-repos", out var s) ? s.EnumerateArray().Select(r => new StandardRepo(Str(r, "handle") ?? "", Str(r, "name") ?? "",
            r.TryGetProperty("status", out var st) ? st.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, JsonValueKind.Number => st.GetInt32() == 1, _ => null } : null,
            Str(r, "description"))).ToList() : [];
        var errors = e.TryGetProperty("errors", out var er) && er.ValueKind == JsonValueKind.Array
            ? er.EnumerateArray().Select(x => $"{Str(x, "path")}: {Str(x, "error")}").ToList() : [];
        return new AptRepositories(Str(e, "digest") ?? "", files, std, errors);
    }

    public async Task SetRepositoryEnabledAsync(string node, string path, int index, bool enabled, string digest, CancellationToken ct = default)
        => await PostAsync($"nodes/{node}/apt/repositories", new Dictionary<string, string?>
        {
            ["path"] = path, ["index"] = index.ToString(), ["enabled"] = enabled ? "1" : "0", ["digest"] = digest,
        }, ct);

    public async Task AddStandardRepositoryAsync(string node, string handle, string digest, CancellationToken ct = default)
        => await PutAsync($"nodes/{node}/apt/repositories", new Dictionary<string, string?> { ["handle"] = handle, ["digest"] = digest }, ct);

    // ---------------------------------------------------------------- logs and services

    public async Task<IReadOnlyList<string>> GetSyslogAsync(string node, int limit = 1000, string? service = null, CancellationToken ct = default)
    {
        var q = new Dictionary<string, string?> { ["limit"] = limit.ToString(), ["start"] = "0" };
        if (!string.IsNullOrEmpty(service)) q["service"] = service;
        // Without "start" PVE returns the oldest lines; ask for the newest by counting from the end.
        var head = await GetRootAsync($"nodes/{node}/syslog", new Dictionary<string, string?> { ["limit"] = "1", ["start"] = "0" }, ct);
        var total = head.TryGetProperty("total", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetInt32() : 0;
        if (total > limit) q["start"] = (total - limit).ToString();
        var data = await GetAsync($"nodes/{node}/syslog", q, ct);
        return data.EnumerateArray().Select(e => Str(e, "t") ?? "").ToList();
    }

    public async Task<IReadOnlyList<string>> GetJournalAsync(string node, int lastEntries = 1000, CancellationToken ct = default)
    {
        var data = await GetAsync($"nodes/{node}/journal", new Dictionary<string, string?> { ["lastentries"] = lastEntries.ToString() }, ct);
        return data.ValueKind == JsonValueKind.Array ? data.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : Str(e, "t") ?? "").ToList() : [];
    }

    public async Task<IReadOnlyList<NodeService>> GetServicesAsync(string node, CancellationToken ct = default)
    {
        var data = await GetAsync($"nodes/{node}/services", ct: ct);
        return data.EnumerateArray().Select(e => new NodeService(Str(e, "service") ?? "", Str(e, "name") ?? "", Str(e, "desc") ?? "",
            Str(e, "state") ?? "", Str(e, "active-state") ?? "", Str(e, "unit-state") ?? "")).OrderBy(s => s.Service).ToList();
    }

    /// <summary>action: start | stop | restart | reload. Returns a UPID.</summary>
    public async Task<string> ServiceActionAsync(string node, string service, string action, CancellationToken ct = default)
        => Upid(await PostAsync($"nodes/{node}/services/{service}/{action}", ct: ct));

    // ---------------------------------------------------------------- certificates

    public async Task<IReadOnlyList<NodeCertificate>> GetCertificatesAsync(string node, CancellationToken ct = default)
    {
        var data = await GetAsync($"nodes/{node}/certificates/info", ct: ct);
        return data.EnumerateArray().Select(e => new NodeCertificate(Str(e, "filename") ?? "", Str(e, "subject") ?? "", Str(e, "issuer") ?? "",
            Long(e, "notbefore"), Long(e, "notafter"), Str(e, "fingerprint") ?? "",
            e.TryGetProperty("san", out var san) && san.ValueKind == JsonValueKind.Array ? san.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : [])).ToList();
    }

    /// <summary>Installs a custom certificate (PEM chain + key) and restarts the web service.</summary>
    public async Task UploadCertificateAsync(string node, string pemChain, string? pemKey, CancellationToken ct = default)
    {
        var form = new Dictionary<string, string?> { ["certificates"] = pemChain, ["force"] = "1", ["restart"] = "1" };
        if (!string.IsNullOrWhiteSpace(pemKey)) form["key"] = pemKey;
        await PostAsync($"nodes/{node}/certificates/custom", form, ct);
    }

    public async Task DeleteCustomCertificateAsync(string node, CancellationToken ct = default)
        => await DeleteAsync($"nodes/{node}/certificates/custom", new Dictionary<string, string?> { ["restart"] = "1" }, ct);
}
