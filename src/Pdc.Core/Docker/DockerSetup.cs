using Pdc.Core.Api;
using Pdc.Core.Models;

namespace Pdc.Core.Docker;

/// <summary>The parts of setup that touch this PC or the new VM rather than the PVE API.</summary>
public interface IDockerSetupHost
{
    /// <summary>Makes a key, keeps the private half safe and returns the public half.</summary>
    Task<string> MakeKeyAsync(DockerMachine m);
    /// <summary>Saves progress.</summary>
    void Save(DockerMachine m);
    Task<CloudBootOutput> WatchBootAsync(Guest vm, TimeSpan patience, CancellationToken ct);
    Task<CommandResult> RunAsync(DockerMachine m, string command, string? input, TimeSpan patience, Action<string>? onLine, CancellationToken ct);
}

/// <summary>Setup stopped for a reason worth telling the user in these words.</summary>
public sealed class DockerSetupException(string message) : Exception(message);

/// <summary>
/// One-click setup: makes a Debian VM, installs Docker in it and joins it to a backup job. Every step
/// looks at what's already there, so setup can be stopped, fail, or lose PDC at any point, and then be
/// run again from the step it was on.
/// </summary>
public sealed class DockerSetup(PveClient client, DockerMachine m, IDockerSetupHost host)
{
    public static readonly IReadOnlyList<string> Steps =
        ["Private key", "Debian 13", "Create and start the VM", "Find its address", "Install Docker", "Test container", "Backups"];

    /// <summary>Raised when a step starts, ends or has something new to say.</summary>
    public event Action? Changed;
    public event Action<string>? Line;

    public int Current { get; private set; } = -1;
    public string Doing { get; private set; } = "";

    /// <summary>How long to wait between tries. Tests set it to zero.</summary>
    public TimeSpan Pause { get; init; } = TimeSpan.FromSeconds(3);

    private DockerSetupOptions O => m.Setup;
    private Guest Vm => new() { Type = GuestType.Qemu, VmId = m.VmId, Node = O.Node, Name = O.Name };

    public async Task RunAsync(CancellationToken ct = default)
    {
        Func<CancellationToken, Task>[] work = [KeyAsync, ImageAsync, VmAsync, AddressAsync, InstallAsync, TestAsync, BackupAsync];
        if (m.PendingTask is { } left)
        {
            // Let whatever was going on when PDC closed finish, whichever way it goes.
            try { await client.WaitForTaskAsync(PveClient.NodeFromUpid(left), left, ct: ct); } catch (PveApiException) { }
            m.PendingTask = null;
        }
        for (var i = m.StepsDone; i < work.Length; i++)
        {
            Current = i;
            Say(Steps[i]);
            await work[i](ct);
            m.StepsDone = i + 1;
            host.Save(m);
            Changed?.Invoke();
        }
        Current = -1;
        m.Ready = true;
        host.Save(m);
        Changed?.Invoke();
    }

    private void Say(string doing) { Doing = doing; Line?.Invoke(doing); Changed?.Invoke(); }

    private async Task TaskAsync(string what, Func<Task<string>> start, CancellationToken ct)
    {
        Say(what);
        var upid = await start();
        if (string.IsNullOrEmpty(upid)) return;
        m.PendingTask = upid;
        host.Save(m);
        var s = await client.WaitForTaskAsync(PveClient.NodeFromUpid(upid), upid, ct: ct);
        m.PendingTask = null;
        host.Save(m);
        // A task that ends with "WARNINGS: 1" did its job.
        if (!s.Succeeded && s.ExitStatus?.StartsWith("WARNINGS", StringComparison.Ordinal) != true)
            throw new DockerSetupException($"{what}: {s.ExitStatus ?? "it failed without saying why"}");
    }

    // ---------------------------------------------------------------- 1. key

    private async Task KeyAsync(CancellationToken ct)
    {
        if (m.PublicKey.Length == 0) m.PublicKey = await host.MakeKeyAsync(m);
    }

    // ---------------------------------------------------------------- 2. image

    private static CloudImage Image => CloudInit.Images[0];
    private string ImageVolume => $"{O.ImageStorage}:import/{Image.FileName}";

    private async Task ImageAsync(CancellationToken ct)
    {
        var ready = await client.GetStoragesAsync(O.Node, "import", ct);
        if (ready.All(s => s.Storage != O.ImageStorage))
        {
            if (!O.EnableImport) throw new DockerSetupException($"Storage \"{O.ImageStorage}\" doesn't accept disk images. Turn on its \"Import\" content type.");
            Say($"Letting {O.ImageStorage} hold disk images");
            var path = $"storage/{PveClient.Seg(O.ImageStorage)}";
            var content = (await client.GetObjectAsync(path, ct: ct)).GetValueOrDefault("content", "");
            if (!content.Split(',').Contains("import"))
                await client.PutAsync(path, new Dictionary<string, string?> { ["content"] = content.Length > 0 ? content + ",import" : "import" }, ct);
        }
        if ((await client.GetStorageContentAsync(O.Node, O.ImageStorage, "import", ct)).Any(i => i.VolId == ImageVolume)) return;
        await TaskAsync($"Downloading {Image.Name}", () => client.DownloadUrlAsync(O.Node, O.ImageStorage, "import", Image.Url, Image.FileName, ct: ct), ct);
    }

    // ---------------------------------------------------------------- 3. VM

    /// <summary>The VM's settings if it exists and is ours, otherwise null.</summary>
    private async Task<Dictionary<string, string>?> OursAsync(CancellationToken ct)
    {
        if (m.VmId == 0 || (await client.GetGuestsAsync(ct)).All(g => g.VmId != m.VmId)) return null;
        var cfg = await client.GetConfigAsync(Vm, ct);
        return cfg.GetValueOrDefault("description")?.Contains(m.Note, StringComparison.Ordinal) == true ? cfg : null;
    }

    private async Task VmAsync(CancellationToken ct)
    {
        var cfg = await OursAsync(ct);
        if (cfg is null)
        {
            var id = await client.GetNextIdAsync(ct);
            var hostCores = (await client.GetNodesAsync(ct)).FirstOrDefault(n => n.Name == O.Node)?.MaxCpu ?? O.Cores;
            m.VmId = id;
            m.Node = O.Node;
            m.Name = O.Name;
            host.Save(m); // before creating it, so a crash can't leave a VM nobody remembers
            await TaskAsync($"Creating VM {id}", () => client.CreateQemuAsync(O.Node, Form(id, hostCores), ct), ct);
            cfg = await client.GetConfigAsync(Vm, ct);
        }
        if (SizeGb(cfg.GetValueOrDefault("scsi0")) is { } size && size < O.DiskGb)
        {
            Say($"Making its disk {O.DiskGb} GB");
            await client.ResizeDiskAsync(Vm, "scsi0", $"{O.DiskGb}G", ct);
        }
        if ((await client.GetGuestStatusAsync(Vm, ct)).Status != "running")
            await TaskAsync("Starting it", () => client.GuestActionAsync(Vm, "start", ct), ct);
    }

    internal Dictionary<string, string?> Form(int id, int hostCores)
    {
        var fixedIp = !string.IsNullOrWhiteSpace(O.StaticAddress);
        var form = CloudInit.VmFromImage(id, O.Name, ImageVolume, O.Storage, Math.Max(hostCores, O.Cores), O.MemoryGb * 1024, O.Bridge,
            DockerMachine.UserName, m.PublicKey, fixedIp ? CloudInit.IpConfig(O.StaticAddress, O.Gateway, null, null) : "ip=dhcp");
        // "cores" is the most it can ever have and "vcpus" what it has now: that's how PVE adds cores live.
        form["vcpus"] = O.Cores.ToString();
        form["numa"] = "1"; // needed to add memory live
        form["hotplug"] = "disk,network,usb,memory,cpu";
        form["balloon"] = "0";
        form["onboot"] = O.StartOnBoot ? "1" : "0";
        form["description"] = $"Runs Docker. PDC made this VM and manages it.\n\n{m.Note}";
        if (!string.IsNullOrEmpty(O.DataStorage) && O.DataGb > 0)
            form["scsi1"] = $"{O.DataStorage}:{O.DataGb},discard=on,iothread=1" + (O.BackUpData ? "" : ",backup=0");
        return form;
    }

    internal static double? SizeGb(string? disk)
    {
        var s = disk?.Split(',').FirstOrDefault(p => p.StartsWith("size=", StringComparison.Ordinal))?[5..];
        if (string.IsNullOrEmpty(s) || !double.TryParse(s[..^1], System.Globalization.CultureInfo.InvariantCulture, out var n)) return null;
        return s[^1] switch { 'T' => n * 1024, 'G' => n, 'M' => n / 1024, 'K' => n / 1048576, _ => null };
    }

    // ---------------------------------------------------------------- 4. address

    private async Task AddressAsync(CancellationToken ct)
    {
        var fixedIp = O.StaticAddress is { Length: > 0 } a ? a.Split('/')[0].Trim() : null;
        m.Address = fixedIp ?? m.Address;
        if (m.Address is null || m.HostKeys.Count == 0)
        {
            // It says its address once, while starting. If that was missed before, start it again.
            for (var go = m.AddressMissed ? 1 : 0; go < 2; go++)
            {
                if (go == 1) await TaskAsync("Restarting it to read its address", () => client.GuestActionAsync(Vm, "reset", ct), ct);
                Say("Waiting for it to start and say what its address is");
                var boot = await host.WatchBootAsync(Vm, TimeSpan.FromMinutes(3), ct);
                if (boot.HostKeys.Count > 0) m.HostKeys = [.. boot.HostKeys];
                m.Address = fixedIp ?? boot.Ipv4 ?? m.Address;
                if (m.Address is not null) break;
                m.AddressMissed = true;
                host.Save(m);
            }
            if (m.Address is null)
                throw new DockerSetupException("The VM started but never got an address. Check that your router hands out addresses (DHCP) on this network, or delete the VM and set a fixed address.");
            host.Save(m);
        }
        Say($"Connecting to {m.Address}");
        CommandResult r = new(-1, "", "");
        for (var i = 0; i < 30 && !r.Ok; i++)
        {
            if (i > 0) await Task.Delay(Pause, ct);
            r = await host.RunAsync(m, "true", null, TimeSpan.FromSeconds(20), null, ct);
        }
        if (!r.Ok) throw new DockerSetupException($"Couldn't connect to the VM at {m.Address}: {r.Last}");
    }

    // ---------------------------------------------------------------- 5 and 6. Docker

    private async Task InstallAsync(CancellationToken ct)
    {
        Say("Waiting for Debian to finish starting");
        await host.RunAsync(m, "cloud-init status --wait", null, TimeSpan.FromMinutes(5), null, ct);
        Say("Installing Docker, Compose and the guest agent");
        var r = await host.RunAsync(m, DockerScripts.RunAsRoot, DockerScripts.Install(O.DataGb > 0), TimeSpan.FromMinutes(20), l => Line?.Invoke(l), ct);
        if (!r.Ok) throw new DockerSetupException($"Installing Docker stopped: {r.Last}");
    }

    private async Task TestAsync(CancellationToken ct)
    {
        Say("Running a test container");
        var r = await host.RunAsync(m, "docker run --rm hello-world && docker image rm hello-world", null, TimeSpan.FromMinutes(3), l => Line?.Invoke(l), ct);
        if (!r.Ok) throw new DockerSetupException($"Docker is installed, but the test container didn't run: {r.Last}");
    }

    // ---------------------------------------------------------------- 7. backups

    private async Task BackupAsync(CancellationToken ct)
    {
        Say(O.Backup.Length > 0 ? "Adding it to your backups" : "Skipping backups, as you chose");
        m.BackupNote = await BackupChoice.ApplyAsync(client, O.Backup, m.VmId, ct);
    }

    // ---------------------------------------------------------------- undo

    /// <summary>Deletes the VM, only if it carries this machine's mark. Returns false if there was none.</summary>
    public async Task<bool> DeleteVmAsync(CancellationToken ct = default)
    {
        if (await OursAsync(ct) is null) return false;
        if ((await client.GetGuestStatusAsync(Vm, ct)).Status != "stopped")
            await TaskAsync("Stopping the VM", () => client.GuestActionAsync(Vm, "stop", ct), ct);
        await TaskAsync("Deleting the VM", () => client.DeleteGuestAsync(Vm, ct: ct), ct);
        return true;
    }
}
