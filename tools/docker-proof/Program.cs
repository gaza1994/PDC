// Proves the three unknowns in docs/DOCKER.md on a throwaway VM, then deletes it:
//   1. find a new VM's address from its serial output (no guest agent)
//   2. add memory and cores without a restart
//   3. use the Docker API over SSH from Windows, live logs included
//
//   dotnet run --project tools/docker-proof                run it (asks first)
//   dotnet run --project tools/docker-proof -- --plan      show what it would do, change nothing
//   dotnet run --project tools/docker-proof -- --keep      leave the VM for a look round
//   dotnet run --project tools/docker-proof -- --cleanup   delete a VM an earlier run left behind
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Pdc.Core.Api;
using Pdc.Core.Docker;
using Pdc.Core.Launchers;
using Pdc.Core.Models;
using Pdc.Core.Storage;
using Pdc.Core.Terminal;

const string VmName = "pdc-docker-test";
const string Marker = "pdc-docker-proof"; // in the VM's notes: only a VM carrying it is ever deleted
const string User = "pdc";

bool Has(string f) => args.Contains(f, StringComparer.OrdinalIgnoreCase);
if (args.FirstOrDefault(a => a is not ("--plan" or "--keep" or "--cleanup")) is { } unknown) { Console.WriteLine($"Unknown option {unknown}. Use --plan, --keep or --cleanup."); return 2; }

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { if (!stop.IsCancellationRequested) { e.Cancel = true; Console.WriteLine("\nStopping…"); stop.Cancel(); } };
var ct = stop.Token;
var results = new List<(string Test, string Outcome, string Detail)>();
var clock = Stopwatch.StartNew();
string? work = null;
Guest? vm = null;
PveClient? client = null;
var exit = 0;

try
{
    client = await SignInAsync();
    if (client is null) return 2;

    if (Has("--cleanup"))
    {
        var left = (await client.GetGuestsAsync(ct)).Where(g => g.Type == GuestType.Qemu && g.Name == VmName).ToList();
        if (left.Count == 0) Console.WriteLine("Nothing to clean up.");
        foreach (var g in left) await DeleteVmAsync(g);
        return 0;
    }

    // ------------------------------------------------------------ plan
    var node = (await client.GetNodesAsync(ct)).FirstOrDefault(n => n.IsOnline) ?? throw new Stop("No node is online.");
    var image = CloudInit.Images[0];
    var disks = (await client.GetStoragesAsync(node.Name, "images", ct)).OrderByDescending(s => s.Avail).ToList();
    if (disks.Count == 0) throw new Stop("No storage accepts VM disks.");
    var bridge = (await client.GetBridgesAsync(node.Name, ct)).OrderBy(b => b == "vmbr0" ? 0 : 1).FirstOrDefault() ?? throw new Stop("The host has no network bridge.");
    var imports = await client.GetStoragesAsync(node.Name, "import", ct);
    var importTo = imports.OrderByDescending(s => s.Avail).FirstOrDefault();
    var enableImport = importTo is null;
    importTo ??= (await client.GetStoragesAsync(node.Name, null, ct)).Where(s => s.Type is "dir" or "nfs" or "cifs").OrderBy(s => s.Storage == "local" ? 0 : 1).FirstOrDefault()
        ?? throw new Stop("No storage can hold the Debian image (it needs a folder, NFS or SMB storage).");
    var volume = $"{importTo.Storage}:import/{image.FileName}";
    var haveImage = !enableImport && (await client.GetStorageContentAsync(node.Name, importTo.Storage, "import", ct)).Any(i => i.VolId == volume);
    var maxCores = Math.Clamp(node.MaxCpu, 1, 4);
    var cores = Math.Max(1, maxCores - 1);
    var freeGb = (node.MaxMem - node.Mem) / 1073741824.0;

    Console.WriteLine();
    Console.WriteLine($"This will, on {node.Name}:");
    if (enableImport) Console.WriteLine($"  - turn on the \"Import\" content type for storage \"{importTo.Storage}\" (stays on; PDC's Docker setup needs it)");
    Console.WriteLine(haveImage ? $"  - use the {image.Name} image already on {importTo.Storage}" : $"  - download {image.Name} to {importTo.Storage} (kept afterwards, so setup is quicker next time)");
    Console.WriteLine($"  - create a VM called {VmName}: {cores} of {maxCores} cores, 2 GB memory (then 3 GB), 10 GB disk, on {bridge}");
    Console.WriteLine("  - install Docker in it, run the three tests");
    Console.WriteLine(Has("--keep") ? "  - leave the VM there (--keep)" : "  - delete the VM");
    Console.WriteLine(enableImport ? "Your existing guests and backups aren't touched." : "Your existing guests, backups and settings aren't touched.");
    Console.WriteLine($"Host memory free now: {freeGb:0.0} GB.");
    if (freeGb < 4) throw new Stop("That leaves too little room to test safely (it wants 4 GB free).");
    if (Has("--plan")) return 0;

    Console.WriteLine("\nWhich storage should its disk go on?");
    for (var i = 0; i < disks.Count; i++) Console.WriteLine($"  {i + 1}. {disks[i].Storage}  ({disks[i].Type}, {disks[i].Avail / 1073741824} GB free)");
    var pick = Ask("Number [1]: ");
    if (pick.Length == 0) pick = "1";
    if (!int.TryParse(pick, out var d) || d < 1 || d > disks.Count) throw new Stop("That isn't one of the numbers. Nothing was changed.");
    if (Ask("Type yes to start: ").Trim().ToLowerInvariant() != "yes") throw new Stop("Nothing was changed.");
    clock.Restart();

    // ------------------------------------------------------------ create
    work = Directory.CreateTempSubdirectory("pdc-docker-proof-").FullName;
    var keyFile = Path.Combine(work, "key");
    await RunAsync(new ProcessStartInfo(Path.Combine(Path.GetDirectoryName(ToolLocator.Detect().Ssh) ?? "", "ssh-keygen.exe"),
        ["-q", "-t", "ed25519", "-N", "", "-C", Marker, "-f", keyFile]), null, TimeSpan.FromSeconds(30));
    if (!File.Exists(keyFile + ".pub")) throw new Stop("ssh-keygen didn't make a key.");

    if (enableImport)
    {
        var cfg = await client.GetObjectAsync($"storage/{PveClient.Seg(importTo.Storage)}", ct: ct);
        await client.PutAsync($"storage/{PveClient.Seg(importTo.Storage)}", new Dictionary<string, string?> { ["content"] = cfg.GetValueOrDefault("content", importTo.Content) + ",import" }, ct);
        Say($"Import turned on for {importTo.Storage}");
    }
    if (!haveImage) await TaskAsync("Downloading Debian", node.Name, () => client.DownloadUrlAsync(node.Name, importTo.Storage, "import", image.Url, image.FileName, ct: ct));

    var id = await client.GetNextIdAsync(ct);
    var form = CloudInit.VmFromImage(id, VmName, volume, disks[d - 1].Storage, maxCores, 2048, bridge, User, File.ReadAllText(keyFile + ".pub"), "ip=dhcp");
    form["description"] = Marker;
    form["numa"] = "1";
    form["hotplug"] = "disk,network,usb,memory,cpu";
    form["vcpus"] = cores.ToString();
    form["balloon"] = "0"; // so the memory figures below are exact
    var made = new Guest { Type = GuestType.Qemu, VmId = id, Node = node.Name, Name = VmName };
    vm = made;
    await TaskAsync($"Creating VM {id}", node.Name, () => client.CreateQemuAsync(node.Name, form, ct));
    await client.ResizeDiskAsync(made, "scsi0", "10G", ct);

    // ------------------------------------------------------------ 1. address
    await TaskAsync("Starting it", node.Name, () => client.GuestActionAsync(made, "start", ct));
    var t = Stopwatch.StartNew();
    Say("Reading its boot output…");
    var boot = await WatchBootAsync(made, TimeSpan.FromMinutes(3));
    var how = $"found after {t.Elapsed.TotalSeconds:0} s";
    if (boot.Ipv4 is null)
    {
        Say("No address yet, so restarting it once to read the output from the top…");
        await TaskAsync("Resetting", node.Name, () => client.GuestActionAsync(made, "reset", ct));
        boot = await WatchBootAsync(made, TimeSpan.FromMinutes(3));
        how = "found only after a second boot";
    }
    if (boot.Ipv4 is not { } ip)
    {
        var tail = Path.Combine(PdcPaths.LogsDir, "docker-proof-boot.txt");
        Directory.CreateDirectory(PdcPaths.LogsDir);
        File.WriteAllText(tail, boot.Text);
        Record("1. Address", "FAILED", $"no address in {boot.Text.Length} characters of boot output, saved to {tail}");
        throw new Stop("Tests 2 and 3 need the address, so they didn't run.");
    }
    Say($"Address: {ip}");
    Record("1. Address", "PASS", $"{how}; host keys seen: {(boot.HostKeys.Count > 0 ? "yes" : "no")}");

    // The keys came over the authenticated PVE connection, so ssh can insist on them.
    var known = Path.Combine(work, "known_hosts");
    File.WriteAllText(known, boot.KnownHosts(ip));
    var strict = boot.HostKeys.Count > 0 ? "yes" : "accept-new";
    ProcessStartInfo Ssh(string command) => new(ToolLocator.Detect().Ssh,
        ["-F", "none", "-i", keyFile, "-o", "IdentitiesOnly=yes", "-o", "BatchMode=yes", "-o", $"UserKnownHostsFile=\"{known}\"",
         "-o", $"StrictHostKeyChecking={strict}", "-o", "ConnectTimeout=10", "-o", "ServerAliveInterval=15", $"{User}@{ip}", command]);
    async Task<string> InVm(string script, int seconds = 60)
    {
        var r = await RunAsync(Ssh("sudo sh -s"), script, TimeSpan.FromSeconds(seconds));
        return r.Code == 0 ? r.Out.Trim() : throw new InvalidOperationException($"command in the VM failed ({r.Code}): {Last(r.Err.Length > 0 ? r.Err : r.Out)}");
    }

    (int Code, string Out, string Err) hello = (-1, "", "");
    for (var i = 0; i < 20 && hello.Code != 0; i++)
    {
        if (i > 0) await Task.Delay(3000, ct);
        hello = await RunAsync(Ssh("true"), null, TimeSpan.FromSeconds(20));
    }
    if (hello.Code != 0) { Record("   Sign in by key", "FAILED", Last(hello.Err)); throw new Stop("Couldn't sign in to the VM, so tests 2 and 3 didn't run."); }
    Record("   Sign in by key", "PASS", strict == "yes" ? "host key checked against the boot output" : "host key accepted on first use");
    await RunAsync(Ssh("cloud-init status --wait"), null, TimeSpan.FromMinutes(5));

    // ------------------------------------------------------------ 2. grow live
    try { await GrowAsync(); }
    catch (Exception ex) when (ex is not OperationCanceledException) { Record("2. Grow live", "FAILED", ex.Message); }

    // ------------------------------------------------------------ 3. docker
    try { await DockerAsync(); }
    catch (Exception ex) when (ex is not OperationCanceledException) { Record("3. Docker over SSH", "FAILED", ex.Message); }

    async Task GrowAsync()
    {
        const string look = "awk '/MemTotal/{print $2}' /proc/meminfo; nproc; cat /proc/sys/kernel/random/boot_id";
        var before = (await InVm(look)).Split('\n');
        Say($"Before: {int.Parse(before[0]) / 1024} MB, {before[1]} core(s)");
        foreach (var (what, key, value, line) in new[] { ("Memory", "memory", "3072", 0), ("Cores", "vcpus", maxCores.ToString(), 1) })
        {
            if (line == 1 && maxCores == cores) { Record($"2. {what} live", "SKIPPED", "the host has only one core"); continue; }
            long was = long.Parse(before[line]), want = line == 0 ? was + 900_000 : maxCores;
            try { await client!.SetConfigAsync(made, new Dictionary<string, string?> { [key] = value }, ct); }
            catch (PveApiException ex) { Record($"2. {what} live", "FAILED", "PVE refused: " + ex.Message); continue; }
            async Task<string[]> Settle()
            {
                string[] now = before;
                for (var i = 0; i < 6; i++) { await Task.Delay(2500, ct); now = (await InVm(look)).Split('\n'); if (long.Parse(now[line]) >= want) break; }
                return now;
            }
            var after = await Settle();
            var nudged = false;
            if (long.Parse(after[line]) < want)
            {
                // The hardware may have arrived but be waiting to be switched on; a small udev rule would do this for good.
                await InVm(line == 0
                    ? "for f in /sys/devices/system/memory/memory*/state; do grep -q offline $f && echo online > $f; done; true"
                    : "for f in /sys/devices/system/cpu/cpu*/online; do echo 1 > $f; done 2>/dev/null; true");
                nudged = true;
                after = await Settle();
            }
            var pending = (await client.GetPendingAsync(made, ct)).Any(p => p.Key == key);
            var figures = line == 0 ? $"{was / 1024} to {long.Parse(after[0]) / 1024} MB" : $"{was} to {after[1]}";
            if (long.Parse(after[line]) >= want && after[2] == before[2])
                Record($"2. {what} live", "PASS", figures + (nudged ? ", but the guest needs a rule to switch it on" : ", no help needed"));
            else
            {
                var kernel = await InVm("uname -r; grep -E 'CONFIG_(ACPI_HOTPLUG_MEMORY|MEMORY_HOTPLUG|HOTPLUG_CPU|ACPI_HOTPLUG_CPU)=' /boot/config-$(uname -r) || true");
                Record($"2. {what} live", "FAILED", $"{figures}; waiting for a reboot: {(pending ? "yes" : "no")}; kernel: {kernel.Replace('\n', ' ')}");
            }
        }
    }

    async Task DockerAsync()
    {
        Say("Installing Docker (a few minutes)…");
        t.Restart();
        await InVm($"""
            set -e
            export DEBIAN_FRONTEND=noninteractive
            apt-get -o DPkg::Lock::Timeout=300 update -q
            apt-get -o DPkg::Lock::Timeout=300 install -y -q ca-certificates curl qemu-guest-agent
            install -m 0755 -d /etc/apt/keyrings
            curl -fsSL https://download.docker.com/linux/debian/gpg -o /etc/apt/keyrings/docker.asc
            chmod a+r /etc/apt/keyrings/docker.asc
            . /etc/os-release
            echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/debian $VERSION_CODENAME stable" > /etc/apt/sources.list.d/docker.list
            apt-get update -q
            apt-get install -y -q docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin
            usermod -aG docker {User}
            systemctl start qemu-guest-agent
            """, 900);
        Record("3. Install Docker", "PASS", $"{t.Elapsed.TotalSeconds:0} s");

        await Task.Delay(3000, ct);
        var agent = await client!.GetGuestIpv4Async(made, ct);
        Record("   Guest agent agrees", agent.Contains(ip) ? "PASS" : "FAILED", agent.Contains(ip) ? "same address as the boot output" : $"it reported {agent.Count} other address(es)");

        using var docker = DockerOverSsh.CreateClient(Ssh);
        t.Restart();
        using var version = JsonDocument.Parse(await docker.GetStringAsync("version", ct));
        var first = t.ElapsedMilliseconds;
        t.Restart();
        await docker.GetStringAsync("containers/json?all=1", ct);
        Record("3. API over SSH", "PASS", $"Docker {version.RootElement.GetProperty("Version").GetString()}, API {version.RootElement.GetProperty("ApiVersion").GetString()}; first call {first} ms, then {t.ElapsedMilliseconds} ms");

        Say("Running a test container…");
        using (var pull = await docker.PostAsync("images/create?fromImage=alpine&tag=3", null, ct))
        {
            var said = await pull.Content.ReadAsStringAsync(ct);
            if (!pull.IsSuccessStatusCode || said.Contains("\"error\"")) throw new InvalidOperationException("pull failed: " + Last(said));
        }
        async Task<JsonElement> Post(string path, string json)
        {
            using var r = await docker.PostAsync(path, new StringContent(json, Encoding.UTF8, "application/json"), ct);
            var body = await r.Content.ReadAsStringAsync(ct);
            if (!r.IsSuccessStatusCode) throw new InvalidOperationException($"{path.Split('?')[0]}: {(int)r.StatusCode} {body}");
            return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
        }
        var made2 = await Post("containers/create?name=ticker", """{"Image":"alpine:3","Cmd":["sh","-c","for i in 1 2 3 4 5 6; do echo tick $i; sleep 1; done; sleep 60"]}""");
        var cid = made2.GetProperty("Id").GetString()!;
        await Post($"containers/{cid}/start", "");

        // Live means each line arrives as it's written, not all at once when the stream ends.
        var times = new List<double>();
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            using var log = await docker.GetAsync($"containers/{cid}/logs?follow=1&stdout=1&stderr=1", HttpCompletionOption.ResponseHeadersRead, limit.Token);
            log.EnsureSuccessStatusCode();
            t.Restart();
            var other = 0;
            try
            {
                await foreach (var (_, text) in DockerLogFrames.ReadAsync(await log.Content.ReadAsStreamAsync(limit.Token), limit.Token))
                {
                    times.AddRange(text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(_ => t.Elapsed.TotalSeconds));
                    if (times.Count == 3) other = (await docker.GetStringAsync("containers/json", ct)).Length; // another call while the log streams
                    if (times.Count >= 6) break;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            var live = times.Count >= 6 && times[^1] - times[0] >= 2.5 && other > 2;
            Record("3. Live logs", live ? "PASS" : "FAILED", times.Count == 0 ? "no lines arrived" : $"{times.Count} lines over {times[^1] - times[0]:0.0} s; other calls worked meanwhile: {(other > 2 ? "yes" : "no")}");
        }

        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            limit.CancelAfter(TimeSpan.FromSeconds(15));
            var samples = 0;
            try
            {
                using var stats = await docker.GetAsync($"containers/{cid}/stats?stream=1", HttpCompletionOption.ResponseHeadersRead, limit.Token);
                using var reader = new StreamReader(await stats.Content.ReadAsStreamAsync(limit.Token));
                while (samples < 3 && await reader.ReadLineAsync(limit.Token) is not null) samples++;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            Record("3. Live stats", samples >= 3 ? "PASS" : "FAILED", $"{samples} samples");
        }

        var compose = await RunAsync(Ssh("sudo install -d -o $USER /opt/stacks/hello && cd /opt/stacks/hello && cat > compose.yaml && docker compose up -d && docker compose ps --services --status running"),
            "services:\n  hello:\n    image: alpine:3\n    command: sleep 60\n", TimeSpan.FromMinutes(2));
        Record("3. Compose stack", compose.Code == 0 && compose.Out.Contains("hello") ? "PASS" : "FAILED", compose.Code == 0 ? "written, started and listed" : Last(compose.Err));
    }
}
catch (Stop s) { Console.WriteLine("\n" + s.Message); exit = 1; }
catch (OperationCanceledException) { Console.WriteLine("Stopped."); exit = 1; }
catch (Exception ex) { Console.WriteLine($"\nStopped by an error: {ex.Message}"); exit = 1; }
finally
{
    if (vm is not null && client is not null)
    {
        if (Has("--keep")) Console.WriteLine($"\nVM {vm.VmId} is still there. Delete it later with --cleanup.");
        else
        {
            try { await DeleteVmAsync(vm); }
            catch (Exception ex) { Console.WriteLine($"\nCOULDN'T DELETE VM {vm.VmId}: {ex.Message}\nRun this again with --cleanup."); exit = 1; }
        }
    }
    if (work is not null) { try { Directory.Delete(work, true); } catch { Console.WriteLine($"Couldn't delete the temporary key in {work}. It only opened the test VM."); } }
    if (results.Count > 0)
    {
        var sb = new StringBuilder($"PDC Docker proof, {DateTime.Now:yyyy-MM-dd HH:mm}, {clock.Elapsed.TotalMinutes:0.0} min\n\n");
        foreach (var (test, outcome, detail) in results) sb.Append($"{outcome,-8} {test,-22} {detail}\n");
        Console.WriteLine("\n" + sb);
        Directory.CreateDirectory(PdcPaths.LogsDir);
        var file = Path.Combine(PdcPaths.LogsDir, "docker-proof.txt");
        File.WriteAllText(file, sb.ToString());
        Console.WriteLine($"Saved to {file}");
        if (results.Any(r => r.Outcome == "FAILED")) exit = 1;
    }
    client?.Dispose();
}
return exit;

// ---------------------------------------------------------------- helpers

void Say(string text) => Console.WriteLine($"[{clock.Elapsed:mm\\:ss}] {text}");
void Record(string test, string outcome, string detail) { results.Add((test, outcome, detail)); Say($"{outcome}  {test.Trim()}: {detail}"); }
static string Last(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "no message";
static string Ask(string prompt) { Console.Write(prompt); return Console.ReadLine() ?? ""; }

static string AskSecret(string prompt)
{
    if (Console.IsInputRedirected) return Ask(prompt);
    Console.Write(prompt);
    var sb = new StringBuilder();
    while (Console.ReadKey(true) is var k && k.Key != ConsoleKey.Enter)
    {
        if (k.Key == ConsoleKey.Backspace) { if (sb.Length > 0) sb.Length--; }
        else if (!char.IsControl(k.KeyChar)) sb.Append(k.KeyChar);
    }
    Console.WriteLine();
    return sb.ToString();
}

async Task<PveClient?> SignInAsync()
{
    var settings = new ProfileStore().Load();
    var profile = settings.Profiles.FirstOrDefault(p => p.Id == settings.LastProfileId) ?? settings.Profiles.FirstOrDefault();
    if (profile is null) { Console.WriteLine("PDC has no saved connection. Connect once in PDC, then run this again."); return null; }
    Console.WriteLine($"Using PDC's saved connection \"{profile}\".");
    var secret = CredentialStore.Read(CredentialStore.TargetFor(profile.Id, "secret"));
    if (string.IsNullOrEmpty(secret)) secret = AskSecret(profile.AuthMode == AuthMode.ApiToken ? "API token secret: " : $"Password for {profile.FullUser}: ");
    var c = new PveClient(profile);
    try
    {
        if (profile.AuthMode == AuthMode.ApiToken) { c.UseApiToken(secret); await c.GetNextIdAsync(ct); }
        else
        {
            try { await c.LoginAsync(secret, ct); }
            catch (TotpRequiredException) { await c.CompleteTotpAsync(Ask("Two-factor code: "), ct); }
        }
        return c;
    }
    catch (UntrustedCertificateException) { Console.WriteLine("The host's certificate isn't the one PDC trusts. Connect in PDC first and check it there."); }
    catch (Exception ex) when (ex is not OperationCanceledException) { Console.WriteLine($"Couldn't sign in: {ex.Message}"); }
    c.Dispose();
    return null;
}

async Task TaskAsync(string label, string node, Func<Task<string>> start)
{
    Say(label + "…");
    var upid = await start();
    var s = await client!.WaitForTaskAsync(node, upid, ct: ct);
    // "WARNINGS: n" is a finished task too.
    if (!s.Succeeded && s.ExitStatus?.StartsWith("WARNINGS", StringComparison.Ordinal) != true) throw new Stop($"{label} failed: {s.ExitStatus}");
}

async Task DeleteVmAsync(Guest g)
{
    // Never on Ctrl+C's token: the VM must go even when the run was stopped.
    Dictionary<string, string> cfg;
    try { cfg = await client!.GetConfigAsync(g); }
    catch (PveApiException) when (vm is not null) { Say($"VM {g.VmId} was never created."); return; }
    if (cfg.GetValueOrDefault("name") != VmName || cfg.GetValueOrDefault("description")?.Contains(Marker) != true)
    {
        Console.WriteLine($"VM {g.VmId} doesn't carry this test's mark, so it was left alone.");
        return;
    }
    Say($"Deleting VM {g.VmId}…");
    if ((await client!.GetGuestStatusAsync(g)).Status != "stopped")
        await client.WaitForTaskAsync(g.Node, await client.GuestActionAsync(g, "stop"));
    var s = await client.WaitForTaskAsync(g.Node, await client.DeleteGuestAsync(g));
    if (!s.Succeeded && s.ExitStatus?.StartsWith("WARNINGS", StringComparison.Ordinal) != true) throw new InvalidOperationException(s.ExitStatus);
    Say("Deleted.");
}

async Task<CloudBootOutput> WatchBootAsync(Guest g, TimeSpan patience)
{
    var seen = new CloudBootOutput();
    using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
    limit.CancelAfter(patience);
    try
    {
        while (true)
        {
            try
            {
                var session = await client!.CreateTermSessionAsync($"{PveClient.GuestPath(g)}/termproxy", "boot", ct: limit.Token);
                await using var term = await TermProxyConnection.ConnectAsync(session, limit.Token);
                seen.Saw(term.InitialOutput.Span);
                using var pinging = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
                var ping = Task.Run(async () => { try { while (true) { await Task.Delay(15000, pinging.Token); await term.PingAsync(pinging.Token); } } catch { /* the reader notices */ } });
                var buf = new byte[16 * 1024];
                try
                {
                    int n;
                    while ((n = await term.ReceiveAsync(buf, limit.Token)) > 0)
                    {
                        var had = seen.Ipv4 is not null;
                        seen.Saw(buf.AsSpan(0, n));
                        if (seen.Ipv4 is not null && seen.HostKeys.Count > 0) return seen;
                        if (seen.Ipv4 is not null && !had) limit.CancelAfter(TimeSpan.FromSeconds(45)); // the keys follow shortly, or not at all
                    }
                }
                finally { pinging.Cancel(); await ping; }
            }
            catch (Exception ex) when (ex is PveApiException or IOException or System.Net.WebSockets.WebSocketException) { /* not up yet */ }
            await Task.Delay(1000, limit.Token);
        }
    }
    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return seen; }
}

async Task<(int Code, string Out, string Err)> RunAsync(ProcessStartInfo info, string? input, TimeSpan patience)
{
    info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
    info.UseShellExecute = false;
    info.CreateNoWindow = true;
    using var p = Process.Start(info) ?? throw new InvalidOperationException($"{info.FileName} did not start.");
    using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
    limit.CancelAfter(patience);
    try
    {
        var so = p.StandardOutput.ReadToEndAsync(limit.Token);
        var se = p.StandardError.ReadToEndAsync(limit.Token);
        // Scripts must reach Linux with Unix line endings, however this file was saved.
        try { if (input is not null) await p.StandardInput.BaseStream.WriteAsync(Encoding.UTF8.GetBytes(input.ReplaceLineEndings("\n")), limit.Token); p.StandardInput.Close(); }
        catch (IOException) { /* it exited early; its error text says why */ }
        await p.WaitForExitAsync(limit.Token);
        return (p.ExitCode, await so, await se);
    }
    catch (OperationCanceledException)
    {
        try { p.Kill(true); } catch { /* already gone */ }
        if (ct.IsCancellationRequested) throw;
        return (-1, "", $"no answer within {patience.TotalSeconds:0} s");
    }
}

/// <summary>Ends the run with a plain message.</summary>
sealed class Stop(string message) : Exception(message);
