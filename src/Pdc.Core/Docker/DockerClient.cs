using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Pdc.Core.Docker;

public sealed record DockerPort(int Private, int Public, string Protocol)
{
    /// <summary>Whether it's worth offering as a web link.</summary>
    public bool IsTcp => Protocol == "tcp";
    /// <summary>As Docker writes it: the machine's port, then the container's.</summary>
    public override string ToString() => $"{Public}:{Private}{(IsTcp ? "" : "/" + Protocol)}";
}

public sealed record DockerContainer(string Id, string Name, string Image, string State, string Status, string Stack, IReadOnlyList<DockerPort> Ports)
{
    /// <summary>Its name in the stack's file, and where that file is.</summary>
    public string Service { get; init; } = "";
    public string StackFolder { get; init; } = "";
    public string StackFile { get; init; } = "";
    /// <summary>The image it was made from, the volumes it keeps data in, and the networks it's on.</summary>
    public string ImageId { get; init; } = "";
    public IReadOnlyList<string> Volumes { get; init; } = [];
    public IReadOnlyList<string> Networks { get; init; } = [];
    public bool IsRunning => State is "running";
    /// <summary>Docker's wording for a container that ended with an error, e.g. "Exited (1) 2 hours ago".</summary>
    public bool Failed => State is "dead" or "restarting" || (State == "exited" && !Status.StartsWith("Exited (0)", StringComparison.Ordinal)
        // 137 and 143 are what a normal stop looks like.
        && !Status.StartsWith("Exited (137)", StringComparison.Ordinal) && !Status.StartsWith("Exited (143)", StringComparison.Ordinal));
}

/// <summary>One look at the machine: per-container CPU and memory, and its own totals.</summary>
public sealed record DockerFigures(DockerUsage Machine, IReadOnlyDictionary<string, (double CpuPercent, long Memory)> Containers);

/// <summary>The Docker Engine API, over whatever HttpClient it's given.</summary>
public sealed partial class DockerClient(HttpClient http)
{
    private async Task<string> SendAsync(HttpMethod method, string path, CancellationToken ct, System.Text.Json.Nodes.JsonNode? what = null, TimeSpan? patience = null, string? auth = null)
    {
        var wait = patience ?? TimeSpan.FromSeconds(60);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(wait);
        using var req = new HttpRequestMessage(method, path);
        if (what is not null) req.Content = new StringContent(what.ToJsonString(), Encoding.UTF8, "application/json");
        if (auth is not null) req.Headers.Add("X-Registry-Auth", auth);
        HttpResponseMessage? r = null;
        string body;
        try
        {
            r = await http.SendAsync(req, limit.Token);
            body = await r.Content.ReadAsStringAsync(limit.Token);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !ct.IsCancellationRequested) { r?.Dispose(); throw new TimeoutException($"Docker didn't answer within {(wait.TotalMinutes > 1 ? $"{wait.TotalMinutes:0} minutes" : $"{wait.TotalSeconds:0} seconds")}."); }
        using var _ = r;
        // 304: already in the state you asked for.
        if (r.IsSuccessStatusCode || r.StatusCode == HttpStatusCode.NotModified) return body;
        string? why = null;
        try { using var d = JsonDocument.Parse(body); why = d.RootElement.GetProperty("message").GetString(); } catch { /* not JSON */ }
        throw new InvalidOperationException(why ?? $"Docker answered {(int)r.StatusCode} {r.ReasonPhrase}");
    }

    public async Task<string> VersionAsync(CancellationToken ct = default)
    {
        using var d = JsonDocument.Parse(await SendAsync(HttpMethod.Get, "version", ct));
        return d.RootElement.GetProperty("Version").GetString() ?? "";
    }

    public async Task<IReadOnlyList<DockerContainer>> ContainersAsync(CancellationToken ct = default)
    {
        using var d = JsonDocument.Parse(await SendAsync(HttpMethod.Get, "containers/json?all=1", ct));
        return d.RootElement.EnumerateArray().Select(Parse).OrderBy(c => c.Stack.Length == 0).ThenBy(c => c.Stack).ThenBy(c => c.Name).ToList();
    }

    private static DockerContainer Parse(JsonElement e)
    {
        string S(string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        var ports = new List<DockerPort>();
        if (e.TryGetProperty("Ports", out var ps) && ps.ValueKind == JsonValueKind.Array)
            foreach (var p in ps.EnumerateArray())
            {
                // Bound to the machine itself only: not reachable from here.
                if (!p.TryGetProperty("PublicPort", out var pub) || (p.TryGetProperty("IP", out var ip) && ip.GetString() is "127.0.0.1" or "::1")) continue;
                ports.Add(new DockerPort(p.GetProperty("PrivatePort").GetInt32(), pub.GetInt32(), p.GetProperty("Type").GetString() ?? "tcp"));
            }
        string Label(string k) => e.TryGetProperty("Labels", out var l) && l.ValueKind == JsonValueKind.Object && l.TryGetProperty("com.docker.compose." + k, out var c) ? c.GetString() ?? "" : "";
        var name = e.TryGetProperty("Names", out var n) && n.ValueKind == JsonValueKind.Array && n.GetArrayLength() > 0 ? n[0].GetString()!.TrimStart('/') : S("Id")[..12];
        // IPv4 and IPv6 are listed separately.
        return new DockerContainer(S("Id"), name, S("Image"), S("State"), S("Status"), Label("project"), ports.Distinct().OrderBy(p => p.Public).ToList())
            { Service = Label("service"), StackFolder = Label("project.working_dir"), StackFile = Label("project.config_files"), ImageId = S("ImageID"),
              Volumes = e.TryGetProperty("Mounts", out var ms) && ms.ValueKind == JsonValueKind.Array ? ms.EnumerateArray().Where(m => m.GetProperty("Type").GetString() == "volume" && m.TryGetProperty("Name", out _)).Select(m => m.GetProperty("Name").GetString() ?? "").ToList() : [],
              Networks = e.TryGetProperty("NetworkSettings", out var ns) && ns.TryGetProperty("Networks", out var nets) && nets.ValueKind == JsonValueKind.Object ? nets.EnumerateObject().Select(n => n.Name).ToList() : [] };
    }

    /// <summary>Everything about one container.</summary>
    public async Task<DockerDetails> DetailsAsync(string id, CancellationToken ct = default)
    {
        using var c = JsonDocument.Parse(await SendAsync(HttpMethod.Get, $"containers/{id}/json", ct));
        JsonDocument? image = null;
        // The image says which settings are its own. It may have been deleted since.
        try { image = JsonDocument.Parse(await SendAsync(HttpMethod.Get, $"images/{c.RootElement.GetProperty("Image").GetString()}/json", ct)); }
        catch (InvalidOperationException) { }
        using (image) return DockerDetails.Parse(c.RootElement, image?.RootElement);
    }

    /// <summary>How much each named volume holds. Docker measures them, so this can take a while.</summary>
    public async Task<IReadOnlyDictionary<string, long>> VolumeSizesAsync(CancellationToken ct = default)
    {
        using var d = JsonDocument.Parse(await SendAsync(HttpMethod.Get, "system/df?type=volume", ct, patience: TimeSpan.FromMinutes(10)));
        var r = new Dictionary<string, long>();
        if (d.RootElement.TryGetProperty("Volumes", out var vs) && vs.ValueKind == JsonValueKind.Array)
            foreach (var v in vs.EnumerateArray())
                if (v.TryGetProperty("UsageData", out var u) && u.ValueKind == JsonValueKind.Object && u.GetProperty("Size").GetInt64() is >= 0 and var size) r[v.GetProperty("Name").GetString()!] = size;
        return r;
    }

    /// <summary>action: start, stop or restart. Some containers take minutes to stop.</summary>
    public Task ActAsync(string id, string action, CancellationToken ct = default) => SendAsync(HttpMethod.Post, $"containers/{id}/{action}", ct, patience: Long);

    /// <summary>Deletes a container. Its volumes are always kept.</summary>
    public Task RemoveAsync(string id, CancellationToken ct = default) => SendAsync(HttpMethod.Delete, $"containers/{id}?force=1", ct);

    public async Task<string> LogsAsync(string id, int lines = 300, CancellationToken ct = default)
    {
        bool tty;
        using (var d = JsonDocument.Parse(await SendAsync(HttpMethod.Get, $"containers/{id}/json", ct)))
            tty = d.RootElement.GetProperty("Config").GetProperty("Tty").GetBoolean();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        using var r = await http.GetAsync($"containers/{id}/logs?stdout=1&stderr=1&tail={lines}", HttpCompletionOption.ResponseHeadersRead, limit.Token);
        if (!r.IsSuccessStatusCode) throw new InvalidOperationException($"Docker couldn't read the logs ({(int)r.StatusCode}).");
        await using var s = await r.Content.ReadAsStreamAsync(limit.Token);
        var sb = new StringBuilder();
        if (tty) sb.Append(await new StreamReader(s, Encoding.UTF8).ReadToEndAsync(limit.Token));
        else await foreach (var (_, text) in DockerLogFrames.ReadAsync(s, limit.Token)) sb.Append(text);
        return System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"\x1b\[[0-9;?]*[ -/]*[@-~]", "").Replace("\r", "").TrimEnd();
    }

    // ---------------------------------------------------------------- figures from DockerScripts.Watch

    /// <summary>Reads one block of the watch script's output (the lines before its ".").</summary>
    public static DockerFigures? ParseFigures(IEnumerable<string> lines)
    {
        DockerUsage? machine = null;
        var each = new Dictionary<string, (double, long)>();
        foreach (var line in lines)
        {
            var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length >= 4 && p[0] == "c") each[p[1]] = (Num(p[2].TrimEnd('%')), Size(p[3]));
            else if (p.Length == 8 && p[0] == "h") machine = DockerUsage.Parse(line[2..]);
        }
        return machine is null ? null : new DockerFigures(machine, each);
    }

    private static double Num(string s) => double.TryParse(s, CultureInfo.InvariantCulture, out var v) ? v : 0;

    /// <summary>"12.5MiB" in bytes.</summary>
    internal static long Size(string s)
    {
        var i = s.TakeWhile(c => char.IsDigit(c) || c == '.').Count();
        return (long)(Num(s[..i]) * s[i..] switch
        {
            "KiB" => 1024.0, "MiB" => 1048576.0, "GiB" => 1073741824.0, "TiB" => 1099511627776.0,
            "kB" => 1e3, "MB" => 1e6, "GB" => 1e9, _ => 1.0,
        });
    }
}
