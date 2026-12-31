using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Pdc.Core.Docker;

/// <summary>A stack's data. Key: its name in the compose file. Fixed: its real name doesn't come from the stack's.</summary>
public sealed record PackVolume(string Key, string Name, bool Fixed, bool External, long Size)
{
    /// <summary>What it's called in a stack with this name.</summary>
    public string For(string stack) => Fixed ? Name : $"{stack}_{Key}";
}

public sealed record PackImage(string Name, string Id, long Size);

/// <summary>What an exported stack has in it. Kept in the file as pdc-stack.json.</summary>
public sealed record PackList(int Format, string Name, DateTimeOffset Made, string Architecture, IReadOnlyList<PackImage> Images, bool HasEnv, IReadOnlyList<PackVolume> Volumes, IReadOnlyList<string> LeftOut)
{
    /// <summary>The names in a .env that was left out, so they can be filled in again.</summary>
    public IReadOnlyList<string> EnvNames { get; init; } = [];
}

/// <summary>What could be exported. Missing: images it uses that aren't on the machine.</summary>
public sealed record PackPlan(string Architecture, IReadOnlyList<PackImage> Images, IReadOnlyList<string> Missing, IReadOnlyList<PackVolume> Volumes, IReadOnlyList<string> LeftOut);

/// <summary>A pack that was opened to look at.</summary>
public sealed record OpenPack(string Path, PackList List, string Compose, string Env, long Unpacked);

/// <summary>
/// A stack in one ZIP file: its compose file, images, and if wanted its .env and data. The images and
/// volumes are TAR files inside it, which PDC passes on without unpacking them on this PC.
/// </summary>
public static partial class StackPack
{
    private const int Format = 1;
    private const string ListFile = "pdc-stack.json", ComposeFileName = "compose.yaml", EnvName = ".env", ImagesFile = "images.tar";
    private const string Mark = "==pdc==";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9_.-]{0,200}$")] private static partial Regex GoodVolume();
    private static string Q(string s) => "'" + s.Replace("'", "'\\''") + "'";
    private static string Tar(int i) => $"volumes/{i + 1}.tar";
    /// <summary>Docker keeps volumes where only root can read them.</summary>
    private const string Root = "S=; [ \"$(id -u)\" = 0 ] || S=sudo";

    // ---------------------------------------------------------------- export

    /// <summary>Asks the machine what the stack really uses, once its variables are filled in.</summary>
    public static async Task<PackPlan> PlanAsync(Func<string, string?, TimeSpan, Action<string>?, CancellationToken, Task<CommandResult>> run, DockerStack s, IReadOnlyList<DockerImage> images, IReadOnlyDictionary<string, long> sizes, CancellationToken ct = default)
    {
        string Config(string name) => $"{DockerStacks.Compose(s with { Name = name })} --profile '*' config --format json";
        var r = await run(DockerStacks.RunScript, $$$"""
            # pdc-move look {{{s.Name}}}
            cd {{{Q(s.Folder)}}} || exit 1
            docker version --format '{{.Server.Arch}}'
            echo {{{Mark}}}
            {{{Config(s.Name)}}} 2>/dev/null || { {{{Config(s.Name)}}} > /dev/null; exit 1; }
            echo {{{Mark}}}
            {{{Config("pdc-name-check")}}} 2>/dev/null
            echo {{{Mark}}}
            docker volume ls -q | while read -r v; do docker volume inspect -f '{{.Name}}|{{.Driver}}|{{len .Options}}' "$v"; done
            """, TimeSpan.FromSeconds(60), null, ct);
        if (!r.Ok) throw new InvalidOperationException(DockerStacks.Why(r));
        var p = r.Output.Split(Mark + "\n");
        if (p.Length != 4) throw new InvalidOperationException("The Docker machine's answer didn't make sense.");
        return Plan(p[0].Trim(), p[1], p[2], p[3], s.Name, images, sizes);
    }

    internal static PackPlan Plan(string architecture, string config, string renamed, string volumes, string stack, IReadOnlyList<DockerImage> images, IReadOnlyDictionary<string, long> sizes)
    {
        using var doc = JsonDocument.Parse(config);
        using var other = JsonDocument.Parse(renamed);
        static IEnumerable<JsonProperty> Each(JsonElement e, string k) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Object ? v.EnumerateObject() : [];
        static string? Str(JsonElement e, string k) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        // Volumes that are really a network share or the like: their data isn't in Docker's folder.
        var plain = volumes.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim().Split('|')).Where(l => l.Length == 3).ToDictionary(l => l[0], l => l[1] == "local" && l[2] == "0");
        var (vols, left) = (new List<PackVolume>(), new List<string>());
        foreach (var v in Each(doc.RootElement, "volumes"))
        {
            var name = Str(v.Value, "name") ?? $"{stack}_{v.Name}";
            if (!plain.TryGetValue(name, out var ours)) continue; // never made, so there's nothing in it
            if (!ours) { left.Add($"{name} (a volume kept elsewhere)"); continue; }
            if (!GoodVolume().IsMatch(name) || !GoodVolume().IsMatch(v.Name)) { left.Add($"{name} (a volume)"); continue; }
            var then = Each(other.RootElement, "volumes").FirstOrDefault(o => o.Name == v.Name);
            var isFixed = then.Value.ValueKind != JsonValueKind.Undefined && Str(then.Value, "name") == name;
            vols.Add(new(v.Name, name, isFixed, v.Value.ValueKind == JsonValueKind.Object && v.Value.TryGetProperty("external", out var x) && x.ValueKind == JsonValueKind.True, sizes.GetValueOrDefault(name)));
        }
        var (have, missing) = (new List<PackImage>(), new List<string>());
        foreach (var service in Each(doc.RootElement, "services"))
        {
            // A service that's only built has no image here; compose names what it built after the stack.
            var image = Str(service.Value, "image") ?? $"{stack}-{service.Name}";
            var full = DockerImage.Full(image);
            if (images.FirstOrDefault(i => i.Reference.Length > 0 && DockerImage.Full(i.Reference) == full) is { } i) { if (have.All(h => h.Name != i.Reference)) have.Add(new(i.Reference, i.Id, i.Size)); }
            else if (!missing.Contains(image)) missing.Add(image);
            if (service.Value.TryGetProperty("volumes", out var m) && m.ValueKind == JsonValueKind.Array)
                foreach (var e in m.EnumerateArray())
                    if (Str(e, "type") == "bind" && Str(e, "source") is { } folder) left.Add(folder);
                    else if (Str(e, "type") == "volume" && Str(e, "source") is null) left.Add($"{Str(e, "target")} in {service.Name} (a volume without a name)");
        }
        foreach (var kind in new[] { "configs", "secrets" })
            left.AddRange(Each(doc.RootElement, kind).Select(c => Str(c.Value, "file")).OfType<string>());
        return new(architecture, have, missing, vols, left.Distinct().ToList());
    }

    /// <summary>Stops what uses the volumes. When this side goes away, for whatever reason, it all starts again.</summary>
    internal static string PauseScript(string stack, IEnumerable<PackVolume> volumes) => $"""
        # pdc-move pause {stack}
        # Losing the connection must not end this before it has started everything again.
        trap '' PIPE HUP
        ids=$(for f in {Q("label=com.docker.compose.project=" + stack)} {string.Join(' ', volumes.Select(v => Q("volume=" + v.Name)))}; do docker ps -q --filter "$f"; done | sort -u)
        [ -z "$ids" ] || docker stop $ids > /dev/null || {"{"} docker start $ids > /dev/null; echo "The stack couldn't be stopped."; exit 1; {"}"}
        echo ready
        cat > /dev/null
        [ -z "$ids" ] || docker start $ids > /dev/null
        """;

    internal static string ReadVolumeScript(string name) => $"# pdc-move read-volume {name}\n{Root}\nd=$(docker volume inspect -f '{{{{.Mountpoint}}}}' {Q(name)}) || exit 1\n$S tar -C \"$d\" --numeric-owner -cf - .";

    public static Task ExportAsync(IDockerCopy copy, DockerStack s, StackSource files, PackPlan plan, bool env, bool data, string path, Action<CopyProgress> say, CancellationToken ct) =>
        ImageFiles.WholeAsync(path, async f =>
        {
            using var zip = new ZipArchive(f, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8);
            async Task Text(string name, string text)
            {
                await using var e = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
                await e.WriteAsync(Encoding.UTF8.GetBytes(text), ct).ConfigureAwait(false);
            }
            async Task Fetch(string name, string script, string what, long size)
            {
                say(new(what, 0, 0));
                await using var e = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
                // The size Docker gives isn't exactly what comes over, so it's only good enough for a rough bar.
                var r = await copy.DownloadAsync(script, e, n => say(new(what, n, Math.Max(n, size))), ct).ConfigureAwait(false);
                if (!r.Ok) throw new InvalidOperationException($"{what} failed: {r.Last}");
            }
            await Text(ComposeFileName, files.Compose).ConfigureAwait(false);
            if (env) await Text(EnvName, files.Env).ConfigureAwait(false);
            if (plan.Images.Count > 0) await Fetch(ImagesFile, ImageFiles.SaveScript(plan.Images.Select(i => i.Name)), "Copying its images", plan.Images.DistinctBy(i => i.Id).Sum(i => i.Size)).ConfigureAwait(false);
            var volumes = data ? plan.Volumes : [];
            if (volumes.Count > 0)
            {
                say(new($"Stopping {s.Name}", 0, 0));
                await using var pause = await copy.HoldAsync(PauseScript(s.Name, volumes), ct).ConfigureAwait(false);
                foreach (var (v, i) in volumes.Select((v, i) => (v, i))) await Fetch(Tar(i), ReadVolumeScript(v.Name), $"Copying the data in {v.Name}", v.Size).ConfigureAwait(false);
                say(new($"Starting {s.Name} again", 0, 0));
            }
            var left = data ? plan.LeftOut : [.. plan.LeftOut, .. plan.Volumes.Select(v => $"{v.Name} (a volume)")];
            await Text(ListFile, JsonSerializer.Serialize(new PackList(Format, s.Name, DateTimeOffset.Now, plan.Architecture, plan.Images, env, volumes, left) { EnvNames = env ? [] : new EnvFile(files.Env).Values.Select(v => v.Name).Distinct().ToList() }, Json)).ConfigureAwait(false);
        });

    // ---------------------------------------------------------------- import

    /// <summary>Reads what a file has in it. It may come from anyone, so nothing in it is taken on trust.</summary>
    public static OpenPack Open(string path)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            string? Text(string name)
            {
                if (zip.GetEntry(name) is not { } e) return null;
                using var r = new StreamReader(e.Open(), Encoding.UTF8);
                var some = new char[2_000_001];
                var n = r.ReadBlock(some);
                return n < some.Length ? new string(some, 0, n) : throw new InvalidDataException("too long");
            }
            if (Text(ListFile) is not { } json) throw new InvalidOperationException("That isn't a stack that PDC exported.");
            var l = JsonSerializer.Deserialize<PackList>(json) ?? throw new JsonException();
            if (l.Format > Format) throw new InvalidOperationException("A newer PDC made that file. Update PDC to import it.");
            if (l.Name is null || l.Images is null || l.Volumes is null || l.LeftOut is null || l.Images.Contains(null!) || l.LeftOut.Contains(null!) || Text(ComposeFileName) is not { } compose
                || (l.Images.Count > 0 && zip.GetEntry(ImagesFile) is null)
                || l.Volumes.Where((v, i) => v is null || !GoodVolume().IsMatch(v.Key ?? "") || !GoodVolume().IsMatch(v.Name ?? "") || zip.GetEntry(Tar(i)) is null).Any()) throw new InvalidDataException("incomplete");
            l = l with { EnvNames = (l.EnvNames ?? []).Where(n => EnvFile.IsName(n ?? "")).ToList() };
            return new(path, l, compose, Text(EnvName) ?? "", zip.Entries.Sum(e => e.Length));
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException) { throw new InvalidOperationException("That file is damaged, or isn't a stack that PDC exported."); }
    }

    /// <summary>On every volume an import makes, saying which import. Undoing one only deletes its own.</summary>
    private const string Label = "pdc.import";
    private const string ReadLabel = "docker volume inspect -f '{{index .Labels \"" + Label + "\"}}'";

    /// <summary>Fills a new volume. One that's already there is never touched.</summary>
    internal static string WriteVolumeScript(PackVolume v, string stack, string import)
    {
        var (name, labels) = (Q(v.For(stack)), v.External ? "" : $"--label com.docker.compose.project={stack} --label com.docker.compose.volume={v.Key} ");
        return $"""
            # pdc-move write-volume {v.For(stack)}
            {Root}
            if docker volume inspect {name} > /dev/null 2>&1; then echo "There's already a volume called {v.For(stack)}." >&2; exit 3; fi
            docker volume create --label {Label}={import} {labels}{name} > /dev/null || exit 3
            if [ "$({ReadLabel} {name})" != {import} ]; then echo "There's already a volume called {v.For(stack)}." >&2; exit 3; fi
            d=$(docker volume inspect -f '{"{{.Mountpoint}}"}' {name}) && $S tar -C "$d" --numeric-owner -xpf -
            """;
    }

    /// <summary>
    /// Loads the images and data, then the stack. If anything fails before the stack's files are
    /// saved, the volumes it made are deleted again.
    /// </summary>
    /// <param name="deploy">Saves the files, and starts the stack if that was asked for. Calls back once they're saved.</param>
    public static async Task ImportAsync(IDockerCopy copy, OpenPack pack, string name, Func<Action, Task> deploy, Action<CopyProgress> say, CancellationToken ct)
    {
        if (!DockerStacks.IsName(name)) throw new InvalidOperationException($"\"{name}\" isn't a name a stack can have.");
        var made = new List<string>();
        var import = Guid.NewGuid().ToString("n");
        var saved = false;
        try
        {
            using var zip = ZipFile.OpenRead(pack.Path);
            async Task<CommandResult> Send(string file, string script, string what)
            {
                var e = zip.GetEntry(file)!;
                say(new(what, 0, e.Length));
                await using var from = e.Open();
                return await copy.UploadAsync(script, from, n => say(new(what, n, e.Length)), ct).ConfigureAwait(false);
            }
            if (pack.List.Images.Count > 0 && await Send(ImagesFile, ImageFiles.LoadScript, "Loading its images").ConfigureAwait(false) is { Ok: false } bad)
                throw new InvalidOperationException($"Loading the images failed: {bad.Last}");
            foreach (var (v, i) in pack.List.Volumes.Select((v, i) => (v, i)))
            {
                var called = v.For(name);
                // Counted as made even when cancelled halfway; its label tells then. Code 3 means it wasn't.
                made.Add(called);
                var r = await Send(Tar(i), WriteVolumeScript(v, name, import), $"Copying the data into {called}").ConfigureAwait(false);
                if (r.Code == 3) made.Remove(called);
                if (!r.Ok) throw new InvalidOperationException(r.Code == 3 ? r.Last : $"Copying the data into {called} failed: {r.Last}");
            }
            say(new($"Setting up {name}", 0, 0));
            await deploy(() => saved = true).ConfigureAwait(false);
        }
        catch when (!saved && made.Count > 0)
        {
            say(new("Tidying up", 0, 0));
            // The other side may still be closing its files after being cut off.
            try { await copy.DownloadAsync($"# pdc-move undo\nfor v in {string.Join(' ', made.Select(Q))}; do [ \"$({ReadLabel} \"$v\" 2>/dev/null)\" = {import} ] || continue; for i in 1 2 3 4 5; do docker volume rm -f \"$v\" > /dev/null 2>&1 && break; sleep 1; done; done", Stream.Null).ConfigureAwait(false); }
            catch (IOException) { /* not reachable any more */ }
            throw;
        }
    }
}
