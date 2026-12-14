using Pdc.Core.Api;
using Pdc.Core.Models;

namespace Pdc.Core.Tests;

public class NodeTests
{
    private const string Api = "/api2/json/";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (PveClient, FakeHandler) LoggedIn()
    {
        var h = new FakeHandler().On("POST", Api + "access/ticket",
            """{"data":{"ticket":"PVE:root@pam:1","CSRFPreventionToken":"csrf","username":"root@pam"}}""");
        var c = new PveClient(new ServerProfile { Host = "pve.lan", User = "root", Realm = "pam" }, h);
        c.LoginAsync("pw").GetAwaiter().GetResult();
        return (c, h);
    }

    [Fact]
    public async Task Summary_parses_nested_status()
    {
        var (c, h) = LoggedIn();
        h.On("GET", Api + "nodes/pve1/status", """
            {"data":{"pveversion":"pve-manager/9.1.2/abc","current-kernel":{"release":"6.17.2-1-pve"},
             "cpuinfo":{"model":"Intel N100","cpus":4,"sockets":1},"loadavg":["0.10","0.20","0.30"],"uptime":3600,
             "memory":{"used":4000,"total":16000},"swap":{"used":0,"total":8000},"rootfs":{"used":10,"total":100},
             "boot-info":{"mode":"efi","secureboot":0},"cpu":0.05,"wait":0.01}}
            """);
        var s = await c.GetNodeSummaryAsync("pve1", Ct);
        Assert.Equal("6.17.2-1-pve", s.Kernel);
        Assert.Equal("Intel N100", s.CpuModel);
        Assert.Equal("0.10  0.20  0.30", s.LoadAvg);
        Assert.Equal(16000, s.MemTotal);
        Assert.Equal("UEFI", s.BootMode);
    }

    [Fact]
    public async Task Repositories_parse_files_and_standard_repos()
    {
        var (c, h) = LoggedIn();
        h.On("GET", Api + "nodes/pve1/apt/repositories", """
            {"data":{"digest":"d1","errors":[],
              "files":[{"path":"/etc/apt/sources.list","repositories":[
                 {"Types":["deb"],"URIs":["http://deb.debian.org/debian"],"Suites":["trixie"],"Components":["main","contrib"],"Enabled":1}]}],
              "standard-repos":[{"handle":"enterprise","name":"Enterprise","status":0},{"handle":"no-subscription","name":"No-Subscription"}]}}
            """);
        var r = await c.GetRepositoriesAsync("pve1", Ct);
        Assert.Equal("d1", r.Digest);
        Assert.Equal("deb http://deb.debian.org/debian trixie main contrib", r.Files[0].Repositories[0].Line);
        Assert.True(r.Files[0].Repositories[0].Enabled);
        Assert.False(r.Standard[0].Enabled);
        Assert.Null(r.Standard[1].Enabled);

        h.On("POST", Api + "nodes/pve1/apt/repositories", """{"data":null}""");
        await c.SetRepositoryEnabledAsync("pve1", "/etc/apt/sources.list", 0, false, "d1", Ct);
        Assert.Contains("enabled=0", h.Requests.Last().Body);
        Assert.Contains("digest=d1", h.Requests.Last().Body);
    }

    [Fact]
    public async Task Syslog_asks_for_the_newest_lines()
    {
        var (c, h) = LoggedIn();
        h.On("GET", Api + "nodes/pve1/syslog", """{"data":[{"n":1,"t":"line"}],"total":5000}""");
        var lines = await c.GetSyslogAsync("pve1", 500, ct: Ct);
        Assert.Equal("line", lines[0]);
        Assert.Contains("start=4500", h.Requests.Last().Request.RequestUri!.Query);
    }

    [Fact]
    public async Task Bulk_start_forces_and_power_sends_command()
    {
        var (c, h) = LoggedIn();
        h.On("POST", Api + "nodes/pve1/startall", """{"data":"UPID:pve1:1:2:3:startall::root@pam:"}""");
        h.On("POST", Api + "nodes/pve1/status", """{"data":null}""");
        await c.BulkGuestsAsync("pve1", "startall", ct: Ct);
        Assert.Contains("force=1", h.Requests.Last().Body);
        await c.NodePowerAsync("pve1", "reboot", Ct);
        Assert.Contains("command=reboot", h.Requests.Last().Body);
    }

    [Fact]
    public async Task Array_keys_are_sent_repeated()
    {
        var (c, h) = LoggedIn();
        h.On("POST", Api + "cluster/notifications/matchers", """{"data":null}""");
        await c.PostAsync("cluster/notifications/matchers", new Dictionary<string, string?> { ["name"] = "m", ["target[]"] = "a\n b\r\n", ["map[]"] = "node=x,path=1" }, Ct);
        Assert.Equal("name=m&target=a&target=b&map=node%3Dx%2Cpath%3D1", h.Requests.Last().Body);
    }

    [Fact]
    public async Task Generic_rows_flatten_values()
    {
        var (c, h) = LoggedIn();
        h.On("GET", Api + "cluster/test", """{"data":[{"a":"x","b":2,"c":true,"d":null,"e":{"k":1}},"plain"]}""");
        var rows = await c.GetRowsAsync("cluster/test", ct: Ct);
        Assert.Equal("x", rows[0]["a"]);
        Assert.Equal("2", rows[0]["b"]);
        Assert.Equal("1", rows[0]["c"]);
        Assert.Equal("", rows[0]["d"]);
        Assert.Equal("""{"k":1}""", rows[0]["e"]);
        Assert.Equal("plain", rows[1]["value"]);
    }
}
