using System.Net;
using System.Text;
using Pdc.Core.Docker;
using Pdc.Core.Mcp;

namespace Pdc.Core.Tests;

public sealed partial class McpTests
{
    private sealed class FakeDocker : IMcpDocker
    {
        public readonly FakeHandler H = new();
        public string Compose = "services:\n  app:\n    image: nginx:1\n    environment:\n      DB_PASSWORD: hunter2\n", Env = "TOKEN=abc123\nMODE=x\n";
        public List<string> Scripts = [];
        public string Id { get; set; } = "m1";
        public string Machine => "docker";
        public string? Address => "192.0.2.10";
        public IReadOnlyList<DockerContainer> Containers { get; set; } = [
            new("aaaaaaaaaaaa", "site-app-1", "nginx:1", "running", "Up", "site", [new(80, 8080, "tcp")]) { Service = "app", StackFolder = "/opt/stacks/site", StackFile = "/opt/stacks/site/compose.yaml", Volumes = ["site_data"], ImageId = "sha256:1" },
            new("bbbbbbbbbbbb", "whoami", "traefik/whoami", "exited", "Exited (0)", "", []) { ImageId = "sha256:2" }];
        public IReadOnlyList<DockerStack> Stacks => DockerStacks.Combine([("site", "compose.yaml")], Containers);
        public DockerClient Client { get; }
        public DockerStacks Files { get; }

        public FakeDocker()
        {
            Client = new DockerClient(new HttpClient(H) { BaseAddress = new Uri("http://docker/") });
            Files = new DockerStacks((_, input, _, _, _) =>
            {
                Scripts.Add(input!);
                return Task.FromResult(input!.Contains("pdc-stack read") ? new CommandResult(0, $"{B(Compose)}\n{B(Env)}\n", "") : new CommandResult(0, "", ""));
            });
            H.On("GET", "/images/json", """[{"Id":"sha256:1","RepoTags":["nginx:1"],"RepoDigests":[],"Created":1700000000,"Size":5},{"Id":"sha256:3","RepoTags":["old:1"],"RepoDigests":[],"Created":1700000000,"Size":5}]""");
            H.On("GET", "/volumes", """{"Volumes":[{"Name":"site_data","Driver":"local"},{"Name":"spare","Driver":"local"}]}""");
            H.On("GET", "/networks", """[{"Id":"n0","Name":"bridge","Driver":"bridge"},{"Id":"n1","Name":"lab","Driver":"bridge"}]""");
            H.On("DELETE", "/volumes/spare", "", HttpStatusCode.NoContent);
            H.On("POST", "/containers/aaaaaaaaaaaa/stop", "", HttpStatusCode.NoContent);
        }
        private static string B(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));
        public Task RefreshAsync() => Task.CompletedTask;
        public Task WithContainerAsync(DockerContainer c, string doing, Func<DockerClient, Task> work) => work(Client);
        public Task WithStackAsync(string name, string action, Func<DockerStacks, Task> work) => work(Files);
        public Task ChangeAsync(Func<DockerClient, DockerJobs, Task> work) => work(Client, new DockerJobs((_, i, _, _, _) => { Scripts.Add(i!); return Task.FromResult(new CommandResult(0, "", "")); }));
        public int Writes => Scripts.Count(s => !s.Contains("pdc-stack read")) + H.Requests.Count(r => r.Request.Method != HttpMethod.Get);
    }

    [Fact]
    public async Task Changing_a_stack_shows_the_difference_and_keeps_its_secrets()
    {
        var d = new FakeDocker();
        var h = Host(new World { Docker = d });
        var (text, error) = await h.CallAsync(_app, "get_stack", A(new { stack = "site" }), Ct);
        Assert.False(error, text);
        Assert.DoesNotContain("hunter2", text);
        Assert.DoesNotContain("abc123", text);
        Assert.Contains("TOKEN", text); // names, not values
        Assert.Contains("\"8080:80\"", text);
        var o = System.Text.Json.Nodes.JsonNode.Parse(text)!;
        var changed = ((string)o["compose"]!).Replace("nginx:1", "nginx:2");
        Assert.Contains("read it with get_stack first", (await h.CallAsync(_app, "deploy_stack", A(new { stack = "site", compose = changed, reason = "r" }), Ct)).Text);

        await h.CallAsync(_app, "deploy_stack", A(new { stack = "site", compose = changed, version = (string)o["version"]!, reason = "Newer nginx" }), Ct);
        var e = Assert.Single(h.Waiting);
        Assert.Equal(StepKind.Change, e.Kind);
        Assert.Contains("nginx:2", e.Steps[0].Texts[0].Text);
        Assert.All(e.Steps[0].Texts, t => Assert.DoesNotContain("hunter2", t.Text));
        Assert.Equal(0, d.Writes);
        await Yes(h, e);
        Assert.True(e.State == EntryState.Done, e.Outcome);
        var sent = d.Scripts.Single(s => s.Contains("pdc-stack deploy"));
        Assert.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(d.Compose.Replace("nginx:1", "nginx:2"))), sent);
        Assert.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(d.Env)), sent);
        Assert.DoesNotContain("nginx", File.ReadAllText(Path.Combine(_dir, "record.jsonl")).Split("Texts").Last().Split("Warnings")[0]);
    }

    [Fact]
    public async Task A_stack_changed_meanwhile_is_not_overwritten()
    {
        var d = new FakeDocker();
        var h = Host(new World { Docker = d });
        var version = (string)System.Text.Json.Nodes.JsonNode.Parse((await h.CallAsync(_app, "get_stack", A(new { stack = "site" }), Ct)).Text)!["version"]!;
        await h.CallAsync(_app, "deploy_stack", A(new { stack = "site", compose = "services:\n  app:\n    image: nginx:2\n", version, reason = "r" }), Ct);
        d.Compose += "# edited by hand\n";
        await Yes(h, h.Entries[0]);
        Assert.Equal((EntryState.Failed, 0), (h.Entries[0].State, d.Writes));
        Assert.Contains("has changed since you read it", h.Entries[0].Outcome);
    }

    [Fact]
    public async Task Deleting_docker_things_says_what_goes_and_refuses_what_is_used()
    {
        var d = new FakeDocker();
        var h = Host(new World { Docker = d });
        Task<(string Text, bool Error)> Del(string kind, string name, bool? data = null) => h.CallAsync(_app, "delete_docker", data is null ? A(new { kind, name, reason = "r" }) : A(new { kind, name, with_data = data, reason = "r" }), Ct);
        Assert.Contains("used by site-app-1", (await Del("volume", "site_data")).Text);
        Assert.Contains("used by site-app-1", (await Del("image", "nginx:1")).Text);
        Assert.Contains("comes with Docker", (await Del("network", "bridge")).Text);
        Assert.Contains("no volume called", (await Del("volume", "nope")).Text);
        Assert.Empty(h.Waiting);

        await Del("stack", "site", true);
        Assert.Contains(h.Entries[0].Steps[0].Rows, r => r is { Label: "Volumes deleted", Value: "site_data" });
        Assert.Contains(h.Entries[0].Steps[0].Warnings, w => w.Contains("can't be undone"));
        await Del("volume", "spare");
        Assert.Equal(0, d.Writes);
        await Yes(h, h.Entries[0]);
        Assert.True(h.Entries[0].State == EntryState.Done, h.Entries[0].Outcome);
        Assert.Contains(d.H.Requests, r => r.Request.Method == HttpMethod.Delete && r.Request.RequestUri!.AbsolutePath == "/volumes/spare");
    }

    [Fact]
    public async Task Runs_a_container_only_after_showing_all_of_it()
    {
        var d = new FakeDocker();
        var h = Host(new World { Docker = d });
        Task<(string Text, bool Error)> Run(string command) => h.CallAsync(_app, "run_docker_container", A(new { command, reason = "r" }), Ct);
        Assert.Contains("8080", (await Run("docker run -d -p 8080:80 --name two traefik/whoami")).Text); // taken
        Assert.Contains("already a container called", (await Run("docker run -d --name whoami traefik/whoami")).Text);
        Assert.Empty(h.Waiting);
        await Run("docker run -d -p 8081:80 -v /srv/x:/x -e KEY=s3cret --name two traefik/whoami");
        var s = Assert.Single(h.Waiting).Steps[0];
        Assert.Contains("s3cret", s.Rows.Single(r => r.Label == "Settings").Value); // the user sees everything
        Assert.NotEmpty(s.Warnings);
        await Yes(h, h.Entries[0]);
        Assert.True(h.Entries[0].State == EntryState.Done, h.Entries[0].Outcome);
        Assert.DoesNotContain("s3cret", File.ReadAllText(Path.Combine(_dir, "record.jsonl")));
    }

    [Fact]
    public async Task Another_docker_machine_means_asking_again()
    {
        var d = new FakeDocker();
        var h = Host(new World { Docker = d });
        await h.CallAsync(_app, "stop_docker", A(new { kind = "container", name = "site-app-1", reason = "r" }), Ct);
        var e = h.Entries[0];
        Assert.Equal(EntryState.Waiting, e.State);
        await Yes(h, e);
        Assert.Equal((EntryState.Done, 1), (e.State, d.Writes));
        Assert.Contains("192.0.2.10", (await h.CallAsync(_app, "list_docker", [], Ct)).Text);
        Assert.Contains("isn't connected to a Docker machine", (await Host(new World()).CallAsync(_app, "list_docker", [], Ct)).Text);
    }
}
