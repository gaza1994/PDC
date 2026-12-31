using System.Text;
using System.Text.Json;
using Pdc.Core.Docker;

namespace Pdc.Core.Tests;

public class DockerStackTests
{
    private static string Yaml(ComposeDraft d) => ComposeFile.Parse("").AddService(d).Text;

    [Fact]
    public void A_docker_run_command_becomes_a_container()
    {
        var (d, missed) = DockerRun.Parse("""
            $ sudo docker run -d \
              --name=uptime-kuma --restart always \
              -p 3001:3001 -p3002:3002/udp \
              -v uptime-kuma:/app/data -v "$(pwd)/my data":/x:ro \
              -e TZ="Europe/London" -e 'PASS=a$b' --env EMPTY= \
              --mount type=bind,source=/srv,target=/srv,readonly \
              --add-host host.docker.internal:host-gateway --label a.b=c --net proxy --gpus all \
              --rm --log-opt max-size=10m \
              louislam/uptime-kuma:1 node server.js --port 80   # done
            """);
        Assert.Equal("""
            services:
              uptime-kuma:
                image: louislam/uptime-kuma:1
                container_name: uptime-kuma
                restart: always
                ports:
                  - "3001:3001"
                  - "3002:3002/udp"
                volumes:
                  - uptime-kuma:/app/data
                  - "./my data:/x:ro"
                  - /srv:/srv:ro
                environment:
                  TZ: Europe/London
                  PASS: a$$b
                  EMPTY: ""
                extra_hosts:
                  - host.docker.internal:host-gateway
                labels:
                  a.b: c
                networks:
                  - proxy
                gpus: all
                command:
                  - node
                  - server.js
                  - "--port"
                  - "80"

            networks:
              proxy:
                external: true

            volumes:
              uptime-kuma:

            """.ReplaceLineEndings("\n"), Yaml(d));
        Assert.Equal(["--rm", "--log-opt max-size=10m"], missed);
    }

    [Theory]
    [InlineData("docker run -dit -p 80:80 nginx", "nginx", "tty")]
    [InlineData("docker run `\n -dp 80:80 `\n ghcr.io/a/web:2", "web", "ports")]
    [InlineData("docker container run --privileged=true --network host x@sha256:abc", "x", "network_mode")]
    public void Other_ways_of_writing_it(string command, string name, string has)
    {
        var (d, missed) = DockerRun.Parse(command);
        Assert.Equal(name, d.Name);
        Assert.Contains(d.Keys, k => k.Key == has);
        Assert.Empty(missed);
        _ = Yaml(d);
    }

    [Theory]
    [InlineData("docker compose up")] [InlineData("")] [InlineData("docker run -d")] [InlineData("docker run -p")] [InlineData("docker run -e 'x nginx")]
    public void Not_a_command_says_so(string s) => Assert.Throws<ComposeException>(() => DockerRun.Parse(s));

    [Fact]
    public void Pasted_passwords_go_to_env()
    {
        var s = new StackFiles(ComposeFile.Parse(""), new EnvFile("")).Add(DockerRun.Parse("docker run -e 'DB_PASSWORD=a$b' x").Draft);
        Assert.Contains("DB_PASSWORD: ${DB_PASSWORD}", s.Compose.Text);
        Assert.Equal("a$b", s.Env.Get("DB_PASSWORD"));
    }

    private const string Inspect = """
        {"Id":"abcdef0123456789","Name":"/kuma","Image":"sha256:1","Created":"2026-12-28T10:00:00.123456789Z",
         "State":{"StartedAt":"2026-12-28T10:00:01Z","FinishedAt":"0001-01-01T00:00:00Z","ExitCode":0,"OOMKilled":false,"Error":"","Health":{"Status":"healthy"}},
         "Config":{"Image":"louislam/uptime-kuma:1","Hostname":"abcdef012345","Env":["PATH=/bin","TZ=UTC","API_KEY=a$b"],"Cmd":["node","server.js"],"Entrypoint":["init"],"Labels":{"own":"1","mine":"2"},"Tty":false},
         "HostConfig":{"RestartPolicy":{"Name":"always","MaximumRetryCount":0},"NetworkMode":"bridge","ShmSize":67108864,
            "PortBindings":{"3001/tcp":[{"HostIp":"","HostPort":"3001"}],"53/udp":[{"HostIp":"127.0.0.1","HostPort":"5353"}]},"Ulimits":[{"Name":"nofile"}],"LogConfig":{"Type":"json-file","Config":{}}},
         "Mounts":[{"Type":"volume","Name":"kuma","Source":"/var/lib/docker/volumes/kuma/_data","Destination":"/app/data","RW":true},{"Type":"bind","Source":"/srv","Destination":"/srv","RW":false}],
         "NetworkSettings":{"Networks":{"bridge":{"IPAddress":"172.17.0.2"}}}}
        """;

    [Fact]
    public void Details_leave_out_what_the_image_brings()
    {
        using var c = JsonDocument.Parse(Inspect);
        using var i = JsonDocument.Parse("""{"Config":{"Env":["PATH=/bin"],"Cmd":["node","server.js"],"Entrypoint":["init"],"Labels":{"own":"1"}}}""");
        var d = DockerDetails.Parse(c.RootElement, i.RootElement);
        Assert.Equal(("kuma", "always", "healthy"), (d.Name, d.Restart, d.Health));
        Assert.Null(d.Finished);
        Assert.Equal([("TZ", "UTC"), ("API_KEY", "a$b")], d.Settings);
        Assert.Equal("172.17.0.2", d.Networks[0].Address);
        Assert.Equal(["limits (--ulimit)"], d.NotCarried);
        Assert.Equal("""
            services:
              kuma:
                image: louislam/uptime-kuma:1
                container_name: kuma
                restart: always
                ports:
                  - "3001:3001"
                  - "127.0.0.1:5353:53/udp"
                volumes:
                  - kuma:/app/data
                  - /srv:/srv:ro
                environment:
                  TZ: UTC
                  API_KEY: a$$b
                labels:
                  mine: "2"

            volumes:
              kuma:
                external: true

            """.ReplaceLineEndings("\n"), Yaml(d.Draft));
    }

    // ---------------------------------------------------------------- stacks

    private static DockerContainer C(string name, string stack, string folder, string file, string state = "running") =>
        new(name, name, "x", state, "Up", stack, []) { Service = name, StackFolder = folder, StackFile = file };

    [Fact]
    public void Files_and_containers_are_put_together()
    {
        var s = DockerStacks.Combine([("media", "compose.yaml"), ("idle", "compose.yml")],
            [C("a", "media", "/opt/stacks/media", "/opt/stacks/media/compose.yaml"), C("b", "else", "/srv/else", "/srv/else/docker-compose.yml"), C("c", "two", "/x", "/x/a.yml,/x/b.yml"), C("d", "", "", "")]);
        Assert.Equal(["else", "idle", "media", "two"], s.Select(x => x.Name));
        Assert.Equal(("docker-compose.yml", false), (s[0].File, s[0].IsOurs));
        Assert.Empty(s[1].Containers);
        Assert.True(s[2].IsOurs);
        Assert.Equal("", s[3].File);
    }

    [Fact]
    public async Task Saving_checks_first_and_notices_changes()
    {
        var ct = TestContext.Current.CancellationToken;
        string sent = "";
        var answer = new CommandResult(0, "", "");
        var stacks = new DockerStacks((_, input, _, _, _) => { sent = input!; return Task.FromResult(answer); });
        var s = new DockerStack("media", "/opt/stacks/media", "compose.yaml", []);
        await stacks.DeployAsync(s, "services: {}", "A=1", "abc", ct: ct);
        Assert.Contains(Convert.ToBase64String("services: {}"u8), sent);
        Assert.True(sent.IndexOf("config -q", StringComparison.Ordinal) < sent.IndexOf("> 'compose.yaml'", StringComparison.Ordinal));
        Assert.True(sent.IndexOf("> 'compose.yaml'", StringComparison.Ordinal) < sent.IndexOf("up -d", StringComparison.Ordinal));
        answer = new(9, "", "");
        await Assert.ThrowsAsync<StackChangedException>(() => stacks.DeployAsync(s, "", "", "abc", ct: ct));
        answer = new(1, "time=\"x\" level=warning msg=\"obsolete\"\nvalidating /opt/stacks/media/.pdc-compose.yaml: services.a.ports.0 invalid\n", "");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => stacks.DeployAsync(s, "", "", null, ct: ct));
        Assert.Equal("validating the compose file: services.a.ports.0 invalid", ex.Message);
    }

    [Fact]
    public async Task Both_files_are_watched_for_changes()
    {
        var ct = TestContext.Current.CancellationToken;
        var sent = "";
        CommandResult answer = new(0, Convert.ToBase64String("a: 1\r\n"u8) + "\n" + Convert.ToBase64String("P=1\r\n"u8) + "\n", "");
        var stacks = new DockerStacks((_, input, _, _, _) => { sent = input!; return Task.FromResult(answer); });
        var s = new DockerStack("media", "/opt/stacks/media", "compose.yaml", []);
        var src = await stacks.ReadAsync(s, ct);
        Assert.Equal(("a: 1\r\n", "P=1\r\n", DockerStacks.Hash("a: 1\r\n", "P=1\r\n")), (src.Compose, src.Env, src.Hash));
        Assert.NotEqual(src.Hash, DockerStacks.Hash("a: 1\r\n", "P=2\r\n"));
        await stacks.DeployAsync(s, "a: 2", "P=1", src.Hash, ct: ct);
        Assert.Contains($"= {src.Hash} ] || exit 9", sent);
        Assert.Contains("cat .env", sent);
    }

    [Fact]
    public async Task An_env_kept_from_before_is_never_written_over()
    {
        var ct = TestContext.Current.CancellationToken;
        var sent = "";
        CommandResult answer = new(10, "", "");
        var stacks = new DockerStacks((_, input, _, _, _) => { sent = input!; return Task.FromResult(answer); });
        var s = new DockerStack("media", "/opt/stacks/media", "compose.yaml", []);
        Assert.Contains("called media", (await Assert.ThrowsAsync<EnvKeptException>(() => stacks.DeployAsync(s, "a: 1", "", null, ct: ct))).Message);
        Assert.DoesNotContain("mv .env", sent);
        answer = new(0, "", "");
        await stacks.DeployAsync(s, "a: 1", "", null, setEnvAside: true, ct: ct);
        Assert.True(sent.IndexOf("mv .env", StringComparison.Ordinal) is > 0 and var mv && mv < sent.IndexOf("cat .pdc-env > .env", StringComparison.Ordinal) && mv > sent.IndexOf("config -q", StringComparison.Ordinal));
        Assert.DoesNotContain("exit 10", sent);
    }

    [Theory]
    [InlineData("type=bind,source=/a,source=/b,target=/x", "/b:/x")]
    [InlineData("type=bind,source=/a,target=/b,,", "/a:/b")]
    public void The_last_mount_option_counts(string mount, string volume) =>
        Assert.Contains($"- {volume}\n", Yaml(DockerRun.Parse($"docker run --mount {mount} nginx").Draft));

    [Fact]
    public async Task Removing_never_touches_files_elsewhere()
    {
        var ct = TestContext.Current.CancellationToken;
        string sent = "";
        var stacks = new DockerStacks((_, input, _, _, _) => { sent = input!; return Task.FromResult(new CommandResult(0, "", "")); });
        await stacks.RemoveAsync(new("web", "/home/me/web", "compose.yaml", []), withData: true, ct: ct);
        Assert.DoesNotContain("rm -rf", sent);
        await stacks.RemoveAsync(new("web", "/opt/stacks/web", "compose.yaml", []), withData: false, ct: ct);
        Assert.DoesNotContain("rm -rf", sent);
        Assert.DoesNotContain("--volumes", sent);
        Assert.Contains("compose.yaml.removed", sent);
        await stacks.RemoveAsync(new("web", "/opt/stacks/web", "compose.yaml", []), withData: true, ct: ct);
        Assert.Contains("rm -rf '/opt/stacks/web'", sent);
        await Assert.ThrowsAsync<InvalidOperationException>(() => stacks.RemoveAsync(new("..", "/opt/stacks/..", "compose.yaml", []), withData: true, ct: ct));
    }

    [Fact]
    public void Log_lines_are_read()
    {
        var l = DockerStacks.ParseLog("jellyfin-1  | 2026-12-30T10:00:00.123456789Z \u001b[33mWRN\u001b[0m slow", stack: true);
        Assert.Equal(("jellyfin-1", "WRN slow", LogLevel.Warning), (l.Who, l.Text, l.Level));
        Assert.Equal(new DateTimeOffset(2026, 12, 30, 10, 0, 0, TimeSpan.Zero).LocalDateTime, l.At!.Value, TimeSpan.FromSeconds(1));
        Assert.Equal(LogLevel.Plain, DockerStacks.ParseLog("2026-12-30T10:00:00Z done, 0 errors", false).Level);
        Assert.Equal((null, "plain | text"), (DockerStacks.ParseLog("plain | text", false).At, DockerStacks.ParseLog("plain | text", false).Text));
    }
}
