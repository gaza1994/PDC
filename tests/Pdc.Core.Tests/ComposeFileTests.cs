using Pdc.Core.Docker;

namespace Pdc.Core.Tests;

public class ComposeFileTests
{
    /// <summary>Awkward on purpose: comments everywhere, both list styles, anchors, options the builder has no field for.</summary>
    private const string Awkward = """
        # My media stack. Don't touch the ports!
        name: media
        x-common: &common
          TZ: Europe/London   # London time

        services:
          # Films and TV
          jellyfin:
            image: jellyfin/jellyfin:latest  # pinned later
            container_name: jelly
            restart: unless-stopped
            devices:
              - /dev/dri:/dev/dri   # transcoding
            ports:
            - "8096:8096"   # web
            # discovery
            - 7359:7359/udp
            volumes: [ "config:/config", '/data/media:/media:ro' ]
            environment: *common
            healthcheck:
              test: ["CMD", "curl", "-f", "http://localhost:8096"]
              interval: 1m

          sonarr:
            image: 'linuxserver/sonarr:latest'
            depends_on:
              jellyfin:
                condition: service_started
            environment:
              - PUID=1000
              - "NOTE=hello world"
            ports:
              - target: 8989
                published: "8989"
            command: |
              one
              two

          db:
            image: postgres:16
            environment:
              POSTGRES_USER: me    # who
              POSTGRES_PASSWORD: ${DB_PASS}
              EMPTY:

        volumes:
          config:     # keep this one

        """;

    private static ComposeFile File => ComposeFile.Parse(Awkward);

    /// <summary>The lines that differ, as "-old" and "+new".</summary>
    private static string Diff(string a, string b)
    {
        var (x, y) = (a.ReplaceLineEndings("\n").Split('\n').ToList(), b.ReplaceLineEndings("\n").Split('\n').ToList());
        while (x.Count > 0 && y.Count > 0 && x[0] == y[0]) { x.RemoveAt(0); y.RemoveAt(0); }
        while (x.Count > 0 && y.Count > 0 && x[^1] == y[^1]) { x.RemoveAt(x.Count - 1); y.RemoveAt(y.Count - 1); }
        return string.Join("\n", x.Select(l => "-" + l).Concat(y.Select(l => "+" + l)));
    }

    private static void Only(string expected, ComposeFile f) => Assert.Equal(expected.ReplaceLineEndings("\n"), Diff(Awkward, f.Text));

    [Fact]
    public void Reads_what_the_builder_shows()
    {
        var f = File;
        Assert.Equal(["jellyfin", "sonarr", "db"], f.Services.Select(s => s.Name));
        var j = f.Services[0];
        Assert.Equal(("jellyfin/jellyfin:latest", "unless-stopped"), (j.Image, j.Restart));
        Assert.Equal([new("8096", "8096"), new("7359", "7359/udp")], j.Ports);
        Assert.Equal([new("config", "/config"), new("/data/media", "/media:ro")], j.Volumes);
        Assert.Equal([new("*common", "", true)], j.Settings);
        Assert.Contains("environment", j.Locked);
        Assert.Equal(["devices", "healthcheck"], j.Extra);
        Assert.Equal("jelly", j.ContainerName);
        Assert.Equal([new("8989", "8989", true)], f.Services[1].Ports);
        Assert.Equal(["jellyfin"], f.Services[1].After);
        Assert.Equal(new ComposeRow("NOTE", "hello world"), f.Services[1].Settings[1]);
        Assert.StartsWith("jellyfin:", f.Text[j.Start..]);
        Assert.EndsWith("interval: 1m", f.Text.Substring(j.Start, j.Length));
    }

    [Fact]
    public void Changing_a_value_changes_only_that_value()
    {
        Only("""
            -    image: jellyfin/jellyfin:latest  # pinned later
            +    image: jellyfin/jellyfin:10.10  # pinned later
            """, File.Set("jellyfin", "image", "jellyfin/jellyfin:10.10"));
        Only("""
            -    image: 'linuxserver/sonarr:latest'
            +    image: 'linuxserver/sonarr:4'
            """, File.Set("sonarr", "image", "linuxserver/sonarr:4"));
        Only("""
            -    restart: unless-stopped
            +    restart: "no"
            """, File.Set("jellyfin", "restart", "no"));
        Only("""
            -    - 7359:7359/udp
            +    - "7360:7359/udp"
            """, File.SetPort("jellyfin", 1, "7360", "7359/udp"));
        Only("""
            -    volumes: [ "config:/config", '/data/media:/media:ro' ]
            +    volumes: [ "config:/config", '/data/films:/media:ro' ]
            """, File.SetVolume("jellyfin", 1, "/data/films", "/media:ro"));
        Only("""
            -      POSTGRES_USER: me    # who
            +      POSTGRES_USER: you    # who
            """, File.SetSetting("db", 0, "POSTGRES_USER", "you"));
        Only("""
            -      EMPTY:
            +      EMPTY: "42"
            """, File.SetSetting("db", 2, "EMPTY", "42"));
        Only("""
            -      - "NOTE=hello world"
            +      - "NOTE=bye"
            """, File.SetSetting("sonarr", 1, "NOTE", "bye"));
    }

    [Fact]
    public void Adding_goes_in_the_right_place_and_style()
    {
        Only("""
            +    - "8920:8920"
            """, File.SetPort("jellyfin", -1, "8920", "8920"));
        Only("""
            -    volumes: [ "config:/config", '/data/media:/media:ro' ]
            +    volumes: [ "config:/config", '/data/media:/media:ro', /data/tv:/tv ]
            """, File.SetVolume("jellyfin", -1, "/data/tv", "/tv"));
        Only("""
            +      - PGID=1000
            """, File.SetSetting("sonarr", -1, "PGID", "1000"));
        Only("""
            +    restart: always
            """, File.Set("sonarr", "restart", "always"));
        Only("""
            +      db:
            +        condition: service_started
            """, File.SetAfter("sonarr", "db", true));
        Only("""
            +    depends_on:
            +      - sonarr
            """, File.SetAfter("db", "sonarr", true));
    }

    [Fact]
    public void Removing_takes_only_its_own_lines()
    {
        Only("""
            -    - "8096:8096"   # web
            """, File.Remove("jellyfin", "ports", 0));
        Only("""
            -    restart: unless-stopped
            """, File.Set("jellyfin", "restart", ""));
        Only("""
            -    depends_on:
            -      jellyfin:
            -        condition: service_started
            """, File.SetAfter("sonarr", "jellyfin", false));
        var f = File.Remove("jellyfin", "volumes", 0);
        Assert.Contains("    volumes: [ '/data/media:/media:ro' ]", f.Text);
        Assert.Contains("  config:     # keep this one", f.Text); // it has a comment, so it stays
    }

    [Fact]
    public void Volumes_are_declared_while_used()
    {
        var f = ComposeFile.Parse("services:\n  a:\n    image: x\n");
        var g = f.SetVolume("a", -1, "d", "/data");
        Assert.Equal("services:\n  a:\n    image: x\n    volumes:\n      - d:/data\n\nvolumes:\n  d:\n", g.Text);
        // Typing a longer name leaves no half-typed ones behind.
        g = g.SetVolume("a", 0, "da", "/data").SetVolume("a", 0, "data", "/data");
        Assert.Equal("services:\n  a:\n    image: x\n    volumes:\n      - data:/data\n\nvolumes:\n  data:\n", g.Text);
        Assert.Equal(f.Text, g.Remove("a", "volumes", 0).Text);
    }

    [Fact]
    public void Renaming_follows_every_mention()
    {
        var f = File.Rename("jellyfin", "films");
        Assert.Equal(["films", "sonarr", "db"], f.Services.Select(s => s.Name));
        Assert.Equal(["films"], f.Services[1].After);
        Assert.Contains("image: jellyfin/jellyfin:latest  # pinned later", f.Text);
        Assert.Throws<ComposeException>(() => File.Rename("jellyfin", "db"));
        Assert.Throws<ComposeException>(() => File.Rename("jellyfin", "a b"));
    }

    [Fact]
    public void A_container_name_follows_only_when_asked()
    {
        var f = ComposeFile.Parse("services:\n  web:\n    image: a\n    container_name: \"web\" # fixed\n  db:\n    image: b\n    container_name: web-db\n    depends_on: [web]\n");
        Assert.Equal("services:\n  server:\n    image: a\n    container_name: \"server\" # fixed\n  db:\n    image: b\n    container_name: web-db\n    depends_on: [server]\n", f.Rename("web", "server", container: true).Text);
        Assert.Equal("web", f.Rename("web", "server").Services[0].ContainerName);
        // One that has none doesn't get one.
        Assert.DoesNotContain("container_name", ComposeFile.Parse("services:\n  web:\n    image: a\n").Rename("web", "x", container: true).Text);
    }

    [Fact]
    public void Container_names_are_checked()
    {
        var f = ComposeFile.Parse("services:\n  web:\n    image: a\n  db:\n    image: b\n    container_name: data\n");
        Assert.Equal("site", f.SetContainerName("web", "site").Services[0].ContainerName);
        Assert.Equal("${NAME}", f.SetContainerName("web", "${NAME}").Services[0].ContainerName);
        Assert.DoesNotContain("container_name", f.SetContainerName("db", "").Text);
        foreach (var bad in new[] { "a", "-web", "a b", "data" }) Assert.Throws<ComposeException>(() => f.SetContainerName("web", bad));
    }

    [Fact]
    public void Containers_go_by_their_service_unless_several_share_it()
    {
        DockerContainer C(string name, string service) => new(name, name, "a", "running", "Up", "s", []) { Service = service };
        var s = new DockerStack("s", "", "", [C("uptime-kuma", "server"), C("s-web-1", "web"), C("s-web-2", "web"), C("odd", "")]);
        Assert.Equal(["server", "s-web-1", "s-web-2", "odd"], s.Containers.Select(s.NameOf));
    }

    [Fact]
    public void Containers_come_and_go()
    {
        var d = new ComposeDraft("kuma");
        d.Set("image", "louislam/uptime-kuma:1");
        d.Set("restart", "always");
        d.Add("ports", "3001:3001");
        d.Add("volumes", "kuma:/app/data");
        d.Add("environment", "TZ", "Europe/London");
        var f = File.AddService(d);
        Assert.Contains("      EMPTY:\n\n  kuma:\n    image: louislam/uptime-kuma:1\n    restart: always\n    ports:\n      - \"3001:3001\"\n", f.Text);
        Assert.Contains("  config:     # keep this one\n  kuma:\n", f.Text);
        Assert.Equal(File.Text, f.RemoveService("kuma").Text);
        Assert.Equal(["sonarr", "db"], File.RemoveService("jellyfin").Services.Select(s => s.Name));
        Assert.Empty(File.RemoveService("jellyfin").Services[0].After);
        foreach (var start in new[] { "", "services:\n", "services: {}\n", "# just a note\n" })
        {
            var g = ComposeFile.Parse(start).AddService(d);
            Assert.Equal("kuma", Assert.Single(g.Services).Name);
        }
    }

    [Fact]
    public void Shared_or_unusual_parts_are_refused_not_broken()
    {
        Assert.Throws<ComposeException>(() => File.SetSetting("jellyfin", 0, "TZ", "UTC"));
        Assert.Throws<ComposeException>(() => File.SetPort("sonarr", 0, "1", "2"));
        Assert.Throws<ComposeException>(() => File.SetPort("jellyfin", 0, "8096", ""));
        Assert.Throws<ComposeException>(() => File.SetSetting("db", 0, "POSTGRES_PASSWORD", "x"));
    }

    [Theory]
    [InlineData("services:\n  a:\n   image: x\n  b: [\n", 4)]
    [InlineData("services:\n  a:\n    image: x\n    image: y\n", 4)]
    [InlineData("services:\n  - a\n", 2)]
    [InlineData("services:\n\ta: 1\n", 2)]
    public void Mistakes_point_at_a_line(string text, int line)
    {
        var ex = Assert.Throws<ComposeException>(() => ComposeFile.Parse(text));
        Assert.InRange(ex.Line, line - 1, line + 1);
        Assert.DoesNotContain("Lin:", ex.Message);
    }

    [Theory]
    [InlineData("yes")] [InlineData("1000")] [InlineData("22:22")] [InlineData("a: b")] [InlineData("a #b")] [InlineData("")] [InlineData(" x ")]
    [InlineData("C:\\dir\"q\"")] [InlineData("*star")] [InlineData("- dash")] [InlineData("${X:-y}")] [InlineData("p@ss,w[o]rd!")] [InlineData("~")] [InlineData("end:")] [InlineData("é😀")] [InlineData("it's")]
    public void Any_value_survives_the_round_trip(string value)
    {
        foreach (var text in new[] { "services:\n  a:\n    environment:\n      K: v\n", "services:\n  a:\n    environment: {K: v}\n", "services:\n  a:\n    environment: ['K=v']\n", "services:\n  a:\n    environment:\n      K: 'v'\n" })
        {
            var f = ComposeFile.Parse(text).SetSetting("a", 0, "K", value);
            Assert.Equal(new ComposeRow("K", value), Assert.Single(f.Services[0].Settings));
            f = f.SetSetting("a", -1, "L", value);
            Assert.Equal(new ComposeRow("L", value), f.Services[0].Settings[1]);
        }
    }

    [Fact]
    public void Windows_line_endings_and_a_missing_last_one_are_fine()
    {
        var f = ComposeFile.Parse("services:\r\n  a:\r\n    image: x").SetPort("a", -1, "80", "80");
        Assert.Equal("services:\n  a:\n    image: x\n    ports:\n      - \"80:80\"\n", f.Text);
        f = ComposeFile.Parse("services:\n  a:\n").Set("a", "image", "nginx");
        Assert.Equal("services:\n  a:\n    image: nginx\n", f.Text);
    }

    // ---------------------------------------------------------------- .env

    [Fact]
    public void Passwords_go_to_env_and_come_back()
    {
        var s = new StackFiles(ComposeFile.Parse("services:\n  db:\n    image: x\n  web:\n    image: y\n"), new EnvFile("# mine\nTZ=UTC\n"));
        s = s.SetSetting("db", -1, "DB_PASSWORD", "h");
        s = s.SetSetting("db", 0, "DB_PASSWORD", "hun$ter 2");
        Assert.Contains("DB_PASSWORD: ${DB_PASSWORD}", s.Compose.Text);
        Assert.Equal("# mine\nTZ=UTC\nDB_PASSWORD='hun$ter 2'\n", s.Env.Text);
        Assert.Equal("hun$ter 2", s.Shown(s.Compose.Services[0].Settings[0]));
        // Another container's different password gets a name of its own.
        s = s.SetSetting("web", -1, "DB_PASSWORD", "other");
        Assert.Contains("${WEB_DB_PASSWORD}", s.Compose.Text);
        s = s.RemoveSetting("web", 0);
        Assert.Null(s.Env.Get("WEB_DB_PASSWORD"));
        Assert.Equal("hun$ter 2", s.Env.Get("DB_PASSWORD"));
    }

    [Theory]
    [InlineData("simple")] [InlineData("it's $5 \"now\"")] [InlineData("a#b")] [InlineData("")] [InlineData("back\\slash's")] [InlineData("two\nlines")]
    public void Env_values_survive(string v) => Assert.Equal(v, new EnvFile("A=1\n").Set("B", v).Set("A", "2").Get("B"));

    [Theory]
    [InlineData('"')]
    [InlineData('\'')]
    public void Env_values_can_span_lines(char q)
    {
        var e = new EnvFile($"A=1\nexport KEY={q}-----BEGIN\nX=not a value\n\n-----END{q} # mine\nB=2\n");
        Assert.Equal([("A", "1"), ("KEY", "-----BEGIN\nX=not a value\n\n-----END"), ("B", "2")], e.Values);
        Assert.Equal("A=1\nB=2\n", e.Remove("KEY").Text);
        Assert.Equal("A=1\nKEY=x\nB=2\n", e.Set("KEY", "x").Text);
        Assert.Equal(e.Text.Replace("KEY", "CERT"), e.Rename("KEY", "CERT").Text);
        Assert.Equal(e.Get("KEY"), new EnvFile("KEY=old\n").Merge(e).Get("KEY"));
        // Quotes that are never closed are just part of the value.
        Assert.Equal([("A", $"{q}open"), ("B", "2")], new EnvFile($"A={q}open\nB=2\n").Values);
    }

    [Fact]
    public void A_new_password_never_replaces_another()
    {
        var s = new StackFiles(ComposeFile.Parse("services:\n  app:\n    image: x\n"), new EnvFile("DB_PASSWORD=one\nAPP_DB_PASSWORD=two\n"));
        var t = s.SetSetting("app", -1, "DB_PASSWORD", "three");
        Assert.Equal([("DB_PASSWORD", "one"), ("APP_DB_PASSWORD", "two"), ("APP_DB_PASSWORD_2", "three")], t.Env.Values);
        Assert.Contains("DB_PASSWORD: ${APP_DB_PASSWORD_2}", t.Compose.Text);
        var pasted = s.Add(DockerRun.Parse("docker run --name app2 -e DB_PASSWORD=one x").Draft);
        Assert.Equal(s.Env.Text, pasted.Env.Text);
    }

    [Fact]
    public void Problems_are_found_before_deploying()
    {
        var s = new StackFiles(ComposeFile.Parse("""
            services:
              a:
                ports: ["80:80", "127.0.0.1:81:80", "53:53/udp", "53:53/tcp"]
                environment:
                  X: ${MISSING}   # ${COMMENTED}
                  Y: ${FINE:-1} $${NOT_ONE}
              b:
                image: x
                ports: ["80:8080", "90:90"]
            """), new EnvFile(""));
        Assert.Equal(["a needs an image", "Port 80 is used twice", "Port 90 is already used by nas", "MISSING isn't set in .env"], s.Problems(new Dictionary<int, string> { [90] = "nas" }));
    }

    /// <summary>The editor reads the file while it's being typed, so every half-finished state must give a file or a ComposeException.</summary>
    [Fact]
    public void Half_typed_files_never_throw_anything_unexpected()
    {
        const string full = "# x\nservices:\n  web: &w\n    image: \"nginx:1\"\n    ports: [\"80:80\", 8098:3000]\n    environment: {A: 'b', C: \"d\"}\n    volumes:\n      - data:/x\n      - type: bind\n        source: /a\n    command: >\n      run it\n  two:\n    <<: *w\n    depends_on: [web]\nvolumes:\n  data:\n";
        var texts = Enumerable.Range(0, full.Length + 1).Select(n => full[..n])
            .Concat(Enumerable.Range(0, full.Length).Select(n => full.Remove(n, 1)))
            .Concat(Enumerable.Range(0, full.Length).SelectMany(n => new[] { "[", "{", "\"", ":", "\t", "*", "&", "!", "- ", "\n", "|", "%", "---\n" }.Select(x => full.Insert(n, x))))
            .Append("services:\n  wiki:\n    image: ghcr.io/requarks/wiki:2\n    ports: [8098:3000\n    restart: always\n");
        foreach (var t in texts)
        {
            try { var f = ComposeFile.Parse(t); _ = f.Services; _ = new StackFiles(f, new EnvFile("")).Problems(new Dictionary<int, string>()); }
            catch (ComposeException) { }
            catch (Exception ex) { Assert.Fail($"{ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}\n---\n{t}"); }
        }
    }
}
