using Pdc.Core.Api;
using Pdc.Core.Models;

namespace Pdc.Core.Tests;

public class StorageTests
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
    public async Task Upload_sends_content_and_file_as_multipart_with_csrf()
    {
        var (c, h) = LoggedIn();
        h.On("POST", Api + "nodes/pve1/storage/local/upload", """{"data":"UPID:pve1:1:2:3:imgcopy::root@pam:"}""");
        var file = Path.Combine(Path.GetTempPath(), $"pdc-test-{Guid.NewGuid():N}.iso");
        await File.WriteAllBytesAsync(file, new byte[3000], TestContext.Current.CancellationToken);
        try
        {
            var seen = new List<double>();
            var upid = await c.UploadAsync("pve1", "local", "iso", file, new Progress<double>(seen.Add), TestContext.Current.CancellationToken);
            Assert.StartsWith("UPID:", upid);
            var (req, body) = h.Requests.Last();
            Assert.Equal("multipart/form-data", req.Content!.Headers.ContentType!.MediaType);
            Assert.Contains("name=content", body);
            Assert.Contains("name=filename; filename=" + Path.GetFileName(file), body);
            Assert.True(req.Headers.Contains("CSRFPreventionToken"));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task Download_url_leaves_out_empty_checksum()
    {
        var (c, h) = LoggedIn();
        h.On("POST", Api + "nodes/pve1/storage/local/download-url", """{"data":"UPID:pve1:1:2:3:download::root@pam:"}""");
        await c.DownloadUrlAsync("pve1", "local", "iso", "https://example.org/a.iso", "a.iso", ct: TestContext.Current.CancellationToken);
        var body = h.Requests.Last().Body!;
        Assert.Contains("content=iso", body);
        Assert.Contains("filename=a.iso", body);
        Assert.DoesNotContain("checksum", body);
    }

    [Fact]
    public async Task Appliances_list_system_templates_first()
    {
        var (c, h) = LoggedIn();
        h.On("GET", Api + "nodes/pve1/aplinfo", """
            {"data":[{"template":"turnkey-wordpress_18.0-1_amd64.tar.gz","section":"turnkeylinux","os":"debian-12","headline":"WordPress"},
                     {"template":"debian-12-standard_12.7-1_amd64.tar.zst","section":"system","os":"debian-12","headline":"Debian 12 Bookworm (standard)"}]}
            """);
        var list = await c.GetAppliancesAsync("pve1", TestContext.Current.CancellationToken);
        Assert.Equal("system", list[0].Section);
        Assert.Equal(2, list.Count);
    }

    [Fact]
    public async Task Delete_volume_escapes_the_volume_id()
    {
        var (c, h) = LoggedIn();
        h.On("DELETE", Api + "nodes/pve1/storage/local/content/local%3Aiso%2Fa.iso", """{"data":null}""");
        var upid = await c.DeleteVolumeAsync("pve1", "local", "local:iso/a.iso", TestContext.Current.CancellationToken);
        Assert.Equal("", upid);
        Assert.Contains("local%3Aiso%2Fa.iso", h.Requests.Last().Request.RequestUri!.OriginalString);
    }

    [Theory]
    [InlineData("local:iso/debian-12.iso", "debian-12.iso")]
    [InlineData("local:vztmpl/alpine.tar.xz", "alpine.tar.xz")]
    public void File_name_from_volume_id(string volid, string name) => Assert.Equal(name, new StorageItem(volid, "iso", 1).FileName);
}
