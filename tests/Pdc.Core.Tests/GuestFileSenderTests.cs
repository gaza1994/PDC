using System.Net;
using Pdc.Core.Api;
using Pdc.Core.Models;

namespace Pdc.Core.Tests;

public class GuestFileSenderTests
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

    private static byte[] Bytes(int n) => Enumerable.Range(0, n).Select(i => (byte)(i * 7)).ToArray();

    private static Dictionary<string, string> Form(string body) => body.Split('&')
        .Select(kv => kv.Split('=', 2)).GroupBy(kv => WebUtility.UrlDecode(kv[0]))
        .ToDictionary(g => g.Key, g => WebUtility.UrlDecode(g.Last()[1]));

    [Fact]
    public void Chunks_fit_the_PVE_limit()
    {
        Assert.True(Convert.ToBase64String(new byte[GuestFileSender.ChunkBytes]).Length <= PveClient.AgentFileWriteMaxBase64);
        Assert.Equal(1, GuestFileSender.PartsFor(0));
        Assert.Equal(1, GuestFileSender.PartsFor(GuestFileSender.ChunkBytes));
        Assert.Equal(2, GuestFileSender.PartsFor(GuestFileSender.ChunkBytes + 1));
    }

    [Fact]
    public async Task A_small_file_is_one_write_to_the_destination()
    {
        var (c, h) = LoggedIn();
        h.On("POST", Api + "nodes/pve1/qemu/101/agent/file-write", """{"data":null}""");
        var data = Bytes(1000);
        double last = 0;

        await new GuestFileSender(c).SendAsync(Vm101, new MemoryStream(data), data.Length, "/tmp/a b.bin", windows: false,
            new Progress<double>(p => last = p), TestContext.Current.CancellationToken);

        var writes = h.Requests.Where(r => r.Request.RequestUri!.AbsolutePath.EndsWith("agent/file-write")).ToList();
        var form = Form(Assert.Single(writes).Body!);
        Assert.Equal("/tmp/a b.bin", form["file"]);
        Assert.Equal("0", form["encode"]);
        Assert.Equal(data, Convert.FromBase64String(form["content"]));
        Assert.DoesNotContain(h.Requests, r => r.Request.RequestUri!.AbsolutePath.EndsWith("agent/exec"));
    }

    [Fact]
    public async Task A_big_file_goes_in_ordered_parts_then_is_joined_in_the_guest()
    {
        var (c, h) = LoggedIn();
        h.On("POST", Api + "nodes/pve1/qemu/101/agent/file-write", """{"data":null}""");
        h.On("POST", Api + "nodes/pve1/qemu/101/agent/exec", """{"data":{"pid":5}}""");
        h.On("GET", Api + "nodes/pve1/qemu/101/agent/exec-status", """{"data":{"exited":1,"exitcode":0,"out-data":"PDC-OK\n"}}""");
        var data = Bytes(GuestFileSender.ChunkBytes * 2 + 10);

        await new GuestFileSender(c).SendAsync(Vm101, new MemoryStream(data), data.Length, "/root/big.iso", windows: false,
            ct: TestContext.Current.CancellationToken);

        var writes = h.Requests.Where(r => r.Request.RequestUri!.AbsolutePath.EndsWith("agent/file-write")).Select(r => Form(r.Body!)).ToList();
        Assert.Equal(3, writes.Count);
        Assert.All(writes, w => Assert.StartsWith("/tmp/.pdc-upload-", w["file"]));
        Assert.Equal(writes.Select(w => w["file"]).Order(StringComparer.Ordinal), writes.Select(w => w["file"]));
        Assert.Equal(data, writes.SelectMany(w => Convert.FromBase64String(w["content"])).ToArray());

        var exec = h.Requests.First(r => r.Request.RequestUri!.AbsolutePath.EndsWith("agent/exec")).Body!;
        var prefix = writes[0]["file"][..writes[0]["file"].LastIndexOf('.')];
        // sh -c <script> sh <prefix> <destination>: paths travel as arguments, not inside the script.
        Assert.EndsWith($"&command=sh&command={WebUtility.UrlEncode(prefix)}&command={WebUtility.UrlEncode("/root/big.iso")}", exec);
    }

    [Fact]
    public async Task A_failed_join_cleans_up_and_reports()
    {
        var (c, h) = LoggedIn();
        h.On("POST", Api + "nodes/pve1/qemu/101/agent/file-write", """{"data":null}""");
        h.On("POST", Api + "nodes/pve1/qemu/101/agent/exec", """{"data":{"pid":5}}""");
        h.On("GET", Api + "nodes/pve1/qemu/101/agent/exec-status", """{"data":{"exited":1,"exitcode":1,"err-data":"No such file or directory"}}""");
        var data = Bytes(GuestFileSender.ChunkBytes + 1);

        var ex = await Assert.ThrowsAsync<PveApiException>(() => new GuestFileSender(c).SendAsync(Vm101, new MemoryStream(data), data.Length,
            "/nope/x", windows: false, ct: TestContext.Current.CancellationToken));

        Assert.Contains("No such file or directory", ex.Message);
        // The join, then the clean-up of the parts.
        Assert.Equal(2, h.Requests.Count(r => r.Request.RequestUri!.AbsolutePath.EndsWith("agent/exec")));
    }

    [Fact]
    public void Windows_join_quotes_paths_for_PowerShell()
    {
        var cmd = GuestFileSender.JoinCommand(@"C:\Windows\Temp\pdc-upload-abc", @"C:\Users\Public\Downloads\it's.zip", windows: true);
        Assert.Equal("powershell.exe", cmd[0]);
        Assert.Contains(@"'C:\Users\Public\Downloads\it''s.zip'", cmd[^1]);
        Assert.Contains("'pdc-upload-abc.*'", cmd[^1]);
    }
}
