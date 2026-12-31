using System.Net;
using System.Text;
using Pdc.Core.Api;
using Pdc.Core.Docker;
using Pdc.Core.Models;

namespace Pdc.Core.Tests;

public class DockerSetupTests
{
    private const string Api = "/api2/json/";
    private const string Upid = "UPID:pve1:0001:0002:0003:x:105:root@pam:";

    /// <summary>A small PVE that remembers whether the VM exists and runs.</summary>
    private sealed class World : IDockerSetupHost
    {
        public readonly FakeHandler H = new();
        public readonly PveClient Client;
        public bool Exists, Running;
        public string Note = "";
        public string Size = "3G";
        public string TaskResult = "OK";
        public int Boots, Saves;
        public string? BootIp = "192.168.1.45";
        public List<string> Commands = [];
        public Func<string, CommandResult> Answer = _ => new(0, "", "");

        public World()
        {
            H.On("POST", Api + "access/ticket", """{"data":{"ticket":"PVE:root@pam:1","CSRFPreventionToken":"csrf","username":"root@pam"}}""");
            H.On("GET", Api + "nodes/pve1/storage", """{"data":[{"storage":"local","type":"dir","content":"import","avail":1,"total":2}]}""");
            H.On("GET", Api + "nodes/pve1/storage/local/content", """{"data":[]}""");
            H.On("POST", Api + "nodes/pve1/storage/local/download-url", $$"""{"data":"{{Upid}}"}""");
            H.On("GET", Api + "nodes", """{"data":[{"node":"pve1","status":"online","maxcpu":4}]}""");
            H.On("GET", Api + "cluster/nextid", """{"data":"105"}""");
            H.On("GET", Api + "cluster/resources", _ => (HttpStatusCode.OK, Exists
                ? """{"data":[{"type":"qemu","vmid":105,"node":"pve1","name":"docker","status":"running"}]}""" : """{"data":[]}"""));
            H.On("POST", Api + "nodes/pve1/qemu", _ => { Exists = true; return (HttpStatusCode.OK, $$"""{"data":"{{Upid}}"}"""); });
            H.On("GET", Api + "nodes/pve1/qemu/105/config", _ => (HttpStatusCode.OK,
                System.Text.Json.JsonSerializer.Serialize(new { data = new { description = Note, scsi0 = "x:vm-105-disk-0,size=" + Size } })));
            H.On("PUT", Api + "nodes/pve1/qemu/105/resize", _ => { Size = "40G"; return (HttpStatusCode.OK, """{"data":null}"""); });
            H.On("GET", Api + "nodes/pve1/qemu/105/status/current", _ => (HttpStatusCode.OK, $$"""{"data":{"status":"{{(Running ? "running" : "stopped")}}"} }"""));
            foreach (var a in new[] { "start", "reset", "stop" })
                H.On("POST", Api + "nodes/pve1/qemu/105/status/" + a, _ => { Running = a != "stop"; return (HttpStatusCode.OK, $$"""{"data":"{{Upid}}"}"""); });
            H.On("DELETE", Api + "nodes/pve1/qemu/105", _ => { Exists = false; return (HttpStatusCode.OK, $$"""{"data":"{{Upid}}"}"""); });
            H.On("GET", Api + $"nodes/pve1/tasks/{Uri.EscapeDataString(Upid)}/status", _ => (HttpStatusCode.OK, $$"""{"data":{"status":"stopped","exitstatus":"{{TaskResult}}"} }"""));
            H.On("GET", Api + "cluster/backup", """{"data":[{"id":"nightly","enabled":1,"schedule":"02:00","storage":"nas","vmid":"100,101"}]}""");
            H.On("PUT", Api + "cluster/backup/nightly", """{"data":null}""");
            Client = new PveClient(new ServerProfile { Host = "pve.lan", User = "root", Realm = "pam" }, H);
            Client.LoginAsync("pw").GetAwaiter().GetResult();
        }

        public Task<string> MakeKeyAsync(DockerMachine m) => Task.FromResult("ssh-ed25519 AAAA PDC");
        public void Save(DockerMachine m) { Saves++; if (m.VmId > 0) Note = m.Note; }
        public Task<CloudBootOutput> WatchBootAsync(Guest vm, TimeSpan patience, CancellationToken ct)
        {
            Boots++;
            var b = new CloudBootOutput();
            if (BootIp is not null) b.Saw(Encoding.UTF8.GetBytes($"ci-info: | ens18 | True | {BootIp} | 255.255.255.0 | global | x |\r\nssh-ed25519 AAAAhost root@docker\r\n"));
            return Task.FromResult(b);
        }
        public Task<CommandResult> RunAsync(DockerMachine m, string command, string? input, TimeSpan patience, Action<string>? onLine, CancellationToken ct)
        {
            Commands.Add(command);
            return Task.FromResult(Answer(command));
        }
        public string? Body(string method, string path) => H.Requests.LastOrDefault(r => r.Request.Method.Method == method && r.Request.RequestUri!.AbsolutePath == Api + path).Body;
        public int Count(string method, string path) => H.Requests.Count(r => r.Request.Method.Method == method && r.Request.RequestUri!.AbsolutePath == Api + path);
    }

    private static DockerMachine Machine() => new()
    {
        Setup = new DockerSetupOptions { Node = "pve1", Storage = "fast", ImageStorage = "local", Backup = "job:nightly" },
    };

    private static DockerSetup Setup(World w, DockerMachine m) => new(w.Client, m, w) { Pause = TimeSpan.Zero };
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Goes_from_nothing_to_ready()
    {
        var (w, m) = (new World(), Machine());
        await Setup(w, m).RunAsync(Ct);

        Assert.True(m.Ready);
        Assert.Equal(DockerSetup.Steps.Count, m.StepsDone);
        Assert.Equal("192.168.1.45", m.Address);
        Assert.Equal(["ssh-ed25519 AAAAhost"], m.HostKeys);
        var form = Uri.UnescapeDataString(w.Body("POST", "nodes/pve1/qemu")!);
        Assert.Contains("vcpus=2", form);
        Assert.Contains("cores=4", form); // room to add cores live, up to what the host has
        Assert.Contains("memory=4096", form);
        Assert.Contains("onboot=1", form);
        Assert.Contains(m.Id, form);
        Assert.Contains("100,101,105", Uri.UnescapeDataString(w.Body("PUT", "cluster/backup/nightly")!));
        Assert.Contains("02:00 to nas", m.BackupNote);
    }

    [Fact]
    public async Task Carries_on_from_the_step_that_failed_without_making_a_second_VM()
    {
        var (w, m) = (new World(), Machine());
        w.Answer = c => c.StartsWith("sudo") ? new(100, "", "E: no network\n") : new(0, "", "");
        var ex = await Assert.ThrowsAsync<DockerSetupException>(() => Setup(w, m).RunAsync(Ct));
        Assert.Contains("no network", ex.Message);
        Assert.Equal(4, m.StepsDone);
        Assert.False(m.Ready);

        w.Answer = _ => new(0, "", "");
        await Setup(w, m).RunAsync(Ct);
        Assert.True(m.Ready);
        Assert.Equal(1, w.Count("POST", "nodes/pve1/qemu"));
        Assert.Equal(1, w.Boots);
    }

    [Fact]
    public async Task Interrupted_while_creating_reuses_the_VM_it_made()
    {
        var (w, m) = (new World { Exists = true }, Machine());
        (m.VmId, m.StepsDone, w.Note) = (105, 2, m.Note);
        await Setup(w, m).RunAsync(Ct);
        Assert.Equal(0, w.Count("POST", "nodes/pve1/qemu"));
        Assert.Equal("40G", w.Size);
        Assert.True(w.Running);
    }

    [Fact]
    public async Task Missing_the_address_twice_restarts_once_then_explains()
    {
        var (w, m) = (new World { BootIp = null }, Machine());
        var ex = await Assert.ThrowsAsync<DockerSetupException>(() => Setup(w, m).RunAsync(Ct));
        Assert.Contains("DHCP", ex.Message);
        Assert.Equal(1, w.Count("POST", "nodes/pve1/qemu/105/status/reset"));
        Assert.Equal(3, m.StepsDone);
    }

    [Fact]
    public async Task Never_deletes_a_VM_without_its_mark()
    {
        var (w, m) = (new World { Exists = true, Running = true, Note = "Someone else's" }, Machine());
        m.VmId = 105;
        Assert.False(await Setup(w, m).DeleteVmAsync(Ct));
        Assert.Equal(0, w.Count("DELETE", "nodes/pve1/qemu/105"));
        w.Note = "Runs Docker.\n" + m.Note;
        Assert.True(await Setup(w, m).DeleteVmAsync(Ct));
        Assert.Equal(1, w.Count("DELETE", "nodes/pve1/qemu/105"));
    }

    [Fact]
    public async Task A_failed_task_says_why()
    {
        var (w, m) = (new World { TaskResult = "no space left on device" }, Machine());
        var ex = await Assert.ThrowsAsync<DockerSetupException>(() => Setup(w, m).RunAsync(Ct));
        Assert.Contains("no space left", ex.Message);
        Assert.Equal(1, m.StepsDone);
        Assert.Null(m.PendingTask);
    }

    [Fact]
    public void Bulky_data_disk_is_left_out_of_backups_unless_asked()
    {
        var (w, m) = (new World(), Machine());
        (m.Setup.DataStorage, m.Setup.DataGb) = ("big", 500);
        Assert.Equal("big:500,discard=on,iothread=1,backup=0", Setup(w, m).Form(105, 4)["scsi1"]);
        m.Setup.BackUpData = true;
        Assert.Equal("big:500,discard=on,iothread=1", Setup(w, m).Form(105, 4)["scsi1"]);
    }

    // ---------------------------------------------------------------- choices

    [Fact]
    public void Storage_is_ranked_by_real_disk_type_then_snapshots_then_space()
    {
        static StorageChoice S(string name, string type, DiskKind k, long free) => new(new StorageInfo(name, type, "images", free, free), k, DockerStorage.CanSnapshot(type));
        var r = DockerStorage.Rank([S("tank", "zfspool", DiskKind.HardDisk, 9000), S("Slow", "lvm", DiskKind.Ssd, 1900), S("sata", "lvmthin", DiskKind.Ssd, 100), S("fast", "lvmthin", DiskKind.Nvme, 50)]);
        Assert.Equal(["fast", "sata", "Slow", "tank"], r.Select(c => c.Info.Storage));
    }

    [Theory]
    [InlineData("/dev/nvme0n1p3", DiskKind.Nvme)]
    [InlineData("/dev/sda3", DiskKind.Ssd)]
    [InlineData("/dev/sdab1", DiskKind.HardDisk)]
    [InlineData("ata-WD_1-part1", DiskKind.HardDisk)]
    [InlineData("/dev/sdz", DiskKind.Unknown)]
    public void Disk_kind_comes_from_the_disk_under_the_partition(string device, DiskKind kind)
    {
        List<Dictionary<string, string>> disks =
        [
            new() { ["devpath"] = "/dev/nvme0n1", ["type"] = "nvme" },
            new() { ["devpath"] = "/dev/sda", ["type"] = "ssd" },
            new() { ["devpath"] = "/dev/sdab", ["type"] = "hdd", ["by_id_link"] = "/dev/disk/by-id/ata-WD_1" },
        ];
        Assert.Equal(kind, DockerStorage.KindOf([device], disks));
    }

    [Fact]
    public void Backup_choices_prefer_the_widest_job_and_skip_ones_that_cannot_help()
    {
        static BackupJob J(params (string, string)[] kv) => BackupJob.From(kv.ToDictionary(x => x.Item1, x => x.Item2));
        var c = BackupChoice.For(
        [
            J(("id", "few"), ("vmid", "100"), ("schedule", "01:00"), ("storage", "a")),
            J(("id", "all"), ("all", "1"), ("schedule", "02:00"), ("storage", "b")),
            J(("id", "off"), ("enabled", "0"), ("all", "1")),
            J(("id", "excluded"), ("all", "1"), ("exclude", "105")),
            J(("id", "pool"), ("pool", "x")),
            J(("id", "elsewhere"), ("all", "1"), ("node", "pve2")),
        ], ["nas"], 105, "pve1");
        Assert.Equal(["job:all", "job:few", "new:nas"], c.Select(x => x.Value));
    }

    // ---------------------------------------------------------------- figures and advice

    private static readonly DockerRoom Room = new(MemoryGb: 4, Cores: 2, DiskGb: 40, SpareMemoryGb: 11, HostCores: 4, SpareDiskGb: 500);
    private static DockerUsage U(int minutesAgo, double busy = 0.2, double memShare = 0.5, int cores = 2, double disk = 0.4) =>
        new(DateTimeOffset.UnixEpoch.AddDays(100).AddMinutes(-minutesAgo), busy, cores, (long)(4_000_000 * memShare), 4_000_000, (long)(40_000_000 * disk), 40_000_000);

    [Fact]
    public void Tight_memory_suggests_the_next_size_the_host_can_afford()
    {
        var v = DockerAdvice.For([U(60, memShare: 0.91), U(10)], U(0), Room)[0];
        Assert.True(v.Tight);
        Assert.Equal(6, v.Next);
        Assert.Equal(91, v.Peak, 1);
        Assert.Equal(5, DockerAdvice.For([U(60, memShare: 0.91)], U(0), Room with { SpareMemoryGb = 1 })[0].Next);
        var none = DockerAdvice.For([U(60, memShare: 0.91)], U(0), Room with { SpareMemoryGb = 0 })[0];
        Assert.Null(none.Next);
        Assert.NotNull(none.Why);
    }

    [Fact]
    public void A_cpu_spike_is_fine_but_half_an_hour_flat_out_is_not()
    {
        Assert.False(DockerAdvice.For([U(40, 1.9), U(30), U(20, 1.9), U(10)], U(0), Room)[1].Tight);
        var v = DockerAdvice.For([U(40, 1.9), U(30, 1.9), U(20, 1.9), U(10)], U(0), Room)[1];
        Assert.True(v.Tight);
        Assert.Equal(4, v.Next);
        // The same load after going to four cores is no longer tight.
        Assert.False(DockerAdvice.For([U(40, 1.9), U(30, 1.9), U(20, 1.9)], U(0, cores: 4), Room with { Cores = 4 })[1].Tight);
    }

    [Fact]
    public void Suggests_less_only_after_a_whole_quiet_week()
    {
        Assert.Null(DockerAdvice.For([U(60, memShare: 0.1)], U(0, memShare: 0.1), Room)[0].Less);
        var v = DockerAdvice.For([U(7 * 1440 - 10, memShare: 0.1), U(60, memShare: 0.1)], U(0, memShare: 0.1), Room);
        Assert.Equal(3, v[0].Less);
        Assert.Equal(1, v[1].Less);
    }

    [Fact]
    public void Host_memory_to_spare_counts_what_guests_may_use_and_a_reserve()
    {
        const long gb = 1L << 30;
        Assert.Equal(64 - 7 - 20, DockerAdvice.SpareMemoryGb(64 * gb, [12 * gb, 8 * gb]) );
        Assert.Equal(0, DockerAdvice.SpareMemoryGb(16 * gb, [16 * gb]));
    }

    [Fact]
    public void Awk_never_writes_a_comparison_to_a_file()
    {
        // In awk, "print t>0 ? a : b" writes to a file named by the rest. It needs brackets.
        foreach (var script in new[] { DockerScripts.Install(true), DockerScripts.Watch, DockerScripts.ReadUsage })
            Assert.DoesNotMatch(@"print [^({}'"";]*>", script);
    }

    [Fact]
    public void Reads_the_watch_output()
    {
        var f = DockerClient.ParseFigures(["c abc 12.50% 980.5MiB / 3.8GiB", "c def 0.00% 0B / 0B", "h 1000 150 2 2000 4000 10 40"])!;
        Assert.Equal((12.5, (long)(980.5 * 1048576)), f.Containers["abc"]);
        Assert.Equal((1.5, 2, 2000L), (f.Machine.Busy, f.Machine.Cores, f.Machine.MemUsedKb));
        Assert.Null(DockerClient.ParseFigures(["c abc 1% 1MiB / 2MiB"]));
    }

    [Fact]
    public async Task Lists_containers_and_explains_refusals()
    {
        var h = new FakeHandler()
            .On("GET", "/containers/json", """
                [{"Id":"aaaaaaaaaaaaaaaa","Names":["/web"],"Image":"nginx","State":"running","Status":"Up 2 hours","Labels":{},
                  "Ports":[{"IP":"0.0.0.0","PrivatePort":80,"PublicPort":8080,"Type":"tcp"},{"IP":"::","PrivatePort":80,"PublicPort":8080,"Type":"tcp"},
                           {"IP":"127.0.0.1","PrivatePort":9,"PublicPort":9,"Type":"tcp"},{"PrivatePort":443,"Type":"tcp"}]},
                 {"Id":"bbbbbbbbbbbbbbbb","Names":["/db"],"Image":"postgres:16","State":"exited","Status":"Exited (1) 2 hours ago","Labels":{"com.docker.compose.project":"photos"},"Ports":[]}]
                """)
            .On("POST", "/containers/x/start", """{"message":"port is already allocated"}""", HttpStatusCode.InternalServerError)
            .On("POST", "/containers/y/start", "", HttpStatusCode.NotModified);
        var c = new DockerClient(new HttpClient(h) { BaseAddress = new Uri("http://docker/") });
        var list = await c.ContainersAsync(Ct);
        Assert.Equal(["db", "web"], list.Select(x => x.Name));
        Assert.True(list[0].Failed);
        Assert.Equal([new DockerPort(80, 8080, "tcp")], list[1].Ports);
        Assert.Equal("port is already allocated", (await Assert.ThrowsAsync<InvalidOperationException>(() => c.ActAsync("x", "start", Ct))).Message);
        await c.ActAsync("y", "start", Ct);
        h.On("DELETE", "/containers/z", "", HttpStatusCode.NoContent);
        await c.RemoveAsync("z", Ct);
        Assert.Equal("?force=1", h.Requests[^1].Request.RequestUri!.Query); // not v=1: volumes are kept
    }

    [Fact]
    public void Ssh_config_pins_the_machine_by_name_and_handles_awkward_folders()
    {
        var m = new DockerMachine { Address = "192.168.1.45", HostKeys = ["ssh-ed25519 AAAA"] };
        var dir = Path.Combine(Path.GetTempPath(), "pdc test 100% " + Guid.NewGuid().ToString("N")[..6]);
        var ssh = new DockerSsh(m, "ssh.exe", dir);
        try
        {
            ssh.Prepare("KEY\r\nLINE\r\n");
            var c = File.ReadAllText(ssh.ConfigFile);
            Assert.Contains("HostKeyAlias pdc-docker", c);
            Assert.Contains("StrictHostKeyChecking yes", c);
            Assert.Contains("100%% ", c);
            Assert.Equal("KEY\nLINE\n", File.ReadAllText(Path.Combine(dir, m.Id, "key")));
            Assert.Equal("pdc-docker ssh-ed25519 AAAA\n", File.ReadAllText(Path.Combine(dir, m.Id, "known_hosts")));
            ssh.Forget();
            Assert.False(Directory.Exists(Path.Combine(dir, m.Id)));
        }
        finally { Directory.Delete(dir, true); }
    }
}
