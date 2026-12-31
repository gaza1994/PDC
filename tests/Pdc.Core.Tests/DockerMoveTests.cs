using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Pdc.Core.Docker;

namespace Pdc.Core.Tests;

public sealed class DockerMoveTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _dir = Directory.CreateTempSubdirectory("pdc-move-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);
    private string At(string name) => Path.Combine(_dir, name);

    private sealed class Copy : IDockerCopy, IAsyncDisposable
    {
        public List<string> Ran { get; } = [];
        public Func<string, string> Gives { get; init; } = s => "data of " + s.Split('\n')[0];
        public Func<string, string, CommandResult> Takes { get; init; } = (_, _) => new(0, "Loaded image: postgres:16\n", "");
        public async Task<CommandResult> DownloadAsync(string script, Stream to, Action<long>? copied, CancellationToken ct)
        {
            Ran.Add(script.Split('\n')[0]);
            await to.WriteAsync(Encoding.UTF8.GetBytes(Gives(script)), ct);
            return script.Contains("broken") ? new(1, "", "it broke") : new(0, "", "");
        }
        public async Task<CommandResult> UploadAsync(string script, Stream from, Action<long>? copied, CancellationToken ct)
        {
            Ran.Add(script.Split('\n')[0]);
            return Takes(script, await new StreamReader(from).ReadToEndAsync(ct));
        }
        public Task<IAsyncDisposable> HoldAsync(string script, CancellationToken ct) { Ran.Add("stop"); return Task.FromResult<IAsyncDisposable>(this); }
        public ValueTask DisposeAsync() { Ran.Add("start"); return default; }
    }

    private static readonly DockerStack Photos = new("photos", "/opt/stacks/photos", "compose.yaml", []);
    private static readonly PackPlan Plan = new("amd64", [new("postgres:16", "sha256:1", 10)], [], [new("db", "photos_db", false, false, 5), new("cache", "shared", true, true, 1)], ["/data/photos"]);

    [Fact]
    public void Plans_what_goes_in()
    {
        const string config = """
            {"name":"photos","services":{
              "db":{"image":"docker.io/library/postgres:16","volumes":[{"type":"volume","source":"db","target":"/d"},{"type":"volume","target":"/anon"}]},
              "web":{"image":"ghcr.io/me/web:1","volumes":[{"type":"bind","source":"/data/photos","target":"/p"},{"type":"tmpfs","target":"/t"}]},
              "own":{"build":{"context":"."}}},
             "volumes":{"db":{"name":"photos_db"},"cache":{"name":"shared","external":true},"nas":{"name":"photos_nas"},"never":{"name":"photos_never"}},
             "secrets":{"s":{"file":"/opt/stacks/photos/s.txt"}}}
            """;
        var renamed = config.Replace("photos_", "pdc-name-check_");
        var p = StackPack.Plan("arm64", config, renamed, "photos_db|local|0\nshared|local|0\nphotos_nas|local|3\n", "photos",
            [new("sha256:1", "postgres:16", "postgres:16", 10, default), new("sha256:2", "photos-own:latest", "photos-own:latest", 20, default)], new Dictionary<string, long> { ["photos_db"] = 5 });
        Assert.Equal([new("postgres:16", "sha256:1", 10), new("photos-own:latest", "sha256:2", 20)], p.Images);
        Assert.Equal(["ghcr.io/me/web:1"], p.Missing);
        Assert.Equal([new("db", "photos_db", false, false, 5), new("cache", "shared", true, true, 0)], p.Volumes);
        Assert.Equal(["photos_nas (a volume kept elsewhere)", "/anon in db (a volume without a name)", "/data/photos", "/opt/stacks/photos/s.txt"], p.LeftOut);
    }

    [Fact]
    public async Task Goes_out_and_comes_back_under_another_name()
    {
        var o = new Copy();
        await StackPack.ExportAsync(o, Photos, new("services:\n", "A=1\n", ""), Plan, env: true, data: true, At("p.zip"), _ => { }, Ct);
        // The images are copied before anything stops.
        Assert.Equal(["# pdc-move save", "stop", "# pdc-move read-volume photos_db", "# pdc-move read-volume shared", "start"], o.Ran);
        var p = StackPack.Open(At("p.zip"));
        Assert.Equal(("services:\n", "A=1\n", "amd64"), (p.Compose, p.Env, p.List.Architecture));
        Assert.Equal(["/data/photos"], p.List.LeftOut);

        var got = new List<string>();
        var i = new Copy { Takes = (s, d) => { got.Add(d); return new(0, "", ""); } };
        await StackPack.ImportAsync(i, p, "copy", saved => { i.Ran.Add("deploy"); saved(); return Task.CompletedTask; }, _ => { }, Ct);
        Assert.Equal(["# pdc-move load", "# pdc-move write-volume copy_db", "# pdc-move write-volume shared", "deploy"], i.Ran);
        Assert.Equal(["data of # pdc-move save", "data of # pdc-move read-volume photos_db", "data of # pdc-move read-volume shared"], got);
    }

    [Fact]
    public async Task Leaves_out_passwords_and_data_unless_asked()
    {
        var o = new Copy();
        await StackPack.ExportAsync(o, Photos, new("services:\n", "A=1\n", ""), Plan, env: false, data: false, At("p.zip"), _ => { }, Ct);
        var p = StackPack.Open(At("p.zip"));
        Assert.Equal(("", false, 0), (p.Env, p.List.HasEnv, p.List.Volumes.Count));
        Assert.Equal(["A"], p.List.EnvNames);
        using (var z = ZipFile.OpenRead(At("p.zip"))) Assert.DoesNotContain("A=1", new StreamReader(z.GetEntry("pdc-stack.json")!.Open()).ReadToEnd());
        Assert.Equal(["/data/photos", "photos_db (a volume)", "shared (a volume)"], p.List.LeftOut);
        Assert.DoesNotContain("stop", o.Ran);
    }

    [Fact]
    public async Task A_failed_export_starts_the_stack_and_leaves_no_file()
    {
        File.WriteAllText(At("p.zip"), "the last good one");
        var o = new Copy();
        var plan = Plan with { Volumes = [new("db", "broken", true, false, 0)] };
        await Assert.ThrowsAsync<InvalidOperationException>(() => StackPack.ExportAsync(o, Photos, new("", "", ""), plan, true, true, At("p.zip"), _ => { }, Ct));
        Assert.Equal("start", o.Ran[^1]);
        Assert.Equal([At("p.zip")], Directory.GetFiles(_dir));
        Assert.Equal("the last good one", File.ReadAllText(At("p.zip")));
    }

    [Fact]
    public async Task A_failed_import_removes_only_what_it_made()
    {
        await StackPack.ExportAsync(new Copy(), Photos, new("", "", ""), Plan, true, true, At("p.zip"), _ => { }, Ct);
        var p = StackPack.Open(At("p.zip"));
        var undone = "";
        var written = "";
        var i = new Copy { Gives = s => undone = s, Takes = (s, _) => (written += s).Length > 0 && s.Contains("write-volume shared") ? new(3, "", "There's already a volume called shared.") : new(0, "", "") };
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => StackPack.ImportAsync(i, p, "copy", _ => Task.CompletedTask, _ => { }, Ct));
        Assert.Contains("already a volume called shared", ex.Message);
        Assert.Contains("'copy_db'", undone);
        // Only if it carries this import's mark, which is put on when it's made.
        var mark = System.Text.RegularExpressions.Regex.Match(undone, "= ([0-9a-f]{32}) ] \\|\\| continue").Groups[1].Value;
        Assert.Equal(32, mark.Length);
        Assert.Contains($"--label pdc.import={mark} ", written);
        Assert.DoesNotContain("shared", undone);

        // Once the stack's files are saved, its data belongs to it.
        var late = new Copy();
        await Assert.ThrowsAsync<InvalidOperationException>(() => StackPack.ImportAsync(late, p, "copy", saved => { saved(); throw new InvalidOperationException("port taken"); }, _ => { }, Ct));
        Assert.DoesNotContain("# pdc-move undo", late.Ran);
    }

    [Theory]
    [InlineData("""{"Format":1,"Name":"x","Images":[],"HasEnv":false,"Volumes":[{"Key":"a","Name":"$(reboot)"}],"LeftOut":[]}""", "damaged")]
    [InlineData("""{"Format":1,"Name":"x","Images":[],"HasEnv":false,"Volumes":[{"Key":"a","Name":"a"}],"LeftOut":[]}""", "damaged")]
    [InlineData("""{"Format":2,"Name":"x"}""", "newer PDC")]
    [InlineData("""{"Format":1,"Name":"x","Images":[],"HasEnv":false,"Volumes":[null],"LeftOut":[]}""", "damaged")]
    [InlineData("""{"Format":1,"Name":"x","Images":[null],"HasEnv":false,"Volumes":[],"LeftOut":[]}""", "damaged")]
    [InlineData("nonsense", "damaged")]
    [InlineData(null, "isn't a stack")]
    public void Refuses_files_that_arent_right(string? list, string why)
    {
        using (var z = ZipFile.Open(At("p.zip"), ZipArchiveMode.Create))
            foreach (var (n, t) in new[] { ("pdc-stack.json", list), ("compose.yaml", "services:") })
                if (t is not null) { using var w = new StreamWriter(z.CreateEntry(n).Open()); w.Write(t); }
        Assert.Contains(why, Assert.Throws<InvalidOperationException>(() => StackPack.Open(At("p.zip"))).Message);
    }

    [Fact]
    public void Tells_images_from_other_tars()
    {
        void Tar(string file, params string[] names)
        {
            using var t = new TarWriter(File.Create(At(file)));
            foreach (var n in names) t.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, n) { DataStream = new MemoryStream(new byte[700]) });
        }
        Tar("images.tar", "blobs/sha256/1", "manifest.json");
        Tar("container.tar", "etc/passwd", "bin/sh");
        File.WriteAllText(At("notes.txt"), new string('x', 2000));
        File.WriteAllBytes(At("a.tar.gz"), [0x1f, 0x8b, 8, 0, 0]);
        using (ZipFile.Open(At("s.zip"), ZipArchiveMode.Create)) { }
        Assert.Equal((ImageFiles.Kind.Images, ImageFiles.Kind.Container, ImageFiles.Kind.Unknown, ImageFiles.Kind.Images),
            (ImageFiles.Look(At("images.tar")), ImageFiles.Look(At("container.tar")), ImageFiles.Look(At("notes.txt")), ImageFiles.Look(At("a.tar.gz"))));
        Assert.Equal(["a:1", "sha256:2"], ImageFiles.Loaded("x: Loading layer\nLoaded image: a:1\nLoaded image ID: sha256:2\n"));
    }

    // ---------------------------------------------------------------- registries

    [Theory]
    [InlineData("nginx", "docker.io")]
    [InlineData("louislam/uptime-kuma:1", "docker.io")]
    [InlineData("ghcr.io/me/app:1", "ghcr.io")]
    [InlineData("localhost:5000/app", "localhost:5000")]
    [InlineData("nas:5000/app", "nas:5000")]
    [InlineData("registry-1.docker.io/me/app", "docker.io")]
    public void Knows_where_an_image_comes_from(string image, string host) => Assert.Equal(host, Registries.Of(image));

    [Theory]
    [InlineData("https://GHCR.io/me", "ghcr.io")]
    [InlineData("hub.docker.com", "docker.io")]
    [InlineData("nas:5000", "nas:5000")]
    [InlineData("nonsense", null)]
    [InlineData("a b.c", null)]
    [InlineData("nas.example.com:65535", "nas.example.com:65535")]
    [InlineData("nas.example.com:65536", null)]
    [InlineData("nas.example.com:0", null)]
    public void Cleans_an_address(string typed, string? host) => Assert.Equal(host, Registries.Clean(typed));

    [Fact]
    public void Adds_accounts_to_dockers_settings()
    {
        var c = JsonNode.Parse(Registries.Config("""{"credsStore":"x","auths":{"quay.io":{"auth":"q"}},"proxies":{}}""", [new("docker.io", "me", "t:1"), new("ghcr.io", "me", "t2")]))!;
        Assert.Null(c["credsStore"]);
        Assert.NotNull(c["proxies"]);
        Assert.Equal("q", c["auths"]!["quay.io"]!["auth"]!.GetValue<string>());
        Assert.Equal("me:t:1", Encoding.UTF8.GetString(Convert.FromBase64String(c["auths"]!["https://index.docker.io/v1/"]!["auth"]!.GetValue<string>())));
        Assert.NotNull(JsonNode.Parse(Registries.Config("", [new("ghcr.io", "me", "t2")]))!["auths"]!["ghcr.io"]);
    }

    [Fact]
    public void Keeps_accounts_in_the_machines_own_store()
    {
        var c = JsonNode.Parse(Registries.Config("""{"credsStore":"pass","auths":{"registry.example.com":{},"ghcr.io":{},"https://index.docker.io/v1/":{},"quay.io":{"auth":"q"}},"credHelpers":{"aws":"ecr"}}""", [new("ghcr.io", "me", "t"), new("docker.io", "me", "t")]))!;
        Assert.Null(c["credsStore"]);
        Assert.Equal("""{"aws":"ecr","registry.example.com":"pass"}""", c["credHelpers"]!.ToJsonString());
    }

    [Fact]
    public async Task Signs_in_only_for_downloads_and_never_on_a_command_line()
    {
        var ran = new List<(string Command, string? Script)>();
        Task<CommandResult> Run(string c, string? s, TimeSpan t, Action<string>? l, CancellationToken ct) { ran.Add((c, s)); return Task.FromResult(new CommandResult(1, s is null ? "" : "denied: requested access", "")); }
        IReadOnlyList<RegistryLogin> logins = [new("ghcr.io", "me", "secret")];
        var run = Registries.SignedIn(Run, () => logins);
        await run(DockerStacks.RunScript, "# pdc-stack stop x\n", default, null, Ct);
        Assert.Equal((DockerStacks.RunScript, "# pdc-stack stop x\n"), ran.Single());
        ran.Clear();
        var r = await run(DockerStacks.RunScript, "# pdc-job pull ghcr.io/me/app\r\ndocker pull x\n", default, null, Ct);
        Assert.Equal(Registries.RunSignedIn, ran[1].Command);
        Assert.StartsWith("# pdc-job pull ghcr.io/me/app\n", ran[1].Script!.ReplaceLineEndings("\n"));
        Assert.EndsWith("docker pull x\n", ran[1].Script!.ReplaceLineEndings("\n").TrimEnd() + "\n");
        Assert.Contains("sign in", DockerStacks.Why(r));
        logins = [];
        ran.Clear();
        await run(DockerStacks.RunScript, "# pdc-job pull a\n", default, null, Ct);
        Assert.Equal(DockerStacks.RunScript, ran.Single().Command);
    }
}
