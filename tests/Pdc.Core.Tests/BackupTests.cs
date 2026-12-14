using Pdc.Core.Api;
using Pdc.Core.Models;

namespace Pdc.Core.Tests;

public class BackupTests
{
    private const string Api = "/api2/json/";

    private static (PveClient, FakeHandler) LoggedIn()
    {
        var h = new FakeHandler().On("POST", Api + "access/ticket",
            """{"data":{"ticket":"PVE:root@pam:1","CSRFPreventionToken":"csrf","username":"root@pam"}}""");
        var c = new PveClient(new ServerProfile { Host = "pve.lan", User = "root", Realm = "pam" }, h);
        c.LoginAsync("pw").GetAwaiter().GetResult();
        return (c, h);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Backups_parse_newest_first_with_type_from_name_when_missing()
    {
        var (c, h) = LoggedIn();
        h.On("GET", Api + "nodes/pve1/storage/local/content", """
            {"data":[
              {"volid":"local:backup/vzdump-qemu-101-2026_12_01-02_00_00.vma.zst","ctime":1764554400,"size":1000,"format":"vma.zst","notes":"web","protected":1,"vmid":101,"subtype":"qemu"},
              {"volid":"local:backup/vzdump-lxc-200-2026_12_10-02_00_00.tar.zst","ctime":1765332000,"size":500,"format":"tar.zst"}]}
            """);
        var list = await c.GetBackupsAsync("pve1", "local", ct: Ct);
        Assert.Contains("content=backup", h.Requests.Last().Request.RequestUri!.Query);
        Assert.Equal(200, list[0].VmId);
        Assert.Equal("lxc", list[0].Subtype);
        Assert.False(list[0].IsVm);
        Assert.True(list[1].Protected);
        Assert.Equal("web", list[1].Notes);
        Assert.Equal("vzdump-qemu-101-2026_12_01-02_00_00.vma.zst", list[1].FileName);
        Assert.Equal(123, BackupItem.VmIdFromName("pbs:backup/vm/123/2026-12-01T02:00:00Z"));
        Assert.Equal("qemu", BackupItem.SubtypeFromName("pbs:backup/vm/123/2026-12-01T02:00:00Z"));
    }

    [Fact]
    public async Task Backup_now_and_restore_send_the_right_forms()
    {
        var (c, h) = LoggedIn();
        h.On("POST", Api + "nodes/pve1/vzdump", """{"data":"UPID:pve1:1:2:3:vzdump::root@pam:"}""");
        h.On("POST", Api + "nodes/pve1/qemu", """{"data":"UPID:pve1:1:2:3:qmrestore:150:root@pam:"}""");
        h.On("POST", Api + "nodes/pve1/lxc", """{"data":"UPID:pve1:1:2:3:vzrestore:250:root@pam:"}""");

        await c.BackupNowAsync("pve1", [101, 200], "local", "snapshot", "zstd", "{{guestname}}", protect: true, Ct);
        var body = h.Requests.Last().Body!;
        Assert.Contains("vmid=101%2C200", body);
        Assert.Contains("notes-template=%7B%7Bguestname%7D%7D", body);
        Assert.Contains("protected=1", body);

        var vm = new BackupItem("local:backup/vzdump-qemu-101-x.vma.zst", "local", 101, "qemu", 0, 0, "", null, false, null);
        await c.RestoreAsync("pve1", vm, 150, "local-lvm", unique: true, overwrite: false, start: false, ct: Ct);
        body = h.Requests.Last().Body!;
        Assert.Contains("archive=local%3Abackup", body);
        Assert.Contains("unique=1", body);
        Assert.DoesNotContain("force", body);

        var ct = vm with { VolId = "local:backup/vzdump-lxc-200-x.tar.zst", Subtype = "lxc", VmId = 200 };
        await c.RestoreAsync("pve1", ct, 200, null, unique: false, overwrite: true, start: true, unprivileged: true, ct: Ct);
        body = h.Requests.Last().Body!;
        Assert.Contains("ostemplate=local%3Abackup", body);
        Assert.Contains("restore=1", body);
        Assert.Contains("force=1", body);
        Assert.Contains("unprivileged=1", body);
    }

    [Fact]
    public async Task Attributes_and_extract_config()
    {
        var (c, h) = LoggedIn();
        h.On("PUT", Api + "nodes/pve1/storage/local/content/local%3Abackup%2Fa.vma.zst", """{"data":null}""");
        h.On("GET", Api + "nodes/pve1/vzdump/extractconfig", """{"data":"cores: 2\nmemory: 2048\n"}""");
        await c.SetBackupAttributesAsync("pve1", "local", "local:backup/a.vma.zst", "keep me", true, Ct);
        Assert.Contains("protected=1", h.Requests.Last().Body);
        Assert.Contains("notes=keep+me", h.Requests.Last().Body);
        Assert.StartsWith("cores: 2", await c.ExtractBackupConfigAsync("pve1", "local:backup/a.vma.zst", Ct));
    }

    [Fact]
    public void Job_changes_clear_the_other_selection_key()
    {
        var job = BackupJob.From(new Dictionary<string, string>
        {
            ["id"] = "backup-1", ["schedule"] = "sun 01:00", ["storage"] = "local", ["vmid"] = "100,101",
            ["mode"] = "snapshot", ["compress"] = "zstd", ["enabled"] = "1", ["mailto"] = "x@y", ["next-run"] = "1765760400",
        });
        Assert.Equal("100, 101", job.Selection);
        Assert.NotNull(job.NextRun);
        Assert.Empty(job.ToForm(isNew: false));

        job.All = true;
        job.Exclude = [101];
        var form = job.ToForm(isNew: false);
        Assert.Equal("1", form["all"]);
        Assert.Equal("101", form["exclude"]);
        Assert.Equal("vmid", form["delete"]);
        Assert.Equal("All guests except 101", job.Selection);

        var run = job.VzdumpParams();
        Assert.False(run.ContainsKey("schedule"));
        Assert.False(run.ContainsKey("next-run"));
        Assert.Equal("x@y", run["mailto"]);
    }

    [Fact]
    public void New_job_form_and_retention()
    {
        var job = new BackupJob { Schedule = "daily", Storage = "local", VmIds = [100], PruneBackups = Retention.Format(new Dictionary<string, int> { ["keep-daily"] = 7, ["keep-last"] = 3, ["keep-weekly"] = 0 }) };
        var form = job.ToForm(isNew: true);
        Assert.Equal("keep-last=3,keep-daily=7", form["prune-backups"]);
        Assert.Equal("100", form["vmid"]);
        Assert.False(form.ContainsKey("all"));
        Assert.False(form.ContainsKey("node"));
        Assert.Equal("3 last, 7 daily", Retention.Describe(form["prune-backups"]));
        Assert.Equal("keep all", Retention.Describe(""));
    }

    [Fact]
    public async Task Run_job_now_limits_to_given_guests_and_lists_jobs()
    {
        var (c, h) = LoggedIn();
        h.On("GET", Api + "cluster/backup", """{"data":[{"id":"backup-a","all":1,"exclude":"105","schedule":"21:00","storage":"local","mode":"snapshot","enabled":1,"type":"vzdump"}]}""");
        h.On("POST", Api + "nodes/pve1/vzdump", """{"data":"UPID:pve1:1:2:3:vzdump::root@pam:"}""");
        var job = Assert.Single(await c.GetBackupJobsAsync(Ct));
        Assert.True(job.All);
        await c.RunBackupJobAsync(job, "pve1", ct: Ct);
        Assert.Contains("all=1", h.Requests.Last().Body);
        Assert.Contains("exclude=105", h.Requests.Last().Body);
        Assert.DoesNotContain("schedule", h.Requests.Last().Body);
        await c.RunBackupJobAsync(job, "pve1", [100], Ct);
        Assert.DoesNotContain("all=1", h.Requests.Last().Body);
        Assert.Contains("vmid=100", h.Requests.Last().Body);
    }

    [Fact]
    public async Task Prune_preview_and_not_backed_up()
    {
        var (c, h) = LoggedIn();
        h.On("GET", Api + "nodes/pve1/storage/local/prunebackups", """{"data":[{"volid":"a","vmid":100,"ctime":1,"mark":"remove"},{"volid":"b","vmid":100,"ctime":2,"mark":"keep"}]}""");
        h.On("GET", Api + "cluster/backup-info/not-backed-up", """{"data":[{"vmid":104,"name":"scratch","type":"lxc"}]}""");
        var marks = await c.PreviewPruneAsync("pve1", "local", "keep-last=1", 100, "qemu", Ct);
        Assert.Equal("keep", marks[0].Mark);
        Assert.Contains("prune-backups=keep-last%3D1", h.Requests.Last().Request.RequestUri!.Query);
        Assert.Equal("scratch", Assert.Single(await c.GetNotBackedUpAsync(Ct)).Name);
    }
}
