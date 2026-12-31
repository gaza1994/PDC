using Pdc.Core.Api;
using Pdc.Core.Models;

namespace Pdc.Core.Tests;

public class OptionsTests
{
    private static GuestOptions Vm(params (string, string)[] cfg) =>
        GuestOptions.FromConfig(GuestType.Qemu, cfg.ToDictionary(c => c.Item1, c => c.Item2));

    [Fact]
    public void Nothing_changed_sends_nothing()
    {
        var o = Vm(("onboot", "1"), ("startup", "order=2,up=30"), ("tags", "web;prod"), ("agent", "enabled=1,fstrim_cloned_disks=1"), ("digest", "abc"));
        Assert.True(o.OnBoot);
        Assert.Equal(2, o.StartupOrder);
        Assert.Equal(30, o.StartupUp);
        Assert.True(o.Agent);
        Assert.Empty(o.Changes());
    }

    [Fact]
    public void Changes_include_digest_and_only_what_differs()
    {
        var o = Vm(("onboot", "1"), ("tags", "web"), ("digest", "abc"));
        o.OnBoot = false;
        o.Tags = ["web", "Prod"];
        var c = o.Changes();
        Assert.Equal("0", c["onboot"]);
        Assert.Equal("web;prod", c["tags"]);
        Assert.Equal("abc", c["digest"]);
        Assert.False(c.ContainsKey("startup"));
    }

    [Fact]
    public void Notes_keep_every_line_and_are_only_sent_when_changed()
    {
        var o = Vm(("description", "one\ntwo\n"));
        o.Notes = "one\rtwo"; // as WinUI's text box hands it back
        Assert.False(o.Changes().ContainsKey("description"));
        o.Notes = "one\rtwo\rthree";
        Assert.Equal("one\ntwo\nthree", o.Changes()["description"]);
        o = Vm(("description", "one\r\ntwo\r\n")); // saved by something else, with Windows line endings
        Assert.False(o.Changes().ContainsKey("description"));
    }

    [Fact]
    public void Cleared_values_are_deleted()
    {
        var o = Vm(("description", "old notes"), ("startup", "order=1"));
        o.Notes = "";
        o.StartupOrder = null;
        Assert.Equal(["description", "startup"], o.Changes()["delete"]!.Split(',').Order());
    }

    [Fact]
    public void Turning_the_agent_off_keeps_its_other_options()
    {
        var o = Vm(("agent", "1,fstrim_cloned_disks=1"));
        o.Agent = false;
        Assert.Equal("enabled=0,fstrim_cloned_disks=1", o.Changes()["agent"]);
        var fresh = Vm();
        fresh.Agent = true;
        Assert.Equal("1", fresh.Changes()["agent"]);
    }

    [Fact]
    public void Container_features_merge_with_existing_ones()
    {
        var o = GuestOptions.FromConfig(GuestType.Lxc, new Dictionary<string, string> { ["features"] = "nesting=1,mount=nfs", ["unprivileged"] = "1" });
        Assert.True(o.Nesting);
        Assert.True(o.Unprivileged);
        o.Keyctl = true;
        Assert.Equal("nesting=1,mount=nfs,keyctl=1", o.Changes()["features"]);
        Assert.False(o.Changes().ContainsKey("agent"));
    }

    private const string Api = "/api2/json/";

    private static (PveClient, FakeHandler) LoggedIn()
    {
        var h = new FakeHandler().On("POST", Api + "access/ticket",
            """{"data":{"ticket":"PVE:root@pam:1","CSRFPreventionToken":"csrf","username":"root@pam"}}""");
        var c = new PveClient(new ServerProfile { Host = "pve.lan", User = "root", Realm = "pam" }, h);
        c.LoginAsync("pw").GetAwaiter().GetResult();
        return (c, h);
    }

    private static readonly Guest Vm101 = new() { Type = GuestType.Qemu, VmId = 101, Node = "pve1", Status = "running" };

    [Fact]
    public async Task Rrd_points_parse_with_gaps_as_nan()
    {
        var (c, h) = LoggedIn();
        h.On("GET", Api + "nodes/pve1/qemu/101/rrddata", """
            {"data":[{"time":1700000060,"cpu":0.5,"maxcpu":4,"mem":100,"maxmem":400,"netin":10,"netout":20},
                     {"time":1700000000}]}
            """);
        var pts = await c.GetGuestRrdAsync(Vm101, "hour", TestContext.Current.CancellationToken);
        Assert.Equal(2, pts.Count);
        Assert.True(double.IsNaN(pts[0].Cpu)); // sorted oldest first; the gap point
        Assert.Equal(0.5, pts[1].Cpu);
        Assert.Contains("timeframe=hour", h.Requests.Last().Request.RequestUri!.Query);
    }

    [Fact]
    public async Task Pending_lists_only_real_changes()
    {
        var (c, h) = LoggedIn();
        h.On("GET", Api + "nodes/pve1/qemu/101/pending", """
            {"data":[{"key":"memory","value":"2048","pending":"4096"},{"key":"cores","value":"2"},{"key":"serial0","value":"socket","delete":1},{"key":"digest","value":"x"}]}
            """);
        var p = await c.GetPendingAsync(Vm101, TestContext.Current.CancellationToken);
        Assert.Equal(2, p.Count);
        Assert.Equal("4096", p[0].Pending);
        Assert.True(p[1].IsDelete);
    }

    [Fact]
    public async Task Agent_info_reads_os_host_and_ips_and_is_null_without_agent()
    {
        var (c, h) = LoggedIn();
        h.On("GET", Api + "nodes/pve1/qemu/101/agent/get-osinfo", """{"data":{"result":{"pretty-name":"Debian GNU/Linux 13","kernel-release":"6.12"}}}""");
        h.On("GET", Api + "nodes/pve1/qemu/101/agent/get-host-name", """{"data":{"result":{"host-name":"web1"}}}""");
        h.On("GET", Api + "nodes/pve1/qemu/101/agent/network-get-interfaces", """
            {"data":{"result":[{"name":"lo","ip-addresses":[{"ip-address-type":"ipv4","ip-address":"127.0.0.1"}]},
                               {"name":"eth0","ip-addresses":[{"ip-address-type":"ipv4","ip-address":"10.0.0.5"}]}]}}
            """);
        var info = await c.GetAgentInfoAsync(Vm101, TestContext.Current.CancellationToken);
        Assert.Equal("Debian GNU/Linux 13", info!.OsName);
        Assert.Equal("web1", info.HostName);
        Assert.Contains("10.0.0.5", info.Ips);

        var (c2, h2) = LoggedIn();
        h2.On("GET", Api + "nodes/pve1/qemu/101/agent/get-osinfo", """{"data":null,"message":"QEMU guest agent is not running"}""", System.Net.HttpStatusCode.InternalServerError);
        Assert.Null(await c2.GetAgentInfoAsync(Vm101, TestContext.Current.CancellationToken));
    }
}
