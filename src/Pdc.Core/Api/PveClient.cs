using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Pdc.Core.Models;

namespace Pdc.Core.Api;

/// <summary>
/// Thin client for the PVE REST API (https://host:8006/api2/json).
/// Supports ticket auth (password + optional TOTP, auto-renewed) and API tokens.
/// </summary>
public sealed partial class PveClient : IDisposable
{
    private static readonly TimeSpan TicketRenewAfter = TimeSpan.FromMinutes(90);

    private readonly HttpClient _http;
    private readonly CertificatePinning? _pinning;
    private readonly ServerProfile _profile;

    private string? _ticket;
    private string? _csrf;
    private DateTimeOffset _ticketIssued;
    private string? _pendingTfaTicket;
    private string? _apiTokenSecret;

    public ServerProfile Profile => _profile;
    public string? Username { get; private set; }
    public bool IsAuthenticated => _ticket is not null || _apiTokenSecret is not null;
    public bool IsRoot => string.Equals(Username ?? _profile.FullUser, "root@pam", StringComparison.OrdinalIgnoreCase);

    /// <summary>Production constructor: TOFU certificate pinning against the profile.</summary>
    public PveClient(ServerProfile profile)
    {
        _profile = profile;
        _pinning = new CertificatePinning(profile.PinnedCertFingerprint);
        _http = CreateHttp(_pinning.CreateHandler(), profile);
    }

    /// <summary>Test constructor: custom handler, no pinning.</summary>
    public PveClient(ServerProfile profile, HttpMessageHandler handler)
    {
        _profile = profile;
        _http = CreateHttp(handler, profile);
    }

    private static HttpClient CreateHttp(HttpMessageHandler handler, ServerProfile profile) => new(handler)
    {
        BaseAddress = new Uri($"{profile.BaseUrl}/api2/json/"),
        Timeout = Timeout.InfiniteTimeSpan, // per request instead: API calls 30 s, uploads as long as they take
    };

    private static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(30);

    // ---------------------------------------------------------------- auth

    public async Task LoginAsync(string password, CancellationToken ct = default)
    {
        var form = new Dictionary<string, string> { ["username"] = _profile.FullUser, ["password"] = password };
        var result = await PostTicketAsync(form, ct);
        if (result.NeedTfa == 1)
        {
            _pendingTfaTicket = result.Ticket;
            throw new TotpRequiredException();
        }
        ApplyTicket(result);
    }

    public async Task CompleteTotpAsync(string code, CancellationToken ct = default)
    {
        if (_pendingTfaTicket is null) throw new InvalidOperationException("No two-factor login is pending.");
        var form = new Dictionary<string, string>
        {
            ["username"] = _profile.FullUser,
            ["tfa-challenge"] = _pendingTfaTicket,
            ["password"] = $"totp:{code.Trim()}",
        };
        var result = await PostTicketAsync(form, ct);
        _pendingTfaTicket = null;
        ApplyTicket(result);
    }

    /// <summary>Use an API token (profile.User must be "user@realm!tokenid").</summary>
    public void UseApiToken(string secret)
    {
        _apiTokenSecret = secret;
        Username = _profile.User.Split('!')[0];
    }

    /// <summary>
    /// True when signed in with a root@pam ticket. Only then does the node's API shell start as root
    /// straight away (anyone else, API tokens included, gets a login prompt).
    /// </summary>
    public bool HasRootShell => _ticket is not null && IsRoot;

    /// <summary>Builds what pdc-term needs to open an API terminal at <paramref name="apiPath"/>.</summary>
    public async Task<Terminal.TermSession> CreateTermSessionAsync(string apiPath, string title, string? initialInput = null, CancellationToken ct = default, int initialInputDelayMs = 0)
    {
        await RenewTicketIfNeededAsync(ct);
        if (!IsAuthenticated) throw new InvalidOperationException("Not logged in.");
        return new Terminal.TermSession
        {
            BaseUrl = _profile.BaseUrl,
            ApiPath = apiPath,
            Title = title,
            Ticket = _apiTokenSecret is null ? _ticket : null,
            Csrf = _apiTokenSecret is null ? _csrf : null,
            TokenAuth = _apiTokenSecret is null ? null : $"{_profile.User}={_apiTokenSecret}",
            PinnedFingerprint = _profile.PinnedCertFingerprint,
            InitialInput = initialInput,
            InitialInputDelayMs = initialInputDelayMs,
        };
    }

    private async Task RenewTicketIfNeededAsync(CancellationToken ct)
    {
        if (_ticket is null || DateTimeOffset.UtcNow - _ticketIssued < TicketRenewAfter) return;
        // A valid ticket can be exchanged for a fresh one by passing it as the password.
        var result = await PostTicketAsync(
            new Dictionary<string, string> { ["username"] = Username ?? _profile.FullUser, ["password"] = _ticket }, ct);
        ApplyTicket(result);
    }

    private void ApplyTicket(LoginResult r)
    {
        _ticket = r.Ticket;
        _csrf = r.CsrfToken;
        _ticketIssued = DateTimeOffset.UtcNow;
        Username = r.Username;
    }

    private async Task<LoginResult> PostTicketAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "access/ticket") { Content = new FormUrlEncodedContent(form) };
        var data = await SendAsync(req, authenticate: false, ct);
        return data.Deserialize<LoginResult>() ?? throw new PveApiException(HttpStatusCode.Unauthorized, "Empty login response.");
    }

    // ---------------------------------------------------------------- core HTTP

    public async Task<JsonElement> GetAsync(string path, IDictionary<string, string?>? query = null, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, path + QueryString(query));
        return await SendAsync(req, authenticate: true, ct);
    }

    /// <summary>The whole response, for the few calls that put extra fields beside "data" (e.g. network "changes").</summary>
    public async Task<JsonElement> GetRootAsync(string path, IDictionary<string, string?>? query = null, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, path + QueryString(query));
        return await SendAsync(req, authenticate: true, ct, whole: true);
    }

    public async Task<JsonElement> PostAsync(string path, IDictionary<string, string?>? form = null, CancellationToken ct = default)
        => await SendWithFormAsync(HttpMethod.Post, path, form, ct);

    public async Task<JsonElement> PutAsync(string path, IDictionary<string, string?>? form = null, CancellationToken ct = default)
        => await SendWithFormAsync(HttpMethod.Put, path, form, ct);

    public async Task<JsonElement> DeleteAsync(string path, IDictionary<string, string?>? query = null, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Delete, path + QueryString(query));
        return await SendAsync(req, authenticate: true, ct);
    }

    private async Task<JsonElement> SendWithFormAsync(HttpMethod method, string path, IDictionary<string, string?>? form, CancellationToken ct)
    {
        // A key ending in "[]" is an array parameter: its value, one item per line, is sent as repeated keys.
        var pairs = (form ?? new Dictionary<string, string?>())
            .Where(kv => kv.Value is not null)
            .SelectMany(kv => kv.Key.EndsWith("[]", StringComparison.Ordinal)
                ? kv.Value!.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(v => new KeyValuePair<string, string>(kv.Key[..^2], v))
                : [new KeyValuePair<string, string>(kv.Key, kv.Value!)]);
        using var req = new HttpRequestMessage(method, path) { Content = new FormUrlEncodedContent(pairs) };
        return await SendAsync(req, authenticate: true, ct);
    }

    private async Task<JsonElement> SendAsync(HttpRequestMessage req, bool authenticate, CancellationToken ct, TimeSpan? timeout = null, bool whole = false)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var max = timeout ?? ApiTimeout;
        if (max != Timeout.InfiniteTimeSpan) limit.CancelAfter(max);
        try
        {
            return await SendCoreAsync(req, authenticate, limit.Token, whole);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"The node didn't answer within {max.TotalSeconds:0} seconds.");
        }
    }

    private async Task<JsonElement> SendCoreAsync(HttpRequestMessage req, bool authenticate, CancellationToken ct, bool whole = false)
    {
        if (authenticate)
        {
            await RenewTicketIfNeededAsync(ct);
            if (_apiTokenSecret is not null)
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("PVEAPIToken", $"{_profile.User}={_apiTokenSecret}");
            }
            else if (_ticket is not null)
            {
                req.Headers.Add("Cookie", $"PVEAuthCookie={Uri.EscapeDataString(_ticket)}");
                if (req.Method != HttpMethod.Get && _csrf is not null)
                    req.Headers.Add("CSRFPreventionToken", _csrf);
            }
            else
            {
                throw new InvalidOperationException("Not logged in.");
            }
        }

        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, ct);
        }
        catch (HttpRequestException ex) when (_pinning?.LastRejectedFingerprint is { } fp)
        {
            throw new UntrustedCertificateException(fp, _pinning.LastRejectedSubject, ex);
        }

        using (resp)
        {
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                var msg = resp.ReasonPhrase ?? resp.StatusCode.ToString();
                // PVE puts parameter validation errors in "errors".
                try
                {
                    using var errDoc = JsonDocument.Parse(body);
                    if (errDoc.RootElement.TryGetProperty("errors", out var errs) && errs.ValueKind == JsonValueKind.Object)
                        msg += ": " + string.Join("; ", errs.EnumerateObject().Select(p => $"{p.Name}: {p.Value}"));
                    else if (errDoc.RootElement.TryGetProperty("message", out var m))
                        msg += ": " + m.GetString();
                }
                catch (JsonException) { }
                throw new PveApiException(resp.StatusCode, msg.Trim(), body);
            }
            if (string.IsNullOrWhiteSpace(body)) return default;
            using var doc = JsonDocument.Parse(body);
            if (whole) return doc.RootElement.Clone();
            return doc.RootElement.TryGetProperty("data", out var data) ? data.Clone() : default;
        }
    }

    internal static string QueryString(IDictionary<string, string?>? query)
    {
        if (query is null || query.Count == 0) return "";
        var parts = query.Where(kv => kv.Value is not null)
            .Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value!)}");
        var qs = string.Join("&", parts);
        return qs.Length == 0 ? "" : "?" + qs;
    }

    // ---------------------------------------------------------------- inventory

    public async Task<IReadOnlyList<Guest>> GetGuestsAsync(CancellationToken ct = default)
    {
        var data = await GetAsync("cluster/resources", new Dictionary<string, string?> { ["type"] = "vm" }, ct);
        var list = new List<Guest>();
        foreach (var e in data.EnumerateArray())
        {
            list.Add(new Guest
            {
                Type = GuestTypeExtensions.ParseGuestType(Str(e, "type") ?? "qemu"),
                VmId = Int(e, "vmid"),
                Node = Str(e, "node") ?? "",
                Name = Str(e, "name") ?? "",
                Status = Str(e, "status") ?? "unknown",
                IsTemplate = Int(e, "template") == 1,
                Cpu = Dbl(e, "cpu"),
                MaxCpu = Int(e, "maxcpu"),
                Mem = Long(e, "mem"),
                MaxMem = Long(e, "maxmem"),
                Disk = Long(e, "disk"),
                MaxDisk = Long(e, "maxdisk"),
                Uptime = Long(e, "uptime"),
                Tags = Str(e, "tags") ?? "",
                Lock = Str(e, "lock") ?? "",
            });
        }
        return list.OrderBy(g => g.VmId).ToList();
    }

    public async Task<IReadOnlyList<NodeInfo>> GetNodesAsync(CancellationToken ct = default)
    {
        var nodesTask = GetAsync("nodes", ct: ct);
        Dictionary<string, string> ips = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            var status = await GetAsync("cluster/status", ct: ct);
            foreach (var e in status.EnumerateArray())
                if (Str(e, "type") == "node" && Str(e, "name") is { } n && Str(e, "ip") is { } ip)
                    ips[n] = ip;
        }
        catch (PveApiException) { /* needs Sys.Audit; fall back to profile host */ }

        var data = await nodesTask;
        return data.EnumerateArray().Select(e =>
        {
            var name = Str(e, "node") ?? "";
            return new NodeInfo
            {
                Name = name,
                Status = Str(e, "status") ?? "unknown",
                Cpu = Dbl(e, "cpu"),
                MaxCpu = Int(e, "maxcpu"),
                Mem = Long(e, "mem"),
                MaxMem = Long(e, "maxmem"),
                Uptime = Long(e, "uptime"),
                Ip = ips.GetValueOrDefault(name),
            };
        }).OrderBy(n => n.Name).ToList();
    }

    public async Task<int> GetNextIdAsync(CancellationToken ct = default)
    {
        var data = await GetAsync("cluster/nextid", ct: ct);
        return data.ValueKind == JsonValueKind.Number ? data.GetInt32() : int.Parse(data.GetString()!, CultureInfo.InvariantCulture);
    }

    // ---------------------------------------------------------------- lifecycle

    public static string GuestPath(Guest g) => $"nodes/{g.Node}/{g.Type.ApiName()}/{g.VmId}";

    /// <summary>action: start | stop | shutdown | reboot | suspend | resume. Returns the task UPID.</summary>
    public async Task<string> GuestActionAsync(Guest g, string action, CancellationToken ct = default)
        => Upid(await PostAsync($"{GuestPath(g)}/status/{action}", ct: ct));

    public async Task<string> DeleteGuestAsync(Guest g, bool purge = true, CancellationToken ct = default)
        => Upid(await DeleteAsync(GuestPath(g), new Dictionary<string, string?>
        {
            ["purge"] = purge ? "1" : null,
            ["destroy-unreferenced-disks"] = "1",
        }, ct));

    public async Task<PveTaskStatus> GetTaskStatusAsync(string node, string upid, CancellationToken ct = default)
    {
        var data = await GetAsync($"nodes/{node}/tasks/{Uri.EscapeDataString(upid)}/status", ct: ct);
        return new PveTaskStatus(Str(data, "status") ?? "unknown", Str(data, "exitstatus"));
    }

    public async Task<IReadOnlyList<string>> GetTaskLogAsync(string node, string upid, CancellationToken ct = default)
    {
        var data = await GetAsync($"nodes/{node}/tasks/{Uri.EscapeDataString(upid)}/log",
            new Dictionary<string, string?> { ["limit"] = "500" }, ct);
        return data.EnumerateArray().Select(e => Str(e, "t") ?? "").ToList();
    }

    /// <summary>Polls a task until it stops. Returns the final status.</summary>
    public async Task<PveTaskStatus> WaitForTaskAsync(string node, string upid, TimeSpan? pollInterval = null, CancellationToken ct = default)
    {
        while (true)
        {
            var s = await GetTaskStatusAsync(node, upid, ct);
            if (!s.IsRunning) return s;
            await Task.Delay(pollInterval ?? TimeSpan.FromSeconds(1), ct);
        }
    }

    /// <summary>Recent tasks across the cluster, newest first: what the web UI's task list shows.</summary>
    public async Task<IReadOnlyList<PveTaskInfo>> GetClusterTasksAsync(CancellationToken ct = default)
    {
        var data = await GetAsync("cluster/tasks", ct: ct);
        return data.EnumerateArray().Select(e =>
        {
            var end = Long(e, "endtime");
            return new PveTaskInfo
            {
                Upid = Str(e, "upid") ?? "",
                Node = Str(e, "node") ?? "",
                Type = Str(e, "type") ?? "",
                Id = Str(e, "id") ?? "",
                User = Str(e, "user") ?? "",
                Started = DateTimeOffset.FromUnixTimeSeconds(Long(e, "starttime")).LocalDateTime,
                Ended = end > 0 ? DateTimeOffset.FromUnixTimeSeconds(end).LocalDateTime : null,
                ExitStatus = end > 0 ? Str(e, "status") ?? "unknown" : null,
            };
        }).Where(t => t.Upid.Length > 0).OrderByDescending(t => t.Started).ToList();
    }

    /// <summary>A guest's live state (status/current), merged into what the inventory already knows.</summary>
    public async Task<Guest> GetGuestStatusAsync(Guest g, CancellationToken ct = default)
    {
        var e = await GetAsync($"{GuestPath(g)}/status/current", ct: ct);
        var disk = Long(e, "disk");
        return g with
        {
            Status = Str(e, "status") ?? g.Status,
            Name = Str(e, "name") ?? g.Name,
            Cpu = Dbl(e, "cpu"),
            MaxCpu = Int(e, "cpus") is > 0 and var c ? c : g.MaxCpu,
            Mem = Long(e, "mem"),
            MaxMem = Long(e, "maxmem") is > 0 and var m ? m : g.MaxMem,
            Disk = disk > 0 ? disk : g.Disk,
            MaxDisk = Long(e, "maxdisk") is > 0 and var d ? d : g.MaxDisk,
            Uptime = Long(e, "uptime"),
            Lock = Str(e, "lock") ?? "",
            QmpStatus = Str(e, "qmpstatus") ?? "",
        };
    }

    /// <summary>A node's live CPU, memory and uptime (nodes/{node}/status).</summary>
    public async Task<NodeInfo> GetNodeStatusAsync(NodeInfo n, CancellationToken ct = default)
    {
        var e = await GetAsync($"nodes/{n.Name}/status", ct: ct);
        var mem = e.TryGetProperty("memory", out var m) ? m : default;
        var cpus = e.TryGetProperty("cpuinfo", out var ci) ? Int(ci, "cpus") : 0;
        return n with
        {
            Status = "online",
            Cpu = Dbl(e, "cpu"),
            MaxCpu = cpus > 0 ? cpus : n.MaxCpu,
            Mem = mem.ValueKind == JsonValueKind.Object ? Long(mem, "used") : n.Mem,
            MaxMem = mem.ValueKind == JsonValueKind.Object && Long(mem, "total") > 0 ? Long(mem, "total") : n.MaxMem,
            Uptime = Long(e, "uptime"),
        };
    }

    /// <summary>The node a UPID belongs to: "UPID:node:pid:...".</summary>
    public static string NodeFromUpid(string upid)
    {
        var parts = upid.Split(':');
        return parts.Length > 1 ? parts[1] : "";
    }

    // ---------------------------------------------------------------- storage, templates, network

    /// <summary>Removes an ISO, template or other volume. Returns a UPID, or "" when the node did it at once.</summary>
    public async Task<string> DeleteVolumeAsync(string node, string storage, string volId, CancellationToken ct = default)
        => Upid(await DeleteAsync($"nodes/{node}/storage/{storage}/content/{Uri.EscapeDataString(volId)}", ct: ct));

    /// <summary>The container template catalogue (what `pveam available` lists).</summary>
    public async Task<IReadOnlyList<ApplianceInfo>> GetAppliancesAsync(string node, CancellationToken ct = default)
    {
        var data = await GetAsync($"nodes/{node}/aplinfo", ct: ct);
        return data.EnumerateArray().Select(e => new ApplianceInfo(
                Str(e, "template") ?? "", Str(e, "section") ?? "", Str(e, "os") ?? "", Str(e, "version") ?? "",
                Str(e, "headline") ?? Str(e, "description") ?? ""))
            .Where(a => a.Template.Length > 0)
            .OrderBy(a => a.Section == "system" ? 0 : 1).ThenBy(a => a.Template).ToList();
    }

    /// <summary>Downloads a catalogue template to a storage (`pveam download`). Returns the task UPID.</summary>
    public async Task<string> DownloadApplianceAsync(string node, string storage, string template, CancellationToken ct = default)
        => Upid(await PostAsync($"nodes/{node}/aplinfo", new Dictionary<string, string?> { ["storage"] = storage, ["template"] = template }, ct));

    /// <summary>File name and size the node sees at a URL, to fill in the download form.</summary>
    public async Task<(string? FileName, long Size)> QueryUrlAsync(string node, string url, CancellationToken ct = default)
    {
        var e = await GetAsync($"nodes/{node}/query-url-metadata", new Dictionary<string, string?> { ["url"] = url, ["verify-certificates"] = "1" }, ct);
        return (Str(e, "filename"), Long(e, "size"));
    }

    /// <summary>Has the node fetch a file from a URL into a storage. content: iso | vztmpl. Returns the task UPID.</summary>
    public async Task<string> DownloadUrlAsync(string node, string storage, string content, string url, string fileName,
        string? checksum = null, string? checksumAlgorithm = null, CancellationToken ct = default)
        => Upid(await PostAsync($"nodes/{node}/storage/{storage}/download-url", new Dictionary<string, string?>
        {
            ["content"] = content,
            ["url"] = url,
            ["filename"] = fileName,
            ["checksum"] = string.IsNullOrWhiteSpace(checksum) ? null : checksum.Trim(),
            ["checksum-algorithm"] = string.IsNullOrWhiteSpace(checksum) ? null : checksumAlgorithm,
            ["verify-certificates"] = "1",
        }, ct));

    /// <summary>Uploads a local file (ISO or template) to a storage. Reports progress 0..1. Returns the task UPID.</summary>
    public async Task<string> UploadAsync(string node, string storage, string content, string filePath,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        await using var file = File.OpenRead(filePath);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(content), "content");
        var part = new ProgressStreamContent(file, progress);
        part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(part, "filename", Path.GetFileName(filePath));
        using var req = new HttpRequestMessage(HttpMethod.Post, $"nodes/{node}/storage/{storage}/upload") { Content = form };
        return Upid(await SendAsync(req, authenticate: true, ct, Timeout.InfiniteTimeSpan));
    }

    private sealed class ProgressStreamContent(Stream stream, IProgress<double>? progress) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream target, System.Net.TransportContext? context)
        {
            var buffer = new byte[1 << 20];
            long sent = 0, total = stream.Length;
            int n;
            while ((n = await stream.ReadAsync(buffer)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, n));
                sent += n;
                progress?.Report(total == 0 ? 1 : (double)sent / total);
            }
        }

        protected override bool TryComputeLength(out long length) { length = stream.Length; return true; }
    }

    public async Task<IReadOnlyList<StorageInfo>> GetStoragesAsync(string node, string? content = null, CancellationToken ct = default)
    {
        var data = await GetAsync($"nodes/{node}/storage", new Dictionary<string, string?> { ["content"] = content, ["enabled"] = "1" }, ct);
        return data.EnumerateArray().Select(e => new StorageInfo(
            Str(e, "storage") ?? "", Str(e, "type") ?? "", Str(e, "content") ?? "", Long(e, "avail"), Long(e, "total")))
            .OrderBy(s => s.Storage).ToList();
    }

    public async Task<IReadOnlyList<StorageItem>> GetStorageContentAsync(string node, string storage, string content, CancellationToken ct = default)
    {
        var data = await GetAsync($"nodes/{node}/storage/{storage}/content", new Dictionary<string, string?> { ["content"] = content }, ct);
        return data.EnumerateArray().Select(e => new StorageItem(Str(e, "volid") ?? "", Str(e, "format") ?? "", Long(e, "size"), Long(e, "ctime")))
            .OrderBy(i => i.FileName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<IReadOnlyList<string>> GetBridgesAsync(string node, CancellationToken ct = default)
    {
        var data = await GetAsync($"nodes/{node}/network", new Dictionary<string, string?> { ["type"] = "any_bridge" }, ct);
        return data.EnumerateArray().Select(e => Str(e, "iface") ?? "").Where(s => s.Length > 0).OrderBy(s => s).ToList();
    }

    // ---------------------------------------------------------------- create / clone

    public async Task<string> CreateLxcAsync(string node, IDictionary<string, string?> parameters, CancellationToken ct = default)
        => Upid(await PostAsync($"nodes/{node}/lxc", parameters, ct));

    public async Task<string> CreateQemuAsync(string node, IDictionary<string, string?> parameters, CancellationToken ct = default)
        => Upid(await PostAsync($"nodes/{node}/qemu", parameters, ct));

    public async Task<string> CloneAsync(Guest source, int newId, string name, bool full, string? targetNode = null,
        string? storage = null, CancellationToken ct = default)
    {
        var form = new Dictionary<string, string?>
        {
            ["newid"] = newId.ToString(CultureInfo.InvariantCulture),
            [source.Type == GuestType.Lxc ? "hostname" : "name"] = name,
            ["full"] = full ? "1" : "0",
            ["target"] = targetNode,
            ["storage"] = full ? storage : null,
        };
        return Upid(await PostAsync($"{GuestPath(source)}/clone", form, ct));
    }

    // ---------------------------------------------------------------- config

    public async Task<Dictionary<string, string>> GetConfigAsync(Guest g, CancellationToken ct = default)
    {
        var data = await GetAsync($"{GuestPath(g)}/config", ct: ct);
        return data.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : p.Value.ToString());
    }

    public async Task SetConfigAsync(Guest g, IDictionary<string, string?> changes, CancellationToken ct = default)
        => await PutAsync($"{GuestPath(g)}/config", changes, ct);

    /// <summary>Settings waiting for the next reboot (only keys with a pending value or delete).</summary>
    public async Task<IReadOnlyList<PendingChange>> GetPendingAsync(Guest g, CancellationToken ct = default)
    {
        var data = await GetAsync($"{GuestPath(g)}/pending", ct: ct);
        return data.EnumerateArray()
            .Where(e => e.TryGetProperty("pending", out _) || Int(e, "delete") > 0)
            .Select(e => new PendingChange(Str(e, "key") ?? "", Str(e, "value"), Str(e, "pending"), Int(e, "delete") > 0))
            .Where(p => p.Key is not "digest")
            .ToList();
    }

    /// <summary>Turns a stopped guest into a template. Returns a UPID (VMs) or "" (containers, done at once).</summary>
    public async Task<string> ConvertToTemplateAsync(Guest g, CancellationToken ct = default)
        => Upid(await PostAsync($"{GuestPath(g)}/template", ct: ct));

    /// <summary>History for graphs. timeframe: hour | day | week | month | year.</summary>
    public async Task<IReadOnlyList<RrdPoint>> GetGuestRrdAsync(Guest g, string timeframe, CancellationToken ct = default)
        => ParseRrd(await GetAsync($"{GuestPath(g)}/rrddata", new Dictionary<string, string?> { ["timeframe"] = timeframe, ["cf"] = "AVERAGE" }, ct));

    public async Task<IReadOnlyList<RrdPoint>> GetNodeRrdAsync(string node, string timeframe, CancellationToken ct = default)
        => ParseRrd(await GetAsync($"nodes/{node}/rrddata", new Dictionary<string, string?> { ["timeframe"] = timeframe, ["cf"] = "AVERAGE" }, ct));

    private static IReadOnlyList<RrdPoint> ParseRrd(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Array) return [];
        double D(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : double.NaN;
        return data.EnumerateArray().Select(e => new RrdPoint(
                DateTimeOffset.FromUnixTimeSeconds(Long(e, "time")).LocalDateTime,
                D(e, "cpu"), D(e, "maxcpu"),
                // nodes report memory as memused/memtotal, guests as mem/maxmem
                double.IsNaN(D(e, "mem")) ? D(e, "memused") : D(e, "mem"),
                double.IsNaN(D(e, "maxmem")) ? D(e, "memtotal") : D(e, "maxmem"),
                D(e, "netin"), D(e, "netout"), D(e, "diskread"), D(e, "diskwrite")))
            .OrderBy(p => p.Time).ToList();
    }

    /// <summary>OS, kernel, hostname and IPs from the QEMU guest agent; null when the agent isn't answering.</summary>
    /// <summary>
    /// Runs a program inside a VM through the QEMU guest agent and waits for it to finish
    /// (agent/exec, then agent/exec-status). <paramref name="argv"/> is the program and its
    /// arguments, sent as-is (no shell unless you pass one). Gives up waiting after <paramref name="timeout"/>.
    /// </summary>
    /// <summary>
    /// Writes a file inside a VM through the guest agent (replacing any file at that path).
    /// <paramref name="base64"/> is the content, base64-encoded, at most <see cref="AgentFileWriteMaxBase64"/> characters.
    /// </summary>
    public Task AgentFileWriteAsync(Guest g, string path, string base64, CancellationToken ct = default) =>
        PostAsync($"{GuestPath(g)}/agent/file-write", new Dictionary<string, string?>
        {
            ["file"] = path,
            ["content"] = base64,
            ["encode"] = "0", // already base64: the agent decodes it, so any bytes go through
        }, ct);

    /// <summary>The largest content PVE accepts in one agent file-write.</summary>
    public const int AgentFileWriteMaxBase64 = 61440;

    public async Task<AgentExecResult> AgentExecAsync(Guest g, IReadOnlyList<string> argv, TimeSpan timeout, CancellationToken ct = default)
    {
        if (argv.Count == 0) throw new ArgumentException("Nothing to run.", nameof(argv));
        // "command" is an array: one form field per item. Sent directly so items may contain newlines.
        // Line endings are made Unix-style: a script with \r\n (e.g. a C# string from a CRLF source file)
        // fails in sh on its first line ("done\r"), and cmd and PowerShell are fine with plain \n.
        var pairs = argv.Select(a => new KeyValuePair<string, string>("command", a.Replace("\r\n", "\n")));
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{GuestPath(g)}/agent/exec") { Content = new FormUrlEncodedContent(pairs) };
        var started = await SendAsync(req, authenticate: true, ct);
        var pid = Long(started, "pid");

        var deadline = DateTime.UtcNow + timeout;
        var delay = TimeSpan.FromMilliseconds(250);
        while (true)
        {
            var st = await GetAsync($"{GuestPath(g)}/agent/exec-status", new Dictionary<string, string?> { ["pid"] = pid.ToString() }, ct);
            if (Flag(st, "exited"))
                return new AgentExecResult(pid, true, st.TryGetProperty("exitcode", out var ec) && ec.ValueKind == JsonValueKind.Number ? ec.GetInt32() : null,
                    Str(st, "out-data") ?? "", Str(st, "err-data") ?? "",
                    Flag(st, "out-truncated") || Flag(st, "err-truncated"));
            if (DateTime.UtcNow >= deadline) return new AgentExecResult(pid, false, null, "", "", false);
            await Task.Delay(delay, ct);
            if (delay < TimeSpan.FromSeconds(1)) delay *= 2;
        }

        static bool Flag(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.Number && v.GetInt32() != 0));
    }

    public async Task<AgentInfo?> GetAgentInfoAsync(Guest g, CancellationToken ct = default)
    {
        if (g.Type != GuestType.Qemu || !g.IsRunning) return null;
        try
        {
            var os = await GetAsync($"{GuestPath(g)}/agent/get-osinfo", ct: ct);
            var r = os.TryGetProperty("result", out var res) ? res : os;
            string? host = null;
            try
            {
                var h = await GetAsync($"{GuestPath(g)}/agent/get-host-name", ct: ct);
                host = Str(h.TryGetProperty("result", out var hr) ? hr : h, "host-name");
            }
            catch (PveApiException) { }
            var ips = await GetGuestIpv4Async(g, ct);
            return new AgentInfo(Str(r, "pretty-name") ?? Str(r, "name"), Str(r, "kernel-release"), host, ips);
        }
        catch (PveApiException) { return null; } // agent off, not installed, or not running yet
    }

    /// <summary>Moves a disk (VM) or volume (container) to another storage. Returns a UPID.</summary>
    public async Task<string> MoveDiskAsync(Guest g, string disk, string storage, bool deleteSource, CancellationToken ct = default)
    {
        var form = new Dictionary<string, string?> { ["storage"] = storage, ["delete"] = deleteSource ? "1" : "0" };
        if (g.Type == GuestType.Qemu)
        {
            form["disk"] = disk;
            return Upid(await PostAsync($"{GuestPath(g)}/move_disk", form, ct));
        }
        form["volume"] = disk;
        return Upid(await PostAsync($"{GuestPath(g)}/move_volume", form, ct));
    }

    /// <summary>USB devices plugged into the node, hubs left out.</summary>
    public async Task<IReadOnlyList<UsbDevice>> GetUsbDevicesAsync(string node, CancellationToken ct = default)
    {
        var data = await GetAsync($"nodes/{node}/hardware/usb", ct: ct);
        return data.EnumerateArray()
            .Where(e => Str(e, "class") is not "9" && Int(e, "class") != 9)
            .Select(e => new UsbDevice(Str(e, "vendid")?.Replace("0x", "") ?? "", Str(e, "prodid")?.Replace("0x", "") ?? "",
                $"{Int(e, "busnum")}-{Str(e, "usbpath") ?? Str(e, "port") ?? "?"}", Str(e, "manufacturer"), Str(e, "product"), Int(e, "speed")))
            .OrderBy(d => d.Label).ToList();
    }

    /// <summary>PCI devices on the node.</summary>
    public async Task<IReadOnlyList<PciDevice>> GetPciDevicesAsync(string node, CancellationToken ct = default)
    {
        var data = await GetAsync($"nodes/{node}/hardware/pci", ct: ct);
        return data.EnumerateArray()
            .Select(e => new PciDevice(Str(e, "id") ?? "", Str(e, "vendor_name"), Str(e, "device_name"),
                e.TryGetProperty("iommugroup", out _) ? Int(e, "iommugroup") : -1, Str(e, "class") ?? ""))
            .OrderBy(d => d.Id).ToList();
    }

    /// <summary>size e.g. "+10G" or "64G".</summary>
    public async Task ResizeDiskAsync(Guest g, string disk, string size, CancellationToken ct = default)
        => await PutAsync($"{GuestPath(g)}/resize", new Dictionary<string, string?> { ["disk"] = disk, ["size"] = size }, ct);

    // ---------------------------------------------------------------- snapshots

    public async Task<IReadOnlyList<Snapshot>> GetSnapshotsAsync(Guest g, CancellationToken ct = default)
    {
        var data = await GetAsync($"{GuestPath(g)}/snapshot", ct: ct);
        return data.EnumerateArray()
            .Where(e => Str(e, "name") != "current")
            .Select(e => new Snapshot(Str(e, "name") ?? "", Str(e, "description") ?? "",
                e.TryGetProperty("snaptime", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetInt64() : null,
                Str(e, "parent")))
            .ToList();
    }

    public async Task<string> CreateSnapshotAsync(Guest g, string name, string? description = null, bool includeRam = false, CancellationToken ct = default)
        => Upid(await PostAsync($"{GuestPath(g)}/snapshot", new Dictionary<string, string?>
        {
            ["snapname"] = name,
            ["description"] = description,
            ["vmstate"] = g.Type == GuestType.Qemu && includeRam ? "1" : null,
        }, ct));

    public async Task<string> RollbackSnapshotAsync(Guest g, string name, CancellationToken ct = default)
        => Upid(await PostAsync($"{GuestPath(g)}/snapshot/{Uri.EscapeDataString(name)}/rollback", ct: ct));

    public async Task<string> DeleteSnapshotAsync(Guest g, string name, CancellationToken ct = default)
        => Upid(await DeleteAsync($"{GuestPath(g)}/snapshot/{Uri.EscapeDataString(name)}", ct: ct));

    // ---------------------------------------------------------------- console helpers

    /// <summary>
    /// Best-effort IPv4 addresses of a running guest: QEMU via the guest agent, LXC via /interfaces.
    /// Loopback and link-local addresses are skipped. Returns an empty list if unavailable.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetGuestIpv4Async(Guest g, CancellationToken ct = default)
    {
        var ips = new List<string>();
        try
        {
            if (g.Type == GuestType.Qemu)
            {
                var data = await GetAsync($"{GuestPath(g)}/agent/network-get-interfaces", ct: ct);
                var result = data.TryGetProperty("result", out var r) ? r : data;
                foreach (var iface in result.EnumerateArray())
                {
                    if (!iface.TryGetProperty("ip-addresses", out var addrs)) continue;
                    foreach (var a in addrs.EnumerateArray())
                        if (Str(a, "ip-address-type") == "ipv4" && Str(a, "ip-address") is { } ip)
                            ips.Add(ip);
                }
            }
            else
            {
                var data = await GetAsync($"{GuestPath(g)}/interfaces", ct: ct);
                foreach (var iface in data.EnumerateArray())
                    if (Str(iface, "inet") is { } inet)
                        ips.Add(inet.Split('/')[0]);
            }
        }
        catch (PveApiException) { }
        return ips.Where(ip => !ip.StartsWith("127.") && !ip.StartsWith("169.254.")).Distinct().ToList();
    }

    /// <summary>Returns the key/values for a virt-viewer .vv file.</summary>
    public async Task<IReadOnlyDictionary<string, string>> GetSpiceConfigAsync(Guest g, CancellationToken ct = default)
    {
        var data = await PostAsync($"{GuestPath(g)}/spiceproxy", new Dictionary<string, string?> { ["proxy"] = _profile.Host }, ct);
        return data.EnumerateObject().ToDictionary(p => p.Name,
            p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : p.Value.ToString());
    }

    // ---------------------------------------------------------------- json helpers

    private static string Upid(JsonElement e) => e.ValueKind == JsonValueKind.String ? e.GetString()! : "";

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString(),
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                _ => v.ToString(),
            }
            : null;

    private static int Int(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind == JsonValueKind.Number ? (int)v.GetDouble()
              : int.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : 0
            : 0;

    private static long Long(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind == JsonValueKind.Number ? (long)v.GetDouble()
              : long.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : 0
            : 0;

    private static double Dbl(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

    public void Dispose() => _http.Dispose();
}
