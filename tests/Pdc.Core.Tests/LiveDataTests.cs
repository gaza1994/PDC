using Pdc.Core.Api;
using Pdc.Core.Models;

namespace Pdc.Core.Tests;

public class LiveDataTests
{
    private const string Api = "/api2/json/";
    private static readonly ServerProfile Profile = new() { Host = "pve.lan", User = "root", Realm = "pam" };

    private static (PveClient, FakeHandler) LoggedIn()
    {
        var h = new FakeHandler().On("POST", Api + "access/ticket",
            """{"data":{"ticket":"PVE:root@pam:1","CSRFPreventionToken":"csrf","username":"root@pam"}}""");
        var c = new PveClient(Profile, h);
        c.LoginAsync("pw").GetAwaiter().GetResult();
        return (c, h);
    }

    [Fact]
    public async Task Cluster_tasks_parse_running_and_finished_newest_first()
    {
        var (c, h) = LoggedIn();
        h.On("GET", Api + "cluster/tasks", """
            {"data":[
              {"upid":"UPID:pve1:00001:00002:65000000:qmstart:101:root@pam:","node":"pve1","type":"qmstart","id":"101","user":"root@pam","starttime":1700000000,"endtime":1700000005,"status":"OK"},
              {"upid":"UPID:pve1:00003:00004:65000100:vzshutdown:200:root@pam:","node":"pve1","type":"vzshutdown","id":"200","user":"root@pam","starttime":1700000100}
            ]}
            """);
        var tasks = await c.GetClusterTasksAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, tasks.Count);
        Assert.Equal("vzshutdown", tasks[0].Type);
        Assert.True(tasks[0].IsRunning);
        Assert.False(tasks[1].IsRunning);
        Assert.True(tasks[1].Succeeded);
    }

    [Fact]
    public async Task Guest_live_status_updates_numbers_and_keeps_node()
    {
        var (c, h) = LoggedIn();
        h.On("GET", Api + "nodes/pve1/qemu/101/status/current",
            """{"data":{"status":"running","cpu":0.25,"cpus":4,"mem":1073741824,"maxmem":4294967296,"disk":0,"maxdisk":34359738368,"uptime":42}}""");
        var g = new Guest { Type = GuestType.Qemu, VmId = 101, Node = "pve1", Status = "stopped", Disk = 5 };
        var fresh = await c.GetGuestStatusAsync(g, TestContext.Current.CancellationToken);
        Assert.Equal("running", fresh.Status);
        Assert.Equal("pve1", fresh.Node);
        Assert.Equal(4, fresh.MaxCpu);
        Assert.Equal(42, fresh.Uptime);
        Assert.Equal(5, fresh.Disk); // VMs report 0 disk use live; keep what the list said
    }

    [Fact]
    public async Task Node_live_status_reads_nested_memory()
    {
        var (c, h) = LoggedIn();
        h.On("GET", Api + "nodes/pve1/status",
            """{"data":{"cpu":0.1,"uptime":99,"memory":{"used":2000,"total":8000},"cpuinfo":{"cpus":8}}}""");
        var n = await c.GetNodeStatusAsync(new NodeInfo { Name = "pve1" }, TestContext.Current.CancellationToken);
        Assert.Equal(2000, n.Mem);
        Assert.Equal(8000, n.MaxMem);
        Assert.Equal(8, n.MaxCpu);
        Assert.True(n.IsOnline);
    }

    [Theory]
    [InlineData("UPID:pve1:00001:00002:65000000:qmstart:101:root@pam:", "Start VM 101", 101)]
    [InlineData("UPID:pve1:00001:00002:65000000:vncshell::root@pam:", "Host shell", null)]
    [InlineData("UPID:pve1:00001:00002:65000000:aptupdate::root@pam:", "Update package database", null)]
    public void Task_names_and_guest_ids(string upid, string title, int? guest)
    {
        var (type, id) = TaskNames.FromUpid(upid);
        Assert.Equal(title, TaskNames.Describe(type, id));
        Assert.Equal(guest, TaskNames.GuestId(id));
    }

    [Fact]
    public async Task Backup_lock_and_paused_state_are_read()
    {
        var (c, h) = LoggedIn();
        h.On("GET", Api + "nodes/pve1/qemu/108/status/current",
            """{"data":{"status":"running","qmpstatus":"paused","lock":"backup","cpus":4,"maxmem":8,"uptime":5}}""");
        var g = await c.GetGuestStatusAsync(new Guest { Type = GuestType.Qemu, VmId = 108, Node = "pve1" }, TestContext.Current.CancellationToken);
        Assert.True(g.IsLocked);
        Assert.Equal("backup", g.Lock);
        Assert.True(g.IsPaused);
    }

    [Theory]
    [InlineData("running", "running", false)]
    [InlineData("running", "paused", true)]
    [InlineData("running", "suspended", true)]
    [InlineData("stopped", "paused", false)]
    [InlineData("running", "", false)]
    public void Paused_means_running_with_cpus_stopped(string status, string qmp, bool paused) =>
        Assert.Equal(paused, new Guest { Type = GuestType.Qemu, VmId = 1, Node = "n", Status = status, QmpStatus = qmp }.IsPaused);
}
