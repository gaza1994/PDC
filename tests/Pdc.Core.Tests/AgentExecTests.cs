using System.Net;
using Pdc.Core.Api;
using Pdc.Core.Models;

namespace Pdc.Core.Tests;

public class AgentExecTests
{
    private const string Api = "/api2/json/";
    private static readonly Guest Vm101 = new() { Type = GuestType.Qemu, VmId = 101, Node = "pve1", Status = "running" };

    private static (PveClient, FakeHandler) LoggedIn()
    {
        var h = new FakeHandler().On("POST", Api + "access/ticket",
            """{"data":{"ticket":"PVE:root@pam:1","CSRFPreventionToken":"csrf","username":"root@pam"}}""");
        var c = new PveClient(new ServerProfile { Host = "pve.lan", User = "root", Realm = "pam" }, h);
        c.LoginAsync("pw").GetAwaiter().GetResult();
        return (c, h);
    }

    [Fact]
    public async Task Sends_each_argument_as_a_command_field_and_waits_for_exit()
    {
        var (c, h) = LoggedIn();
        var polls = 0;
        h.On("POST", Api + "nodes/pve1/qemu/101/agent/exec", """{"data":{"pid":42}}""");
        h.On("GET", Api + "nodes/pve1/qemu/101/agent/exec-status", _ => ++polls < 2
            ? (HttpStatusCode.OK, """{"data":{"exited":0}}""")
            : (HttpStatusCode.OK, """{"data":{"exited":1,"exitcode":3,"out-data":"hello\nworld\n","err-data":"oops"}}"""));

        var r = await c.AgentExecAsync(Vm101, ["sh", "-c", "echo hello\necho world"], TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.True(r.Exited);
        Assert.Equal(3, r.ExitCode);
        Assert.Equal("hello\nworld\n", r.Output);
        Assert.Equal("oops", r.Error);
        Assert.Equal(42, r.Pid);
        var body = h.Requests.First(x => x.Request.RequestUri!.AbsolutePath.EndsWith("agent/exec")).Body;
        // Three command fields, the script's newline kept (URL-encoded).
        Assert.Equal("command=sh&command=-c&command=echo+hello%0Aecho+world", body);
        Assert.Contains("pid=42", h.Requests.Last().Request.RequestUri!.Query);
    }

    [Fact]
    public async Task Sends_scripts_with_unix_line_endings()
    {
        var (c, h) = LoggedIn();
        h.On("POST", Api + "nodes/pve1/qemu/101/agent/exec", """{"data":{"pid":7}}""");
        h.On("GET", Api + "nodes/pve1/qemu/101/agent/exec-status", """{"data":{"exited":1,"exitcode":0}}""");

        // A script from a CRLF source file: sh would choke on "done\r".
        await c.AgentExecAsync(Vm101, ["sh", "-c", "for p in a b; do\r\n  echo $p\r\ndone"], TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        var body = h.Requests.First(x => x.Request.RequestUri!.AbsolutePath.EndsWith("agent/exec")).Body;
        Assert.DoesNotContain("%0D", body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("do%0A", body);
    }

    [Fact]
    public async Task Stops_waiting_after_the_timeout()
    {
        var (c, h) = LoggedIn();
        h.On("POST", Api + "nodes/pve1/qemu/101/agent/exec", """{"data":{"pid":7}}""");
        h.On("GET", Api + "nodes/pve1/qemu/101/agent/exec-status", """{"data":{"exited":false}}""");

        var r = await c.AgentExecAsync(Vm101, ["sleep", "100"], TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken);

        Assert.False(r.Exited);
        Assert.Null(r.ExitCode);
    }

    [Fact]
    public async Task Agent_errors_surface()
    {
        var (c, h) = LoggedIn();
        h.On("POST", Api + "nodes/pve1/qemu/101/agent/exec", """{"data":null,"message":"QEMU guest agent is not running"}""", HttpStatusCode.InternalServerError);
        await Assert.ThrowsAsync<PveApiException>(() =>
            c.AgentExecAsync(Vm101, ["uptime"], TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }
}
