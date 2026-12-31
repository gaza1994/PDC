using System.Net;
using System.Text;
using Pdc.Core.Docker;

namespace Pdc.Core.Tests;

public class DockerJoinTests
{
    private const string Key = "ssh-ed25519 AAAAkey PDC";
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static DockerImage Image(string name, string id = "sha256:1", params string[] digests) => new(id, name, name, 1, Now) { Digests = digests };

    [Theory]
    [InlineData("192.168.1.20", "192.168.1.20", 22)]
    [InlineData(" docker.lan:2222 ", "docker.lan", 2222)]
    public void Reads_an_address(string typed, string host, int port) => Assert.Equal((host, port), DockerJoin.Address(typed));

    [Theory]
    [InlineData("")]
    [InlineData("a b")]
    [InlineData("-oProxyCommand=calc")]
    [InlineData("host\nProxyCommand calc")]
    [InlineData("host:0")]
    [InlineData("host:ssh")]
    [InlineData("root@host")]
    public void Refuses_what_isnt_an_address(string typed) => Assert.Null(DockerJoin.Address(typed));

    [Fact]
    public void Reads_the_identity_only_when_let_in()
    {
        Assert.Null(DockerJoin.HostKeys("Docker isn't installed on that machine.\n"));
        Assert.Equal(["ssh-ed25519 AAAA", "ecdsa-sha2-nistp256 BBBB"], DockerJoin.HostKeys($"noise\r\n{DockerScripts.LetIn}\r\nssh-ed25519 AAAA root@x\r\necdsa-sha2-nistp256 BBBB root@x\r\n"));
        Assert.Empty(DockerJoin.HostKeys(DockerScripts.LetIn)!);
    }

    [Fact]
    public void Skips_addresses_that_only_work_on_the_machine() => Assert.Equal("10.0.0.5", DockerJoin.Best(["127.0.0.1", "169.254.3.4", "10.0.0.5", "172.17.0.1"]));

    [Fact]
    public void The_command_carries_the_whole_script()
    {
        var c = DockerScripts.LetInCommand(Key);
        Assert.DoesNotContain('\n', c);
        Assert.Equal(DockerScripts.LetInScript(Key).ReplaceLineEndings("\n"), Encoding.UTF8.GetString(Convert.FromBase64String(c.Split(' ')[1])));
    }

    [Fact]
    public void Ssh_uses_the_machines_own_user_and_port()
    {
        var c = new DockerSsh(new DockerMachine { Address = "10.0.0.5", User = "root", Port = 2222 }, "ssh.exe").Config();
        Assert.Contains("  User root\n  Port 2222\n", c);
        Assert.Contains("  User pdc\n  Port 22\n", new DockerSsh(new DockerMachine { Address = "10.0.0.5" }, "ssh.exe").Config());
    }

    [Fact]
    public void Helper_scripts_end_their_files_at_the_start_of_a_line()
    {
        foreach (var s in new[] { DockerScripts.Helpers, DockerScripts.OwnHelpers, DockerScripts.Install(true) })
        {
            var lines = s.ReplaceLineEndings("\n").Split('\n');
            Assert.Equal(lines.Count(l => l.EndsWith("<<'PDC'", StringComparison.Ordinal)), lines.Count(l => l == "PDC"));
            Assert.Contains("#!/bin/sh", lines);
        }
    }

    [Fact]
    public void An_image_is_newer_when_its_registry_says_something_else()
    {
        var i = Image("nginx:1", "sha256:1", "sha256:a", "sha256:b");
        Dictionary<string, ImageCheck> Said(string digest, string on = "sha256:1") => new() { ["nginx:1"] = new(Now, on, digest) };
        Assert.True(ImageUpdates.IsNewer(i, Said("sha256:c")));
        Assert.False(ImageUpdates.IsNewer(i, Said("sha256:b")));
        Assert.False(ImageUpdates.IsNewer(i, Said("")));               // the registry wouldn't say
        Assert.False(ImageUpdates.IsNewer(i, Said("sha256:c", "sha256:0"))); // updated since it was asked
        Assert.False(ImageUpdates.IsNewer(Image("mine:1"), Said("sha256:c"))); // built here
    }

    [Fact]
    public async Task Asks_only_about_what_is_due()
    {
        var images = new[] { Image("a:1", "1", "x"), Image("b:1", "1", "x"), Image("c:1", "2", "x"), Image("mine:1", "1"), Image("p@sha256:9", "1", "x") };
        var checks = new Dictionary<string, ImageCheck> { ["a:1"] = new(Now.AddHours(-1), "1", "x"), ["b:1"] = new(Now.AddHours(-13), "1", "x"), ["c:1"] = new(Now, "1", "x"), ["gone:1"] = new(Now, "1", "x") };
        var asked = new List<string>();
        Task<string> Ask(string r) { asked.Add(r); return Task.FromResult("y"); }
        Assert.Null(await ImageUpdates.CheckAsync(images, checks, false, Now, Ask));
        Assert.Equal(["b:1", "c:1"], asked);
        Assert.Equal(["a:1", "b:1", "c:1"], checks.Keys.Order());
        asked.Clear();
        await ImageUpdates.CheckAsync(images, checks, true, Now, Ask);
        Assert.Equal(["a:1", "b:1", "c:1"], asked);
    }

    [Fact]
    public async Task A_private_image_is_skipped_but_a_limit_stops_that_registry()
    {
        var images = new[] { Image("a:1", "1", "x"), Image("b:1", "1", "x"), Image("c:1", "1", "x"), Image("ghcr.io/me/d:1", "1", "x"), Image("nas:5000/e:1", "1", "x"), Image("nas:5000/f:1", "1", "x"), Image("quay.io/g:1", "1", "x") };
        var asked = new List<string>();
        var checks = new Dictionary<string, ImageCheck>();
        var why = await ImageUpdates.CheckAsync(images, checks, false, Now, r =>
        {
            asked.Add(r);
            return r[0] switch
            {
                'a' => throw new InvalidOperationException("denied: requested access to the resource is denied"),
                'b' => throw new InvalidOperationException("toomanyrequests: You have reached your unauthenticated pull rate limit"),
                'n' => throw new TimeoutException("no answer"),
                _ => Task.FromResult("y"),
            };
        });
        Assert.Equal("docker.io: toomanyrequests: You have reached your unauthenticated pull rate limit\nnas:5000: no answer", why);
        Assert.Equal(["a:1", "b:1", "ghcr.io/me/d:1", "nas:5000/e:1", "quay.io/g:1"], asked);
        Assert.Equal(["a:1", "ghcr.io/me/d:1", "quay.io/g:1"], checks.Keys);
        Assert.Equal("", checks["a:1"].Digest);
    }

    [Fact]
    public async Task Reads_a_digest_through_docker()
    {
        var h = new FakeHandler().On("GET", "/distribution/ghcr.io/me/app:1/json", """{"Descriptor":{"digest":"sha256:abc"},"Platforms":[]}""");
        var c = new DockerClient(new HttpClient(h) { BaseAddress = new Uri("http://docker/") });
        Assert.Equal("sha256:abc", await c.RemoteDigestAsync("ghcr.io/me/app:1", "secret", TestContext.Current.CancellationToken));
        Assert.Equal("secret", h.Requests[^1].Request.Headers.GetValues("X-Registry-Auth").Single());
    }
}
