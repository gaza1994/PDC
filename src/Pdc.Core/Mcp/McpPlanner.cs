using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Pdc.Core.Api;
using Pdc.Core.Docker;
using Pdc.Core.Models;

namespace Pdc.Core.Mcp;

/// <summary>A step ready to go: what the user is shown, and the work that does exactly that.</summary>
public sealed record PlannedStep(ShownStep Show, ToolGroup Group, Func<McpRun, CancellationToken, Task<string>> Run);

/// <summary>What a step reports while it works.</summary>
public sealed class McpRun(Action<string> say, Action<string> task, Action<string, bool> print)
{
    public void Say(string doing) => say(doing);
    /// <summary>All of what a command has printed so far.</summary>
    public void Printed(string all) => print(all, false);
    /// <summary>One more line a command printed.</summary>
    public void Line(string line) { say(line); print(line, true); }
    /// <summary>A PVE task it started.</summary>
    public void Task(string upid) => task(upid);
}

/// <summary>
/// Turns a tool call into a plan. Nothing is changed while planning. The guests seen here include the
/// ones earlier steps of the same job will make, so later steps can use them.
/// </summary>
public sealed partial class McpPlanner(IMcpWorld world)
{
    private readonly McpLook _look = new(world);
    private PveClient Client => _look.Client;

    /// <summary>The guests as they'll be when a step runs, and which of them don't exist yet.</summary>
    private sealed class Future
    {
        public required List<Guest> Guests { get; init; }
        public HashSet<int> New { get; } = [];
        /// <summary>What a new guest is a copy of.</summary>
        public Dictionary<int, Guest> CopyOf { get; } = [];
        public void Set(Guest g) { Known.Add(g.VmId); Put(g); }
        public void Put(Guest g) { Guests.RemoveAll(x => x.VmId == g.VmId); Guests.Add(g); }
        /// <summary>Those whose state was asked for, or is set by an earlier step.</summary>
        public HashSet<int> Known { get; } = [];
        /// <summary>Those that are on right now, whatever earlier steps will do.</summary>
        public HashSet<int> On { get; } = [];
    }

    /// <summary>A cloud image and the user it lets in.</summary>
    internal sealed record CloudChoice(CloudImage Image, string User);

    internal static readonly IReadOnlyDictionary<string, CloudChoice> CloudImages = ToolCatalog.Images
        .Zip(CloudInit.Images, (n, i) => (n, i)).ToDictionary(x => x.n, x => new CloudChoice(x.i, x.n.Split('-')[0]));

    public Task<IReadOnlyList<PlannedStep>> PlanAsync(IReadOnlyList<(string Tool, JsonObject Args)> asked, CancellationToken ct = default) =>
        new McpPlanner(new SameWorld(world)) { Pause = Pause }.PlanHereAsync(asked, ct);

    private async Task<IReadOnlyList<PlannedStep>> PlanHereAsync(IReadOnlyList<(string Tool, JsonObject Args)> asked, CancellationToken ct)
    {
        var f = new Future { Guests = [.. await Client.GetGuestsAsync(ct)] };
        var steps = new List<PlannedStep>();
        foreach (var (tool, args) in asked)
        {
            try
            {
                var s = await StepAsync(tool, new ToolArgs(args), f, ct);
                if (tool is "deploy_stack" or "run_docker_container" || tool.EndsWith("_docker", StringComparison.Ordinal))
                    s = s with { Show = s.Show with { Rows = [.. s.Show.Rows, Row("Docker machine", _look.Docker.Machine, false)] } };
                steps.Add(s);
            }
            catch (McpProblem ex) when (asked.Count > 1) { throw new McpProblem($"Step {steps.Count + 1} ({tool}): {ex.Message}"); }
        }
        return steps;
    }

    private Task<PlannedStep> StepAsync(string tool, ToolArgs a, Future f, CancellationToken ct) => tool switch
    {
        "create_vm" => CreateVmAsync(a, f, ct),
        "create_container" => CreateLxcAsync(a, f, ct),
        "clone_guest" => CloneAsync(a, f, ct),
        "start_guest" => StartAsync(a, f, ct),
        "take_snapshot" => SnapshotAsync(a, f, ct),
        "back_up_guest" => BackUpAsync(a, f, ct),
        "change_guest" => ChangeAsync(a, f, ct),
        "grow_disk" => GrowAsync(a, f, ct),
        "stop_guest" or "restart_guest" => StopAsync(tool, a, f, ct),
        "delete_guest" => DeleteAsync(a, f, ct),
        "roll_back" => RollBackAsync(a, f, ct),
        "run_in_vm" or "run_in_container" => RunInAsync(tool, a, f, ct),
        "start_docker" or "stop_docker" or "restart_docker" => DockerPowerAsync(tool, a),
        "delete_docker" => DeleteDockerAsync(a, ct),
        "deploy_stack" => DeployAsync(a, ct),
        "run_docker_container" => RunContainerAsync(a),
        _ => throw new McpProblem($"\"{AiText.Line(tool)}\" can't be a step."),
    };

    // ---------------------------------------------------------------- shared

    [GeneratedRegex("^[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?$")] private static partial Regex GuestName();
    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_-]{1,39}$")] private static partial Regex SnapshotName();
    [GeneratedRegex("^[a-z0-9_][a-z0-9_+.-]*$")] private static partial Regex Tag();

    private static string What(Guest g) => $"{(g.Type == GuestType.Lxc ? "container" : "VM")} {(g.Name.Length > 0 ? AiText.Line(g.Name) : "")} ({g.VmId})".Replace("  ", " ");

    private async Task<Guest> FindAsync(ToolArgs a, Future f, CancellationToken ct)
    {
        var g = await _look.FindAsync(a.Str("guest")!, f.Guests, ct);
        if (!f.Known.Add(g.VmId)) return g;
        // PVE's list is several seconds behind, so one that has just started or stopped looks as it was before.
        try { var live = await Client.GetGuestStatusAsync(g, ct); g = g with { Status = live.Status, Uptime = live.Uptime }; f.Put(g); }
        catch (PveApiException) { /* the list will have to do */ }
        if (g.IsRunning) f.On.Add(g.VmId);
        return g;
    }

    private static string NewName(string name, Future f)
    {
        if (!GuestName().IsMatch(name)) throw new McpProblem($"\"{AiText.Line(name)}\" can't be a guest's name. Use letters, numbers and dashes.");
        if (f.Guests.FirstOrDefault(g => g.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } g) throw new McpProblem($"There's already a guest called \"{name}\" ({g.VmId}). Pick another name.");
        return name;
    }

    private async Task<int> NextIdAsync(Future f, CancellationToken ct)
    {
        var id = await Client.GetNextIdAsync(ct);
        while (f.Guests.Any(g => g.VmId == id)) id++;
        f.New.Add(id);
        return id;
    }

    private static void Existing(Future f, Guest g)
    {
        if (f.New.Contains(g.VmId)) throw new McpProblem($"{g.Name} is made by an earlier step of this job. Give it the right settings there.");
    }

    private static void NotTemplate(Guest g, string doing) { if (g.IsTemplate) throw new McpProblem($"{g.Name} ({g.VmId}) is a template, so PDC can't {doing} it."); }

    /// <summary>Waits for a PVE task and says why it failed, if it did.</summary>
    private async Task TaskAsync(McpRun run, string doing, Func<Task<string>> start, CancellationToken ct)
    {
        run.Say(doing);
        var upid = await start();
        if (string.IsNullOrEmpty(upid)) return;
        run.Task(upid);
        var s = await Client.WaitForTaskAsync(PveClient.NodeFromUpid(upid), upid, ct: ct);
        if (!s.Succeeded && s.ExitStatus?.StartsWith("WARNINGS", StringComparison.Ordinal) != true) throw new McpProblem($"{doing} failed: {s.ExitStatus ?? "PVE didn't say why"}");
    }

    private static string Size(int mb) => mb % 1024 == 0 ? $"{mb / 1024} GB" : $"{mb} MB";
    private static ShownRow Row(string label, string value, bool given) => new(label, value, Chosen: !given);
    private static string YesNo(bool b) => b ? "Yes" : "No";

    /// <summary>Where a disk goes: what was asked for if it can hold one, or the best there is.</summary>
    private async Task<StorageInfo> StorageAsync(string node, string? asked, string content, int needGb, CancellationToken ct)
    {
        var all = await Client.GetStoragesAsync(node, content, ct);
        StorageInfo? s;
        if (asked is not null)
            s = all.FirstOrDefault(x => x.Storage == asked) ?? throw new McpProblem($"Storage \"{AiText.Line(asked)}\" can't hold that. These can: {string.Join(", ", all.Select(x => x.Storage))}.");
        else
        {
            var ranked = await DockerStorage.LoadAsync(Client, node, ct);
            s = ranked.Select(r => all.FirstOrDefault(x => x.Storage == r.Info.Storage)).Concat(all.OrderByDescending(x => x.Avail)).FirstOrDefault(x => x is not null && x.Avail >> 30 > needGb)
                ?? throw new McpProblem($"No storage has {needGb} GB free for it.");
        }
        return s.Avail >> 30 >= needGb ? s : throw new McpProblem($"{s.Storage} only has {McpLook.Gb(s.Avail)} free.");
    }

    private async Task<string> BridgeAsync(string node, string? asked, CancellationToken ct)
    {
        var all = await Client.GetBridgesAsync(node, ct);
        if (asked is null) return all.Contains("vmbr0") ? "vmbr0" : all.FirstOrDefault() ?? throw new McpProblem("The host has no network bridge.");
        return all.Contains(asked) ? asked : throw new McpProblem($"There's no bridge called \"{AiText.Line(asked)}\". There's: {string.Join(", ", all)}.");
    }

    /// <summary>A fixed address and its gateway, or nulls for DHCP. Only real addresses get through, because they end up inside a longer setting.</summary>
    private static (string? Address, string? Gateway) Address(ToolArgs a)
    {
        var (ip, gw) = (a.Str("address"), a.Str("gateway"));
        if (ip is null or "dhcp") return gw is null ? (null, null) : throw new McpProblem("A gateway only goes with a fixed address.");
        var p = ip.Split('/');
        if (p.Length != 2 || !Ipv4(p[0]) || !int.TryParse(p[1], out var bits) || bits is < 1 or > 32) throw new McpProblem("\"address\" should look like 192.168.1.50/24.");
        if (gw is null || !Ipv4(gw)) throw new McpProblem("A fixed address needs \"gateway\", like 192.168.1.1.");
        return ($"{p[0]}/{bits}", gw);
        static bool Ipv4(string s) => Regex.IsMatch(s, @"^\d{1,3}(\.\d{1,3}){3}$", RegexOptions.ECMAScript) && IPAddress.TryParse(s, out _);
    }

    private static List<string> RoomNotes(NodeInfo n, int memoryMb, Future f)
    {
        var promised = f.Guests.Where(g => g.Node == n.Name && g.IsRunning).Sum(g => g.MaxMem) + ((long)memoryMb << 20);
        return promised > n.MaxMem ? [$"With this, running guests can use {McpLook.Gb(promised)} between them. {n.Name} has {McpLook.Gb(n.MaxMem)}."] : [];
    }

    // ---------------------------------------------------------------- create

    private const string AgentWhat = "Installed on first start, so commands can be run in it";

    private async Task<PlannedStep> CreateVmAsync(ToolArgs a, Future f, CancellationToken ct)
    {
        var name = NewName(a.Str("name")!, f);
        var node = await _look.NodeAsync(a.Str("host"), ct);
        var pick = CloudImages[a.Str("image") ?? "debian-13"];
        var (cores, memory, disk) = (a.Int("cores") ?? 2, a.Int("memory_mb") ?? 2048, a.Int("disk_gb") ?? 20);
        if (cores > node.MaxCpu && node.MaxCpu > 0) throw new McpProblem($"{node.Name} has {node.MaxCpu} CPU threads, so a VM can't have {cores} cores.");
        var (start, boot) = (a.Bool("start") ?? true, a.Bool("start_on_boot") ?? false);
        var storage = await StorageAsync(node.Name, a.Str("storage"), "images", disk, ct);
        var bridge = await BridgeAsync(node.Name, a.Str("bridge"), ct);
        var (ip, gw) = Address(a);

        // Somewhere to download the image to, turning that on if nothing is set up for it.
        var ready = await Client.GetStoragesAsync(node.Name, "import", ct);
        var holder = ready.OrderByDescending(s => s.Avail).FirstOrDefault()?.Storage;
        var turnOn = holder is null;
        holder ??= (await Client.GetStoragesAsync(node.Name, ct: ct)).Where(s => s.Type is "dir" or "nfs" or "cifs" or "btrfs" or "cephfs").OrderBy(s => s.Storage == "local" ? 0 : 1).FirstOrDefault()?.Storage
            ?? throw new McpProblem("The host has no storage that can hold downloaded images.");
        var volume = $"{holder}:import/{pick.Image.FileName}";
        var have = !turnOn && (await Client.GetStorageContentAsync(node.Name, holder, "import", ct)).Any(i => i.VolId == volume);

        var id = await NextIdAsync(f, ct);
        f.Set(new Guest { Type = GuestType.Qemu, VmId = id, Node = node.Name, Name = name, Status = start ? "running" : "stopped", MaxMem = (long)memory << 20, MaxCpu = cores });
        var own = world.SshKey;
        var rows = new List<ShownRow>
        {
            Row("Name", name, true), Row("Number", id.ToString(), false), Row("System", pick.Image.Name + (have ? "" : $", downloaded to {holder} first"), a.Has("image")),
            Row("Cores", cores.ToString(), a.Has("cores")), Row("Memory", Size(memory), a.Has("memory_mb")), Row("Disk", $"{disk} GB on {storage.Storage}", a.Has("disk_gb") && a.Has("storage")),
            Row("Network", ip is null ? $"{bridge}, address from DHCP" : $"{bridge}, {ip}, gateway {gw}", a.Has("bridge") || ip is not null),
            Row("Sign in", own is null ? $"User {pick.User}, but only from PDC: this PC has no SSH key" : $"User {pick.User}, with this PC's SSH key", false),
            Row("Guest agent", start ? AgentWhat : "Not installed, because it isn't started", false),
            Row("Start now", YesNo(start), a.Has("start")), Row("Start with the host", YesNo(boot), a.Has("start_on_boot")),
        };
        if (turnOn) rows.Add(new("Also", $"Turns on \"Import\" for storage {holder}, so it can hold the image", Chosen: true));

        return new(new("create_vm", StepKind.Create, $"VM {name}") { Rows = rows, Notes = RoomNotes(node, start ? memory : 0, f), VmId = id }, ToolGroup.Create, async (run, c) =>
        {
            if (turnOn)
            {
                run.Say($"Letting {holder} hold disk images");
                var path = $"storage/{PveClient.Seg(holder)}";
                var content = (await Client.GetObjectAsync(path, ct: c)).GetValueOrDefault("content", "");
                if (!content.Split(',').Contains("import")) await Client.PutAsync(path, new Dictionary<string, string?> { ["content"] = content.Length > 0 ? content + ",import" : "import" }, c);
            }
            if (!have) await TaskAsync(run, $"Downloading {pick.Image.Name}", () => Client.DownloadUrlAsync(node.Name, holder, "import", pick.Image.Url, pick.Image.FileName, ct: c), c);
            var key = start ? await world.MakeKeyAsync() : default;
            var keys = string.Join("\n", new[] { own, start ? key.Public : null }.Where(k => !string.IsNullOrWhiteSpace(k)));
            var form = CloudInit.VmFromImage(id, name, volume, storage.Storage, cores, memory, bridge, pick.User, keys, ip is null ? "ip=dhcp" : CloudInit.IpConfig(ip, gw, null, null), pick.Image.OsType);
            form["onboot"] = boot ? "1" : "0";
            var vm = new Guest { Type = GuestType.Qemu, VmId = id, Node = node.Name, Name = name, Status = "stopped" };
            await TaskAsync(run, $"Creating VM {id}", () => Client.CreateQemuAsync(node.Name, form, c), c);
            run.Say($"Making its disk {disk} GB");
            await Client.ResizeDiskAsync(vm, "scsi0", $"{disk}G", c);
            await world.RefreshAsync();
            if (!start) return $"VM {name} ({id}) is made. It isn't started.";
            await TaskAsync(run, "Starting it", () => Client.GuestActionAsync(vm, "start", c), c);
            var address = await InstallAgentAsync(run, vm, pick.User, key, ip?.Split('/')[0], c);
            return $"VM {name} ({id}) is running at {address}. The user can sign in as {pick.User}{(own is null ? " only from PDC, as this PC has no SSH key" : " with SSH")}, and run_in_vm works.";
        });
    }

    /// <summary>
    /// Cloud images come without the guest agent. PDC signs in to the new VM once, with a key made for
    /// this, installs it and takes the key out again.
    /// </summary>
    private async Task<string> InstallAgentAsync(McpRun run, Guest vm, string user, (string Private, string Public) key, string? fixedIp, CancellationToken ct)
    {
        McpProblem Left(string why) => new($"The VM is made and running, but {why} So commands can't be run in it yet.");
        run.Say("Waiting for it to start and say what its address is");
        var boot = await world.WatchBootAsync(vm, TimeSpan.FromMinutes(4), ct);
        var m = new DockerMachine { Address = fixedIp ?? boot.Ipv4, User = user, HostKeys = [.. boot.HostKeys], VmId = vm.VmId, Node = vm.Node };
        if (m.Address is null) throw Left("it never got an address. Check that the router hands out addresses (DHCP).");
        run.Say($"Connecting to {m.Address}");
        CommandResult r = new(-1, "", "");
        for (var i = 0; i < 30 && !r.Ok; i++)
        {
            if (i > 0) await Task.Delay(Pause, ct);
            r = await world.SshAsync(m, key.Private, "true", null, TimeSpan.FromSeconds(20), null, ct);
        }
        if (!r.Ok) throw Left($"PDC couldn't connect to it at {m.Address}: {r.Last}.");
        run.Say("Waiting for it to finish setting itself up");
        await world.SshAsync(m, key.Private, "cloud-init status --wait", null, TimeSpan.FromMinutes(5), null, ct);
        run.Say("Installing the guest agent");
        r = await world.SshAsync(m, key.Private, DockerScripts.RunAsRoot, AgentScript(user, key.Public.Split(' ')[1]), TimeSpan.FromMinutes(10), l => run.Line(l), ct);
        if (!r.Ok) throw Left($"installing the guest agent failed: {r.Last}.");
        for (var i = 0; i < 20; i++)
        {
            if (await Client.GetAgentInfoAsync(vm with { Status = "running" }, ct) is not null) return m.Address;
            await Task.Delay(Pause, ct);
        }
        throw Left("the guest agent isn't answering.");
    }

    /// <summary>How long to wait between tries. Tests set it to zero.</summary>
    public TimeSpan Pause { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>How often to read what a script in a VM has printed so far.</summary>
    private static readonly TimeSpan LiveEvery = TimeSpan.FromSeconds(1.5);

    // The key goes whether or not the install worked. Rocky and Alma ship an agent that refuses to run commands.
    internal static string AgentScript(string user, string key) => $$"""
        home=$(getent passwd {{user}} | cut -d: -f6)
        forget() { f="$home/.ssh/authorized_keys"; [ -f "$f" ] || return 0; t=$(mktemp); grep -vF '{{key}}' "$f" > "$t"; cat "$t" > "$f"; rm -f "$t"; }
        trap forget EXIT
        if command -v apt-get > /dev/null; then
          export DEBIAN_FRONTEND=noninteractive
          apt-get -o DPkg::Lock::Timeout=180 update -q && apt-get -o DPkg::Lock::Timeout=180 install -yq qemu-guest-agent || exit 1
        else
          dnf install -yq qemu-guest-agent || exit 1
        fi
        if [ -f /etc/sysconfig/qemu-ga ]; then sed -i -E 's/^(FILTER_RPC_ARGS|BLOCK_RPCS|BLACKLIST_RPC)=/#&/' /etc/sysconfig/qemu-ga; fi
        systemctl enable qemu-guest-agent > /dev/null 2>&1
        systemctl restart qemu-guest-agent || exit 1
        """;

    private async Task<PlannedStep> CreateLxcAsync(ToolArgs a, Future f, CancellationToken ct)
    {
        var name = NewName(a.Str("name")!, f);
        var node = await _look.NodeAsync(a.Str("host"), ct);
        var (cores, memory, disk) = (a.Int("cores") ?? 1, a.Int("memory_mb") ?? 1024, a.Int("disk_gb") ?? 8);
        if (cores > node.MaxCpu && node.MaxCpu > 0) throw new McpProblem($"{node.Name} has {node.MaxCpu} CPU threads, so a container can't have {cores} cores.");
        var (start, boot) = (a.Bool("start") ?? true, a.Bool("start_on_boot") ?? false);
        var storage = await StorageAsync(node.Name, a.Str("storage"), "rootdir", disk, ct);
        var bridge = await BridgeAsync(node.Name, a.Str("bridge"), ct);
        var (ip, gw) = Address(a);

        var want = a.Str("template") ?? "debian-";
        var places = await Client.GetStoragesAsync(node.Name, "vztmpl", ct);
        var here = new List<StorageItem>();
        foreach (var s in places) here.AddRange(await Client.GetStorageContentAsync(node.Name, s.Storage, "vztmpl", ct));
        var found = here.Where(i => i.FileName.Contains(want, StringComparison.OrdinalIgnoreCase)).OrderByDescending(i => i.FileName, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        ApplianceInfo? get = null;
        if (found is null)
        {
            get = (await Client.GetAppliancesAsync(node.Name, ct)).Where(t => t.Section == "system" && t.Template.Contains(want, StringComparison.OrdinalIgnoreCase)).OrderByDescending(t => t.Template, StringComparer.OrdinalIgnoreCase).FirstOrDefault()
                ?? throw new McpProblem($"No container template matches \"{AiText.Line(want)}\". Use list_images to see them.");
            if (places.Count == 0) throw new McpProblem("The host has no storage that can hold container templates.");
        }
        var volume = found?.VolId ?? $"{places.MaxBy(p => p.Avail)!.Storage}:vztmpl/{get!.Template}";
        var file = found?.FileName ?? get!.Template;

        var id = await NextIdAsync(f, ct);
        f.Set(new Guest { Type = GuestType.Lxc, VmId = id, Node = node.Name, Name = name, Status = start ? "running" : "stopped", MaxMem = (long)memory << 20, MaxCpu = cores });
        var own = world.SshKey;
        var spec = new LxcSpec
        {
            VmId = id, Hostname = name, Template = volume, RootStorage = storage.Storage, DiskGb = disk, Cores = cores, MemoryMb = memory, Bridge = bridge,
            Ipv4 = ip ?? "dhcp", Gateway = gw, SshPublicKeys = own, StartAfterCreate = false,
        };
        return new(new("create_container", StepKind.Create, $"container {name}")
        {
            VmId = id, Notes = RoomNotes(node, start ? memory : 0, f),
            Rows =
            [
                Row("Name", name, true), Row("Number", id.ToString(), false), Row("Template", file + (get is null ? "" : ", downloaded first"), a.Has("template")),
                Row("Cores", cores.ToString(), a.Has("cores")), Row("Memory", Size(memory) + $", and {Size(spec.SwapMb)} swap", a.Has("memory_mb")), Row("Disk", $"{disk} GB on {storage.Storage}", a.Has("disk_gb") && a.Has("storage")),
                Row("Network", ip is null ? $"{bridge}, address from DHCP" : $"{bridge}, {ip}, gateway {gw}", a.Has("bridge") || ip is not null),
                Row("Sign in", own is null ? "Only from PDC: this PC has no SSH key" : "User root, with this PC's SSH key", false),
                Row("Kind", "Unprivileged, and can run containers inside it", false),
                Row("Start now", YesNo(start), a.Has("start")), Row("Start with the host", YesNo(boot), a.Has("start_on_boot")),
            ],
        }, ToolGroup.Create, async (run, c) =>
        {
            if (get is not null) await TaskAsync(run, $"Downloading {file}", () => Client.DownloadApplianceAsync(node.Name, volume.Split(':')[0], get.Template, c), c);
            var form = spec.ToParameters();
            form["onboot"] = boot ? "1" : "0";
            await TaskAsync(run, $"Creating container {id}", () => Client.CreateLxcAsync(node.Name, form, c), c);
            await world.RefreshAsync();
            if (!start) return $"Container {name} ({id}) is made. It isn't started.";
            var g = new Guest { Type = GuestType.Lxc, VmId = id, Node = node.Name, Name = name, Status = "running" };
            await TaskAsync(run, "Starting it", () => Client.GuestActionAsync(g, "start", c), c);
            run.Say("Waiting for its address");
            for (var i = 0; i < 10; i++)
            {
                if (await Client.GetGuestIpv4Async(g, c) is [var at, ..]) return $"Container {name} ({id}) is running at {at}.";
                await Task.Delay(Pause, c);
            }
            return $"Container {name} ({id}) is running, but has no address yet.";
        });
    }

    private async Task<PlannedStep> CloneAsync(ToolArgs a, Future f, CancellationToken ct)
    {
        var g = await FindAsync(a, f, ct);
        if (f.New.Contains(g.VmId)) throw new McpProblem($"{g.Name} doesn't exist yet, so it can't be copied in the same job.");
        var name = NewName(a.Str("name")!, f);
        var (linked, start) = (a.Bool("linked") ?? false, a.Bool("start") ?? false);
        if (linked && !g.IsTemplate) throw new McpProblem("Only a template can have linked copies. Leave out \"linked\".");
        if (linked && a.Has("storage")) throw new McpProblem("A linked copy stays on the template's storage. Leave out \"storage\".");
        var storage = a.Str("storage") is { } s ? (await StorageAsync(g.Node, s, g.Type == GuestType.Lxc ? "rootdir" : "images", (int)(g.MaxDisk >> 30), ct)).Storage : null;
        var id = await NextIdAsync(f, ct);
        f.CopyOf[id] = f.CopyOf.GetValueOrDefault(g.VmId, g);
        f.Set(g with { VmId = id, Name = name, IsTemplate = false, Status = start ? "running" : "stopped", Lock = "" });
        return new(new("clone_guest", StepKind.Create, $"{(g.Type == GuestType.Lxc ? "container" : "VM")} {name}")
        {
            VmId = id,
            Rows =
            [
                Row("Name", name, true), Row("Number", id.ToString(), false), Row("Copy of", What(g), true),
                Row("Kind of copy", linked ? "Linked: shares the template's disk" : "Full", a.Has("linked")),
                Row("Disk", linked ? "The template's" : storage ?? "The same storage as the original", storage is not null), Row("Start afterwards", YesNo(start), a.Has("start")),
            ],
        }, ToolGroup.Create, async (run, c) =>
        {
            await TaskAsync(run, $"Copying {What(g)}", () => Client.CloneAsync(g, id, name, !linked, storage: storage, ct: c), c);
            await world.RefreshAsync();
            if (start) await TaskAsync(run, "Starting it", () => Client.GuestActionAsync(g with { VmId = id, Name = name }, "start", c), c);
            return $"{name} ({id}) is made{(start ? " and running" : "")}.";
        });
    }

    // ---------------------------------------------------------------- start, snapshot, back up

    private async Task<PlannedStep> StartAsync(ToolArgs a, Future f, CancellationToken ct)
    {
        var g = await FindAsync(a, f, ct);
        NotTemplate(g, "start");
        if (g.IsRunning) throw new McpProblem($"{g.Name} ({g.VmId}) is already running.");
        f.Set(g with { Status = "running" });
        return new(new("start_guest", StepKind.Start, What(g)) { VmId = g.VmId, Rows = [Row("Memory", $"{McpLook.Gb(g.MaxMem)}", true)] }, ToolGroup.Create, async (run, c) =>
        {
            await TaskAsync(run, $"Starting {What(g)}", () => Client.GuestActionAsync(g, "start", c), c);
            await world.RefreshAsync();
            return $"{g.Name} ({g.VmId}) is started.";
        });
    }

    private async Task<PlannedStep> SnapshotAsync(ToolArgs a, Future f, CancellationToken ct)
    {
        var g = await FindAsync(a, f, ct);
        NotTemplate(g, "take a snapshot of");
        var name = a.Str("name")!;
        if (!SnapshotName().IsMatch(name) || name == "current") throw new McpProblem("A snapshot's name starts with a letter and has 2 to 40 letters, numbers, - and _.");
        if (!f.New.Contains(g.VmId) && (await Client.GetSnapshotsAsync(g, ct)).Any(s => s.Name == name)) throw new McpProblem($"{g.Name} already has a snapshot called {name}.");
        var about = a.Str("description") ?? "";
        return new(new("take_snapshot", StepKind.Create, $"snapshot {name} of {What(g)}")
        {
            VmId = g.VmId, Rows = [Row("Of", What(g), true), Row("Name", name, true), Row("Description", about.Length > 0 ? AiText.Visible(about) : "None", about.Length > 0), Row("Its memory", "Not included", false)],
        }, ToolGroup.Create, async (run, c) =>
        {
            await TaskAsync(run, $"Taking a snapshot of {What(g)}", () => Client.CreateSnapshotAsync(g, name, about, false, c), c);
            await world.RefreshAsync();
            return $"Snapshot {name} of {g.Name} is taken.";
        });
    }

    private async Task<PlannedStep> BackUpAsync(ToolArgs a, Future f, CancellationToken ct)
    {
        var g = await FindAsync(a, f, ct);
        var all = await Client.GetStoragesAsync(g.Node, "backup", ct);
        var s = a.Str("storage") is { } want ? all.FirstOrDefault(x => x.Storage == want) ?? throw new McpProblem($"Storage \"{AiText.Line(want)}\" doesn't take backups. These do: {string.Join(", ", all.Select(x => x.Storage))}.")
            : (await Client.GetBackupJobsAsync(ct)).Where(j => j.Enabled).Select(j => all.FirstOrDefault(x => x.Storage == j.Storage)).FirstOrDefault(x => x is not null) ?? all.MaxBy(x => x.Avail) ?? throw new McpProblem("No storage takes backups.");
        return new(new("back_up_guest", StepKind.Create, $"backup of {What(g)}") { VmId = g.VmId, Rows = [Row("Of", What(g), true), Row("To", s.Storage, a.Has("storage")), Row("While it runs", "Yes, from a snapshot", false)] }, ToolGroup.Create, async (run, c) =>
        {
            await TaskAsync(run, $"Backing up {What(g)}", () => Client.BackupNowAsync(g.Node, [g.VmId], s.Storage, notesTemplate: "{{guestname}}", ct: c), c);
            return $"{g.Name} is backed up to {s.Storage}.";
        });
    }

    // ---------------------------------------------------------------- change

    private async Task<PlannedStep> ChangeAsync(ToolArgs a, Future f, CancellationToken ct)
    {
        var g = await FindAsync(a, f, ct);
        Existing(f, g);
        if (world.DockerMachineIn(g.VmId) is not null && (a.Has("cores") || a.Has("memory_mb") || a.Has("notes")))
            throw new McpProblem("PDC looks after this Docker machine's size and notes itself. The user can change its size on the Docker page.");
        var cfg = await Client.GetConfigAsync(g, ct);
        var (rows, set) = (new List<ShownRow>(), new Dictionary<string, string?>());
        void Change(string label, string key, string value, string shown, string now, bool secret = false)
        {
            if (cfg.GetValueOrDefault(key, "") == value || shown == now) return;
            rows.Add(new(label, shown, now, Private: secret));
            set[key] = value;
        }
        var lxc = g.Type == GuestType.Lxc;
        if (a.Str("name") is { } name && !name.Equals(g.Name, StringComparison.Ordinal))
        {
            if (!name.Equals(g.Name, StringComparison.OrdinalIgnoreCase)) NewName(name, f);
            Change("Name", lxc ? "hostname" : "name", name, name, g.Name);
        }
        if (a.Int("cores") is { } cores)
        {
            var node = await _look.NodeAsync(g.Node, ct);
            if (cores > node.MaxCpu && node.MaxCpu > 0) throw new McpProblem($"{node.Name} has {node.MaxCpu} CPU threads.");
            if (cfg.ContainsKey("vcpus")) throw new McpProblem("This VM uses hot-plugged CPUs, so the user has to change its cores in PDC.");
            var sockets = int.TryParse(cfg.GetValueOrDefault("sockets"), out var sk) && sk > 1 ? $" (in each of {sk} sockets)" : "";
            Change("Cores", "cores", cores.ToString(), cores + sockets, cfg.GetValueOrDefault("cores", lxc ? "All of the host's" : "1") + sockets);
        }
        if (a.Int("memory_mb") is { } mem)
        {
            var now = int.TryParse(cfg.GetValueOrDefault("memory", "512").Replace("current=", "").Split(',')[0], out var was) ? was : 512;
            if (int.TryParse(cfg.GetValueOrDefault("balloon"), out var least) && least > mem) throw new McpProblem($"Its smallest memory is set to {Size(least)}, so it can't have less.");
            Change("Memory", "memory", mem.ToString(), Size(mem), Size(now));
        }
        if (a.Bool("start_on_boot") is { } boot) Change("Start with the host", "onboot", boot ? "1" : "0", YesNo(boot), YesNo(cfg.GetValueOrDefault("onboot") == "1"));
        if (a.Has("notes")) { var n = a.Raw("notes") ?? ""; Change("Notes", "description", n, n.Trim().Length > 0 ? AiText.Visible(n) : "None", cfg.GetValueOrDefault("description")?.TrimEnd() is { Length: > 0 } old ? AiText.Visible(old) : "None", secret: true); }
        if (a.Has("tags"))
        {
            var tags = (a.Str("tags") ?? "").ToLowerInvariant().Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();
            if (tags.FirstOrDefault(t => !Tag().IsMatch(t)) is { } bad) throw new McpProblem($"\"{AiText.Line(bad)}\" can't be a tag.");
            Change("Tags", "tags", string.Join(';', tags), tags.Count > 0 ? string.Join(", ", tags) : "None", cfg.GetValueOrDefault("tags") is { Length: > 0 } t0 ? t0.Replace(";", ", ") : "None");
        }
        if (rows.Count == 0) throw new McpProblem($"{g.Name} ({g.VmId}) is already like that, so there's nothing to change.");
        foreach (var k in set.Where(kv => kv.Value == "").Select(kv => kv.Key).ToList()) { set.Remove(k); set["delete"] = set.TryGetValue("delete", out var d) ? $"{d},{k}" : k; }
        // PVE refuses the change if someone else got there first.
        if (cfg.GetValueOrDefault("digest") is { Length: > 0 } digest) set["digest"] = digest;
        return new(new("change_guest", StepKind.Change, What(g)) { Rows = rows, VmId = g.VmId, Notes = g.IsRunning && rows.Any(r => r.Label is "Cores" or "Memory") ? ["It's running, so some of this may only take effect after a restart."] : [] }, ToolGroup.Change, async (run, c) =>
        {
            run.Say($"Changing {What(g)}");
            await Client.SetConfigAsync(g, set, c);
            await world.RefreshAsync();
            var left = g.IsRunning ? (await Client.GetPendingAsync(g, c)).Select(p => p.Key).Where(set.ContainsKey).ToList() : [];
            return $"{g.Name} is changed." + (left.Count > 0 ? $" It needs a restart for: {string.Join(", ", left)}." : "");
        });
    }

    private async Task<PlannedStep> GrowAsync(ToolArgs a, Future f, CancellationToken ct)
    {
        var g = await FindAsync(a, f, ct);
        Existing(f, g);
        if (world.DockerMachineIn(g.VmId) is not null) throw new McpProblem("The user can make the Docker machine's disk bigger on PDC's Docker page, which also makes Linux use the space.");
        var cfg = await Client.GetConfigAsync(g, ct);
        var disks = Hardware.Devices(g.Type, cfg).Where(d => d.Kind is HwKind.Disk or HwKind.RootFs or HwKind.MountPoint && !d.IsBindMount && DockerSetup.SizeGb(d.Value) is not null).ToList();
        var disk = a.Str("disk") is { } k ? disks.FirstOrDefault(d => d.Key == k) : disks.FirstOrDefault(d => d.Key == "rootfs" || cfg.GetValueOrDefault("boot", "").Contains("order=" + d.Key, StringComparison.Ordinal)) ?? disks.FirstOrDefault();
        if (disk is null) throw new McpProblem(disks.Count == 0 ? "It has no disk that can grow." : $"It has no such disk. It has: {string.Join(", ", disks.Select(d => d.Key))}.");
        var (now, add) = (DockerSetup.SizeGb(disk.Value)!.Value, a.Int("add_gb")!.Value);
        var room = (await Client.GetStoragesAsync(g.Node, ct: ct)).FirstOrDefault(s => s.Storage == disk.Storage);
        if (room is not null && room.Avail >> 30 < add) throw new McpProblem($"{room.Storage} only has {McpLook.Gb(room.Avail)} free.");
        return new(new("grow_disk", StepKind.Change, What(g))
        {
            VmId = g.VmId, Rows = [new($"Disk {disk.Key} on {disk.Storage}", $"{now + add:0.##} GB", $"{now:0.##} GB", Chosen: !a.Has("disk"))], Warnings = ["A disk can't be made smaller again."],
            Notes = g.Type == GuestType.Qemu ? ["The system inside the VM may need to be told to use the new space."] : [],
        }, ToolGroup.Change, async (run, c) =>
        {
            run.Say($"Growing {disk.Key} of {What(g)}");
            await Client.ResizeDiskAsync(g, disk.Key, $"+{add}G", c);
            await world.RefreshAsync();
            return $"{disk.Key} of {g.Name} is now {now + add:0.##} GB." + (g.Type == GuestType.Qemu ? " Its partition may still need growing inside the VM." : "");
        });
    }

    private async Task<PlannedStep> StopAsync(string tool, ToolArgs a, Future f, CancellationToken ct)
    {
        var g = await FindAsync(a, f, ct);
        if (!g.IsRunning) throw new McpProblem($"{g.Name} ({g.VmId}) isn't running.");
        var restart = tool == "restart_guest";
        var force = !restart && a.Bool("force") == true;
        if (!restart) f.Set(g with { Status = "stopped" });
        var warnings = new List<string>();
        if (force) warnings.Add("Cuts its power without shutting down, which can lose data.");
        if (world.DockerMachineIn(g.VmId) is not null) warnings.Add("This is the Docker machine: every container on it stops too.");
        return new(new(tool, restart ? StepKind.Change : StepKind.Stop, (restart ? "restart of " : "") + What(g)) { VmId = g.VmId, Rows = [Row("How", restart ? "Shuts down and starts again" : force ? "Power off" : "Shuts down properly", restart || a.Has("force"))], Warnings = warnings }, ToolGroup.Change, async (run, c) =>
        {
            await TaskAsync(run, $"{(restart ? "Restarting" : force ? "Stopping" : "Shutting down")} {What(g)}", () => Client.GuestActionAsync(g, restart ? "reboot" : force ? "stop" : "shutdown", c), c);
            await world.RefreshAsync();
            return $"{g.Name} ({g.VmId}) is {(restart ? "restarted" : "stopped")}.";
        });
    }

    // ---------------------------------------------------------------- delete, roll back

    private async Task<PlannedStep> DeleteAsync(ToolArgs a, Future f, CancellationToken ct)
    {
        var g = await FindAsync(a, f, ct);
        Existing(f, g);
        var cfg = await Client.GetConfigAsync(g, ct);
        if (cfg.GetValueOrDefault("protection") == "1") throw new McpProblem($"{g.Name} is protected against deleting. Only the user can turn that off.");
        var disks = Hardware.Devices(g.Type, cfg).Where(d => d.Kind is HwKind.Disk or HwKind.RootFs or HwKind.MountPoint or HwKind.Unused && !d.IsBindMount).ToList();
        var snaps = await Client.GetSnapshotsAsync(g, ct);
        var backup = await _look.LastBackupAsync(g, ct);
        var warnings = new List<string>();
        if (backup is null) warnings.Add("There's no backup of it. This can't be undone.");
        if (g.IsRunning) warnings.Add("It's running. Its power is cut first.");
        if (world.DockerMachineIn(g.VmId) is { } m) warnings.Add($"This is your Docker machine {m}. Everything in it goes: containers, stacks and their data.");
        f.Guests.RemoveAll(x => x.VmId == g.VmId);
        return new(new("delete_guest", StepKind.Delete, What(g))
        {
            VmId = g.VmId, Warnings = warnings,
            Rows =
            [
                Row("Disks deleted", disks.Count > 0 ? string.Join("\n", disks.Select(d => $"{d.Key}: {d.Volume}{(DockerSetup.SizeGb(d.Value) is { } gb ? $", {gb:0.##} GB" : "")}")) : "None", true),
                Row("Snapshots deleted", snaps.Count > 0 ? string.Join(", ", snaps.Select(s => s.Name)) : "None", true),
                Row("Backups", backup is null ? "None" : $"Kept. The newest is from {backup.Created:d MMM yyyy HH:mm}, on {backup.Storage}", true), Row("Backup jobs", "It's taken out of them", true),
            ],
        }, ToolGroup.Delete, async (run, c) =>
        {
            if ((await Client.GetGuestStatusAsync(g, c)).Status != "stopped") await TaskAsync(run, $"Stopping {What(g)}", () => Client.GuestActionAsync(g, "stop", c), c);
            await TaskAsync(run, $"Deleting {What(g)}", () => Client.DeleteGuestAsync(g, ct: c), c);
            await world.RefreshAsync();
            return $"{g.Name} ({g.VmId}) is deleted.";
        });
    }

    private async Task<PlannedStep> RollBackAsync(ToolArgs a, Future f, CancellationToken ct)
    {
        var g = await FindAsync(a, f, ct);
        Existing(f, g);
        var snaps = await Client.GetSnapshotsAsync(g, ct);
        var s = snaps.FirstOrDefault(x => x.Name == a.Str("snapshot")) ?? throw new McpProblem(snaps.Count == 0 ? $"{g.Name} has no snapshots." : $"{g.Name} has no such snapshot. It has: {string.Join(", ", snaps.Select(x => x.Name))}.");
        var taken = s.SnapTime is { } t ? DateTimeOffset.FromUnixTimeSeconds(t).LocalDateTime.ToString("d MMM yyyy HH:mm") : "an unknown time";
        f.Set(g with { Status = "stopped" });
        return new(new("roll_back", StepKind.Delete, $"everything since {s.Name} in {What(g)}")
        {
            VmId = g.VmId, Warnings = [$"Everything that changed in it since {taken} is lost.", .. g.IsRunning ? new[] { "It's running. It stops, and may need starting again." } : []],
            Rows = [Row("Goes back to", $"{s.Name}, taken {taken}", true), Row("Its description", s.Description.Trim().Length > 0 ? AiText.Visible(s.Description.Trim()) : "None", true)],
        }, ToolGroup.Delete, async (run, c) =>
        {
            await TaskAsync(run, $"Rolling back {What(g)}", () => Client.RollbackSnapshotAsync(g, s.Name, c), c);
            await world.RefreshAsync();
            return $"{g.Name} is back to {s.Name}. It's now {(await Client.GetGuestStatusAsync(g, c)).Status}.";
        });
    }

    // ---------------------------------------------------------------- run

    private static bool AgentOn(IReadOnlyDictionary<string, string> cfg) =>
        cfg.GetValueOrDefault("agent", "").Split(',').Any(x => x.Trim() is "1" or "enabled=1");

    /// <summary>An earlier step may have only just started it, and it takes a while to get going.</summary>
    private async Task WaitForAgentAsync(McpRun run, Guest g, CancellationToken ct)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 100 && waited.Elapsed < TimeSpan.FromMinutes(5); i++)
        {
            if (await Client.GetAgentInfoAsync(g with { Status = "running" }, ct) is not null) return;
            run.Say($"Waiting for {What(g)} to be ready");
            await Task.Delay(Pause, ct);
        }
        throw new McpProblem($"The guest agent in {g.Name} didn't answer within 5 minutes, so the script wasn't run. Either it's still starting, or the user needs to install qemu-guest-agent in it.");
    }

    private async Task<PlannedStep> RunInAsync(string tool, ToolArgs a, Future f, CancellationToken ct)
    {
        var g = await FindAsync(a, f, ct);
        var lxc = tool == "run_in_container";
        if (lxc != (g.Type == GuestType.Lxc)) throw new McpProblem(lxc ? $"{g.Name} is a VM. Use run_in_vm." : $"{g.Name} is an LXC container. Use run_in_container.");
        if (!g.IsRunning) throw new McpProblem($"{g.Name} isn't running. Start it first, or put start_guest before this in a job.");
        if (lxc && !Client.HasRootShell) throw new McpProblem("Running commands in a container goes through the host's shell, which PDC can only do when it's signed in as root@pam.");
        var script = a.Raw("script")!;
        if (script.Length > 60_000) throw new McpProblem("That script is too long. Keep it under 60,000 characters.");
        var minutes = a.Int("timeout_minutes") ?? 10;
        var windows = false;
        // One that an earlier step makes from an image is Linux and gets the agent. A copy is like what it was copied from.
        var like = f.New.Contains(g.VmId) ? f.CopyOf.GetValueOrDefault(g.VmId) : g;
        if (!lxc && like is not null)
        {
            var cfg = await Client.GetConfigAsync(like, ct);
            windows = cfg.GetValueOrDefault("ostype", "").StartsWith('w');
            // While it's off nothing can answer, so all there is to go on is its settings. The step waits for the agent.
            // The same goes for one that has only just started.
            var up = f.On.Contains(g.VmId) && !(g.Uptime is > 0 and < 300 && AgentOn(cfg));
            if (!up)
            {
                if (!AgentOn(cfg)) throw new McpProblem($"The guest agent is turned off in the settings of {like.Name}, so PDC can't run anything in {(like == g ? "it" : "a copy of it")}. The user needs to turn it on under Options and have qemu-guest-agent installed in it.");
            }
            else if (await Client.GetAgentInfoAsync(g, ct) is null) throw new McpProblem($"The guest agent in {g.Name} isn't answering, so PDC can't run anything in it. The user needs to install qemu-guest-agent in it first.");
        }
        return new(new(tool, StepKind.Run, $"a script in {What(g)}")
        {
            VmId = g.VmId, Texts = [new("The script", AiText.Visible(script), Private: false)],
            Rows = [Row("Runs as", windows ? "SYSTEM, in PowerShell" : "root", true), Row("Given up on after", $"{minutes} minute{(minutes == 1 ? "" : "s")}", a.Has("timeout_minutes")), Row("What it prints", "Shown here, and goes to the AI", true)],
        }, ToolGroup.Run, async (run, c) =>
        {
            if (!lxc) await WaitForAgentAsync(run, g, c);
            run.Say($"Running the script in {What(g)}{(windows ? ". Windows only sends what it prints at the end" : "")}");
            var patience = TimeSpan.FromMinutes(minutes);
            int? code;
            string said;
            if (lxc) (code, said) = await world.RunInLxcAsync(g, script, patience, run.Printed, c);
            else
            {
                var r = windows ? await Client.AgentExecAsync(g, ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", script], patience, c)
                    : await VmRun.RunAsync(Client, g, script, patience, run.Printed, LiveEvery, c);
                (code, said) = (r.Exited ? r.ExitCode ?? 0 : null, (r.Output + (r.Error.Trim().Length > 0 ? "\n" + r.Error : "") + (r.Truncated ? "\n(there was more)" : "")).Trim());
            }
            if (said.Length > 0) run.Printed(said);
            if (code is null) throw new McpProblem($"The script was still going after {minutes} minutes, so PDC stopped waiting. It may still be running.", McpLook.Log(said));
            return code == 0 ? $"It worked. {McpLook.Log(said)}" : throw new McpProblem($"The script ended with exit code {code}.", McpLook.Log(said));
        });
    }
}
