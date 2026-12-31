using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Pdc.Core.Docker;

namespace Pdc.Core.Tests;

public class DockerThingsTests
{
    private const string Id = "abcdef123456abcdef";
    private static readonly Dictionary<int, string> Free = [];

    private static JsonNode Container(string state = "\"Running\":true") => JsonNode.Parse($$$$$$$$"""
        {"Id":"{{{{{{{{Id}}}}}}}}","Name":"/kuma","Image":"sha256:old","State":{ {{{{{{{{state}}}}}}}} },
         "Config":{"Image":"louis/kuma:1","Hostname":"abcdef123456","Env":["TZ=UTC","PATH=/bin","NODE=20"],"Cmd":["serve"],"Entrypoint":["/init"],"User":"","WorkingDir":"/app","Labels":{"mine":"1","theirs":"2"},"ExposedPorts":{"3001/tcp":{},"9/udp":{}},"Volumes":{"/cache":{}}},
         "HostConfig":{"NetworkMode":"bridge","RestartPolicy":{"Name":"on-failure","MaximumRetryCount":3},"PortBindings":{"3001/tcp":[{"HostIp":"","HostPort":"3001"}],"53/udp":[{"HostIp":"127.0.0.1","HostPort":"53"}]},
           "Binds":["kuma:/app/data:z","/srv/x:/x:ro"],"Mounts":[{"Type":"tmpfs","Target":"/tmp"}],"Memory":1000,"DeviceRequests":[{"Count":-1}],"AutoRemove":false},
         "Mounts":[{"Type":"volume","Name":"kuma","Source":"/v/kuma","Destination":"/app/data","RW":true},{"Type":"bind","Source":"/srv/x","Destination":"/x","RW":false},{"Type":"volume","Name":"0a1b","Source":"/v/0a1b","Destination":"/cache","RW":true}],
         "NetworkSettings":{"Networks":{"bridge":{"IPAddress":"172.17.0.2"}}}}
        """)!;

    private static readonly JsonNode Image = JsonNode.Parse("""{"Id":"sha256:old","Config":{"Env":["PATH=/bin","NODE=20"],"Cmd":["serve"],"Entrypoint":["/init"],"WorkingDir":"/app","Labels":{"theirs":"2"},"ExposedPorts":{"3001/tcp":{}},"Volumes":{"/cache":{}}}}""")!;

    [Fact]
    public void Reads_a_container_into_the_form()
    {
        var f = ContainerForm.Read(Container(), Image);
        Assert.Equal(("kuma", "louis/kuma:1", "on-failure", ""), (f.Name, f.Image, f.Restart, f.Network));
        Assert.Equal([("3001", "3001"), ("127.0.0.1:53", "53/udp")], f.Ports);
        Assert.Equal([("kuma", "/app/data"), ("0a1b", "/cache"), ("/srv/x", "/x:ro")], f.Volumes);
        Assert.Equal([("TZ", "UTC")], f.Settings);
        Assert.Empty(f.Problems(Free));
    }

    [Fact]
    public void An_unchanged_container_comes_back_the_same()
    {
        var o = ContainerForm.Read(Container(), Image).Remake(Container(), Image);
        var h = o["HostConfig"]!;
        Assert.Equal("""["kuma:/app/data:z","0a1b:/cache","/srv/x:/x:ro"]""", h["Binds"]!.ToJsonString()); // options kept, and the unnamed volume's data
        Assert.Equal("""[{"Type":"tmpfs","Target":"/tmp"}]""", h["Mounts"]!.ToJsonString());
        Assert.Equal(3, h["RestartPolicy"]!["MaximumRetryCount"]!.GetValue<int>());
        Assert.Equal((1000, 1), (h["Memory"]!.GetValue<int>(), h["DeviceRequests"]!.AsArray().Count));
        Assert.Equal("""{"3001/tcp":[{"HostIp":"","HostPort":"3001"}],"53/udp":[{"HostIp":"127.0.0.1","HostPort":"53"}]}""", h["PortBindings"]!.ToJsonString());
        // The image's own things are left for the image to bring.
        Assert.Equal("""["TZ=UTC"]""", o["Env"]!.ToJsonString());
        foreach (var k in new[] { "Cmd", "Entrypoint", "WorkingDir", "Hostname", "NetworkingConfig" }) Assert.Null(o[k]);
        Assert.Equal("""{"mine":"1"}""", o["Labels"]!.ToJsonString());
    }

    [Fact]
    public void Changes_land_where_they_should()
    {
        var f = ContainerForm.Read(Container(), Image) with
        {
            Image = "louis/kuma:2", Restart = "always", Network = "lan", Ports = [("8080-8081", "80-81"), ("", "9")],
            Volumes = [("kuma", "/app/data:ro"), ("", "/new")], Settings = [("TZ", "Europe/London"), ("A", "x=y")],
        };
        var o = f.Remake(Container(), Image);
        Assert.Equal("louis/kuma:2", o["Image"]!.GetValue<string>());
        Assert.Equal("""["TZ=Europe/London","A=x=y"]""", o["Env"]!.ToJsonString());
        Assert.Equal("""{"80/tcp":[{"HostIp":"","HostPort":"8080"}],"81/tcp":[{"HostIp":"","HostPort":"8081"}],"9/tcp":[{"HostIp":"","HostPort":""}]}""", o["HostConfig"]!["PortBindings"]!.ToJsonString());
        Assert.Equal("""["kuma:/app/data:ro"]""", o["HostConfig"]!["Binds"]!.ToJsonString());
        Assert.Equal("""{"/new":{}}""", o["Volumes"]!.ToJsonString());
        Assert.Equal("lan", o["HostConfig"]!["NetworkMode"]!.GetValue<string>());
        Assert.Equal("""{"EndpointsConfig":{"lan":{}}}""", o["NetworkingConfig"]!.ToJsonString());
        Assert.Equal("""{"Name":"always","MaximumRetryCount":0}""", o["HostConfig"]!["RestartPolicy"]!.ToJsonString());
    }

    [Fact]
    public void Its_own_command_and_networks_are_kept()
    {
        var c = Container();
        c["Config"]!["Entrypoint"] = new JsonArray("/mine");
        c["HostConfig"]!["NetworkMode"] = "lan";
        c["NetworkSettings"]!["Networks"] = JsonNode.Parse("""{"lan":{"Aliases":["abcdef123456","web"],"IPAMConfig":{"IPv4Address":"10.0.0.5"},"IPAddress":"10.0.0.5"},"back":{"Aliases":null}}""");
        var o = ContainerForm.Read(c, Image).Remake(c, Image);
        // Docker drops the image's command once there's an entrypoint, so it has to be sent.
        Assert.Equal(("""["/mine"]""", """["serve"]"""), (o["Entrypoint"]!.ToJsonString(), o["Cmd"]!.ToJsonString()));
        Assert.Equal("""{"lan":{"IPAMConfig":{"IPv4Address":"10.0.0.5"},"Aliases":["web"]},"back":{}}""", o["NetworkingConfig"]!["EndpointsConfig"]!.ToJsonString());
    }

    [Theory]
    [InlineData("70000", "80", "/a", "/b", "isn't a port")]
    [InlineData("80", "80", "./here", "/b", "full path")]
    [InlineData("80", "80", "data", "b", "start with /")]
    [InlineData("81", "80", "data", "/b", "already used by nginx")]
    public void Says_what_is_wrong(string outside, string inside, string from, string to, string why)
    {
        var f = ContainerForm.Empty with { Image = "a", Ports = [(outside, inside)], Volumes = [(from, to)] };
        Assert.Contains(why, Assert.Single(f.Problems(new Dictionary<int, string> { [81] = "nginx" })));
    }

    [Fact]
    public void A_docker_run_command_survives_the_form()
    {
        var (d, missed) = DockerRun.Parse("docker run -d --name web -p 8080:80 -p 127.0.0.1:53:53/udp -v /srv:/srv:ro -v data:/d -e 'A=it'\\''s $5' --device /dev/dri --gpus all --privileged --cap-add NET_ADMIN -l x=y --network lan -m 512m nginx:1 serve --port 80");
        Assert.Empty(missed);
        var f = ContainerForm.From(d);
        Assert.Empty(f.Problems(Free));
        Assert.Equal([("8080", "80"), ("127.0.0.1:53", "53/udp")], f.Ports);
        Assert.Equal([("A", "it's $5")], f.Settings);
        var a = f.Args();
        Assert.Equal(["nginx:1", "serve", "--port", "80"], a.TakeLast(4));
        var line = string.Join(' ', a);
        foreach (var x in new[] { "--name web", "--network lan", "--publish 127.0.0.1:53:53/udp", "--volume /srv:/srv:ro", "--env A=it's $5", "--device /dev/dri", "--gpus all", "--privileged", "--cap-add NET_ADMIN", "--label x=y", "--memory 512m" }) Assert.Contains(x, line);
        Assert.Contains("needs a value", ContainerForm.From(DockerRun.Parse("docker run -e SECRET nginx").Draft).Problems(Free)[0]);
    }

    [Theory]
    [InlineData("nginx", "nginx:latest")]
    [InlineData("docker.io/library/nginx:1", "nginx:1")]
    [InlineData("localhost:5000/a/b", "localhost:5000/a/b:latest")]
    [InlineData("a/b@sha256:1", "a/b@sha256:1")]
    public void Image_names_compare_in_full(string name, string full) => Assert.Equal(full, DockerImage.Full(name));

    [Fact]
    public async Task Starting_one_quotes_everything()
    {
        var sent = "";
        var jobs = new DockerJobs((_, input, _, _, _) => { sent = input ?? ""; return Task.FromResult(new CommandResult(0, "", "")); });
        await jobs.StartNewAsync(ContainerForm.Empty with { Image = "nginx", Settings = [("A", "it's $(reboot)")] });
        Assert.Contains("'--env' 'A=it'\\''s $(reboot)' 'nginx'", sent);
        Assert.Contains("|| { echo \"$id\"; exit 1; }", sent);
        await Assert.ThrowsAsync<InvalidOperationException>(() => jobs.PullAsync("a; reboot", false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => jobs.PullAsync("--all-tags", false));
    }

    // ---------------------------------------------------------------- against a pretend Docker

    private sealed class Fake(Func<string, (int, string)?> answer) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var what = System.Text.RegularExpressions.Regex.Replace($"{r.Method} {r.RequestUri!.PathAndQuery.TrimStart('/')}", "-(new|old)-[0-9a-f]{6}", "-$1");
            Asked.Add(what);
            var (code, body) = answer(what) ?? what switch
            {
                $"GET containers/{Id}/json" => (200, Container().ToJsonString()),
                "GET images/sha256:old/json" => (200, Image.ToJsonString()),
                "GET containers/made/json" => (200, """{"State":{"Running":true,"ExitCode":0},"Config":{"Tty":true}}"""),
                "GET containers/json?all=1" => (200, "[]"),
                "POST containers/create?name=kuma-new" => (201, """{"Id":"made"}"""),
                _ => (204, ""),
            };
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)code) { Content = new StringContent(body, Encoding.UTF8) });
        }
        public DockerClient Client => new(new HttpClient(this) { BaseAddress = new Uri("http://docker/") });
        public IEnumerable<string> Done => Asked.Where(a => !a.StartsWith("GET", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_swap_deletes_the_old_one_last()
    {
        var f = new Fake(_ => null);
        await f.Client.ReplaceAsync(Id, null, watch: TimeSpan.Zero);
        Assert.Equal(["POST containers/create?name=kuma-new", $"POST containers/{Id}/stop", "POST containers/made/start", $"POST containers/{Id}/rename?name=kuma-old", "POST containers/made/rename?name=kuma", $"DELETE containers/{Id}?force=1"], f.Done);
    }

    [Fact]
    public async Task A_swap_says_what_is_left_when_the_end_fails()
    {
        var tries = 0;
        var f = new Fake(a => a.StartsWith("POST containers/made/rename", StringComparison.Ordinal) ? ++tries < 2 ? throw new HttpRequestException("cut off") : (409, """{"message":"name in use"}""") : null);
        var left = await f.Client.ReplaceAsync(Id, null, watch: TimeSpan.Zero);
        Assert.Equal(2, tries); // a dropped connection is worth another go, a refusal isn't
        Assert.Matches("name in use\nThe new container is called kuma-new-[0-9a-f]{6}. The old one, called kuma-old-[0-9a-f]{6}, is still there, stopped", left);
        Assert.DoesNotContain(f.Done, x => x.StartsWith("DELETE", StringComparison.Ordinal));

        // The first answer was lost, though Docker had done it.
        tries = 0;
        f = new Fake(a => a switch
        {
            $"POST containers/{Id}/rename?name=kuma-old" => (204, ""),
            "POST containers/made/rename?name=kuma" => ++tries < 2 ? throw new HttpRequestException("cut off") : (409, """{"message":"already has that name"}"""),
            "GET containers/made/json" => (200, """{"Name":"/kuma","State":{"Running":true,"ExitCode":0},"Config":{"Tty":true}}"""),
            _ when a.StartsWith("DELETE", StringComparison.Ordinal) => (404, """{"message":"No such container: x"}"""),
            _ => null,
        });
        Assert.Null(await f.Client.ReplaceAsync(Id, null, watch: TimeSpan.Zero));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_swap_that_fails_puts_the_old_one_back(bool atStart)
    {
        var f = new Fake(a => a switch
        {
            "POST containers/made/start" when atStart => (500, """{"message":"port is already allocated"}"""),
            "GET containers/made/json" => (200, """{"State":{"Running":false,"ExitCode":2},"Config":{"Tty":true}}"""),
            "GET containers/made/logs?stdout=1&stderr=1&tail=5" => (200, "bad setting"),
            _ => null,
        });
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => f.Client.ReplaceAsync(Id, null, watch: TimeSpan.Zero));
        Assert.Contains(atStart ? "port is already allocated" : "bad setting", ex.Message);
        Assert.Contains("back as it was", ex.Message);
        Assert.Equal(["DELETE containers/made?force=1", $"POST containers/{Id}/start"], f.Done.TakeLast(2));
    }

    [Fact]
    public async Task A_swap_that_cannot_be_made_touches_nothing()
    {
        var f = new Fake(a => a.StartsWith("POST containers/create", StringComparison.Ordinal) ? (404, """{"message":"No such image"}""") : null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Client.ReplaceAsync(Id, null, watch: TimeSpan.Zero));
        Assert.Single(f.Done);
        f = new Fake(a => a == "GET containers/json?all=1" ? (200, """[{"Id":"1234567890123","Names":["/taken"],"State":"running"}]""") : null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Client.ReplaceAsync(Id, ContainerForm.Read(Container(), Image) with { Name = "taken" }, watch: TimeSpan.Zero));
        Assert.Empty(f.Done);
    }

    [Fact]
    public async Task Lists_images_volumes_and_networks()
    {
        var hash = new string('a', 64);
        var f = new Fake(a => a switch
        {
            "GET images/json" => (200, """[{"Id":"sha256:1111111111111111","RepoTags":["b:1","a:1"],"Size":5,"Created":1700000000},{"Id":"sha256:2222222222222222","RepoTags":[],"RepoDigests":["nginx@sha256:9"],"Size":6,"Created":1700000000},{"Id":"sha256:3333333333333333","RepoTags":["<none>:<none>"],"RepoDigests":null,"Size":7,"Created":1700000000}]"""),
            "GET volumes" => (200, $$"""{"Volumes":[{"Name":"{{hash}}","Driver":"local","Labels":{"com.docker.volume.anonymous":""} },{"Name":"db","Driver":"local","CreatedAt":"2026-12-01T10:00:00Z","Labels":{"com.docker.compose.project":"photos"} }]}"""),
            "GET networks" => (200, """[{"Id":"1","Name":"bridge","Driver":"bridge","IPAM":{"Config":[{"Subnet":"172.17.0.0/16"}]},"Labels":{}},{"Id":"2","Name":"lan","Driver":"bridge","Internal":true,"IPAM":{"Config":null}}]"""),
            "GET containers/json?all=1" => (200, """[{"Id":"1234567890123","Names":["/x"],"State":"running","ImageID":"sha256:2","Mounts":[{"Type":"volume","Name":"db"},{"Type":"bind"}],"NetworkSettings":{"Networks":{"lan":{}}}}]"""),
            _ when a.StartsWith("POST images/prune", StringComparison.Ordinal) => (200, """{"ImagesDeleted":null,"SpaceReclaimed":42}"""),
            _ => null,
        });
        var t = await f.Client.ThingsAsync();
        Assert.Equal(["333333333333", "a:1", "b:1", "nginx (older version)"], t.Images.Select(i => i.Name));
        Assert.Equal("sha256:2222222222222222", t.Images[3].Key);
        Assert.Equal([("db", "photos", false), (hash, "", true)], t.Volumes.Select(v => (v.Name, v.Stack, v.Unnamed)));
        Assert.Equal([("lan", true, false, ""), ("bridge", false, true, "172.17.0.0/16")], t.Networks.Select(n => (n.Name, n.Internal, n.BuiltIn, n.Subnet)));
        var c = Assert.Single(await f.Client.ContainersAsync());
        Assert.Equal(("sha256:2", "db", "lan"), (c.ImageId, Assert.Single(c.Volumes), Assert.Single(c.Networks)));
        Assert.Equal(42, await f.Client.PruneImagesAsync());
    }
}
