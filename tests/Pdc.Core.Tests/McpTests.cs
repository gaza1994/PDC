using System.IO.Pipes;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pdc.Core.Api;
using Pdc.Core.Docker;
using Pdc.Core.Mcp;
using Pdc.Core.Models;

namespace Pdc.Core.Tests;

public sealed partial class McpTests : IDisposable
{
    private const string Api = "/api2/json/";
    private const string Upid = "UPID:pve1:0001:0002:0003:x:105:root@pam:";
    private readonly string _dir = Directory.CreateTempSubdirectory("pdc-mcp-test").FullName;
    public void Dispose() => Directory.Delete(_dir, true);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class World : IMcpWorld
    {
        public readonly FakeHandler H = new();
        public PveClient? Client { get; set; }
        public IMcpDocker? Docker { get; set; }
        public int? DockerVm;
        public List<(string Command, string? Input)> Ssh = [];
        public Func<string, string, LxcRunResult> Lxc = (_, _) => new(0, "hello");
        public string WebStatus = "running", NextId = "105", TaskResult = "OK", WebConfig = """{"name":"web","cores":2,"memory":"2048","digest":"d1","scsi0":"fast:vm-101-disk-0,size=20G","description":"old notes","cipassword":"hunter2","ostype":"l26","agent":"enabled=1,fstrim_cloned_disks=1"}""";
        public string Snapshots = """[{"name":"clean","snaptime":1700000000,"description":"fresh"},{"name":"current"}]""";
        public bool Agent = true;
        /// <summary>What "off" really is. The list always says it's stopped.</summary>
        public string OffStatus = "stopped";
        public int Uptime = 90000;

        public World()
        {
            H.On("POST", Api + "access/ticket", """{"data":{"ticket":"PVE:root@pam:1","CSRFPreventionToken":"csrf","username":"root@pam"}}""");
            H.On("GET", Api + "nodes", """{"data":[{"node":"pve1","status":"online","maxcpu":8,"maxmem":34359738368,"mem":8589934592}]}""");
            H.On("GET", Api + "nodes/pve1/status", """{"data":{"cpu":0.1,"memory":{"used":1,"total":2},"uptime":5}}""");
            H.On("GET", Api + "cluster/nextid", _ => (HttpStatusCode.OK, $$"""{"data":"{{NextId}}"}"""));
            H.On("GET", Api + "cluster/resources", _ => (HttpStatusCode.OK, $$"""
                {"data":[{"type":"qemu","vmid":101,"node":"pve1","name":"web","status":"{{WebStatus}}","maxmem":2147483648,"maxcpu":2,"maxdisk":21474836480},
                         {"type":"lxc","vmid":102,"node":"pve1","name":"dns","status":"running","maxmem":536870912,"maxcpu":1},
                         {"type":"qemu","vmid":103,"node":"pve1","name":"off","status":"stopped","maxmem":1073741824},
                         {"type":"qemu","vmid":900,"node":"pve1","name":"base","status":"stopped","template":1}]}
                """));
            H.On("GET", Api + "nodes/pve1/storage", r =>
            {
                var all = new[] { ("local", "dir", "iso,vztmpl,import"), ("fast", "lvmthin", "images,rootdir"), ("nas", "nfs", "backup") };
                var want = System.Web.HttpUtility.ParseQueryString(r.RequestUri!.Query)["content"];
                return (HttpStatusCode.OK, JsonSerializer.Serialize(new { data = all.Where(s => want is null || s.Item3.Split(',').Contains(want)).Select(s => new { storage = s.Item1, type = s.Item2, content = s.Item3, avail = 500L << 30, total = 900L << 30, active = 1, enabled = 1 }) }));
            });
            H.On("GET", Api + "nodes/pve1/storage/local/content", r => (HttpStatusCode.OK, r.RequestUri!.Query.Contains("vztmpl")
                ? """{"data":[{"volid":"local:vztmpl/debian-12-standard_12.7-1_amd64.tar.zst","content":"vztmpl"},{"volid":"local:vztmpl/debian-13-standard_13.1-1_amd64.tar.zst","content":"vztmpl"}]}""" : """{"data":[]}"""));
            H.On("GET", Api + "nodes/pve1/storage/nas/content", """{"data":[{"volid":"nas:backup/vzdump-qemu-101-2026.vma.zst","vmid":101,"ctime":1700000000,"content":"backup","size":5}]}""");
            H.On("GET", Api + "nodes/pve1/network", """{"data":[{"iface":"vmbr0","type":"bridge","active":1}]}""");
            H.On("GET", Api + "cluster/backup", """{"data":[]}""");
            foreach (var g in new[] { "qemu/101", "qemu/103", "qemu/105", "lxc/102", "lxc/105" })
            {
                H.On("GET", Api + $"nodes/pve1/{g}/config", _ => (HttpStatusCode.OK, $$"""{"data":{{WebConfig}}}"""));
                H.On("GET", Api + $"nodes/pve1/{g}/snapshot", _ => (HttpStatusCode.OK, $$"""{"data":{{Snapshots}}}"""));
                H.On("GET", Api + $"nodes/pve1/{g}/pending", """{"data":[]}""");
                H.On("GET", Api + $"nodes/pve1/{g}/status/current", _ => (HttpStatusCode.OK, $$"""{"data":{"status":"{{(g == "qemu/103" ? OffStatus : g == "lxc/102" ? "running" : WebStatus)}}","uptime":{{Uptime}}} }"""));
                foreach (var a in new[] { "start", "stop", "shutdown", "reboot" }) H.On("POST", Api + $"nodes/pve1/{g}/status/{a}", _ => { if (a is "stop" or "shutdown") WebStatus = "stopped"; return (HttpStatusCode.OK, $$"""{"data":"{{Upid}}"}"""); });
                H.On("DELETE", Api + $"nodes/pve1/{g}", $$"""{"data":"{{Upid}}"}""");
                H.On("PUT", Api + $"nodes/pve1/{g}/config", """{"data":null}""");
                H.On("POST", Api + $"nodes/pve1/{g}/config", """{"data":null}""");
                H.On("PUT", Api + $"nodes/pve1/{g}/resize", """{"data":null}""");
                H.On("POST", Api + $"nodes/pve1/{g}/snapshot", $$"""{"data":"{{Upid}}"}""");
                H.On("GET", Api + $"nodes/pve1/{g}/agent/get-osinfo", _ => Agent ? (HttpStatusCode.OK, """{"data":{"result":{"pretty-name":"Debian 13"}}}""") : (HttpStatusCode.InternalServerError, """{"data":null}"""));
                H.On("POST", Api + $"nodes/pve1/{g}/agent/exec", """{"data":{"pid":7}}""");
                H.On("GET", Api + $"nodes/pve1/{g}/agent/exec-status", """{"data":{"exited":1,"exitcode":0,"out-data":"installed\npassword=hunter2\n"}}""");
            }
            H.On("POST", Api + "nodes/pve1/qemu", $$"""{"data":"{{Upid}}"}""");
            H.On("POST", Api + "nodes/pve1/lxc", $$"""{"data":"{{Upid}}"}""");
            H.On("POST", Api + "nodes/pve1/storage/local/download-url", $$"""{"data":"{{Upid}}"}""");
            H.On("GET", Api + "nodes/pve1/lxc/105/interfaces", """{"data":[{"name":"eth0","inet":"192.168.1.9/24"}]}""");
            H.On("GET", Api + $"nodes/pve1/tasks/{Uri.EscapeDataString(Upid)}/status", _ => (HttpStatusCode.OK, $$"""{"data":{"status":"stopped","exitstatus":"{{TaskResult}}"} }"""));
            Client = new PveClient(new ServerProfile { Host = "pve.lan", User = "root", Realm = "pam" }, H);
            Client.LoginAsync("pw").GetAwaiter().GetResult();
        }

        public string? DockerMachineIn(int vmid) => vmid == DockerVm ? "Docker" : null;
        public string? SshKey => "ssh-ed25519 AAAAuser me";
        public Task RefreshAsync() => Task.CompletedTask;
        public Task<(string, string)> MakeKeyAsync() => Task.FromResult(("PRIVATE", "ssh-ed25519 AAAAtemp pdc"));
        public Task<CloudBootOutput> WatchBootAsync(Guest vm, TimeSpan patience, CancellationToken ct)
        {
            var b = new CloudBootOutput();
            b.Saw("ci-info: | ens18 | True | 192.168.1.45 | 255.255.255.0 | global | x |\r\n"u8.ToArray());
            return Task.FromResult(b);
        }
        public Task<CommandResult> SshAsync(DockerMachine m, string key, string command, string? input, TimeSpan patience, Action<string>? onLine, CancellationToken ct) { Ssh.Add((command, input)); return Task.FromResult(new CommandResult(0, "", "")); }
        public Task<LxcRunResult> RunInLxcAsync(Guest g, string script, TimeSpan patience, Action<string> live, CancellationToken ct) { Live?.Invoke(live); return Task.FromResult(Lxc(g.Name, script)); }
        public Action<Action<string>>? Live;

        public string? Body(string method, string path) => H.Requests.LastOrDefault(r => r.Request.Method.Method == method && r.Request.RequestUri!.AbsolutePath == Api + path).Body is { } b ? Uri.UnescapeDataString(b.Replace('+', ' ')) : null;
        /// <summary>Everything that wasn't just reading.</summary>
        public int Writes => H.Requests.Count(r => r.Request.Method != HttpMethod.Get && !r.Request.RequestUri!.AbsolutePath.EndsWith("ticket"));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset At = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => At;
    }

    private readonly Clock _clock = new();
    private readonly McpApp _app = new() { Name = "Claude", Program = @"C:\Apps\claude.exe", Allowed = true };
    private McpHost Host(World w, McpSettings? s = null) => new(w, s ?? new McpSettings { On = true }, new McpRecord(_dir), _clock)
    { Planner = new McpPlanner(w) { Pause = TimeSpan.Zero }, CheckWait = TimeSpan.FromMilliseconds(50), RunWait = TimeSpan.FromSeconds(5) };
    private static JsonObject A(object o) => JsonSerializer.SerializeToNode(o)!.AsObject();
    private static Task Yes(McpHost h, McpEntry e) => h.ApproveAsync(e, McpHost.Signature(e.Steps));

    // ---------------------------------------------------------------- looking

    [Fact]
    public async Task Looks_straight_away_and_keeps_secrets_back()
    {
        var (w, h) = (new World(), (McpHost)null!);
        h = Host(w);
        var (text, error) = await h.CallAsync(_app, "get_guest", A(new { guest = "WEB" }), Ct);
        Assert.False(error, text);
        Assert.Contains("\"cores\":\"2\"", text);
        Assert.Contains("nas", text);
        Assert.DoesNotContain("hunter2", text);
        Assert.Equal((EntryState.Looked, "web (101)"), (h.Entries[0].State, h.Entries[0].Title));
        foreach (var t in new[] { "list_guests", "get_host", "list_storage", "list_images" })
        {
            var r = await h.CallAsync(_app, t, [], Ct);
            Assert.False(r.Error, t + ": " + r.Text);
        }
        Assert.Equal(0, w.Writes);
    }

    [Fact]
    public async Task Says_no_when_off_or_not_let_in()
    {
        var h = Host(new World(), new McpSettings());
        Assert.Contains("turned off", (await h.CallAsync(_app, "list_guests", [], Ct)).Text);
        h.TurnOn(true);
        var asked = 0;
        h.NeedsUser += _ => asked++;
        var a = h.Meet("Other", @"C:\x\app-1.2.3\other.exe");
        Assert.Same(a, h.Meet("Other", @"C:\x\app-1.2.4\other.exe"));
        Assert.Equal(1, asked);
        Assert.Contains("asking the user", (await h.CallAsync(a, "list_guests", [], Ct)).Text);
        h.Answer(a, true);
        Assert.False((await h.CallAsync(a, "list_guests", [], Ct)).Error);
        h.Disconnect(a);
        Assert.True((await h.CallAsync(a, "list_guests", [], Ct)).Error);
        Assert.NotEqual("Ask PDC", h.Meet("Ask PDC", "").Name);
        // One that's told no can't keep asking by connecting again.
        var pushy = h.Meet("Pushy", "p.exe");
        h.Answer(pushy, false);
        var before = asked;
        Assert.Contains("didn't let this app", (await h.CallAsync(h.Meet("Pushy", "p.exe"), "list_guests", [], Ct)).Text);
        Assert.Equal(before, asked);
        h.TurnOn(false);
        h.TurnOn(true);
        h.Meet("Pushy", "p.exe");
        Assert.Equal(before + 1, asked);
    }

    [Fact]
    public async Task Wrong_arguments_are_explained()
    {
        var h = Host(new World());
        async Task Says(string part, string tool, object args) => Assert.Contains(part, (await h.CallAsync(_app, tool, A(args), Ct)).Text);
        await Says("needs \"guest\"", "get_guest", new { });
        await Says("has no \"gust\"", "get_guest", new { gust = "x" });
        await Says("needs \"reason\"", "start_guest", new { guest = "off" });
        await Says("from ", "create_vm", new { name = "x", cores = 9999, reason = "r" });
        await Says("no guest called", "start_guest", new { guest = "nope", reason = "r" });
        await Says("already running", "start_guest", new { guest = "web", reason = "r" });
        await Says("can't be a guest's name", "create_vm", new { name = "x,hookscript=y", reason = "r" });
        await Says("should look like", "create_vm", new { name = "x", address = "1.2.3.4/24,gw=9.9.9.9", reason = "r" });
        await Says("no tool", "approve_request", new { request = 1 });
        Assert.DoesNotContain(h.Entries, e => e.State != EntryState.Looked);
    }

    // ---------------------------------------------------------------- asking

    [Fact]
    public async Task Nothing_happens_until_its_approved()
    {
        var w = new World();
        var h = Host(w);
        var (text, _) = await h.CallAsync(_app, "change_guest", A(new { guest = "web", memory_mb = 4096, cores = 2, reason = "More room" }), Ct);
        Assert.Contains("waiting for the user's approval", text);
        Assert.Equal(0, w.Writes);
        var e = Assert.Single(h.Waiting);
        var row = Assert.Single(e.Steps[0].Rows); // cores are already 2
        Assert.Equal(("Memory", "4 GB", "2 GB"), (row.Label, row.Value, row.Before));
        Assert.Contains("still waiting", (await h.CallAsync(_app, "check_request", A(new { request = e.Id }), Ct)).Text);

        await Yes(h, e);
        Assert.Equal(EntryState.Done, e.State);
        var sent = w.Body("PUT", "nodes/pve1/qemu/101/config") ?? w.Body("POST", "nodes/pve1/qemu/101/config");
        Assert.Contains("memory=4096", sent);
        Assert.Contains("digest=d1", sent);
        Assert.Contains("is done", (await h.CallAsync(_app, "check_request", A(new { request = e.Id }), Ct)).Text);
        await Yes(h, e); // a second press does nothing
        Assert.Equal(1, w.Writes);
    }

    [Fact]
    public async Task Asks_again_when_something_changed()
    {
        var w = new World();
        var h = Host(w);
        await h.CallAsync(_app, "change_guest", A(new { guest = "web", memory_mb = 4096, reason = "r" }), Ct);
        var e = h.Entries[0];
        w.WebConfig = w.WebConfig.Replace("2048", "8192");
        await Yes(h, e);
        Assert.True(e.ChangedSince);
        Assert.Equal((EntryState.Waiting, "8 GB"), (e.State, e.Steps[0].Rows[0].Before));
        Assert.Equal(0, w.Writes);
        await Yes(h, e);
        Assert.Equal(EntryState.Done, e.State);
    }

    [Fact]
    public async Task An_approval_only_counts_for_what_was_on_screen()
    {
        var w = new World();
        var h = Host(w);
        await h.CallAsync(_app, "start_guest", A(new { guest = "off", reason = "r" }), Ct);
        await h.ApproveAsync(h.Entries[0], "something else");
        Assert.Equal((EntryState.Waiting, 0), (h.Entries[0].State, w.Writes));
    }

    [Fact]
    public async Task Rejecting_passes_the_reason_on()
    {
        var w = new World();
        var h = Host(w);
        await h.CallAsync(_app, "stop_guest", A(new { guest = "web", reason = "r" }), Ct);
        var e = h.Entries[0];
        var waiting = Host(w); // another app can't see it
        Assert.Contains("no request", (await h.CallAsync(new McpApp { Name = "Else", Allowed = true }, "check_request", A(new { request = e.Id }), Ct)).Text);
        h.Reject(e, "stop dns instead");
        Assert.Contains("stop dns instead", (await h.CallAsync(_app, "check_request", A(new { request = e.Id }), Ct)).Text);
        await Yes(h, e);
        Assert.Equal((EntryState.Rejected, 0), (e.State, w.Writes));
    }

    [Fact]
    public async Task Requests_end_by_themselves_and_dont_pile_up()
    {
        var h = Host(new World());
        for (var i = 0; i < 10; i++) await h.CallAsync(_app, "take_snapshot", A(new { guest = "web", name = $"s{i}", reason = "r" }), Ct);
        Assert.Contains("already waiting", (await h.CallAsync(_app, "take_snapshot", A(new { guest = "web", name = "more", reason = "r" }), Ct)).Text);
        Assert.Contains("taken back", (await h.CallAsync(_app, "cancel_request", A(new { request = h.Entries[0].Id }), Ct)).Text);
        _clock.At += TimeSpan.FromMinutes(31);
        h.Tick();
        Assert.Empty(h.Waiting);
        Assert.Equal(9, h.Entries.Count(e => e.State == EntryState.Expired));
        await h.CallAsync(_app, "take_snapshot", A(new { guest = "web", name = "more", reason = "r" }), Ct);
        h.TurnOn(false);
        Assert.Equal(EntryState.Rejected, h.Entries[0].State);
    }

    [Fact]
    public async Task Permissions_decide_whether_it_asks()
    {
        var w = new World();
        var h = Host(w);
        h.SetPermission(ToolGroup.Create, Allow.Yes);
        var (text, error) = await h.CallAsync(_app, "start_guest", A(new { guest = "off", reason = "r" }), Ct);
        Assert.False(error, text);
        Assert.Contains("is done", text);
        Assert.True(h.Entries[0].WithoutAsking);
        h.SetPermission(ToolGroup.Change, Allow.Off);
        Assert.Contains("turned this off", (await h.CallAsync(_app, "stop_guest", A(new { guest = "web", reason = "r" }), Ct)).Text);
        // The sharp ones always ask, whatever the settings file says.
        h.Settings.May.Delete = h.Settings.May.Run = Allow.Yes;
        await h.CallAsync(_app, "delete_guest", A(new { guest = "web", reason = "r" }), Ct);
        await h.CallAsync(_app, "run_in_vm", A(new { guest = "web", script = "id", reason = "r" }), Ct);
        Assert.Equal(2, h.Waiting.Count());
        // A job follows its strictest step.
        await h.CallAsync(_app, "propose_job", A(new { title = "t", reason = "r", steps = new object[] { new { tool = "start_guest", arguments = new { guest = "off" } }, new { tool = "run_in_vm", arguments = new { guest = "off", script = "id" } } } }), Ct);
        Assert.Equal((EntryState.Waiting, 2), (h.Entries[0].State, h.Entries[0].Steps.Count));
    }

    // ---------------------------------------------------------------- what the steps do

    [Fact]
    public async Task Starts_a_vm_waits_for_it_and_runs_a_script_as_one_job()
    {
        var w = new World { Agent = false, WebConfig = """{"ostype":"win11","agent":"1"}""" };
        var asks = 0;
        w.H.On("GET", Api + "nodes/pve1/qemu/103/agent/get-osinfo", _ => ++asks > 3 ? (HttpStatusCode.OK, """{"data":{"result":{"pretty-name":"Windows Server 2025"}}}""") : (HttpStatusCode.InternalServerError, """{"data":null}"""));
        var h = Host(w);
        var job = A(new { title = "t", reason = "r", steps = new object[] { new { tool = "start_guest", arguments = new { guest = "off" } }, new { tool = "run_in_vm", arguments = new { guest = "off", script = "Get-Date" } } } });
        var (text, error) = await h.CallAsync(_app, "propose_job", job, Ct);
        Assert.False(error, text);
        Assert.Equal(0, asks); // it's off, so there's nothing to ask yet
        Assert.Contains(h.Entries[0].Steps[1].Rows, r => r.Value == "SYSTEM, in PowerShell");
        await Yes(h, h.Entries[0]);
        Assert.Equal((EntryState.Done, ""), (h.Entries[0].State, h.Entries[0].Outcome));
        Assert.Equal(4, asks);
        Assert.Contains("Get-Date", w.Body("POST", "nodes/pve1/qemu/103/agent/exec"));

        // It never answers: the script isn't sent, and it says what to do.
        asks = -1000;
        var before = w.H.Requests.Count(r => r.Request.RequestUri!.AbsolutePath.EndsWith("agent/exec"));
        await h.CallAsync(_app, "propose_job", job, Ct);
        await Yes(h, h.Entries[0]);
        Assert.Equal(EntryState.Failed, h.Entries[0].State);
        Assert.Contains("qemu-guest-agent", h.Entries[0].Outcome);
        Assert.Equal(before, w.H.Requests.Count(r => r.Request.RequestUri!.AbsolutePath.EndsWith("agent/exec")));

        // Turned off in its settings: no point in starting it.
        w.WebConfig = """{"ostype":"l26"}""";
        (text, error) = await h.CallAsync(_app, "propose_job", job, Ct);
        Assert.True(error);
        Assert.Contains("turned off in the settings", text);
    }

    [Theory]
    [InlineData("x-pwd: &pwd hunter2\nservices:\n  a:\n    environment:\n      THING: *pwd\n")]
    [InlineData("x-env: &env\n  THING: hunter2\nservices:\n  a:\n    environment: *env\n")]
    [InlineData("x-env: &env\n  THING: \"hunter2\"\nservices:\n  a:\n    environment:\n      <<: *env\n      B: \"1\"\n")]
    [InlineData("x-a: &a\n  THING: hunter2\nx-b: &b\n  <<: *a\nservices:\n  a:\n    environment:\n      <<: [*b, *a]\n")]
    [InlineData("x-l: &l\n  - THING=hunter2\nservices:\n  a:\n    environment: *l\n")]
    [InlineData("x-i: &i THING=hunter2\nservices:\n  a:\n    environment:\n      - *i\n      - \"B=hunter2\"\n")]
    [InlineData("services:\n  a:\n    environment:\n      ONE: &one hunter2\n      TWO: *one\n")]
    public void Hides_values_that_are_shared_in_a_compose_file(string compose)
    {
        var h = HiddenCompose.From(compose);
        Assert.DoesNotContain("hunter2", h.Text);
        Assert.Equal(compose, h.Restore(h.Text));
    }

    [Theory]
    [InlineData("access_token: Bearer abcdefghij", "access_token: (hidden)")]
    [InlineData("API_TOKEN=basic abc next", "API_TOKEN=(hidden) next")]
    [InlineData("Authorization: Bearer abcdefghij", "Authorization: Bearer (hidden)")]
    public void Hides_the_token_and_not_just_its_kind(string said, string shown) => Assert.Equal(shown, AiText.Hide(said));

    [Fact]
    public async Task Pending_settings_and_old_values_keep_their_secrets()
    {
        var row = new ShownStep("t", StepKind.Change, "x") { Rows = [new ShownRow("Notes", "password=new1", "password=old1")] }.ForRecord().Rows[0];
        Assert.Equal(("password=(hidden)", "password=(hidden)"), (row.Value, row.Before));

        var w = new World();
        w.H.On("GET", Api + "nodes/pve1/lxc/102/pending", """{"data":[{"key":"lxc.environment.runtime","pending":"THING=hunter2"},{"key":"memory","value":"512","pending":"1024"}]}""");
        var (text, _) = await Host(w).CallAsync(_app, "get_guest", A(new { guest = "dns" }), Ct);
        Assert.Contains("memory: 1024", text);
        Assert.DoesNotContain("hunter2", text);
    }

    [Fact]
    public async Task Another_app_with_the_same_name_cannot_see_a_request_after_a_restart()
    {
        var w = new World();
        await Host(w).CallAsync(_app, "stop_guest", A(new { guest = "web", reason = "r" }), Ct);
        // Only what's over is kept, so it's answered first.
        var h = Host(w);
        await h.CallAsync(_app, "stop_guest", A(new { guest = "web", reason = "r" }), Ct);
        var id = h.Entries[0].Id;
        h.Reject(h.Entries[0], "no");
        var later = Host(w);
        var other = new McpApp { Name = _app.Name, Program = @"C:\Other\thing.exe", Allowed = true };
        Assert.Contains("no request", (await later.CallAsync(other, "check_request", A(new { request = id }), Ct)).Text);
        Assert.DoesNotContain("no request", (await later.CallAsync(_app, "check_request", A(new { request = id }), Ct)).Text);
    }

    [Fact]
    public async Task Goes_by_what_a_guest_is_now_as_the_list_lags_behind()
    {
        var w = new World { Agent = false, OffStatus = "running", Uptime = 4 };
        var h = Host(w);
        var run = A(new { guest = "off", script = "id", reason = "r" });
        // Just started: it's not refused for being off, or for its agent not being up yet.
        var (text, error) = await h.CallAsync(_app, "run_in_vm", run, Ct);
        Assert.False(error, text);
        w.Agent = true;
        await Yes(h, h.Entries[0]);
        Assert.Equal(EntryState.Done, h.Entries[0].State);
        Assert.False((await h.CallAsync(_app, "stop_guest", A(new { guest = "off", reason = "r" }), Ct)).Error);
        Assert.Contains("already running", (await h.CallAsync(_app, "start_guest", A(new { guest = "off", reason = "r" }), Ct)).Text);
        // Up for a long time without an agent: that won't change by waiting.
        (w.Agent, w.Uptime) = (false, 90000);
        Assert.Contains("isn't answering", (await h.CallAsync(_app, "run_in_vm", run, Ct)).Text);
    }

    [Fact]
    public async Task Makes_a_vm_and_runs_a_script_in_it_as_one_job()
    {
        var w = new World();
        var h = Host(w);
        var (text, error) = await h.CallAsync(_app, "propose_job", A(new
        {
            title = "Web server", reason = "Asked for nginx",
            steps = new object[] { new { tool = "create_vm", arguments = new { name = "site", memory_mb = 4096 } }, new { tool = "run_in_vm", arguments = new { guest = "site", script = "apt install -y nginx" } } },
        }), Ct);
        Assert.False(error, text);
        var e = h.Entries[0];
        Assert.Equal(0, w.Writes);
        Assert.Contains(e.Steps[0].Rows, r => r is { Label: "Memory", Value: "4 GB", Chosen: false });
        Assert.Contains(e.Steps[0].Rows, r => r is { Label: "Cores", Value: "2", Chosen: true });
        Assert.Equal("apt install -y nginx", e.Steps[1].Texts[0].Text);

        await Yes(h, e);
        Assert.True(e.State == EntryState.Done, e.Outcome);
        var made = w.Body("POST", "nodes/pve1/qemu")!;
        Assert.Contains("vmid=105", made);
        Assert.Contains("AAAAuser", Uri.UnescapeDataString(made));
        Assert.Contains("size=20G", w.Body("PUT", "nodes/pve1/qemu/105/resize"));
        var install = w.Ssh.Single(s => s.Input is not null);
        Assert.Contains("qemu-guest-agent", install.Input);
        Assert.Contains("grep -vF 'AAAAtemp'", install.Input);
        // The AI gets the output with the password out of it, and the record has no output at all.
        Assert.Contains("installed", e.Result);
        Assert.DoesNotContain("hunter2", e.Result);
        Assert.DoesNotContain("installed", File.ReadAllText(Path.Combine(_dir, "record.jsonl")));
    }

    [Fact]
    public async Task A_job_stops_at_the_first_failure_and_says_whats_left()
    {
        var w = new World { TaskResult = "OK" };
        var h = Host(w);
        await h.CallAsync(_app, "propose_job", A(new { title = "t", reason = "r", steps = new object[] {
            new { tool = "grow_disk", arguments = new { guest = "web", add_gb = 5 } }, new { tool = "take_snapshot", arguments = new { guest = "web", name = "after" } }, new { tool = "stop_guest", arguments = new { guest = "web" } } } }), Ct);
        w.TaskResult = "no space left";
        await Yes(h, h.Entries[0]);
        var e = h.Entries[0];
        Assert.Equal((EntryState.Failed, 1), (e.State, e.StepsDone));
        Assert.Contains("Step 2 of 3 failed", e.Outcome);
        Assert.Contains("no space left", e.Outcome);
        Assert.Contains("isn't undone", e.Outcome);
        Assert.Equal("running", w.WebStatus);
    }

    [Fact]
    public async Task Containers_are_unprivileged_and_use_the_newest_template()
    {
        var w = new World();
        var h = Host(w);
        await h.CallAsync(_app, "create_container", A(new { name = "box", template = "debian", reason = "r" }), Ct);
        await Yes(h, h.Entries[0]);
        Assert.True(h.Entries[0].State == EntryState.Done, h.Entries[0].Outcome);
        var made = w.Body("POST", "nodes/pve1/lxc")!;
        Assert.Contains("debian-13", made);
        Assert.Contains("unprivileged=1", made);
        Assert.Contains("192.168.1.9", h.Entries[0].Result);
    }

    [Fact]
    public async Task Deleting_shows_what_goes_and_refuses_what_is_protected()
    {
        var w = new World { DockerVm = 101 };
        var h = Host(w);
        await h.CallAsync(_app, "delete_guest", A(new { guest = "web", reason = "r" }), Ct);
        var s = h.Entries[0].Steps[0];
        Assert.Equal(StepKind.Delete, s.Kind);
        Assert.Contains(s.Rows, r => r.Label == "Disks deleted" && r.Value.Contains("20 GB"));
        Assert.Contains(s.Rows, r => r.Label == "Snapshots deleted" && r.Value == "clean");
        Assert.Contains(s.Rows, r => r.Label == "Backups" && r.Value.Contains("nas"));
        Assert.Contains(s.Warnings, x => x.Contains("Docker machine"));
        await Yes(h, h.Entries[0]);
        Assert.Equal("stopped", w.WebStatus);
        Assert.Contains(w.H.Requests, r => r.Request.Method == HttpMethod.Delete);
        w.WebConfig = """{"protection":1}""";
        Assert.Contains("protected", (await h.CallAsync(_app, "delete_guest", A(new { guest = "off", reason = "r" }), Ct)).Text);
    }

    [Fact]
    public async Task Runs_in_containers_through_the_host_and_reports_failures()
    {
        var w = new World { Lxc = (_, _) => new(3, "it broke") };
        var h = Host(w);
        Assert.Contains("Use run_in_container", (await h.CallAsync(_app, "run_in_vm", A(new { guest = "dns", script = "id", reason = "r" }), Ct)).Text);
        await h.CallAsync(_app, "run_in_container", A(new { guest = "dns", script = "echo \u202Ehi", reason = "r" }), Ct);
        Assert.Contains("<U+202E>", h.Entries[0].Steps[0].Texts[0].Text); // tricks are visible
        await Yes(h, h.Entries[0]);
        Assert.Equal("The script ended with exit code 3.", h.Entries[0].Outcome);
        var (text, error) = await h.CallAsync(_app, "check_request", A(new { request = h.Entries[0].Id }), Ct);
        Assert.True(error);
        Assert.Contains("it broke", text);
    }

    [Fact]
    public async Task The_record_comes_back_without_secrets()
    {
        var w = new World();
        var h = Host(w);
        await h.CallAsync(_app, "run_in_vm", A(new { guest = "web", script = "mysql --password=s3cret", reason = "r" }), Ct);
        h.Reject(h.Entries[0], "no");
        Assert.DoesNotContain("s3cret", File.ReadAllText(Path.Combine(_dir, "record.jsonl")));
        var again = Host(w);
        Assert.Equal((EntryState.Rejected, "no", h.Entries[0].Id), (again.Entries[0].State, again.Entries[0].Outcome, again.Entries[0].Id));
        await again.CallAsync(_app, "list_guests", [], Ct);
        Assert.Equal(h.Entries[0].Id + 1, again.Entries[0].Id);
        _clock.At += TimeSpan.FromDays(91);
        Assert.Empty(new McpRecord(_dir).Load(_clock.At));
    }

    [Fact]
    public async Task Signing_in_elsewhere_stops_the_rest_of_a_job()
    {
        var w = new World();
        var h = Host(w);
        await h.CallAsync(_app, "propose_job", A(new { title = "t", reason = "r", steps = new object[] {
            new { tool = "run_in_container", arguments = new { guest = "dns", script = "id" } }, new { tool = "stop_guest", arguments = new { guest = "web" } } } }), Ct);
        w.Lxc = (_, _) => { w.Client = new World().Client; return new(0, ""); };
        await Yes(h, h.Entries[0]);
        Assert.Equal((EntryState.Failed, 1), (h.Entries[0].State, h.Entries[0].StepsDone));
        Assert.Contains("another host", h.Entries[0].Outcome);
        Assert.Equal("running", w.WebStatus);
    }

    // ---------------------------------------------------------------- pieces

    [Theory]
    [InlineData("DB_PASSWORD=abc123 next", "DB_PASSWORD=(hidden) next")]
    [InlineData("\"apiKey\": \"abc\", \"x\": 1", "\"apiKey\": (hidden), \"x\": 1")]
    [InlineData("postgres://me:pw@db/x", "postgres://me:(hidden)@db/x")]
    [InlineData("Authorization: Bearer abcdefghijkl", "Authorization: Bearer (hidden)")]
    [InlineData("the password was changed", "the password was changed")]
    public void Hides_secrets(string text, string shown) => Assert.Equal(shown, AiText.Hide(text));

    [Fact]
    public void Compose_secrets_survive_a_round_trip()
    {
        const string compose = "services:\n  db:\n    image: postgres:17\n    environment:\n      POSTGRES_PASSWORD: \"hunter2\"\n      URL: ${URL}\n  app:\n    image: app\n    command: run --token=abc\n    environment:\n      - KEY=s3cret\n      - \"TWO=x y\"\n";
        var h = HiddenCompose.From(compose);
        foreach (var s in new[] { "hunter2", "s3cret", "abc", "x y" }) Assert.DoesNotContain(s, h.Text);
        Assert.Contains("${URL}", h.Text);
        Assert.Equal(compose, h.Restore(h.Text));
        Assert.Equal(compose.Replace("postgres:17", "postgres:18"), h.Restore(h.Text.Replace("postgres:17", "postgres:18")));
        Assert.Throws<McpProblem>(() => h.Restore("(hidden-99)"));
        Assert.Throws<McpProblem>(() => h.Restore("(hidden)"));
        Assert.Equal(compose, HiddenCompose.From(compose.Replace("\n", "\r\n")).Restore(h.Text));
    }

    [Fact]
    public void Reach_spots_what_leaves_the_container()
    {
        Assert.Empty(McpPlanner.Reach("services:\n  a:\n    image: nginx\n    volumes:\n      - data:/data\n"));
        Assert.Equal(3, McpPlanner.Reach("services:\n  a:\n    privileged: true\n    volumes:\n      - /var/run/docker.sock:/var/run/docker.sock\n").Count);
        Assert.Single(McpPlanner.Reach("docker run -v /srv/media:/media jellyfin/jellyfin"));
        Assert.Single(McpPlanner.Reach("docker run --privileged x"));
    }

    [Fact]
    public void Reads_a_scripts_output_between_the_marks()
    {
        const string mark = "abc";
        Assert.Null(LxcRun.Read("root@pve1:~# printf PDCB abc", mark));
        Assert.Equal(new LxcRunResult(null, "half"), LxcRun.Read("x\r\nPDCBabc\r\nhalf", mark));
        Assert.Equal(new LxcRunResult(4, "one\ntwo"), LxcRun.Read("x\r\nPDCBabc\r\n\x1b[32mone\x1b[0m\r\ntwo\r\nPDCEabc:4:\r\n", mark));
        // What's typed never contains a finished mark, so its echo can't be taken for one.
        var typed = LxcRun.Typed(102, "echo 'PDCEND'\nrm x; \"$(id)\"", mark);
        Assert.DoesNotContain("PDCB" + mark, typed);
        Assert.DoesNotContain("$(id)", typed);
        // Ending the shell can lose the end mark on its way back, so PDC hangs up instead.
        Assert.EndsWith(" $r\n", typed);
        Assert.All(typed.Split('\n'), l => Assert.True(l.Length < 1000));
    }

    [Fact]
    public void Keeps_lines_that_came_through_several_terminals()
    {
        // Each terminal on the way adds a \r: apt has one for dpkg, pct exec has one, and so does the host's shell.
        const string apt = "PDCBabc\r\nReading package lists... 0%\r\rReading package lists... Done\r\r\r\n"
            + "\u001b7Setting up curl (8.14.1-2) ...\r\r\r\n\u001b8\r\r\n0 upgraded\r\r\nPDCEabc:0:\r\n";
        var want = "Reading package lists... Done\nSetting up curl (8.14.1-2) ...\n\n0 upgraded";
        Assert.Equal(new LxcRunResult(0, want), LxcRun.Read(apt, "abc"));
        Assert.Equal(want, LxcRun.Live(apt, "abc"));
        // Only what's written over goes, so a line doesn't blink out while the next part is on its way.
        Assert.Equal("one\n40%", LxcRun.Live("PDCBabc\r\none\r\n20%\r40%\r", "abc"));
    }

    [Fact]
    public void Shows_a_scripts_output_while_it_runs()
    {
        const string mark = "abc";
        Assert.Null(LxcRun.Live("root@pve1:~# ", mark));
        Assert.Equal("", LxcRun.Live("PDCBabc\r\n", mark));
        Assert.Equal("10%\n\nnext", LxcRun.Live("PDCBabc\r\n5%\r10%\r\n\r\nnext", mark));
        Assert.Equal("done", LxcRun.Live("PDCBabc\r\ndone\r\nPDCEa", mark)); // half an end mark
        Assert.Equal("done", LxcRun.Live("PDCBabc\r\ndone\r\nPDCEabc:0:\r\nroot@pve1:~# ", mark));
        Assert.Equal("PDCEx", LxcRun.Live("PDCBabc\r\nPDCEx", mark));
        var most = LxcRun.Live("PDCBabc\r\n" + string.Concat(Enumerable.Range(0, 9000).Select(i => $"line {i:0000}\r\n")), mark)!;
        Assert.InRange(most.Length, 40_000, 60_000);
        Assert.StartsWith("line ", most);
        Assert.EndsWith("line 8999", most);
    }

    [Fact]
    public async Task What_a_command_prints_reaches_the_user_but_not_the_record()
    {
        var w = new World();
        var h = Host(w);
        var during = "";
        w.Live = live => { live("one\r\ntoken=hunter2"); during = h.Entries[0].Output(0); };
        w.Lxc = (_, _) => new(0, "one\ntwo");
        await h.CallAsync(_app, "run_in_container", A(new { guest = "dns", script = "x", reason = "r" }), Ct);
        await Yes(h, h.Entries[0]);
        Assert.Equal("one\ntoken=(hidden)", during);
        Assert.Equal((EntryState.Done, "one\ntwo", ""), (h.Entries[0].State, h.Entries[0].Output(0), h.Entries[0].Output(1)));
        Assert.DoesNotContain("two", File.ReadAllText(Path.Combine(_dir, "record.jsonl")));

        w.Lxc = (_, _) => new(3, "it broke");
        await h.CallAsync(_app, "run_in_container", A(new { guest = "dns", script = "x", reason = "r" }), Ct);
        await Yes(h, h.Entries[0]);
        Assert.Equal((EntryState.Failed, "it broke"), (h.Entries[0].State, h.Entries[0].Output(0)));
    }

    [Fact]
    public async Task Reads_what_a_script_in_a_VM_has_printed_so_far()
    {
        var w = new World();
        var (polls, reads) = (0, 0);
        w.H.On("GET", Api + "nodes/pve1/qemu/101/agent/exec-status", _ => (HttpStatusCode.OK, ++polls < 4 ? """{"data":{"exited":0}}""" : """{"data":{"exited":1,"exitcode":0,"out-data":"a\nb\nc\n"}}"""));
        w.H.On("GET", Api + "nodes/pve1/qemu/101/agent/file-read", _ => ++reads == 1 ? (HttpStatusCode.InternalServerError, """{"data":null}""") : (HttpStatusCode.OK, reads < 4 ? """{"data":{"content":"a\n"}}""" : """{"data":{"content":"a\nb\n"}}"""));
        var seen = new List<string>();
        var vm = new Pdc.Core.Models.Guest { VmId = 101, Node = "pve1", Name = "web", Type = Pdc.Core.Models.GuestType.Qemu, Status = "running" };
        var r = await VmRun.RunAsync(w.Client!, vm, "echo it's", TimeSpan.FromSeconds(20), seen.Add, TimeSpan.FromMilliseconds(100), Ct);
        Assert.Equal((0, "a\nb\nc\n"), (r.ExitCode, r.Output));
        Assert.Equal(["a\n", "a\nb\n"], seen);
        // Given up on: what there was isn't lost.
        (polls, reads) = (-1000, 1);
        r = await VmRun.RunAsync(w.Client!, vm, "x", TimeSpan.FromMilliseconds(600), _ => { }, TimeSpan.FromMilliseconds(100), Ct);
        Assert.Equal((false, "a\nb\n"), (r.Exited, r.Output));
    }

    [Theory]
    [InlineData("pdc-out", "umask; echo \"it's\"; echo oops >&2; exit 4")]
    [InlineData("no-such-folder/x", "umask; echo \"it's\"; echo oops; exit 4")] // nowhere to keep it, but it still runs
    public async Task A_script_in_a_VM_runs_as_it_would_without_the_file(string file, string script)
    {
        const string sh = @"C:\Program Files\Git\bin\sh.exe";
        Assert.SkipUnless(File.Exists(sh), "needs Git's sh");
        Directory.CreateDirectory(_dir);
        async Task<(int, string)> Run(params string[] args)
        {
            var info = new System.Diagnostics.ProcessStartInfo(sh) { WorkingDirectory = _dir, RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false };
            foreach (var a in args) info.ArgumentList.Add(a);
            using var p = System.Diagnostics.Process.Start(info)!;
            p.StandardInput.Close();
            var said = await p.StandardOutput.ReadToEndAsync(Ct);
            await p.WaitForExitAsync(Ct);
            return (p.ExitCode, said);
        }
        var plain = await Run("-c", script);
        var (code, said) = await Run("-c", VmRun.Wrapper, "sh", file, script);
        Assert.Equal(4, code);
        Assert.StartsWith(plain.Item2.Split('\n')[0] + "\nit's\noops", said); // the script's own umask is what it was
        Assert.False(File.Exists(Path.Combine(_dir, file)));
    }

    [Theory]
    [InlineData("echo \"it's $((1+2))\"; echo oops >&2; exit 4", 4, "it's 3\noops")]
    [InlineData("cat; echo 'PDCEND'\necho end", 0, "PDCEND\nend")] // nothing on standard input, and no way out of the wrapping
    public async Task What_is_typed_works_in_a_real_shell(string script, int code, string output)
    {
        const string sh = @"C:\Program Files\Git\bin\sh.exe";
        Assert.SkipUnless(File.Exists(sh), "needs Git's sh");
        // Stands in for pct: checks the number, then runs the rest here.
        const string pct = "pct() { [ \"$1 $2 $3\" = 'exec 102 --' ] || return 99; shift 3; \"$@\"; }\n";
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(sh) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
        var err = p.StandardError.ReadToEndAsync(Ct);
        await p.StandardInput.WriteAsync((pct + LxcRun.Typed(102, script + "\n" + new string('#', 3000), "abc")).AsMemory(), Ct);
        p.StandardInput.Close();
        Assert.Equal(new LxcRunResult(code, output), LxcRun.Read(await p.StandardOutput.ReadToEndAsync(Ct), "abc"));
        await err;
    }

    [Fact]
    public async Task Talks_over_the_pipe()
    {
        var h = Host(new World());
        var name = McpPipe.Name(_dir);
        using var turn = new SemaphoreSlim(1, 1);
        using var server = new McpPipeServer(name, h, f => f());
        server.Listen(true);
        await using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(5000, Ct);
        var reader = new McpPipe.Reader(pipe);
        await McpPipe.WriteAsync(pipe, new JsonObject { ["app"] = "Tester" }, Ct);
        async Task<string> Call(int id, string tool)
        {
            await McpPipe.WriteAsync(pipe, new JsonObject { ["id"] = id, ["tool"] = tool, ["arguments"] = new JsonObject() }, Ct);
            var m = await McpPipe.ReadAsync(reader, Ct);
            Assert.Equal(id, (int)m!["id"]!);
            return (string)m["text"]!;
        }
        Assert.Contains("asking the user", await Call(1, "list_guests"));
        var app = Assert.Single(h.Strangers);
        Assert.Equal(1, app.Connections);
        h.Answer(app, true);
        Assert.Contains("\"web\"", await Call(2, "list_guests"));
        server.Listen(false);
        Assert.Null(await McpPipe.ReadAsync(reader, Ct));
    }

    [Fact]
    public void Every_tool_has_a_plan_and_a_reason()
    {
        foreach (var t in ToolCatalog.All.Where(t => t.Group is not (ToolGroup.Look or ToolGroup.Requests)))
            Assert.Contains(t.Schema["required"]!.AsArray(), r => (string)r! == "reason");
        Assert.DoesNotContain(ToolCatalog.All, t => t.Name.Contains("approve"));
        Assert.Equal(ToolCatalog.All.Count, ToolCatalog.All.Select(t => t.Name).Distinct().Count());
        Assert.Equal(CloudInit.Images.Count, ToolCatalog.Images.Length);
    }
}
