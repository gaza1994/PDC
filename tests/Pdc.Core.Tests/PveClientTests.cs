using System.Net;
using Pdc.Core.Api;
using Pdc.Core.Models;

namespace Pdc.Core.Tests;

public class PveClientTests
{
    private const string Api = "/api2/json/";
    private static readonly ServerProfile Profile = new() { Host = "pve.lan", User = "root", Realm = "pam" };

    private static (PveClient, FakeHandler) LoggedIn()
    {
        var h = new FakeHandler().On("POST", Api + "access/ticket",
            """{"data":{"ticket":"PVE:root@pam:ABC","CSRFPreventionToken":"csrf123","username":"root@pam"}}""");
        var c = new PveClient(Profile, h);
        c.LoginAsync("pw").GetAwaiter().GetResult();
        return (c, h);
    }

    [Fact]
    public async Task Login_sends_full_username_and_sets_cookie_and_csrf()
    {
        var (c, h) = LoggedIn();
        h.On("POST", Api + "nodes/pve1/lxc/101/status/start", """{"data":"UPID:pve1:0001:start"}""");

        var guest = new Guest { Type = GuestType.Lxc, VmId = 101, Node = "pve1" };
        var upid = await c.GuestActionAsync(guest, "start", TestContext.Current.CancellationToken);

        Assert.Equal("UPID:pve1:0001:start", upid);
        Assert.Contains("username=root%40pam", h.Requests[0].Body);
        var post = h.Requests[^1].Request;
        Assert.Contains("PVEAuthCookie=PVE%3Aroot%40pam%3AABC", post.Headers.GetValues("Cookie").Single());
        Assert.Equal("csrf123", post.Headers.GetValues("CSRFPreventionToken").Single());
        Assert.True(c.IsRoot);
    }

    [Fact]
    public async Task Get_requests_do_not_send_csrf()
    {
        var (c, h) = LoggedIn();
        h.On("GET", Api + "cluster/nextid", """{"data":"105"}""");
        Assert.Equal(105, await c.GetNextIdAsync(TestContext.Current.CancellationToken));
        Assert.False(h.Requests[^1].Request.Headers.Contains("CSRFPreventionToken"));
    }

    [Fact]
    public async Task Totp_flow_uses_tfa_challenge()
    {
        var calls = 0;
        var h = new FakeHandler().On("POST", Api + "access/ticket", _ => ++calls == 1
            ? (HttpStatusCode.OK, """{"data":{"ticket":"PVE:root@pam:!tfa!xyz","username":"root@pam","NeedTFA":1}}""")
            : (HttpStatusCode.OK, """{"data":{"ticket":"PVE:root@pam:FULL","CSRFPreventionToken":"c","username":"root@pam"}}"""));
        var c = new PveClient(Profile, h);

        await Assert.ThrowsAsync<TotpRequiredException>(() => c.LoginAsync("pw", TestContext.Current.CancellationToken));
        Assert.False(c.IsAuthenticated);
        await c.CompleteTotpAsync("123456", TestContext.Current.CancellationToken);

        Assert.True(c.IsAuthenticated);
        var body = h.Requests[1].Body!;
        Assert.Contains("tfa-challenge=PVE%3Aroot%40pam%3A%21tfa%21xyz", body);
        Assert.Contains("password=totp%3A123456", body);
    }

    [Fact]
    public async Task Api_token_sets_authorization_header()
    {
        var h = new FakeHandler().On("GET", Api + "cluster/nextid", """{"data":100}""");
        var c = new PveClient(new ServerProfile { Host = "pve.lan", AuthMode = AuthMode.ApiToken, User = "pdc@pve!desk" }, h);
        c.UseApiToken("secret-uuid");

        Assert.Equal(100, await c.GetNextIdAsync(TestContext.Current.CancellationToken));
        var auth = h.Requests[0].Request.Headers.Authorization!;
        Assert.Equal("PVEAPIToken", auth.Scheme);
        Assert.Equal("pdc@pve!desk=secret-uuid", auth.Parameter);
        Assert.False(c.IsRoot);
    }

    [Fact]
    public async Task GetGuests_parses_cluster_resources()
    {
        var (c, h) = LoggedIn();
        h.On("GET", Api + "cluster/resources", """
            {"data":[
              {"id":"lxc/101","type":"lxc","vmid":101,"node":"pve1","name":"dns","status":"running","maxmem":536870912,"mem":104857600,"cpu":0.02,"maxcpu":1,"uptime":3600,"tags":"infra"},
              {"id":"qemu/100","type":"qemu","vmid":100,"node":"pve2","name":"win11","status":"stopped","template":0},
              {"id":"qemu/9000","type":"qemu","vmid":9000,"node":"pve1","name":"ubuntu-tpl","status":"stopped","template":1}
            ]}
            """);

        var guests = await c.GetGuestsAsync(TestContext.Current.CancellationToken);

        Assert.Equal([100, 101, 9000], guests.Select(g => g.VmId));
        var ct = guests[1];
        Assert.Equal(GuestType.Lxc, ct.Type);
        Assert.True(ct.IsRunning);
        Assert.Equal("infra", ct.Tags);
        Assert.Equal(536870912, ct.MaxMem);
        Assert.True(guests[2].IsTemplate);
        Assert.Contains("type=vm", h.Requests[^1].Request.RequestUri!.Query);
    }

    [Fact]
    public async Task Api_errors_include_parameter_messages()
    {
        var (c, h) = LoggedIn();
        h.On("POST", Api + "nodes/pve1/lxc", """{"data":null,"errors":{"hostname":"invalid format"}}""", HttpStatusCode.BadRequest);

        var ex = await Assert.ThrowsAsync<PveApiException>(() =>
            c.CreateLxcAsync("pve1", new Dictionary<string, string?> { ["hostname"] = "bad name" }, TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.Contains("hostname: invalid format", ex.Message);
    }

    [Fact]
    public async Task Task_status_escapes_upid_and_waits_until_stopped()
    {
        var (c, h) = LoggedIn();
        var n = 0;
        const string upid = "UPID:pve1:000A:0001:65:vzstart:101:root@pam:";
        h.On("GET", Api + $"nodes/pve1/tasks/{Uri.EscapeDataString(upid)}/status", _ => ++n < 3
            ? (HttpStatusCode.OK, """{"data":{"status":"running"}}""")
            : (HttpStatusCode.OK, """{"data":{"status":"stopped","exitstatus":"OK"}}"""));

        var s = await c.WaitForTaskAsync(PveClient.NodeFromUpid(upid), upid, TimeSpan.FromMilliseconds(1), TestContext.Current.CancellationToken);

        Assert.True(s.Succeeded);
        Assert.Equal(3, n);
    }

    [Fact]
    public async Task Guest_ips_from_agent_skip_loopback()
    {
        var (c, h) = LoggedIn();
        h.On("GET", Api + "nodes/pve1/qemu/100/agent/network-get-interfaces", """
            {"data":{"result":[
              {"name":"lo","ip-addresses":[{"ip-address":"127.0.0.1","ip-address-type":"ipv4"}]},
              {"name":"eth0","ip-addresses":[{"ip-address":"10.0.0.5","ip-address-type":"ipv4"},{"ip-address":"fe80::1","ip-address-type":"ipv6"}]}
            ]}}
            """);
        h.On("GET", Api + "nodes/pve1/lxc/101/interfaces", """
            {"data":[{"name":"lo","inet":"127.0.0.1/8"},{"name":"eth0","inet":"10.0.0.6/24"}]}
            """);

        var vm = new Guest { Type = GuestType.Qemu, VmId = 100, Node = "pve1" };
        var ct = new Guest { Type = GuestType.Lxc, VmId = 101, Node = "pve1" };
        Assert.Equal(["10.0.0.5"], await c.GetGuestIpv4Async(vm, TestContext.Current.CancellationToken));
        Assert.Equal(["10.0.0.6"], await c.GetGuestIpv4Async(ct, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Clone_lxc_uses_hostname_and_omits_storage_for_linked()
    {
        var (c, h) = LoggedIn();
        h.On("POST", Api + "nodes/pve1/lxc/9001/clone", """{"data":"UPID:pve1:x"}""");
        var tpl = new Guest { Type = GuestType.Lxc, VmId = 9001, Node = "pve1" };

        await c.CloneAsync(tpl, 120, "web1", full: false, storage: "local-lvm", ct: TestContext.Current.CancellationToken);

        var body = h.Requests[^1].Body!;
        Assert.Contains("hostname=web1", body);
        Assert.Contains("full=0", body);
        Assert.DoesNotContain("storage", body);
    }

    [Fact]
    public void Query_string_skips_nulls() =>
        Assert.Equal("?a=1&c=x%20y", PveClient.QueryString(new Dictionary<string, string?> { ["a"] = "1", ["b"] = null, ["c"] = "x y" }));
}
